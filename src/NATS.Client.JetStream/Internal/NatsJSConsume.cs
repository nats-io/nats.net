using System.Buffers;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.Core.Commands;
using NATS.Client.Core.Internal;
using NATS.Client.JetStream.Models;

namespace NATS.Client.JetStream.Internal;

internal struct PullRequest
{
    public ConsumerGetnextRequest Request { get; init; }

    public string Origin { get; init; }
}

internal class NatsJSConsume<TMsg> : NatsSubBase
{
    private readonly ILogger _logger;
    private readonly bool _debug;
    private readonly Channel<NatsJSMsg<TMsg>> _userMsgs;
    private readonly Channel<PullRequest> _pullRequests;
    private readonly NatsJSContext _context;
    private readonly string _stream;
    private readonly string _consumer;
    private readonly CancellationToken _cancellationToken;
    private readonly INatsDeserialize<TMsg> _serializer;
    private readonly NatsJSPriorityGroupOpts? _priorityGroup;
    private readonly Timer _timer;
    private readonly Task _pullTask;
    private readonly NatsJSNotificationChannel? _notificationChannel;
    private readonly NatsJSConsumer? _jsConsumer;

    private readonly long _maxMsgs;
    private readonly TimeSpan _expires;
    private readonly TimeSpan _idle;
    private readonly long _hbTimeout;
    private readonly long _thresholdMsgs;
    private readonly long _maxBytes;
    private readonly long _thresholdBytes;
    private readonly int _maxConsecutive503Errors;

#if NET9_0_OR_GREATER
    private readonly System.Threading.Lock _pendingGate = new();
#else
    private readonly object _pendingGate = new();
#endif
    private long _pendingMsgs;
    private long _pendingBytes;
    private int _consecutive503Errors;
    private bool _consumerHasReplied;
    private int _quickRepulls;
    private bool _awaitingQuickRepull;
    private volatile bool _draining;
    private int _timeoutNotified;

