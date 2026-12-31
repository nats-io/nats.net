using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream.Models;
#if NETSTANDARD
using Random = NATS.Client.Core.Internal.NetStandardExtensions.Random;
#endif

namespace NATS.Client.JetStream;

/// <summary>
/// NATS JetStream ordered consumer.
/// </summary>
public class NatsJSOrderedConsumer : INatsJSConsumer
{
    private readonly ILogger<NatsJSOrderedConsumer> _logger;
    private readonly string _stream;
    private readonly NatsJSContext _context;
    private readonly NatsJSOrderedConsumerOpts _opts;
    private readonly CancellationToken _cancellationToken;
    private ulong _fetchSeq;
    private string _fetchConsumerName = string.Empty;
    private long _serial;

    /// <summary>
    /// Creates a new NATS JetStream ordered consumer.
    /// </summary>
    /// <param name="stream">Name of the stream.</param>
    /// <param name="context">NATS JetStream context.</param>
    /// <param name="opts">Consumer options.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel consume and fetch operations.</param>
    public NatsJSOrderedConsumer(string stream, NatsJSContext context, NatsJSOrderedConsumerOpts opts, CancellationToken cancellationToken)
    {
        _logger = context.Connection.Opts.LoggerFactory.CreateLogger<NatsJSOrderedConsumer>();
        _stream = stream;
        _context = context;
        _opts = opts;
        _cancellationToken = cancellationToken;

        // For ordered consumer we start with an empty consumer info object
        // since consumers are created and updated during fetch and consume.
        Info = new ConsumerInfo()
        {
            Name = string.Empty,
            StreamName = string.Empty,
        };
    }

    /// <summary>
    /// Consumer info object created during consume and fetch operations.
    /// </summary>
    public ConsumerInfo Info { get; private set; }

