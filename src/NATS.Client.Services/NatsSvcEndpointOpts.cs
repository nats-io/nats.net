namespace NATS.Client.Services;

/// <summary>
/// Options for one service endpoint.
/// </summary>
public sealed record NatsSvcEndpointOpts
{
    private readonly int? _concurrency;

    /// <summary>
    /// Maximum number of requests this endpoint handles at the same time.
    /// </summary>
    /// <remarks>
    /// When <c>null</c>, the endpoint uses <see cref="NatsSvcConfig.EndpointConcurrency"/>.
    /// When set to a value greater than <c>1</c>, this endpoint runs up to that many handlers
    /// concurrently, so handlers must be safe to run in parallel and requests may complete
    /// in a different order than they were received.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than <c>1</c>.</exception>
    public int? Concurrency
    {
        get => _concurrency;
        init
        {
            if (value < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(Concurrency), value, "Endpoint concurrency must be at least 1.");
            }

            _concurrency = value;
        }
    }
}
