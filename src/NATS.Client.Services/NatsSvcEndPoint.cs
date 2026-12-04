using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.Core.Internal;

namespace NATS.Client.Services;

/// <summary>
/// NATS service endpoint.
/// </summary>
public interface INatsSvcEndpoint : IAsyncDisposable
{
    /// <summary>
    /// Number of requests received.
    /// </summary>
    long Requests { get; }

    /// <summary>
    /// Total processing time in nanoseconds.
    /// </summary>
    long ProcessingTime { get; }

    /// <summary>
    /// Number of errors.
    /// </summary>
    long Errors { get; }

    /// <summary>
    /// Last error message.
    /// </summary>
    string? LastError { get; }

    /// <summary>
    /// Average processing time in nanoseconds.
    /// </summary>
    long AverageProcessingTime { get; }

    /// <summary>
    /// Endpoint metadata.
    /// </summary>
    IDictionary<string, string>? Metadata { get; }

    /// <summary>
    /// The name of the endpoint.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// The subject name to subscribe to.
    /// </summary>
    string Subject { get; }

    /// <summary>
    /// Endpoint queue group.
    /// </summary>
    /// <remarks>
    /// If specified, the subscriber will join this queue group. Subscribers with the same queue group name,
    /// become a queue group, and only one randomly chosen subscriber of the queue group will
    /// consume a message each time a message is received by the queue group.
    /// </remarks>
    string? QueueGroup { get; }
}

/// <summary>
/// Endpoint base class exposing general stats.
/// </summary>
public abstract class NatsSvcEndpointBase : NatsSubBase, INatsSvcEndpoint
{
    protected NatsSvcEndpointBase(INatsConnection connection, string subject, string? queueGroup, NatsSubOpts? opts)
        : base(connection, connection.SubscriptionManager, subject, queueGroup, opts)
    {
    }

    /// <inheritdoc/>
    public abstract long Requests { get; }

    /// <inheritdoc/>
    public abstract long ProcessingTime { get; }

    /// <inheritdoc/>
    public abstract long Errors { get; }

    /// <inheritdoc/>
    public abstract string? LastError { get; }

    /// <inheritdoc/>
    public abstract long AverageProcessingTime { get; }

    /// <inheritdoc/>
    public abstract IDictionary<string, string>? Metadata { get; }

    /// <inheritdoc/>
    public abstract string Name { get; }

    internal abstract void IncrementErrors();

    internal abstract void SetLastError(string error);
}

/// <summary>
/// NATS service endpoint.
/// </summary>
/// <typeparam name="T">Serialized type to use when receiving data.</typeparam>
public class NatsSvcEndpoint<T> : NatsSvcEndpointBase
{
    private readonly ILogger _logger;
    private readonly Func<NatsSvcMsg<T>, ValueTask> _handler;
    private readonly INatsConnection _nats;
    private readonly CancellationToken _cancellationToken;
    private readonly Channel<NatsSvcMsg<T>> _channel;
    private readonly INatsDeserialize<T> _serializer;
    private readonly Task _handlerTask;

    private long _requests;
    private long _errors;
    private long _processingTime;
    private string? _lastError;

    /// <summary>
    /// Creates a new instance of <see cref="NatsSvcEndpoint{T}"/>.
    /// </summary>
    /// <param name="nats">NATS connection.</param>
    /// <param name="queueGroup">Queue group.</param>
    /// <param name="name">Optional endpoint name.</param>
    /// <param name="handler">Callback function to handle messages received.</param>
    /// <param name="subject">Optional subject name.</param>
    /// <param name="metadata">Endpoint metadata.</param>
    /// <param name="serializer">Serializer to use for the message type.</param>
    /// <param name="opts">Subscription options.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the API call.</param>
    public NatsSvcEndpoint(INatsConnection nats, string? queueGroup, string name, Func<NatsSvcMsg<T>, ValueTask> handler, string subject, IDictionary<string, string>? metadata, INatsDeserialize<T> serializer, NatsSubOpts? opts, CancellationToken cancellationToken)
        : this(nats, queueGroup, name, handler, subject, metadata, serializer, opts, concurrency: 1, cancellationToken)
    {
    }

