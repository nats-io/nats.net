using NATS.Client.Core;

namespace NATS.Client.KeyValueStore;

/// <summary>
/// Conditional updates with a per-key TTL for NATS key-value stores.
/// </summary>
public static class NatsKVStoreExtensions
{
    /// <summary>
    /// Publishes a new revision with a custom TTL only if the key's current revision matches.
    /// </summary>
    /// <param name="store">The key-value store.</param>
    /// <param name="key">Key of the entry.</param>
    /// <param name="value">Value to publish. Republish the same value to refresh its expiration.</param>
    /// <param name="revision">Last revision to match, or zero to require that the key has no revision.</param>
    /// <param name="ttl">Lifetime from the successful write, in whole seconds. Use <see cref="TimeSpan.MaxValue"/> for "never" or a nonpositive duration to omit the custom TTL.</param>
    /// <param name="serializer">Serializer to use for the message type.</param>
    /// <param name="cancellationToken">A <see cref="CancellationToken"/> used to cancel the API call.</param>
    /// <typeparam name="T">Serialized value type.</typeparam>
    /// <returns>The new revision number.</returns>
    /// <remarks>
    /// Each TTL refresh writes a new revision and notifies watchers. It never changes a message in place.
    /// Positive TTLs require the built-in <see cref="NatsKVStore"/>, NATS Server 2.11 or later,
    /// <see cref="NatsKVConfig.LimitMarkerTTL"/> enabled and <see cref="NatsKVConfig.History"/> of one.
    /// Watcher notifications for per-key expiration require NATS Server 2.11.2 or later.
    /// The store checks cached configuration. If history increases, expiration can expose older values.
    /// Call <see cref="INatsKVStore.GetStatusAsync"/> after configuration changes.
    /// </remarks>
    /// <exception cref="NatsKVWrongLastRevisionException">The revision did not match.</exception>
    /// <exception cref="NatsKVException">The key is invalid or the store does not support TTL updates.</exception>
    public static async ValueTask<ulong> UpdateAsync<T>(this INatsKVStore store, string key, T value, ulong revision, TimeSpan ttl, INatsSerialize<T>? serializer = default, CancellationToken cancellationToken = default)
    {
        var result = await store.TryUpdateAsync(key, value, revision, ttl, serializer, cancellationToken);
        if (!result.Success)
            throw result.Error;

        return result.Value;
    }

    /// <summary>
    /// Tries to publish a new revision with a custom TTL only if the key's current revision matches.
    /// </summary>
    /// <inheritdoc cref="UpdateAsync{T}" path="/param|/typeparam|/remarks"/>
    /// <returns>The new revision number or an error.</returns>
    public static ValueTask<NatsResult<ulong>> TryUpdateAsync<T>(this INatsKVStore store, string key, T value, ulong revision, TimeSpan ttl, INatsSerialize<T>? serializer = default, CancellationToken cancellationToken = default)
    {
        if (ttl <= TimeSpan.Zero)
            return store.TryUpdateAsync(key, value, revision, serializer, cancellationToken);

        if (store is not NatsKVStore kv)
            return new(new NatsKVException("This store does not support TTL updates"));

        return kv.TryUpdateWithTtlAsync(key, value, revision, ttl, serializer, cancellationToken);
    }
}
