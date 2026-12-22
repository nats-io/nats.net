using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core.Internal;
#if NETSTANDARD
using Random = NATS.Client.Core.Internal.NetStandardExtensions.Random;
#endif

namespace NATS.Client.Core;

/// <summary>
/// Specifies the modes for handling request-reply interactions in NATS.
/// </summary>
public enum NatsRequestReplyMode
{
    /// <summary>
    /// Uses a shared inbox for all requests.
    /// </summary>
    SharedInbox,

    /// <summary>
    /// Uses a direct reply for each request.
    /// </summary>
    Direct,
}

/// <summary>
/// Immutable options for NatsConnection, you can configure via `with` operator.
/// </summary>
/// <seealso href="https://www.nuget.org/packages/Synadia.Orbit.NatsContext">Load NatsOpts from NATS CLI context files</seealso>
public sealed record NatsOpts
{
    public static readonly NatsOpts Default = new()
    {
        WebSocketOpts = NatsWebSocketOpts.Default,
        TlsOpts = NatsTlsOpts.Default,
        AuthOpts = NatsAuthOpts.Default,
    };

    // Backing fields for RequestReplyMode. _directSetIntentionally records whether Direct was set
    // explicitly (vs inherited as the default) so no-responders behavior can be preserved across
    // the 3.x default flip; see the RequestReplyMode init accessor.
    private readonly NatsRequestReplyMode _requestReplyMode = NatsRequestReplyMode.Direct;
    private readonly bool _directSetIntentionally;

    /// <summary>
    /// NATS server URL to connect to. (default: nats://localhost:4222)
    /// </summary>
    /// <remarks>
    /// <para>
    /// You can set more than one server as seed servers in a comma-separated list.
    /// The client will randomly select a server from the list to connect to unless
    /// <see cref="NoRandomize"/> (which is <c>false</c> by default) is set to <c>true</c>.
    /// </para>
    /// <para>
    /// User-password or token authentication can be set in the URL.
    /// For example, <c>nats://derek:s3cr3t@localhost:4222</c> or <c>nats://token@localhost:4222</c>.
    /// You can also set the username and password or token separately using <see cref="AuthOpts"/>;
    /// however, if both are set, the <see cref="AuthOpts"/> will take precedence.
    /// You should URL-encode the username and password or token if they contain special characters.
    /// </para>
    /// <para>
    /// If multiple servers are specified and user-password or token authentication is used in the URL,
    /// only the credentials in the first server URL will be used; credentials in the remaining server
    /// URLs will be ignored.
    /// </para>
    /// </remarks>
    public string Url { get; init; } = "nats://localhost:4222";

    public string Name { get; init; } = "NATS .NET Client";

    public bool Echo { get; init; } = true;

    public bool Verbose { get; init; } = false;

    public bool Headers { get; init; } = true;

    public NatsAuthOpts AuthOpts { get; init; } = new();

    /// <summary>
    /// TLS options for the connection.
    /// </summary>
    /// <remarks>
    /// By default the client attempts a TLS upgrade when the server advertises TLS support.
    /// If you don't want TLS (e.g. behind a TLS-terminating proxy), set
    /// <see cref="NatsTlsOpts.Mode"/> to <see cref="TlsMode.Disable"/>.
    /// </remarks>
    /// <seealso cref="NatsTlsOpts.Mode"/>
    /// <seealso cref="TlsMode"/>
    public NatsTlsOpts TlsOpts { get; init; } = new();

    public NatsWebSocketOpts WebSocketOpts { get; init; } = new();

    public INatsSerializerRegistry SerializerRegistry { get; init; } = NatsDefaultSerializerRegistry.Default;

    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;

    public int WriterBufferSize { get; init; } = 65536;

    public int ReaderBufferSize { get; init; } = 65536;

    /// <summary>
    /// Maximum allowed incoming message size. Provides a client-side safeguard against
    /// unexpectedly large messages causing out-of-memory conditions.
    /// Default is 64 MB.
    /// </summary>
    public int MaxPayloadHardCap { get; init; } = 64 * 1024 * 1024;

    public bool UseThreadPoolCallback { get; init; } = false;

