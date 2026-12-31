using System.Buffers;
using NATS.Client.Core2.Tests;
using NATS.Client.TestUtilities2;

namespace NATS.Client.JetStream.Tests;

[Collection("nats-server")]
public class FetchDrainTest
{
    private readonly NatsServerFixture _server;

    public FetchDrainTest(NatsServerFixture server) => _server = server;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fetch_drain_on_cancel_delivers_buffered_and_keeps_connection(bool noWait)
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = _server.Url });
        await nats.ConnectRetryAsync();
        var prefix = _server.GetNextId();

        var js = new NatsJSContext(nats);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        const int total = 100;
        var consumer = await CreateConsumerWithMessagesAsync(js, prefix, total, cts.Token);

        // MaxMsgs above the published count so the fetch stays open after the last message.
        var opts = new NatsJSFetchOpts { MaxMsgs = total + 1, Expires = TimeSpan.FromSeconds(20), DrainOnCancel = true };
        var msgs = noWait
            ? consumer.FetchNoWaitAsync(opts, TestDataJsonSerializer<TestData>.Default, cts.Token)
            : consumer.FetchAsync(opts, TestDataJsonSerializer<TestData>.Default, cts.Token);

        var received = 0;
        await foreach (var msg in msgs)
        {
            // Simulate some processing time.
            await Task.Delay(10, CancellationToken.None);

            // ACK after cancellation must still succeed since the connection stays open.
            await msg.AckAsync(cancellationToken: CancellationToken.None);
            received++;

            if (received == 1)
                cts.Cancel();
        }

        Assert.Equal(total, received);

        // Connection is left usable after the drain completes.
        Assert.Equal(NatsConnectionState.Open, nats.ConnectionState);
        await nats.PingAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Fetch_without_drain_on_cancel_drops_buffered_messages()
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = _server.Url });
        await nats.ConnectRetryAsync();
        var prefix = _server.GetNextId();

        var js = new NatsJSContext(nats);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        const int total = 100;
        var consumer = await CreateConsumerWithMessagesAsync(js, prefix, total, cts.Token);

        var opts = new NatsJSFetchOpts { MaxMsgs = total + 1, Expires = TimeSpan.FromSeconds(20) };

        var received = 0;
        await foreach (var msg in consumer.FetchAsync(opts, TestDataJsonSerializer<TestData>.Default, cts.Token))
        {
            await msg.AckAsync(cancellationToken: CancellationToken.None);
            received++;

            if (received == 1)
                cts.Cancel();
        }

        // DrainOnCancel defaults to false: the fetch stops promptly on cancel and
        // abandons the buffered messages.
        Assert.True(received <= 5, $"expected a prompt stop (<= 5 messages), got {received} of {total}");
    }

    [Fact]
    public async Task Fetch_drain_on_cancel_delivers_message_in_flight()
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = _server.Url });
        await nats.ConnectRetryAsync();
        var prefix = _server.GetNextId();

        var js = new NatsJSContext(nats);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        const int total = 3;
        var consumer = await CreateConsumerWithMessagesAsync(js, prefix, total, cts.Token);

        // The token is cancelled while the first message is being received, before
        // any message has reached the reader.
        var serializer = new CancelOnDeserialize(cts);
        var opts = new NatsJSFetchOpts { MaxMsgs = total + 1, Expires = TimeSpan.FromSeconds(20), DrainOnCancel = true };

        var received = 0;
        await foreach (var msg in consumer.FetchAsync(opts, serializer, cts.Token))
        {
            await msg.AckAsync(cancellationToken: CancellationToken.None);
            received++;
        }

        Assert.Equal(total, received);
    }

    [Fact]
    public async Task Next_drain_on_cancel_returns_message_in_flight()
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = _server.Url });
        await nats.ConnectRetryAsync();
        var prefix = _server.GetNextId();

        var js = new NatsJSContext(nats);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var consumer = await CreateConsumerWithMessagesAsync(js, prefix, 1, cts.Token);

        var serializer = new CancelOnDeserialize(cts);
        var opts = new NatsJSNextOpts { Expires = TimeSpan.FromSeconds(20), DrainOnCancel = true };

        var next = await consumer.NextAsync(serializer, opts, cts.Token);

        Assert.NotNull(next);
        Assert.Equal(0, next!.Data!.Test);
        await next.AckAsync(cancellationToken: CancellationToken.None);
    }

    [Fact]
    public async Task Next_without_drain_on_cancel_drops_message_in_flight()
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = _server.Url });
        await nats.ConnectRetryAsync();
        var prefix = _server.GetNextId();

        var js = new NatsJSContext(nats);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var consumer = await CreateConsumerWithMessagesAsync(js, prefix, 1, cts.Token);

        var serializer = new CancelOnDeserialize(cts);
        var opts = new NatsJSNextOpts { Expires = TimeSpan.FromSeconds(20) };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await consumer.NextAsync(serializer, opts, cts.Token));
    }

    [Fact]
    public async Task Next_drain_on_cancel_throws_when_no_message_arrives()
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = _server.Url });
        await nats.ConnectRetryAsync();
        var prefix = _server.GetNextId();

        var js = new NatsJSContext(nats);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var consumer = await CreateConsumerWithMessagesAsync(js, prefix, 0, cts.Token);

        var opts = new NatsJSNextOpts { Expires = TimeSpan.FromSeconds(20), DrainOnCancel = true };

        cts.CancelAfter(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await consumer.NextAsync(TestDataJsonSerializer<TestData>.Default, opts, cts.Token));

        Assert.Equal(NatsConnectionState.Open, nats.ConnectionState);
    }

    private static async Task<INatsJSConsumer> CreateConsumerWithMessagesAsync(NatsJSContext js, string prefix, int count, CancellationToken cancellationToken)
    {
        await js.CreateStreamAsync($"{prefix}s1", new[] { $"{prefix}s1.*" }, cancellationToken);
        await js.CreateOrUpdateConsumerAsync($"{prefix}s1", $"{prefix}c1", cancellationToken: cancellationToken);

        for (var i = 0; i < count; i++)
        {
            var ack = await js.PublishAsync($"{prefix}s1.foo", new TestData { Test = i }, serializer: TestDataJsonSerializer<TestData>.Default, cancellationToken: cancellationToken);
            ack.EnsureSuccess();
        }

        return await js.GetConsumerAsync($"{prefix}s1", $"{prefix}c1", cancellationToken);
    }

    // Deserialization runs on the connection's read loop, before the message is handed
    // to the reader, so cancelling here puts the message in flight at the time of cancel.
    private sealed class CancelOnDeserialize(CancellationTokenSource cts) : INatsDeserialize<TestData>
    {
        public TestData? Deserialize(in ReadOnlySequence<byte> buffer)
        {
            cts.Cancel();
            return TestDataJsonSerializer<TestData>.Default.Deserialize(buffer);
        }
    }
}
