using System.Buffers;
using NATS.Client.Core.Tests;
using NATS.Client.Core2.Tests;
using NATS.Client.TestUtilities;
using NATS.Client.TestUtilities2;

namespace NATS.Client.KeyValueStore.Tests;

[Collection("nats-server")]
public class UpdateTtlTest(NatsServerFixture server)
{
    [SkipIfNatsServerTheory(versionEarlierThan: "2.11")]
    [InlineData(0)]
    [InlineData(60)]
    public async Task Update_sets_or_shortens_expiration_and_rejects_stale_writes(int originalSeconds)
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = server.Url });
        var store = await CreateStoreAsync(nats);
        var original = await store.CreateAsync("key", "original", TimeSpan.FromSeconds(originalSeconds));
        var other = await store.PutAsync("other", "value");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var watch = store.WatchAsync<string>("key", cancellationToken: cts.Token).GetAsyncEnumerator();
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal(original, watch.Current.Revision);

        var revision = await store.UpdateAsync("key", "updated", original, TimeSpan.FromSeconds(2), new PrefixSerializer(), cts.Token);
        Assert.Equal(other + 1, revision);
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal(NatsKVOperation.Put, watch.Current.Operation);
        Assert.Equal(revision, watch.Current.Revision);
        Assert.Equal("prefix:updated", watch.Current.Value);

        var stale = await store.TryUpdateAsync("key", "stale", original, TimeSpan.FromMinutes(1));
        Assert.False(stale.Success);
        Assert.IsType<NatsKVWrongLastRevisionException>(stale.Error);
        await Assert.ThrowsAsync<NatsKVWrongLastRevisionException>(async () =>
            await store.UpdateAsync("key", "stale", original, TimeSpan.MaxValue));
        var current = await store.GetEntryAsync<string>("key");
        Assert.Equal("prefix:updated", current.Value);
        Assert.Equal(revision, current.Revision);

        await WaitForExpiryAsync(store, "key");

        // nats-server#6741 added markers for per-message expiration in 2.11.2.
        if (new Version(2, 11, 2) <= NatsServerExe.Version)
        {
            Assert.True(await watch.MoveNextAsync());
            Assert.Equal(NatsKVOperation.Purge, watch.Current.Operation);
            Assert.True(watch.Current.Revision > revision);
        }
    }

    [SkipIfNatsServer(versionEarlierThan: "2.11")]
    public async Task Refresh_extends_expiration_and_ordinary_updates_clear_it()
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = server.Url });
        var store = await CreateStoreAsync(nats);
        var ttl = TimeSpan.FromSeconds(2);
        var revision = await store.CreateAsync("refresh", "value", ttl);
        var refreshed = await store.TryUpdateAsync("refresh", "value", revision, TimeSpan.FromSeconds(8));
        Assert.True(refreshed.Success);
        Assert.True(refreshed.Value > revision);

        var zero = await store.CreateAsync("zero", "value", ttl);
        await store.UpdateAsync("zero", "updated", zero, TimeSpan.Zero);
        var negative = await store.CreateAsync("negative", "value", ttl);
        await store.UpdateAsync("negative", "updated", negative, TimeSpan.FromSeconds(-1));
        var ordinary = await store.CreateAsync("ordinary", "value", ttl);
        await store.UpdateAsync("ordinary", "updated", ordinary, default);

        // Wait for the server to expire a later write before checking the original deadlines.
        await store.CreateAsync("control", "value", TimeSpan.FromSeconds(3));
        await WaitForExpiryAsync(store, "control");
        var current = await store.GetEntryAsync<string>("refresh");
        Assert.Equal(refreshed.Value, current.Revision);
        Assert.Equal("value", current.Value);
        await WaitForExpiryAsync(store, "refresh");
        foreach (var key in new[] { "zero", "negative", "ordinary" })
            Assert.Equal("updated", (await store.GetEntryAsync<string>(key)).Value);
    }

    [SkipIfNatsServer(versionEarlierThan: "2.11")]
    public async Task Zero_uses_bucket_max_age_and_max_value_requests_never()
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = server.Url });
        var store = await CreateStoreAsync(nats, maxAge: TimeSpan.FromSeconds(2));
        var revision = await store.PutAsync("permanent", "original");
        await store.UpdateAsync("permanent", "updated", revision, TimeSpan.MaxValue);
        revision = await store.CreateAsync("temporary", "original", TimeSpan.MaxValue);
        await store.UpdateAsync("temporary", "updated", revision, TimeSpan.Zero);
        await WaitForExpiryAsync(store, "temporary");
        Assert.Equal("updated", (await store.GetEntryAsync<string>("permanent")).Value);
    }

    [SkipIfNatsServerTheory(versionEarlierThan: "2.11")]
    [InlineData(NatsRequestReplyMode.Direct)]
    [InlineData(NatsRequestReplyMode.SharedInbox)]
    public async Task Only_one_conditional_update_can_win(NatsRequestReplyMode mode)
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = server.Url, RequestReplyMode = mode });
        var store = await CreateStoreAsync(nats);
        var ttl = TimeSpan.FromMinutes(1);
        var revision = await store.UpdateAsync("key", "initial", 0, ttl);
        var conflict = await store.TryUpdateAsync("key", "conflict", 0, ttl);
        Assert.IsType<NatsKVWrongLastRevisionException>(conflict.Error);

        var results = await Task.WhenAll(
            store.TryUpdateAsync("key", "first", revision, ttl).AsTask(),
            store.TryUpdateAsync("key", "second", revision, ttl).AsTask());
        var winner = Assert.Single(results, r => r.Success);
        Assert.IsType<NatsKVWrongLastRevisionException>(Assert.Single(results, r => !r.Success).Error);
        var current = await store.GetEntryAsync<string>("key");
        Assert.Equal(revision + 1, winner.Value);
        Assert.Equal(winner.Value, current.Revision);
        Assert.Equal(results[0].Success ? "first" : "second", current.Value);
    }

    [Fact]
    public async Task Disabled_TTL_rejects_only_positive_durations()
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = server.Url });
        await nats.ConnectRetryAsync();
        var store = await new NatsKVContext(new NatsJSContext(nats)).CreateStoreAsync(server.GetNextId());
        var revision = await store.PutAsync("key", "value");
        var ttl = TimeSpan.FromSeconds(1);
        var create = await store.TryCreateAsync("other", "value", ttl);
        var update = await store.TryUpdateAsync("key", "updated", revision, ttl);
        Assert.IsType<NatsKVException>(update.Error);
        Assert.Equal(create.Error.Message, update.Error.Message);
        await Assert.ThrowsAsync<NatsKVException>(async () => await store.UpdateAsync("key", "updated", revision, ttl));
        revision = await store.UpdateAsync("key", "updated", revision, TimeSpan.Zero);
        Assert.True((await store.TryUpdateAsync("key", "ordinary", revision, default)).Success);
    }

    [SkipIfNatsServer(versionEarlierThan: "2.11")]
    public async Task History_guard_uses_refreshed_configuration_and_preserves_history()
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = server.Url });
        var store = await CreateStoreAsync(nats);
        var kv = new NatsKVContext(store.JetStreamContext);
        var config = new NatsKVConfig(store.Bucket) { History = 2, LimitMarkerTTL = TimeSpan.FromMinutes(1) };
        var updated = await kv.UpdateStoreAsync(config);
        await store.GetStatusAsync();
        var first = await store.CreateAsync("key", "first", TimeSpan.FromMinutes(1));
        var second = await store.UpdateAsync("key", "second", first, TimeSpan.Zero);
        var result = await store.TryUpdateAsync("key", "third", second, TimeSpan.FromSeconds(2));
        Assert.IsType<NatsKVException>(result.Error);
        Assert.Contains("history", result.Error.Message);
        await Assert.ThrowsAsync<NatsKVException>(async () => await updated.UpdateAsync("key", "third", second, TimeSpan.MaxValue));
        Assert.Equal("first", (await store.GetEntryAsync<string>("key", revision: first)).Value);
        Assert.Equal(second, (await store.GetEntryAsync<string>("key")).Revision);
    }

    [SkipIfNatsServer(versionEarlierThan: "2.11")]
    public async Task Invalid_and_cancelled_updates_do_not_replace_the_value()
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = server.Url });
        var store = await CreateStoreAsync(nats);
        var revision = await store.PutAsync("key", "value");
        var ttl = TimeSpan.FromSeconds(2);
        var invalid = await store.TryUpdateAsync(".key", "updated", revision, ttl);
        Assert.IsType<NatsKVException>(invalid.Error);
        await Assert.ThrowsAsync<NatsKVException>(async () => await store.UpdateAsync("bad key", "updated", revision, ttl));
        var tooShort = await store.TryUpdateAsync("key", "updated", revision, TimeSpan.FromMilliseconds(500));
        Assert.Equal(10165, Assert.IsType<NatsJSApiException>(tooShort.Error).Error.ErrCode);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await store.UpdateAsync("key", "updated", revision, ttl, cancellationToken: new CancellationToken(true)));
        Assert.Equal(revision, (await store.GetEntryAsync<string>("key")).Revision);
    }

    private static Task WaitForExpiryAsync(INatsKVStore store, string key) =>
        Retry.Until(
            $"key {key} expires",
            async () => await store.TryGetEntryAsync<string>(key) is { Success: false, Error: NatsKVKeyDeletedException or NatsKVKeyNotFoundException },
            timeout: TimeSpan.FromSeconds(15));

    private async Task<INatsKVStore> CreateStoreAsync(NatsConnection nats, TimeSpan maxAge = default)
    {
        await nats.ConnectRetryAsync();
        var kv = new NatsKVContext(new NatsJSContext(nats));
        return await kv.CreateStoreAsync(new NatsKVConfig(server.GetNextId()) { LimitMarkerTTL = TimeSpan.FromMinutes(1), MaxAge = maxAge });
    }

    private sealed class PrefixSerializer : INatsSerialize<string>
    {
        public void Serialize(IBufferWriter<byte> bufferWriter, string value) =>
            NatsUtf8PrimitivesSerializer<string>.Default.Serialize(bufferWriter, "prefix:" + value);
    }
}