    public NatsJSConsume(
        long maxMsgs,
        long thresholdMsgs,
        long maxBytes,
        long thresholdBytes,
        TimeSpan expires,
        TimeSpan idle,
        NatsJSContext context,
        string stream,
        string consumer,
        string subject,
        string? queueGroup,
        Func<INatsJSNotification, CancellationToken, Task>? notificationHandler,
        INatsDeserialize<TMsg> serializer,
        NatsSubOpts? opts,
        NatsJSPriorityGroupOpts? priorityGroup,
        int maxConsecutive503Errors,
        NatsJSConsumer? jsConsumer,
        CancellationToken cancellationToken)
        : base(context.Connection, context.Connection.SubscriptionManager, subject, queueGroup, opts)
    {
        _cancellationToken = cancellationToken;
        _logger = Connection.Opts.LoggerFactory.CreateLogger<NatsJSConsume<TMsg>>();
        _debug = _logger.IsEnabled(LogLevel.Debug);
        _context = context;
        _stream = stream;
        _consumer = consumer;
        _serializer = serializer;
        _priorityGroup = priorityGroup;
        _maxConsecutive503Errors = maxConsecutive503Errors;
        _jsConsumer = jsConsumer;

        if (notificationHandler is { } handler)
        {
            _notificationChannel = new NatsJSNotificationChannel(handler, e => _userMsgs?.Writer.TryComplete(e), cancellationToken);
        }

        _maxMsgs = maxMsgs;
        _thresholdMsgs = thresholdMsgs;
        _maxBytes = maxBytes;
        _thresholdBytes = thresholdBytes;
        _expires = expires;
        _idle = idle;
        _hbTimeout = (int)new TimeSpan(idle.Ticks * 2).TotalMilliseconds;

        if (_debug)
        {
            _logger.LogDebug(
                NatsJSLogEvents.Config,
                "Consume setup maxMsgs:{MaxMsgs}, thresholdMsgs:{ThresholdMsgs}, maxBytes:{MaxBytes}, thresholdBytes:{ThresholdBytes}, expires:{Expires}, idle:{Idle}, hbTimeout:{HbTimeout}",
                maxMsgs,
                thresholdMsgs,
                maxBytes,
                thresholdBytes,
                expires,
                idle,
                _hbTimeout);
        }

        _timer = new Timer(
            static state =>
            {
                var self = (NatsJSConsume<TMsg>)state!;

                // A drain is completing the subscription behind a PING/PONG fence. Don't let
                // the heartbeat callback complete the channel (CompleteStop) and skip the
                // fence, which would drop in-flight messages the drain is meant to preserve.
                if (self._draining)
                    return;

                if (Interlocked.Exchange(ref self._timeoutNotified, 1) == 0)
                {
                    self._notificationChannel?.Notify(NatsJSTimeoutNotification.Default);
                }

                if (self._cancellationToken.IsCancellationRequested)
                {
                    // We complete stop here since heartbeat timeout would kick in
                    // when there are no pull requests or messages left in-flight.
                    self.CompleteStop();
                    return;
                }

                if (self.Connection.ConnectionState == NatsConnectionState.Failed)
                {
                    // Connection has permanently failed, complete the channel with exception
                    self._userMsgs.Writer.TryComplete(new NatsConnectionFailedException("Connection is in failed state"));
                    self.CompleteStop();
                    return;
                }

                if (self.Connection.ConnectionState == NatsConnectionState.Open)
                {
                    self.Pull("heartbeat-timeout", self._maxMsgs, self._maxBytes);
                    self.ResetPending();
                    if (self._debug)
                    {
                        self._logger.LogDebug(
                            NatsJSLogEvents.IdleTimeout,
                            "Idle heartbeat timeout after {Timeout}ns",
                            self._idle);
                    }
                }
            },
            this,
            Timeout.Infinite,
            Timeout.Infinite);

        // This channel is used to pass messages to the user from the subscription.
        // Uses connection's channel options (default DropNewest) to avoid blocking socket reads.
        _userMsgs = Channel.CreateBounded<NatsJSMsg<TMsg>>(
            Connection.GetBoundedChannelOpts(opts?.ChannelOpts),
            msg => Connection.OnMessageDropped(this, _userMsgs?.Reader.Count ?? 0, msg.Msg));
        Msgs = new ActivityEndingMsgReader<NatsJSMsg<TMsg>>(_userMsgs.Reader, this);

        // Capacity as 1 is enough here since it's used for signaling only.
        // Uses DropOldest to avoid blocking - old pull requests are superseded by new ones.
        _pullRequests = Channel.CreateBounded<PullRequest>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        _pullTask = Task.Run(PullLoop);

        ResetPending();
    }

    public ChannelReader<NatsJSMsg<TMsg>> Msgs { get; }

    public ValueTask CallMsgNextAsync(string origin, ConsumerGetnextRequest request, CancellationToken cancellationToken = default)
    {
        if (_cancellationToken.IsCancellationRequested)
            return default;

        if (_debug)
        {
            _logger.LogDebug(
                NatsJSLogEvents.PullRequest,
                "Sending pull request for {Origin} {Msgs}, {Bytes}, pinId={PinId}, expires={Expires}, idleHeartbeat={IdleHeartbeat}, group={Group}",
                origin,
                request.Batch,
                request.MaxBytes,
                request.Id,
                request.Expires,
                request.IdleHeartbeat,
                request.Group);
        }

        return Connection.PublishAsync(
            subject: $"{_context.Opts.Prefix}.CONSUMER.MSG.NEXT.{_stream}.{_consumer}",
            data: request,
            replyTo: Subject,
            serializer: NatsJSJsonSerializer<ConsumerGetnextRequest>.Default,
            cancellationToken: cancellationToken);
    }

    public void StopHeartbeatTimer() => _timer.Change(Timeout.Infinite, Timeout.Infinite);

    public void ResetHeartbeatTimer()
    {
        // Once draining, the heartbeat timer stays stopped so it can't re-arm and complete
        // the channel ahead of the drain fence.
        if (_draining)
            return;

        Interlocked.Exchange(ref _timeoutNotified, 0);
        _timer.Change(_hbTimeout, _hbTimeout);
    }