    /// <summary>
    /// Consume messages from the stream in order.
    /// </summary>
    /// <param name="serializer">Serializer to use for the message type.</param>
    /// <param name="opts">Consume options.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel consume operation.</param>
    /// <typeparam name="T">Serialized message data type.</typeparam>
    /// <returns>Asynchronous enumeration which can be used in a <c>await foreach</c> loop.</returns>
    /// <exception cref="NatsJSProtocolException">There was a JetStream server error.</exception>
    public async IAsyncEnumerable<INatsJSMsg<T>> ConsumeAsync<T>(
        INatsDeserialize<T>? serializer = default,
        NatsJSConsumeOpts? opts = default,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        opts ??= _context.Opts.DefaultConsumeOpts;
        var consumerName = string.Empty;
        var notificationHandler = opts.NotificationHandler;

        try
        {
            cancellationToken = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken, cancellationToken).Token;

            ulong seq = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                if (_context.Connection is NatsConnection { IsDisposed: true })
                    yield break;

                var consumer = await RecreateConsumer(consumerName, seq, cancellationToken);
                consumerName = consumer.Info.Name;
                _logger.LogInformation(NatsJSLogEvents.NewConsumer, "Created {ConsumerName} with sequence {Seq}", consumerName, seq);

                ulong cseq = 0;
                NatsJSProtocolException? protocolException = default;

                await using (var cc = await consumer.OrderedConsumeInternalAsync(serializer, opts, cancellationToken))
                {
                    cc.MarkReaderActive();
                    try
                    {
                        while (true)
                        {
                            // We have to check every call to WaitToReadAsync and TryRead for
                            // protocol exceptions individually because we can't yield return
                            // within try-catch.
                            try
                            {
                                var read = await cc.Msgs.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
                                if (!read)
                                    break;
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                            catch (NatsJSProtocolException pe)
                            {
                                protocolException = pe;
                                goto CONSUME_LOOP;
                            }
                            catch (NatsConnectionFailedException)
                            {
                                // Connection has permanently failed, stop consuming and rethrow
                                throw;
                            }
                            catch (NatsJSException e) when (e is not NatsJSProtocolException and not NatsJSConnectionException and not NatsJSTimeoutException)
                            {
                                // Consumer-related errors (like 503 threshold exceeded), stop consuming and rethrow
                                throw;
                            }
                            catch (NatsJSConnectionException e)
                            {
                                _logger.LogWarning(NatsJSLogEvents.Retry, "{Error}. Retrying...", e.Message);
                                goto CONSUME_LOOP;
                            }
                            catch (NatsJSTimeoutException e)
                            {
                                notificationHandler?.Invoke(NatsJSTimeoutNotification.Default, cancellationToken);
                                _logger.LogWarning(NatsJSLogEvents.Retry, "{Error}. Retrying...", e.Message);
                                goto CONSUME_LOOP;
                            }

                            while (true)
                            {
                                NatsJSMsg<T> msg;

                                var canRead = cc.Msgs.TryRead(out msg);
                                if (!canRead)
                                    break;

                                if (msg.Metadata is not { } metadata)
                                    continue;

                                var expected = cseq + 1;
                                if (metadata.Sequence.Consumer != expected)
                                {
                                    _logger.LogWarning(NatsJSLogEvents.Retry, "Consumer sequence mismatch. Expected {Expected}, was {SequenceConsumer}. Retrying...", expected, metadata.Sequence.Consumer);
                                    goto CONSUME_LOOP;
                                }

                                seq = metadata.Sequence.Stream;
                                cseq = metadata.Sequence.Consumer;

                                yield return msg;
                            }
                        }
                    }
                    finally
                    {
                        cc.MarkReaderInactive();
                    }
                }

            CONSUME_LOOP:

                _logger.LogWarning(NatsJSLogEvents.Internal, "Consumer loop exited");

                if (protocolException != null)
                {
                    if (protocolException
                        is { HeaderCode: 409, HeaderMessage: NatsHeaders.Messages.ConsumerDeleted }
                        or { HeaderCode: 404 })
                    {
                        // Ignore missing consumer errors and let the
                        // consumer be recreated above.
                    }
                    else
                    {
                        await TryDeleteConsumer(consumerName, cancellationToken);
                        throw protocolException;
                    }
                }

                if (await TryDeleteConsumer(consumerName, cancellationToken))
                {
                    consumerName = string.Empty;
                }
            }
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(consumerName))
                await TryDeleteConsumer(consumerName, cancellationToken);
        }
    }

    /// <summary>
    /// Fetch messages from the stream in order.
    /// </summary>
    /// <param name="opts">Fetch options.</param>
    /// <param name="serializer">Serializer to use for the message type.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel fetch operation.</param>
    /// <typeparam name="T">Serialized message data type.</typeparam>
    /// <returns>Asynchronous enumeration which can be used in a <c>await foreach</c> loop.</returns>
    public async IAsyncEnumerable<INatsJSMsg<T>> FetchAsync<T>(
        NatsJSFetchOpts opts,
        INatsDeserialize<T>? serializer = default,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        cancellationToken = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken, cancellationToken).Token;
        var processed = 0;
        var bytesProcessed = 0;

        var retry = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            if ((opts.MaxMsgs.HasValue && processed >= opts.MaxMsgs) || (opts.MaxBytes.HasValue && bytesProcessed >= opts.MaxBytes))
                yield break;

            var mismatch = false;
            ulong cseq = 0;

            var consumer = await RecreateConsumer(_fetchConsumerName, _fetchSeq, cancellationToken);
            _fetchConsumerName = consumer.Info.Name;

            try
            {
                // Ordered consumers do not ACK, so there is nothing to gain from a drain on cancel.
                var fetchOpts = opts with { MaxMsgs = opts.MaxMsgs - processed, MaxBytes = opts.MaxBytes - bytesProcessed, DrainOnCancel = false };

                await foreach (var msg in consumer.FetchAsync(fetchOpts, serializer, cancellationToken))
                {
                    if (msg.Metadata is not { } metadata)
                        continue;

                    var expected = cseq + 1;
                    if (metadata.Sequence.Consumer != expected)
                    {
                        _logger.LogWarning(NatsJSLogEvents.Retry, "Consumer sequence mismatch. Expected {Expected}, was {SequenceConsumer}. Retrying...", expected, metadata.Sequence.Consumer);
                        mismatch = true;
                        break;
                    }

                    _fetchSeq = metadata.Sequence.Stream;
                    cseq = metadata.Sequence.Consumer;

                    processed++;
                    bytesProcessed += msg.Size;

                    yield return msg;
                }
            }
            finally
            {
                var deleted = await TryDeleteConsumer(_fetchConsumerName, cancellationToken);

                if (deleted)
                    _fetchConsumerName = string.Empty;
            }

            if (!mismatch)
                yield break;

            if (retry == _opts.MaxResetAttempts)
            {
                throw new NatsJSException("Maximum number of retry attempts reached.");
            }

            await _context.Connection.Opts.BackoffWithJitterAsync(retry++, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<INatsJSMsg<T>> FetchNoWaitAsync<T>(
        NatsJSFetchOpts opts,
        INatsDeserialize<T>? serializer = default,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        cancellationToken = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken, cancellationToken).Token;
        var processed = 0;
        var bytesProcessed = 0;

        var retry = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            if ((opts.MaxMsgs.HasValue && processed >= opts.MaxMsgs) || (opts.MaxBytes.HasValue && bytesProcessed >= opts.MaxBytes))
                yield break;

            var mismatch = false;
            ulong cseq = 0;
            var consumer = await RecreateConsumer(_fetchConsumerName, _fetchSeq, cancellationToken);
            _fetchConsumerName = consumer.Info.Name;

            try
            {
                // Ordered consumers do not ACK, so there is nothing to gain from a drain on cancel.
                var fetchOpts = opts with { MaxMsgs = opts.MaxMsgs - processed, MaxBytes = opts.MaxBytes - bytesProcessed, DrainOnCancel = false };

                await foreach (var msg in consumer.FetchNoWaitAsync(fetchOpts, serializer, cancellationToken))
                {
                    if (msg.Metadata is not { } metadata)
                        continue;

                    var expected = cseq + 1;
                    if (metadata.Sequence.Consumer != expected)
                    {
                        _logger.LogWarning(NatsJSLogEvents.Retry, "Consumer sequence mismatch. Expected {Expected}, was {SequenceConsumer}. Retrying...", expected, metadata.Sequence.Consumer);
                        mismatch = true;
                        break;
                    }

                    _fetchSeq = metadata.Sequence.Stream;
                    cseq = metadata.Sequence.Consumer;

                    processed++;
                    bytesProcessed += msg.Size;

                    yield return msg;
                }
            }
            finally
            {
                var deleted = await TryDeleteConsumer(_fetchConsumerName, cancellationToken);

                if (deleted)
                    _fetchConsumerName = string.Empty;
            }

            if (!mismatch)
                yield break;

            if (retry == _opts.MaxResetAttempts)
            {
                throw new NatsJSException("Maximum number of retry attempts reached.");
            }

            await _context.Connection.Opts.BackoffWithJitterAsync(retry++, cancellationToken);
        }
    }

    /// <summary>
    /// Get the next message from the stream in order.
    /// </summary>
    /// <param name="serializer">Serializer to use for the message type.</param>
    /// <param name="opts">Next options.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the underlying fetch operation.</param>
    /// <typeparam name="T">Serialized message data type.</typeparam>
    /// <returns>The next NATS JetStream message in order.</returns>
    public async ValueTask<INatsJSMsg<T>?> NextAsync<T>(INatsDeserialize<T>? serializer = default, NatsJSNextOpts? opts = default, CancellationToken cancellationToken = default)
    {
        opts ??= _context.Opts.DefaultNextOpts;

        var fetchOpts = new NatsJSFetchOpts
        {
            MaxMsgs = 1,
            IdleHeartbeat = opts.IdleHeartbeat,
            Expires = opts.Expires,
            NotificationHandler = opts.NotificationHandler,
        };

        await foreach (var msg in FetchAsync(fetchOpts, serializer, cancellationToken))
        {
            return msg;
        }

        return default;
    }

    /// <summary>
    /// For ordered consumer this is a no-op.
    /// </summary>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the API call.</param>
    public ValueTask RefreshAsync(CancellationToken cancellationToken = default) => default;

    /// <summary>
    /// For ordered consumer this is a no-op since ordered consumers use ephemeral consumers.
    /// </summary>
    /// <param name="group">The priority group name to unpin.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the API call.</param>
    public ValueTask UnpinAsync(string group, CancellationToken cancellationToken = default) => default;

    /// <summary>
    /// Not supported for ordered consumers, which recreate their underlying ephemeral consumer to seek.
    /// </summary>
    /// <param name="seq">Stream sequence to reset to.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the API call.</param>
    /// <returns>A faulted task.</returns>
    /// <exception cref="NotSupportedException">Always.</exception>
    public ValueTask<ConsumerResetResponse> ResetAsync(ulong seq = 0, CancellationToken cancellationToken = default)
        => new(Task.FromException<ConsumerResetResponse>(new NotSupportedException("Ordered consumers cannot be reset; they recreate their underlying consumer to seek.")));

    private async Task<NatsJSConsumer> RecreateConsumer(string consumer, ulong seq, CancellationToken cancellationToken)
    {
        var consumerOpts = _opts;

        if (seq > 0)
        {
            consumerOpts = _opts with
            {
                OptStartSeq = seq + 1,
                DeliverPolicy = ConsumerConfigDeliverPolicy.ByStartSequence,
                OptStartTime = default,
            };

            if (consumer != string.Empty)
            {
                for (var i = 1; ; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        await _context.DeleteConsumerAsync(_stream, consumer, cancellationToken);
                        break;
                    }
                    catch (NatsJSApiNoResponseException)
                    {
                    }
                    catch (NatsJSApiException apiException)
                    {
                        if (apiException.Error.Code == 404)
                        {
                            break;
                        }
                    }

                    if (i == _opts.MaxResetAttempts)
                    {
                        throw new NatsJSException("Maximum number of delete attempts reached.");
                    }
                }
            }
        }

        var name = string.IsNullOrEmpty(_opts.NamePrefix)
            ? Nuid.NewNuid()
            : $"{_opts.NamePrefix}_{Interlocked.Increment(ref _serial)}";

        ConsumerInfo info;
        for (var i = 0; ; i++)
        {
            try
            {
                info = await _context.CreateOrderedConsumerInternalAsync(_stream, name, consumerOpts, cancellationToken);
                break;
            }
            catch (NatsJSApiNoResponseException)
            {
            }
            catch (NatsJSApiException apiException) when (apiException.Error.Code == 503)
            {
            }

            if (i == _opts.MaxResetAttempts)
            {
                throw new NatsJSException("Maximum number of create attempts reached.");
            }

            await _context.Connection.Opts.BackoffWithJitterAsync(i);
        }

        Info = info;

        return new NatsJSConsumer(_context, info);
    }

    private async ValueTask<bool> TryDeleteConsumer(string consumerName, CancellationToken cancellationToken)
    {
        try
        {
            return await _context.DeleteConsumerAsync(_stream, consumerName, cancellationToken);
        }
        catch
        {
            return false;
        }
    }
}
