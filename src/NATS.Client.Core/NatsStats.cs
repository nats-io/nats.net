namespace NATS.Client.Core;

[Obsolete("No longer populated. Use the metrics of the NatsTelemetry.SourceName (\"NATS.Net\") meter instead.")]
public readonly record struct NatsStats
(
    long SentBytes,
    long ReceivedBytes,
    long PendingMessages,
    long SentMessages,
    long ReceivedMessages,
    long SubscriptionCount);