    public void Delivered(int msgSize)
    {
        lock (_pendingGate)
        {
            if (_pendingMsgs > 0)
                _pendingMsgs--;

            if (_maxBytes > 0)
            {
                _pendingBytes -= msgSize;
                if (_pendingBytes < 0)
                    _pendingBytes = 0;
            }

            CheckPending();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            await DrainOnDisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await _pullTask.ConfigureAwait(false);
#if NETSTANDARD2_0
            _timer.Dispose();
#else
            await _timer.DisposeAsync().ConfigureAwait(false);
#endif
            if (_notificationChannel != null)
            {
                await _notificationChannel.DisposeAsync();
            }
        }
    }

    internal override async ValueTask WriteReconnectCommandsAsync(CommandWriter commandWriter, int sid)
    {
        await base.WriteReconnectCommandsAsync(commandWriter, sid);

        if (_cancellationToken.IsCancellationRequested)
            return;

        // Don't attempt to reconnect if connection has permanently failed
        if (Connection.ConnectionState == NatsConnectionState.Failed)
        {
            _userMsgs.Writer.TryComplete(new NatsConnectionFailedException("Connection is in failed state"));
            return;
        }

        // The consumer must already exist if we're reconnecting
        _consumerHasReplied = true;
        _awaitingQuickRepull = false;

        long maxMsgs = 0;
        long maxBytes = 0;

        // We have to do the pending check here because we can't access
        // the publish method here since the connection state is not open yet
        // and we're just writing the reconnect commands.
        lock (_pendingGate)
        {
            if (_maxBytes > 0 && _pendingBytes <= _thresholdBytes)
            {
                maxBytes = _maxBytes - _pendingBytes;
            }
            else if (_maxBytes == 0 && _pendingMsgs <= _thresholdMsgs && _pendingMsgs < _maxMsgs)
            {
                maxMsgs = _maxMsgs - _pendingMsgs;
            }
        }

        if (maxMsgs > 0 || maxBytes > 0)
        {
            var request = new ConsumerGetnextRequest
            {
                Batch = maxMsgs,
                MaxBytes = maxBytes,
                IdleHeartbeat = _idle,
                Expires = _expires,
                Group = _priorityGroup?.Group,
                MinPending = _priorityGroup?.MinPending ?? 0,
                MinAckPending = _priorityGroup?.MinAckPending ?? 0,
                Priority = _priorityGroup?.Priority ?? 0,
                Id = _jsConsumer?.GetPinId(),
            };

            await commandWriter.PublishAsync(
                subject: $"{_context.Opts.Prefix}.CONSUMER.MSG.NEXT.{_stream}.{_consumer}",
                value: request,
                headers: default,
                replyTo: Subject,
                serializer: NatsJSJsonSerializer<ConsumerGetnextRequest>.Default,
                cancellationToken: CancellationToken.None);

            ResetPending();
        }
    }

    protected override void StopDelivery()
    {
        // Mark draining first so the heartbeat callback, its re-arm, and CompleteStop
        // defer to the drain fence, then stop the timer so it can't pull or complete the
        // channel during the drain.
        _draining = true;
        StopHeartbeatTimer();
    }