    internal NatsSvcEndpoint(INatsConnection nats, string? queueGroup, string name, Func<NatsSvcMsg<T>, ValueTask> handler, string subject, IDictionary<string, string>? metadata, INatsDeserialize<T> serializer, NatsSubOpts? opts, int concurrency, CancellationToken cancellationToken)
        : base(nats, subject, queueGroup, opts)
    {
        _logger = nats.Opts.LoggerFactory.CreateLogger<NatsSvcEndpoint<T>>();
        _handler = handler;
        _nats = nats;
        Name = name;
        Metadata = metadata;
        _cancellationToken = cancellationToken;
        _serializer = serializer;

        // Use DropNewest mode with drop callback to avoid blocking the socket reader
        Channel<NatsSvcMsg<T>>? channel = null;
        channel = Channel.CreateBounded<NatsSvcMsg<T>>(
            _nats.GetBoundedChannelOpts(opts?.ChannelOpts),
            svcMsg => _nats.OnMessageDropped(this, channel?.Reader.Count ?? 0, svcMsg.Msg));
        _channel = channel;

        // Each handler loop takes the next message from the shared channel, so up to
        // 'concurrency' messages are handled at the same time. Draining or disposing
        // completes the channel, and the endpoint waits for every loop to finish.
        _handlerTask = concurrency == 1
            ? Task.Run(HandlerLoop)
            : Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Task.Run(HandlerLoop)));
    }

    /// <inheritdoc/>
    public override string Name { get; }

    /// <inheritdoc/>
    public override long Requests => Volatile.Read(ref _requests);

    /// <inheritdoc/>
    public override long ProcessingTime => Volatile.Read(ref _processingTime);

    /// <inheritdoc/>
    public override long Errors => Volatile.Read(ref _errors);

    /// <inheritdoc/>
    public override string? LastError => Volatile.Read(ref _lastError);

    /// <inheritdoc/>
    public override long AverageProcessingTime => Requests == 0 ? 0 : ProcessingTime / Requests;

    /// <inheritdoc/>
    public override IDictionary<string, string>? Metadata { get; }

    /// <inheritdoc/>
    public override async ValueTask DrainAsync(CancellationToken cancellationToken = default)
    {
        await base.DrainAsync(cancellationToken).ConfigureAwait(false);
        await _handlerTask.ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _handlerTask;
    }

    internal override void IncrementErrors() => Interlocked.Increment(ref _errors);

    internal override void SetLastError(string error) => Interlocked.Exchange(ref _lastError, error);

    internal ValueTask StartAsync(CancellationToken cancellationToken) =>
        _nats.AddSubAsync(this, cancellationToken);

    protected override async ValueTask ReceiveInternalAsync(
        string subject,
        string? replyTo,
        ReadOnlySequence<byte>? headersBuffer,
        ReadOnlySequence<byte> payloadBuffer)
    {
        NatsMsg<T> msg;
        Exception? exception;
        try
        {
            msg = NatsMsg<T>.BuildInternal(subject, replyTo, headersBuffer, payloadBuffer, _nats, _nats.HeaderParser, _serializer, replyParentContext: default, subscriptionSubject: Subject, queueGroup: QueueGroup);
            exception = msg.Error;
        }
        catch (Exception e)
        {
            _logger.LogError(NatsSvcLogEvents.Endpoint, e, "Endpoint {Name} error building message", Name);
            exception = e;

            // Make sure we have a valid message
            // so handler can reply with an error.
            msg = new NatsMsg<T>(subject, replyTo, subject.Length + (replyTo?.Length ?? 0), default, default, _nats);
        }

        // Hand the receive activity to the base class so a failure part way through the
        // hand-off is recorded against the right span, and so a message that never reaches
        // the handler loop still has its activity ended.
        ReceiveActivity = msg.Headers?.Activity;

        if (exception is not null)
        {
            _logger.LogWarning(NatsSvcLogEvents.Endpoint, exception, "Endpoint {Name} error receiving message", Name);
        }

        await _channel.Writer.WriteAsync(new NatsSvcMsg<T>(msg, this, exception), _cancellationToken);

        ResetSlowConsumer(_channel.Reader.Count);
    }

    protected override void TryComplete() => _channel.Writer.TryComplete();

    private async Task HandlerLoop()
    {
        var stopwatch = new Stopwatch();
        try
        {
            await foreach (var svcMsg in _channel.Reader.ReadAllAsync(_cancellationToken).ConfigureAwait(false))
            {
                // Handler exceptions get an error reply below, but the code around the handler can
                // throw too, e.g. an ActivityListener callback when the activity is ended. That must
                // not take this loop down with it: only cancellation or a completed channel ends it.
                try
                {
                    Interlocked.Increment(ref _requests);
                    stopwatch.Restart();

                    // The endpoint is the server side of the request, so this message's receive
                    // activity is the span its handling belongs to. Make it current for the
                    // duration of the handler so spans the handler starts nest under it: receive
                    // activities are kept off the ambient context because they are created on the
                    // read loop, but this is the handler loop's own task and the ambient value is
                    // put back below.
                    var activity = svcMsg.Headers?.Activity;
                    var ambient = Activity.Current;
                    if (activity is not null)
                        Activity.Current = activity;

                    try
                    {
                        await _handler(svcMsg).ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        Telemetry.SetException(activity, e);

                        int code;
                        string message;
                        string body;
                        if (e is NatsSvcEndpointException epe)
                        {
                            code = epe.Code;
                            message = epe.Message;
                            body = epe.Body;
                        }
                        else
                        {
                            // Do not expose exceptions unless explicitly
                            // thrown as NatsSvcEndpointException
                            code = 999;
                            message = "Handler error";
                            body = string.Empty;

                            // Only log unknown exceptions
                            _logger.LogError(NatsSvcLogEvents.Endpoint, e, "Endpoint {Name} error processing message", Name);
                        }

                        try
                        {
                            if (string.IsNullOrWhiteSpace(body))
                            {
                                await svcMsg.ReplyErrorAsync(code, message, cancellationToken: _cancellationToken);
                            }
                            else
                            {
                                await svcMsg.ReplyErrorAsync(code, message, data: Encoding.UTF8.GetBytes(body), cancellationToken: _cancellationToken);
                            }
                        }
                        catch (Exception e1)
                        {
                            _logger.LogError(NatsSvcLogEvents.Endpoint, e1, "Endpoint {Name} error responding", Name);
                        }
                    }
                    finally
                    {
                        Interlocked.Add(ref _processingTime, ToNanos(stopwatch.Elapsed));

                        // Restore before ending: EndActivity preserves whatever is current, and
                        // right now that is the activity about to be stopped.
                        Telemetry.RestoreCurrentActivity(ambient);

                        // The endpoint consumes the message itself rather than handing it to an
                        // ActivityEndingMsgReader, so nothing downstream would ever end this.
                        Telemetry.EndActivity(activity);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _logger.LogError(NatsSvcLogEvents.Endpoint, e, "Endpoint {Name} error handling message", Name);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            _logger.LogError(NatsSvcLogEvents.Endpoint, e, "Endpoint {Name} error in handler loop", Name);
        }
    }

    private long ToNanos(TimeSpan timeSpan) => (long)(timeSpan.TotalMilliseconds * 1_000_000);
}