    /// <summary>
    /// Prefix for generated inbox subjects. Defaults to <c>_INBOX</c>; an empty prefix is allowed.
    /// </summary>
    /// <remarks>
    /// A non-empty prefix must not contain empty dot-separated tokens, wildcard tokens (<c>*</c> or <c>&gt;</c>),
    /// spaces, tabs, carriage returns or line feeds. Invalid prefixes cause <see cref="NatsConnection"/>
    /// construction to throw <see cref="NatsException"/> before connecting to a server.
    /// </remarks>
    public string InboxPrefix { get; init; } = "_INBOX";

    public bool NoRandomize { get; init; } = false;

    public TimeSpan PingInterval { get; init; } = TimeSpan.FromMinutes(2);

    public int MaxPingOut { get; init; } = 2;

    /// <summary>
    /// Minimum amount of time to wait between reconnect attempts. (default: 2s)
    /// </summary>
    public TimeSpan ReconnectWaitMin { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Random amount of time to wait between reconnect attempts. (default: 100ms)
    /// </summary>
    public TimeSpan ReconnectJitter { get; init; } = TimeSpan.FromMilliseconds(100);

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(2);

    public int ObjectPoolSize { get; init; } = 256;

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Maximum time a single socket write may take before the connection is considered dead
    /// and aborted, which triggers a reconnect. Detects a stalled write path (e.g. a peer that
    /// stopped reading without closing the connection) faster than <see cref="PingInterval"/>
    /// and <see cref="MaxPingOut"/>. <see cref="TimeSpan.Zero"/> or
    /// <see cref="Timeout.InfiniteTimeSpan"/> disables it. (default: <see cref="TimeSpan.Zero"/>, disabled)
    /// </summary>
    public TimeSpan SocketWriteTimeout { get; init; } = TimeSpan.Zero;

    public TimeSpan SubscriptionCleanUpInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets or sets encoding used for NATS message header names and values. (default: ASCII)
    /// </summary>
    /// <remarks>
    /// NATS headers follow HTTP/1.1 conventions where header field values are
    /// restricted to visible US-ASCII characters per RFC 9110. Use base64 encoding
    /// for non-ASCII data in header values.
    /// </remarks>
    public Encoding HeaderEncoding { get; init; } = Encoding.ASCII;

    /// <summary>
    /// Gets or sets whether header names are matched case-sensitively in headers the client creates. (default: false)
    /// </summary>
    /// <remarks>
    /// Applies to received messages and to headers the client creates on your behalf, such as trace
    /// context on publish. ADR-4 defines header operations as case-sensitive, but the default is kept
    /// case-insensitive here so existing applications are not broken. Headers you construct yourself
    /// opt in via <see cref="NatsHeaders"/> with <c>caseSensitive: true</c>.
    /// TODO: next major version should make case-sensitive the default and reverse this option.
    /// </remarks>
    public bool CaseSensitiveHeaders { get; init; } = false;

    /// <summary>
    /// Gets or sets encoding used for NATS subjects and reply-to addresses. (default: UTF-8)
    /// </summary>
    /// <remarks>
    /// The NATS protocol specifies that subjects are UTF-8 encoded on the wire.
    /// UTF-8 is backwards compatible with ASCII, so existing ASCII-only subjects
    /// are unaffected by this default.
    /// </remarks>
    public Encoding SubjectEncoding { get; init; } = Encoding.UTF8;

    public bool WaitUntilSent { get; init; } = false;

    /// <summary>
    /// When true, <see cref="NatsConnection.DisposeAsync"/> drains subscriptions
    /// and flushes the command writer before closing the socket. (default: false)
    /// </summary>
    /// <remarks>
    /// <para>
    /// With the default (false), the socket is closed first, which means UNSUB
    /// and any pending writes (e.g. JetStream acks queued by a consume loop)
    /// are dropped. Enable to let subscriptions drain cleanly on dispose.
    /// Required for <see cref="ConsumerDrainOnDisposeTimeout"/> to be effective.
    /// </para>
    /// <para>
    /// Drain mechanism: each subscription sends UNSUB, then a PING and waits
    /// for the PONG (bounded by <see cref="DrainPingTimeout"/>). Once the
    /// PONG arrives the server has processed UNSUB and the socket reader has
    /// delivered any messages the server sent before that, so completing the
    /// user channel afterwards won't drop in-flight messages. Subscriptions
    /// drain in parallel on connection dispose, so total dispose time is
    /// bounded by one round-trip plus the <see cref="ConsumerDrainOnDisposeTimeout"/>
    /// wait if set, not multiplied by the number of subscriptions.
    /// </para>
    /// </remarks>
    public bool DrainSubscriptionsOnDispose { get; init; } = false;

    /// <summary>
    /// When set, JetStream consumer/fetch dispose waits up to this timeout for
    /// the user's consume loop to finish acking buffered messages before
    /// returning. (default: null, no wait)
    /// </summary>
    /// <remarks>
    /// Only effective when <see cref="DrainSubscriptionsOnDispose"/> is also
    /// true. Without this wait, messages already delivered into the consumer
    /// channel but not yet yielded by the user loop are dropped on dispose
    /// and remain NumAckPending until AckWait expires.
    /// </remarks>
    public TimeSpan? ConsumerDrainOnDisposeTimeout { get; init; } = null;

    /// <summary>
    /// Per-subscription PING/PONG timeout used during drain.
    /// (default: 5 seconds)
    /// </summary>
    /// <remarks>
    /// Bounds how long drain will wait for the server to ack the UNSUB before
    /// completing the user channel anyway. Increase for high-latency networks
    /// where a single round-trip can exceed the default. Applies both to drain on
    /// dispose (when <see cref="DrainSubscriptionsOnDispose"/> is true) and to the
    /// explicit per-subscription drain API.
    /// </remarks>
    public TimeSpan DrainPingTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Maximum number of reconnect attempts. (default: -1, unlimited)
    /// </summary>
    /// <remarks>
    /// Set to -1 for unlimited retries.
    /// </remarks>
    public int MaxReconnectRetry { get; init; } = -1;

    /// <summary>
    /// Backoff delay limit for reconnect attempts. (default: 5 seconds)
    /// </summary>
    /// <remarks>
    /// When the connection is lost, the client will wait for <see cref="ReconnectWaitMin"/> before attempting to reconnect.
    /// Every failed attempt will increase the wait time by 2x, up to <see cref="ReconnectWaitMax"/>.
    /// If <see cref="ReconnectWaitMax"/> is equal to or less than <see cref="ReconnectWaitMin"/>, the delay will be constant.
    /// </remarks>
    public TimeSpan ReconnectWaitMax { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Opts-out of the default connect behavior of aborting
    /// subsequent reconnect attempts if server returns the same auth error twice.
    /// </summary>
    public bool IgnoreAuthErrorAbort { get; init; } = false;

    /// <summary>
    /// This value will be used for subscriptions internal bounded message channel capacity.
    /// The default subscriber pending message limit is 16384.
    /// </summary>
    public int SubPendingChannelCapacity { get; init; } = 16384;

    /// <summary>
    /// This value will be used for subscriptions internal bounded message channel <c>FullMode</c>.
    /// The default is to drop newest message when full (<c>BoundedChannelFullMode.DropNewest</c>).
    /// </summary>
    /// <remarks>
    /// If the client reaches this internal limit (bounded channel capacity), by default it will drop messages
    /// and continue to process new messages. This is aligned with NATS at most once delivery. It is up to
    /// the application to detect the missing messages (<seealso cref="NatsConnection.MessageDropped"/>) and recover
    /// from this condition or set a different default such as <c>BoundedChannelFullMode.Wait</c> in which
    /// case it might risk server disconnecting the client as a slow consumer.
    /// </remarks>
    public BoundedChannelFullMode SubPendingChannelFullMode { get; init; } = BoundedChannelFullMode.DropNewest;

    /// <summary>
    /// Determines the mechanism for handling request-reply interactions in NATS.
    /// </summary>
    /// <remarks>
    /// There are two available modes:
    /// <para>
    /// 1. <see cref="NatsRequestReplyMode.SharedInbox"/> - Uses a shared subscription inbox for handling replies
    /// to request messages, using the muxer.
    /// </para>
    /// <para>
    /// 2. <see cref="NatsRequestReplyMode.Direct"/> - While using the same inbox prefix, each reply
    /// is handled before being processed by the muxer. This mode is more resource-efficient.
    /// </para>
    /// The <see cref="RequestReplyMode"/> setting determines which mode is used during message exchanges
    /// initiated by <see cref="NatsConnection.RequestAsync{TRequest, TReply}"/> or other related methods.
    /// Defaults to <see cref="NatsRequestReplyMode.Direct"/>. <see cref="NatsConnection.RequestManyAsync{TRequest, TReply}"/>
    /// always uses the shared inbox path regardless of this setting.
    /// <para>
    /// No-responders handling depends on whether this is set explicitly. Left at its default, request-reply
    /// throws <see cref="NatsNoRespondersException"/> on a 503 no-responders sentinel. Setting it explicitly to
    /// <see cref="NatsRequestReplyMode.Direct"/> instead returns the sentinel as a message with
    /// <see cref="NatsMsg{T}.HasNoResponders"/> set, preserving the behavior of Direct mode before 3.x. Use the
    /// per-call <see cref="NatsSubOpts.ThrowIfNoResponders"/> to override either way.
    /// </para>
    /// </remarks>
    public NatsRequestReplyMode RequestReplyMode
    {
        get => _requestReplyMode;
        init
        {
            _requestReplyMode = value;

            // Explicitly selecting Direct (as opposed to inheriting it as the default) opts out of
            // throwing on no-responders, matching Direct's pre-3.x behavior. The _requestReplyMode
            // field initializer bypasses this accessor, so an unset RequestReplyMode keeps the
            // throwing default.
            _directSetIntentionally = value == NatsRequestReplyMode.Direct;
        }
    }

    /// <summary>
    /// Factory for creating socket connections to the NATS server.
    /// When set, this factory will be used instead of the default connection implementation.
    /// For the library to handle TLS upgrade automatically, implement the <see cref="INatsTlsUpgradeableSocketConnection"/> interface.
    /// If the factory sets up TLS itself, implement <see cref="INatsTlsSocketConnection"/> instead: when TLS is required,
    /// a socket connection that implements neither fails the connection attempt.
    /// </summary>
    /// <seealso cref="INatsTlsUpgradeableSocketConnection"/>
    /// <seealso cref="INatsTlsSocketConnection"/>
    public INatsSocketConnectionFactory? SocketConnectionFactory { get; init; }

    /// <summary>
    /// Determines whether the client should retry connecting to the server during the initial connection
    /// attempt if the connection fails. (default: <c>false</c>)
    /// </summary>
    /// <remarks>
    /// <para>
    /// This property controls the behavior of the initial connection process.
    /// </para>
    /// <para>
    /// When set to <c>true</c>, the client will periodically retry connecting to the server based on the
    /// configured retry intervals until a successful connection is established or the operation is explicitly canceled.
    /// </para>
    /// <para>
    /// When set to <c>false</c> (default behavior), the client will not retry and will throw an exception
    /// if the connection cannot be established initially.
    /// </para>
    /// <para>
    /// The retry intervals are influenced by options such as <see cref="ReconnectWaitMin"/> and <see cref="ReconnectWaitMax"/>, with the potential addition of <see cref="ReconnectJitter"/> for randomized delays between retries.
    /// This property is particularly useful in scenarios where transient network failures or server unavailability are expected during the first connection attempt.
    /// </para>
    /// </remarks>
    public bool RetryOnInitialConnect { get; init; }

    /// <summary>
    /// Gets or sets a value indicating whether publish would throw an exception
    /// when the connection is disconnected and the <see cref="CommandTimeout"/> is reached.
    /// The default is <c>false</c>, meaning publish will not throw on disconnected state
    /// and will wait to publish the message until reconnected.
    /// </summary>
    public bool PublishTimeoutOnDisconnected { get; init; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether to skip subject validation.
    /// The default is <c>false</c>, meaning subject validation is enabled.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When set to <c>false</c> (default), subjects are validated to ensure they are not empty
    /// and don't contain whitespace characters (space, tab, CR, LF). This prevents CRLF
    /// protocol injection where a subject containing \r\n could inject arbitrary NATS commands.
    /// </para>
    /// <para>
    /// When set to <c>true</c>, all subject validation is bypassed for maximum throughput.
    /// Only use this if you fully control all subject strings and can guarantee they never
    /// contain whitespace or CRLF sequences.
    /// </para>
    /// <para>
    /// This option is obsolete and discouraged. With validation off, a subject that merely
    /// contains a space or tab is split into tokens on the wire: <c>PUB foo bar 5</c> is read
    /// by the server as subject <c>foo</c> with reply-to <c>bar</c>, and <c>SUB foo bar 1</c>
    /// as subject <c>foo</c> joined to queue group <c>bar</c>. Either way the call is silently
    /// misrouted with no error. Disabling validation also removes the guard against CRLF
    /// protocol injection. The saving is negligible next to the network round trip, so this
    /// is kept only for compatibility and may be removed in a future release.
    /// </para>
    /// </remarks>
    [Obsolete("Skipping subject validation is discouraged and may be removed in a future release. Leave subject validation enabled.")]
    public bool SkipSubjectValidation { get; init; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether to suppress warning logs when a slow consumer is detected.
    /// The default is <c>false</c>, meaning warnings will be logged once per slow consumer episode.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When a subscription becomes a slow consumer (dropping messages due to channel capacity limits),
    /// a warning is logged once. The warning will be logged again if the subscription recovers
    /// (channel drains to nearly empty) and then becomes slow again.
    /// </para>
    /// <para>
    /// Note that the <see cref="NatsConnection.MessageDropped"/> and <see cref="NatsConnection.SlowConsumerDetected"/>
    /// events will still fire regardless of this setting.
    /// </para>
    /// </remarks>
    public bool SuppressSlowConsumerWarnings { get; init; } = false;

    // True when RequestReplyMode was set to Direct explicitly (vs inherited as the default).
    // NatsConnection.SetBaseReplyOptsDefaults derives the default no-responders behavior from this:
    // explicit Direct returns the 503 sentinel as a message, everything else throws. A per-call
    // NatsSubOpts.ThrowIfNoResponders still takes precedence.
    internal bool DirectSetIntentionally => _directSetIntentionally;

    internal NatsUri[] GetSeedUris(bool suppressRandomization = false)
    {
        var urls = Url.Split(',');
        return NoRandomize || suppressRandomization
            ? urls.Select(x => new NatsUri(x, true)).Distinct().ToArray()
            : urls.Select(x => new NatsUri(x, true)).OrderBy(_ => Guid.NewGuid()).Distinct().ToArray();
    }

    internal NatsOpts ReadUserInfoFromConnectionString()
    {
        // Setting credentials in options takes precedence over URL credentials
        if (AuthOpts.Username is { Length: > 0 } || AuthOpts.Password is { Length: > 0 } || AuthOpts.Token is { Length: > 0 })
        {
            return this;
        }

        var natsUri = GetSeedUris(suppressRandomization: true).First();
        var uriBuilder = new UriBuilder(natsUri.Uri);

        if (uriBuilder.UserName is not { Length: > 0 })
        {
            return this;
        }

        if (uriBuilder.Password is { Length: > 0 })
        {
            return this with
            {
                AuthOpts = AuthOpts with
                {
                    Username = Uri.UnescapeDataString(uriBuilder.UserName),
                    Password = Uri.UnescapeDataString(uriBuilder.Password),
                },
            };
        }
        else
        {
            return this with
            {
                AuthOpts = AuthOpts with
                {
                    Token = Uri.UnescapeDataString(uriBuilder.UserName),
                },
            };
        }
    }
}

public static class NatsOptsExtensions
{
    /// <summary>
    /// Applies an exponential backoff delay with an added random jitter for attempts.
    /// </summary>
    /// <param name="opts">The NatsOpts instance containing configuration settings for intervals and jitter.</param>
    /// <param name="iter">The current attempt iteration, used to calculate the exponential delay.</param>
    /// <param name="cancellationToken">Cancel back-off delay.</param>
    /// <returns>A task that completes after the calculated delay time has elapsed.</returns>
    public static Task BackoffWithJitterAsync(this NatsOpts opts, int iter, CancellationToken cancellationToken = default)
    {
        if (iter < 1)
        {
            // Ensure iter is at least 1 to avoid negative or zero delay calculations
            iter = 1;
        }

        if (iter > 31)
        {
            // This is to prevent infinity in Math.Pow()
            iter = 31;
        }

        var baseDelay = opts.ReconnectWaitMin.TotalMilliseconds * Math.Pow(2, iter - 1);
        var jitter = opts.ReconnectJitter.TotalMilliseconds * Random.Shared.NextDouble();

        var delay = Math.Min(baseDelay + jitter, opts.ReconnectWaitMax.TotalMilliseconds);
        return Task.Delay(TimeSpan.FromMilliseconds(delay), cancellationToken);
    }
}