    protected override async ValueTask ReceiveInternalAsync(
        string subject,
        string? replyTo,
        ReadOnlySequence<byte>? headersBuffer,
        ReadOnlySequence<byte> payloadBuffer)
    {
        ResetHeartbeatTimer();

        if (subject == Subject)
        {
            if (headersBuffer.HasValue)
            {
                var headers = new NatsHeaders();
                if (Connection.HeaderParser.ParseHeaders(new SequenceReader<byte>(headersBuffer.Value), headers))
                {
                    if (_maxBytes == 0 && headers.TryGetValue("Nats-Pending-Messages", out var natsPendingMsgs))
                    {
                        if (long.TryParse(natsPendingMsgs, out var pendingMsgs))
                        {
                            lock (_pendingGate)
                            {
                                if (_debug)
                                {
                                    _logger.LogDebug(
                                        NatsJSLogEvents.PendingCount,
                                        "Header pending messages current {Pending}",
                                        _pendingMsgs);
                                }

                                _pendingMsgs -= pendingMsgs;
                                if (_pendingMsgs < 0)
                                    _pendingMsgs = 0;

                                if (_debug)
                                {
                                    _logger.LogDebug(
                                        NatsJSLogEvents.PendingCount,
                                        "Header pending messages {Header} {Pending}",
                                        natsPendingMsgs,
                                        _pendingMsgs);
                                }
                            }
                        }
                        else
                        {
                            _logger.LogError(NatsJSLogEvents.PendingCount, "Can't parse Nats-Pending-Messages {Header}", natsPendingMsgs);
                        }
                    }

                    if (_maxBytes > 0 && headers.TryGetValue("Nats-Pending-Bytes", out var natsPendingBytes))
                    {
                        if (long.TryParse(natsPendingBytes, out var pendingBytes))
                        {
                            lock (_pendingGate)
                            {
                                if (_debug)
                                {
                                    _logger.LogDebug(NatsJSLogEvents.PendingCount, "Header pending bytes current {Pending}", _pendingBytes);
                                }

                                _pendingBytes -= pendingBytes;
                                if (_pendingBytes < 0)
                                    _pendingBytes = 0;

                                if (_debug)
                                {
                                    _logger.LogDebug(NatsJSLogEvents.PendingCount, "Header pending bytes {Header} {Pending}", natsPendingBytes, _pendingBytes);
                                }
                            }
                        }
                        else
                        {
                            _logger.LogError(NatsJSLogEvents.PendingCount, "Can't parse Nats-Pending-Bytes {Header}", natsPendingBytes);
                        }
                    }

                    // The 503 of a quick re-pull (see below) doesn't count, so the limit isn't reached any sooner for them
                    var repliesToQuickRepull = _awaitingQuickRepull;
                    _awaitingQuickRepull = false;
                    if (headers.Code != 503)
                        _consumerHasReplied = true;

                    if (headers is { Code: 408, Message: NatsHeaders.Messages.RequestTimeout })
                    {
                    }
                    else if (headers is { Code: 100, Message: NatsHeaders.Messages.IdleHeartbeat })
                    {
                        // No action is required for idle heartbeat notifications.
                        // This branch is intentionally left empty.
                    }
                    else if (headers is { Code: 409, Message: NatsHeaders.Messages.MessageSizeExceedsMaxBytes })
                    {
                        _logger.LogWarning(NatsJSLogEvents.MessageSizeExceedsMaxBytes, "Message Size Exceeds MaxBytes");
                        _notificationChannel?.Notify(NatsJSMessageSizeExceedsMaxBytesNotification.Default);
                    }
                    else if (headers.Code == 409 && string.Equals(headers.MessageText, "Leadership Change", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogDebug(NatsJSLogEvents.LeadershipChange, "Leadership Change");
                        _notificationChannel?.Notify(NatsJSLeadershipChangeNotification.Default);
                        ResetPending();
                    }
                    else if (headers.Code == 423)
                    {
                        _logger.LogDebug(NatsJSLogEvents.PinIdMismatch, "Pin ID Mismatch");
                        NatsJSExtensionsInternal.HandlePinIdMismatch(_jsConsumer, _notificationChannel);
                        ClearPending();
                    }
                    else if (headers.Code == 503)
                    {
                        if (!repliesToQuickRepull)
                        {
                            _consecutive503Errors++;
                            _logger.LogDebug(NatsJSLogEvents.NoResponders, "503 no responders (count: {Count})", _consecutive503Errors);
                        }

                        _notificationChannel?.Notify(NatsJSNoRespondersNotification.Default);
                        ResetPending();

                        // If we've had too many consecutive 503 errors, the consumer likely no longer exists
                        // Check against configured threshold (set to -1 to disable)
                        if (_maxConsecutive503Errors > 0 && _consecutive503Errors >= _maxConsecutive503Errors)
                        {
                            _logger.LogWarning(NatsJSLogEvents.NoResponders, "Consumer appears to be deleted after {Count} consecutive 503 errors", _consecutive503Errors);
                            _userMsgs.Writer.TryComplete(new NatsJSException($"Consumer appears to be deleted after {_consecutive503Errors} consecutive 503 errors"));
                            EndSubscription(NatsSubEndReason.JetStreamError);
                        }
                        else if (!_consumerHasReplied && NatsJSOptsDefaults.TryGetNoRespondersQuickRepullDelay(++_quickRepulls, _idle, out var delay))
                        {
                            // A pull to a just-created consumer can race the propagation of its interest across the cluster.
                            // Until the consumer has replied, pull again shortly rather than wait for the heartbeat timer;
                            // after that, a 503 is left to the timer as before. Until then, nothing else pulls (pending is
                            // at its max, and the delay is within the heartbeat timer's), so this is the only pull out.
                            _logger.LogDebug(NatsJSLogEvents.NoResponders, "503 no responders before the consumer replied; pulling again in {Delay}", delay);
                            _awaitingQuickRepull = true;
                            RepullAfter(delay);
                        }
                    }
                    else if (headers.HasTerminalJSError())
                    {
                        _userMsgs.Writer.TryComplete(new NatsJSProtocolException(headers.Code, headers.Message, headers.MessageText));
                        EndSubscription(NatsSubEndReason.JetStreamError);
                    }
                    else
                    {
                        _logger.LogWarning(NatsJSLogEvents.ProtocolMessage, "Unhandled protocol message: {Code} {Description}", headers.Code, headers.MessageText);
                        _notificationChannel?.Notify(new NatsJSProtocolNotification("Unhandled protocol message", headers.Code, headers.MessageText));
                    }
                }
                else
                {
                    _logger.LogError(
                        NatsJSLogEvents.Headers,
                        "Can't parse headers: {HeadersBuffer}",
                        Encoding.ASCII.GetString(headersBuffer.Value.ToArray()));
                    throw new NatsJSException("Can't parse headers");
                }
            }
            else
            {
                throw new NatsJSException("No header found");
            }

            CheckPending();
        }
        else
        {
            // Reset 503 error counter on successful message
            _consecutive503Errors = 0;
            _consumerHasReplied = true;
            _awaitingQuickRepull = false;

            var msg = new NatsJSMsg<TMsg>(
                NatsMsg<TMsg>.BuildInternal(
                    subject,
                    replyTo,
                    headersBuffer,
                    payloadBuffer,
                    Connection,
                    Connection.HeaderParser,
                    _serializer,
                    replyParentContext: default,
                    subscriptionSubject: Subject,
                    queueGroup: QueueGroup),
                _context);

            ReceiveActivity = msg.Headers?.Activity;

            NatsJSExtensionsInternal.TrySetPinIdFromHeaders(msg.Headers, _jsConsumer);

            // We can't pass cancellation token here because we need to hand
            // the message to the user to be processed. Writer will be completed
            // when the user calls Stop() or when the subscription is closed.
            await _userMsgs.Writer.WriteAsync(msg).ConfigureAwait(false);

            ResetSlowConsumer(_userMsgs.Reader.Count);
        }
    }

    protected override void TryComplete()
    {
        _pullRequests.Writer.TryComplete();
        _userMsgs.Writer.TryComplete();
    }

    private void ResetPending()
    {
        lock (_pendingGate)
        {
            _pendingMsgs = _maxMsgs;
            _pendingBytes = _maxBytes;
        }
    }

    private void ClearPending()
    {
        lock (_pendingGate)
        {
            _pendingMsgs = 0;
            _pendingBytes = 0;
        }
    }

    private void CheckPending()
    {
        lock (_pendingGate)
        {
            if (_maxBytes > 0 && _pendingBytes <= _thresholdBytes)
            {
                if (_debug)
                    _logger.LogDebug(NatsJSLogEvents.PendingCount, "Check pending bytes {Pending}, {MaxBytes}", _pendingBytes, _maxBytes);

                Pull("chk-bytes", _maxMsgs, _maxBytes - _pendingBytes);
                ResetPending();
            }
            else if (_maxBytes == 0 && _pendingMsgs <= _thresholdMsgs && _pendingMsgs < _maxMsgs)
            {
                if (_debug)
                    _logger.LogDebug(NatsJSLogEvents.PendingCount, "Check pending messages {Pending}, {MaxMsgs}", _pendingMsgs, _maxMsgs);

                Pull("chk-msgs", _maxMsgs - _pendingMsgs, 0);
                ResetPending();
            }
        }
    }

    private void CompleteStop()
    {
        if (_debug)
        {
            _logger.LogDebug(NatsJSLogEvents.Stopping, "No more pull requests or messages in-flight, stopping");
        }

        // Schedule on the thread pool to avoid potential deadlocks.
        ThreadPool.UnsafeQueueUserWorkItem(
            state =>
            {
                var self = (NatsJSConsume<TMsg>)state!;

                // If a drain started after this stop was queued, leave completion to the
                // drain fence rather than dropping in-flight messages here.
                if (self._draining)
                    return;

                self._userMsgs.Writer.TryComplete();
                self.EndSubscription(NatsSubEndReason.None);
            },
            this);
    }

    private void Pull(string origin, long batch, long maxBytes) => _pullRequests.Writer.TryWrite(new PullRequest
    {
        Request = new ConsumerGetnextRequest
        {
            Batch = batch,
            MaxBytes = maxBytes,
            IdleHeartbeat = _idle,
            Expires = _expires,
            Group = _priorityGroup?.Group,
            MinPending = _priorityGroup?.MinPending ?? 0,
            MinAckPending = _priorityGroup?.MinAckPending ?? 0,
            Priority = _priorityGroup?.Priority ?? 0,
        },
        Origin = origin,
    });

    // Not on the heartbeat timer, since that's reset from outside just after the first pull (in ConsumeInternalAsync),
    // which a 503 can beat. Once disposed, the pull request channel is complete, so a late re-pull is dropped.
    private void RepullAfter(TimeSpan delay) => Task.Delay(delay, _cancellationToken).ContinueWith(
        static (delayTask, state) =>
        {
            var self = (NatsJSConsume<TMsg>)state!;

            // As for the heartbeat timer's pulls, none once draining or while not connected
            if (!delayTask.IsCanceled && !self._draining && self.Connection.ConnectionState == NatsConnectionState.Open)
                self.Pull("503-quick-repull", self._maxMsgs, self._maxBytes);
        },
        this,
        CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);

    private async Task PullLoop()
    {
        await foreach (var pr in _pullRequests.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            // Check if connection has failed before attempting pull
            if (Connection.ConnectionState == NatsConnectionState.Failed)
            {
                _userMsgs.Writer.TryComplete(new NatsConnectionFailedException("Connection is in failed state"));
                break;
            }

            var origin = $"pull-loop({pr.Origin})";
            try
            {
                pr.Request.Id = _jsConsumer?.GetPinId();
                await CallMsgNextAsync(origin, pr.Request).ConfigureAwait(false);
            }
            catch (NatsConnectionFailedException)
            {
                // Connection has failed, propagate to user channel and stop
                _userMsgs.Writer.TryComplete(new NatsConnectionFailedException("Connection is in failed state"));
                break;
            }
            catch (Exception e)
            {
                if (_debug)
                {
                    _logger.LogDebug(NatsJSLogEvents.PullRequest, e, "Error during pull request issued for {Origin} {Batch}, {MaxBytes}", origin, pr.Request.Batch, pr.Request.MaxBytes);
                }

                continue;
            }

            if (_debug)
            {
                _logger.LogDebug(NatsJSLogEvents.PullRequest, "Pull request issued for {Origin} {Batch}, {MaxBytes}", origin, pr.Request.Batch, pr.Request.MaxBytes);
            }
        }
    }
}
