#:package NATS.Net@*

using NATS.Net;

await using var client = new NatsClient("demo.nats.io");

// Subscribe to 'hello' and process messages
await foreach (var msg in client.SubscribeAsync<string>("hello"))
{
    Console.WriteLine($"Received: {msg.Data}");
}
