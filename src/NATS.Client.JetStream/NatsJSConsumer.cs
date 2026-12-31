using System.Runtime.CompilerServices;
using System.Threading.Channels;
using NATS.Client.Core;
using NATS.Client.JetStream.Internal;
using NATS.Client.JetStream.Models;

namespace NATS.Client.JetStream;

/// <summary>
/// Represents a NATS JetStream consumer.
/// </summary>
public class NatsJSConsumer : INatsJSConsumer
{
    private readonly NatsJSContext _context;
    private readonly string _stream;
    private readonly string _consumer;
#if NET9_0_OR_GREATER
    private readonly System.Threading.Lock _pinIdLock = new();
#else
    private readonly object _pinIdLock = new();
#endif
    private volatile bool _deleted;
    private string? _pinId;

    internal NatsJSConsumer(NatsJSContext context, ConsumerInfo info)
    {
        _context = context;
        Info = info;
        _stream = Info.StreamName;
        _consumer = Info.Name;
    }

    /// <inheritdoc />
    public ConsumerInfo Info { get; private set; }

    /// <summary>
    /// Delete this consumer.
    /// </summary>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the API call.</param>
    /// <returns>Whether delete was successful or not.</returns>
    /// <exception cref="NatsJSException">There was an issue retrieving the response.</exception>
    /// <exception cref="NatsJSApiException">Server responded with an error.</exception>
    /// <remarks>After deletion this object can't be used anymore.</remarks>
    /// <exception cref="NatsJSApiException">Server responded with an error.</exception>
    /// <exception cref="NatsJSException">There is an error sending the message or this consumer object isn't valid anymore because it was deleted earlier.</exception>
    public async ValueTask<bool> DeleteAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDeleted();
        return _deleted = await _context.DeleteConsumerAsync(_stream, _consumer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts an enumerator consuming messages from the stream using this consumer.
    /// </summary>
    /// <param name="serializer">Serializer to use for the message type.</param>
    /// <param name="opts">Consume options. (default: <c>MaxMsgs</c> 1,000)</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the call.</param>
    /// <typeparam name="T">Message type to deserialize.</typeparam>
    /// <returns>Async enumerable of messages which can be used in a <c>await foreach</c> loop.</returns>
    /// <exception cref="NatsJSProtocolException">Consumer is deleted, it's push based or request sent to server is invalid.</exception>
    /// <exception cref="NatsConnectionFailedException">Connection has permanently failed and cannot be recovered.</exception>
    /// <exception cref="NatsJSException">Consumer-related errors, such as the consumer being deleted after too many consecutive 503 errors.</exception>
    public async IAsyncEnumerable<INatsJSMsg<T>> ConsumeAsync<T>(
        INatsDeserialize<T>? serializer = default,
        NatsJSConsumeOpts? opts = default,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        opts ??= _context.Opts.DefaultConsumeOpts;
        var drainOnCancel = opts.DrainOnCancel;
        await using var cc = await ConsumeInternalAsync<T>(serializer, opts, cancellationToken).ConfigureAwait(false);
        cc.MarkReaderActive();

        // When draining on cancel we keep reading buffered messages until the channel
        // completes instead of bailing out immediately. The drain stops pulling, fences
        // in-flight messages with a PING/PONG and completes the channel, leaving the
        // connection usable so handlers can still ACK the messages they receive.
        var draining = false;
        var drainTask = default(ValueTask);
        try
        {
            while (true)
            {
                // We have to check calls individually since we can't use yield return in try-catch blocks.
                // WaitToReadAsync throws if the token is already canceled (even with buffered
                // messages), so the catch below is the single place that reacts to cancellation:
                // start the drain when DrainOnCancel is set, otherwise stop.
                bool ready;
                try
                {
                    ready = await cc.Msgs.WaitToReadAsync(draining ? CancellationToken.None : cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (drainOnCancel && !draining)
                    {
                        draining = true;
                        drainTask = cc.DrainAsync();
                        continue;
                    }

                    ready = false;
                }
                catch (NatsConnectionFailedException)
                {
                    // Connection has permanently failed, stop consuming and rethrow
                    throw;
                }
                catch (NatsJSException)
                {
                    // Consumer-related errors (like 503 threshold exceeded), stop consuming and rethrow
                    throw;
                }

                if (!ready)
                    yield break;

                while (true)
                {
                    // Stop promptly on cancel unless we are draining, in which case we
                    // keep reading the buffered messages until the channel completes.
                    if (!draining && cancellationToken.IsCancellationRequested)
                        break;

                    bool read;
                    NatsJSMsg<T> jsMsg;
                    try
                    {
                        read = cc.Msgs.TryRead(out jsMsg);
                    }
                    catch (OperationCanceledException)
                    {
                        read = false;
                        jsMsg = default;
                    }
                    catch (NatsConnectionFailedException)
                    {
                        // Connection has permanently failed, stop consuming and rethrow
                        throw;
                    }
                    catch (NatsJSException)
                    {
                        // Consumer-related errors (like 503 threshold exceeded), stop consuming and rethrow
                        throw;
                    }

                    if (!read)
                        break;

                    // if yield is blocked by the application code, we don't want
                    // heartbeat timer kicking in and issuing unnecessary pull requests.
                    cc.StopHeartbeatTimer();
                    yield return jsMsg;
                    cc.ResetHeartbeatTimer();
                    cc.Delivered(jsMsg.Size);
                }
            }
        }
        finally
        {
            cc.MarkReaderInactive();

            // Observe the drain completion. DrainAsync swallows cancellation and
            // connection errors internally, so this does not throw on the normal path.
            if (draining)
                await drainTask.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Consume a single message from the stream using this consumer.
    /// </summary>
    /// <param name="serializer">Serializer to use for the message type.</param>
    /// <param name="opts">Next message options. (default: 30 seconds timeout)</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the call.</param>
    /// <typeparam name="T">Message type to deserialize.</typeparam>
    /// <returns>Message retrieved from the stream or <c>NULL</c></returns>
    /// <exception cref="NatsJSProtocolException">Consumer is deleted, it's push based or request sent to server is invalid.</exception>
    /// <exception cref="NatsJSException">There is an error sending the message or this consumer object isn't valid anymore because it was deleted earlier.</exception>
    /// <remarks>
    /// <para>
    /// If the request to server expires (in 30 seconds by default) this call returns <c>NULL</c>.
    /// </para>
    /// <para>
    /// This method is implemented as a fetch with <c>MaxMsgs=1</c> which means every request will create a new subscription
    /// on the NATS server. This would be inefficient if you're consuming a lot of messages and you should consider using
    /// fetch or consume methods.
    /// </para>
    /// </remarks>
    /// <example>
    /// The following example shows how you might process messages:
    /// <code lang="C#">
    /// var next = await consumer.NextAsync&lt;Data&gt;();
    /// if (next is { } msg)
    /// {
    ///     // process the message
    ///     await msg.AckAsync();
    /// }
    /// </code>
    /// </example>
    public async ValueTask<INatsJSMsg<T>?> NextAsync<T>(INatsDeserialize<T>? serializer = default, NatsJSNextOpts? opts = default, CancellationToken cancellationToken = default)
    {
        ThrowIfDeleted();
        ThrowIfPinned("next");
        opts ??= _context.Opts.DefaultNextOpts;
        serializer ??= _context.Connection.Opts.SerializerRegistry.GetDeserializer<T>();

        await using var f = await FetchInternalAsync<T>(
            new NatsJSFetchOpts
            {
                MaxMsgs = 1,
                IdleHeartbeat = opts.IdleHeartbeat,
                Expires = opts.Expires,
                NotificationHandler = opts.NotificationHandler,
                PriorityGroup = opts.PriorityGroup,
            },
            serializer,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        f.MarkReaderActive();
        try
        {
            if (opts.DrainOnCancel)
            {
                await foreach (var natsJSMsg in ReadAllDrainOnCancelAsync(f, cancellationToken).ConfigureAwait(false))
                {
                    return natsJSMsg;
                }

                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }

            await foreach (var natsJSMsg in f.Msgs.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                return natsJSMsg;
            }
        }
        finally
        {
            f.MarkReaderInactive();
        }

        return null;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<INatsJSMsg<T>> FetchAsync<T>(
        NatsJSFetchOpts opts,
        INatsDeserialize<T>? serializer = default,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDeleted();
        ThrowIfPinned("fetch");
        serializer ??= _context.Connection.Opts.SerializerRegistry.GetDeserializer<T>();

        await using var fc = await FetchInternalAsync<T>(opts, serializer, cancellationToken).ConfigureAwait(false);
        fc.MarkReaderActive();
        try
        {
            if (opts.DrainOnCancel)
            {
                await foreach (var jsMsg in ReadAllDrainOnCancelAsync(fc, cancellationToken).ConfigureAwait(false))
                {
                    fc.StopHeartbeatTimer();
                    yield return jsMsg;
                    fc.ResetHeartbeatTimer();
                }

                yield break;
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                // We have to check calls individually since we can't use yield return in try-catch blocks.
                bool ready;
                try
                {
                    ready = await fc.Msgs.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    ready = false;
                }

                if (!ready)
                    yield break;

                while (!cancellationToken.IsCancellationRequested)
                {
                    bool read;
                    NatsJSMsg<T> jsMsg;
                    try
                    {
                        read = fc.Msgs.TryRead(out jsMsg);
                    }
                    catch (OperationCanceledException)
                    {
                        read = false;
                        jsMsg = default;
                    }

                    if (!read)
                        break;

                    // if yield is blocked by the application code, we don't want
                    // heartbeat timer kicking in and issuing unnecessary pull requests.
                    fc.StopHeartbeatTimer();
                    yield return jsMsg;
                    fc.ResetHeartbeatTimer();
                }
            }
        }
        finally
        {
            fc.MarkReaderInactive();
        }
    }

    /// <summary>
    /// Consume a set number of messages from the stream using this consumer.
    /// Returns immediately if no messages are available.
    /// </summary>
    /// <param name="serializer">Serializer to use for the message type.</param>
    /// <param name="opts">Fetch options. (default: <c>MaxMsgs</c> 1,000 and timeout is ignored)</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the call.</param>
    /// <typeparam name="T">Message type to deserialize.</typeparam>
    /// <returns>Async enumerable of messages which can be used in a <c>await foreach</c> loop.</returns>
    /// <exception cref="NatsJSProtocolException">Consumer is deleted, it's push based or request sent to server is invalid.</exception>
    /// <exception cref="NatsJSException">There is an error sending the message or this consumer object isn't valid anymore because it was deleted earlier.</exception>
    /// <remarks>
    /// <para>
    /// This method will return immediately if no messages are available.
    /// </para>
    /// <para>
    /// Using this method is discouraged because it might create an unnecessary load on your cluster.
    /// Use <c>Consume</c> or <c>Fetch</c> instead.
    /// </para>
    /// </remarks>
    /// <example>
    /// <para>
    /// However, there are scenarios where this method is useful. For example if your application is
    /// processing messages in batches infrequently (for example every 5 minutes) you might want to
    /// consider <c>FetchNoWait</c>. You must make sure to count your messages and stop fetching
    /// if you received all of them in one call, meaning when <c>count &lt; MaxMsgs</c>.
    /// </para>
    /// <code>
    /// const int max = 10;
    /// var count = 0;
    ///
    /// await foreach (var msg in consumer.FetchAllNoWaitAsync&lt;int&gt;(new NatsJSFetchOpts { MaxMsgs = max }))
    /// {
    ///     count++;
    ///     Process(msg);
    ///     await msg.AckAsync();
    /// }
    ///
    /// if (count &lt; max)
    /// {
    ///     // No more messages. Pause for more.
    ///     await Task.Delay(TimeSpan.FromMinutes(5));
    /// }
    /// </code>
    /// </example>
    public async IAsyncEnumerable<INatsJSMsg<T>> FetchNoWaitAsync<T>(
        NatsJSFetchOpts opts,
        INatsDeserialize<T>? serializer = default,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDeleted();
        ThrowIfPinned("fetch");
        serializer ??= _context.Connection.Opts.SerializerRegistry.GetDeserializer<T>();

        await using var fc = await FetchInternalAsync<T>(opts with { NoWait = true }, serializer, cancellationToken).ConfigureAwait(false);
        fc.MarkReaderActive();
        try
        {
            var msgs = opts.DrainOnCancel
                ? ReadAllDrainOnCancelAsync(fc, cancellationToken)
                : fc.Msgs.ReadAllAsync(cancellationToken);

            await foreach (var jsMsg in msgs.ConfigureAwait(false))
            {
                // if yield is blocked by the application code, we don't want
                // heartbeat timer kicking in and issuing unnecessary pull requests.
                fc.StopHeartbeatTimer();
                yield return jsMsg;
                fc.ResetHeartbeatTimer();
            }
        }
        finally
        {
            fc.MarkReaderInactive();
        }
    }

    /// <inheritdoc />
    public async ValueTask RefreshAsync(CancellationToken cancellationToken = default) =>
        Info = await _context.JSRequestResponseAsync<object, ConsumerInfo>(
            subject: $"{_context.Opts.Prefix}.CONSUMER.INFO.{_stream}.{_consumer}",
            request: null,
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask UnpinAsync(string group, CancellationToken cancellationToken = default)
    {
        ThrowIfDeleted();
        await _context.UnpinConsumerAsync(_stream, _consumer, group, cancellationToken).ConfigureAwait(false);
        SetPinId(null);
    }

    /// <inheritdoc />
    public async ValueTask<ConsumerResetResponse> ResetAsync(ulong seq = 0, CancellationToken cancellationToken = default)
    {
        ThrowIfDeleted();
        var response = await _context.ResetConsumerAsync(_stream, _consumer, seq, cancellationToken).ConfigureAwait(false);

        // The reset response is a superset of consumer info.
        Info = response;
        return response;
    }

    /// <summary>
    /// Gets the current pin ID for pinned client priority policy.
    /// </summary>
    /// <returns>The pin ID or null if not pinned.</returns>
    internal string? GetPinId()
    {
        lock (_pinIdLock)
        {
            return _pinId;
        }
    }

    /// <summary>
    /// Sets the pin ID for pinned client priority policy.
    /// </summary>
    /// <param name="pinId">The pin ID to set, or null to clear.</param>
    internal void SetPinId(string? pinId)
    {
        lock (_pinIdLock)
        {
            _pinId = pinId;
        }
    }

    internal async ValueTask<NatsJSConsume<T>> ConsumeInternalAsync<T>(INatsDeserialize<T>? serializer = default, NatsJSConsumeOpts? opts = default, CancellationToken cancellationToken = default)
    {
        ThrowIfDeleted();
        cancellationToken.ThrowIfCancellationRequested();

        opts ??= new NatsJSConsumeOpts();
        serializer ??= _context.Connection.Opts.SerializerRegistry.GetDeserializer<T>();
        var inbox = _context.NewBaseInbox();

        var max = NatsJSOptsDefaults.SetMax(opts.MaxMsgs, opts.MaxBytes, opts.ThresholdMsgs, opts.ThresholdBytes);
        var timeouts = NatsJSOptsDefaults.SetTimeouts(opts.Expires, opts.IdleHeartbeat);

        var requestOpts = BuildRequestOpts(opts.MaxMsgs);

        var sub = new NatsJSConsume<T>(
            stream: _stream,
            consumer: _consumer,
            context: _context,
            subject: inbox,
            queueGroup: default,
            serializer: serializer,
            opts: requestOpts,
            maxMsgs: max.MaxMsgs,
            maxBytes: max.MaxBytes,
            thresholdMsgs: max.ThresholdMsgs,
            thresholdBytes: max.ThresholdBytes,
            expires: timeouts.Expires,
            idle: timeouts.IdleHeartbeat,
            notificationHandler: opts.NotificationHandler,
            priorityGroup: opts.PriorityGroup,
            maxConsecutive503Errors: opts.MaxConsecutive503Errors,
            jsConsumer: this,
            cancellationToken: cancellationToken);

        await _context.Connection.AddSubAsync(sub: sub, cancellationToken).ConfigureAwait(false);

        // Start consuming with the first Pull Request
        await sub.CallMsgNextAsync(
            "init",
            new ConsumerGetnextRequest
            {
                Batch = max.MaxMsgs,
                MaxBytes = max.MaxBytes,
                IdleHeartbeat = timeouts.IdleHeartbeat,
                Expires = timeouts.Expires,
                Group = opts.PriorityGroup?.Group,
                MinPending = opts.PriorityGroup?.MinPending ?? 0,
                MinAckPending = opts.PriorityGroup?.MinAckPending ?? 0,
                Priority = opts.PriorityGroup?.Priority ?? 0,
                Id = GetPinId(),
            },
            cancellationToken).ConfigureAwait(false);

        sub.ResetHeartbeatTimer();

        return sub;
    }

    internal async ValueTask<NatsJSOrderedConsume<T>> OrderedConsumeInternalAsync<T>(INatsDeserialize<T>? serializer, NatsJSConsumeOpts opts, CancellationToken cancellationToken)
    {
        ThrowIfDeleted();

        serializer ??= _context.Connection.Opts.SerializerRegistry.GetDeserializer<T>();
        var inbox = _context.NewBaseInbox();

        var max = NatsJSOptsDefaults.SetMax(opts.MaxMsgs, opts.MaxBytes, opts.ThresholdMsgs, opts.ThresholdBytes);
        var timeouts = NatsJSOptsDefaults.SetTimeouts(opts.Expires, opts.IdleHeartbeat);

        var requestOpts = BuildRequestOpts(opts.MaxMsgs);

        var sub = new NatsJSOrderedConsume<T>(
            stream: _stream,
            consumer: _consumer,
            context: _context,
            subject: inbox,
            queueGroup: default,
            serializer: serializer,
            opts: requestOpts,
            maxMsgs: max.MaxMsgs,
            maxBytes: max.MaxBytes,
            thresholdMsgs: max.ThresholdMsgs,
            thresholdBytes: max.ThresholdBytes,
            expires: timeouts.Expires,
            idle: timeouts.IdleHeartbeat,
            cancellationToken: cancellationToken);

        await _context.Connection.AddSubAsync(sub: sub, cancellationToken).ConfigureAwait(false);

        // Start consuming with the first Pull Request
        await sub.CallMsgNextAsync(
            "init",
            new ConsumerGetnextRequest
            {
                Batch = max.MaxMsgs,
                MaxBytes = max.MaxBytes,
                IdleHeartbeat = timeouts.IdleHeartbeat,
                Expires = timeouts.Expires,
            },
            cancellationToken).ConfigureAwait(false);

        sub.ResetHeartbeatTimer();

        return sub;
    }

    internal async ValueTask<NatsJSFetch<T>> FetchInternalAsync<T>(
        NatsJSFetchOpts opts,
        INatsDeserialize<T>? serializer = default,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDeleted();
        cancellationToken.ThrowIfCancellationRequested();
        serializer ??= _context.Connection.Opts.SerializerRegistry.GetDeserializer<T>();

        var inbox = _context.NewBaseInbox();

        var max = NatsJSOptsDefaults.SetMax(opts.MaxMsgs, opts.MaxBytes);
        var timeouts = NatsJSOptsDefaults.SetTimeouts(opts.Expires, opts.IdleHeartbeat);

        var requestOpts = BuildRequestOpts(opts.MaxMsgs);

        var sub = new NatsJSFetch<T>(
            stream: _stream,
            consumer: _consumer,
            context: _context,
            subject: inbox,
            queueGroup: default,
            serializer: serializer,
            opts: requestOpts,
            maxMsgs: max.MaxMsgs,
            maxBytes: max.MaxBytes,
            expires: timeouts.Expires,
            notificationHandler: opts.NotificationHandler,
            idle: timeouts.IdleHeartbeat,
            priorityGroup: opts.PriorityGroup,
            jsConsumer: this,
            cancellationToken: cancellationToken);

        await _context.Connection.AddSubAsync(sub: sub, cancellationToken).ConfigureAwait(false);

        await sub.CallMsgNextAsync(
            opts.NoWait

                // When no wait is set we don't need to send the idle heartbeat and expiration
                // If no message is available the server will respond with a 404 immediately
                // If messages are available the server will send a 408 direct after the last message
                ? new ConsumerGetnextRequest
                {
                    Batch = max.MaxMsgs,
                    MaxBytes = max.MaxBytes,
                    NoWait = opts.NoWait,
                    Group = opts.PriorityGroup?.Group,
                    MinPending = opts.PriorityGroup?.MinPending ?? 0,
                    MinAckPending = opts.PriorityGroup?.MinAckPending ?? 0,
                    Priority = opts.PriorityGroup?.Priority ?? 0,
                    Id = GetPinId(),
                }
                : new ConsumerGetnextRequest
                {
                    Batch = max.MaxMsgs,
                    MaxBytes = max.MaxBytes,
                    IdleHeartbeat = timeouts.IdleHeartbeat,
                    Expires = timeouts.Expires,
                    NoWait = opts.NoWait,
                    Group = opts.PriorityGroup?.Group,
                    MinPending = opts.PriorityGroup?.MinPending ?? 0,
                    MinAckPending = opts.PriorityGroup?.MinAckPending ?? 0,
                    Priority = opts.PriorityGroup?.Priority ?? 0,
                    Id = GetPinId(),
                },
            cancellationToken).ConfigureAwait(false);

        sub.ResetHeartbeatTimer();

        return sub;
    }

    private static NatsSubOpts BuildRequestOpts(int? maxMsgs) =>
        new()
        {
            ChannelOpts = new NatsSubChannelOpts
            {
                // Keep capacity large enough not to block the socket reads.
                // Uses connection's default FullMode (typically DropNewest) to avoid
                // blocking the main NATS TCP connection on slow consumers.
                Capacity = maxMsgs > 0 ? maxMsgs * 2 : 1_000,

                // FullMode intentionally not set - uses connection's SubPendingChannelFullMode
                // (default: DropNewest) to prevent slow consumers from blocking socket reads.
            },
        };

    private void ThrowIfDeleted()
    {
        if (_deleted)
            throw new NatsJSException($"Consumer '{_stream}:{_consumer}' is deleted");
    }

    private void ThrowIfPinned(string operation)
    {
        if (Info.Config.PriorityPolicy == ConsumerConfigPriorityPolicy.PinnedClient)
            throw new NatsJSException($"Pinned client priority policy is not allowed with {operation}. Use Consume instead.");
    }

    // Reads a fetch until its channel completes. When the token is cancelled it starts a
    // drain (UNSUB, then a PING/PONG fence) and keeps reading, so messages the server had
    // already sent are yielded instead of dropped.
    private async IAsyncEnumerable<NatsJSMsg<T>> ReadAllDrainOnCancelAsync<T>(NatsJSFetch<T> fc, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var draining = false;
        var drainTask = default(ValueTask);
        try
        {
            while (true)
            {
                // WaitToReadAsync throws if the token is already cancelled, even with
                // buffered messages, so this is the one place that reacts to cancellation.
                bool ready;
                try
                {
                    ready = await fc.Msgs.WaitToReadAsync(draining ? CancellationToken.None : cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!draining)
                {
                    draining = true;
                    drainTask = fc.DrainAsync();
                    continue;
                }

                if (!ready)
                    yield break;

                while (draining || !cancellationToken.IsCancellationRequested)
                {
                    if (!fc.Msgs.TryRead(out var jsMsg))
                        break;

                    yield return jsMsg;
                }
            }
        }
        finally
        {
            // DrainAsync swallows cancellation and connection errors, so this does not throw.
            if (draining)
                await drainTask.ConfigureAwait(false);
        }
    }
}
