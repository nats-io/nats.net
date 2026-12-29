# Key/Value Store

[Key/Value Store](https://docs.nats.io/nats-concepts/jetstream/key-value-store) allows client applications to create
'buckets' and use them as immediately consistent, persistent associative arrays.

Under the covers KV is a client side construct that allows you to store and retrieve values by a key using JetStream as
the stream persistence engine. It's a simple, yet powerful way to store and retrieve data.

To be able to use KV you need to enable JetStream by running the server with `-js` flag e.g. `nats-server -js`.

## Key/Value Store Quick Start

[Download the latest](https://nats.io/download/) `nats-server` for your platform and run it with JetStream enabled:

```shell
$ nats-server -js
```

Install [NATS.Net](https://www.nuget.org/packages/NATS.Net) from Nuget.

Before we can do anything, we need a Key/Value Store context:

[!code-csharp[](../../../../tests/NATS.Net.DocsExamples/KeyValueStore/IntroPage.cs#kv)]

Let's create our store first. In Key/Value Store, a bucket is simply a storage for key/value pairs:

[!code-csharp[](../../../../tests/NATS.Net.DocsExamples/KeyValueStore/IntroPage.cs#store)]

Now that we have a KV bucket in our stream, let's see its status using the [NATS command
line client](https://github.com/nats-io/natscli):

```shell
$ nats kv ls
╭───────────────────────────────────────────────────────────────────────────────╮
│                               Key-Value Buckets                               │
├─────────────┬─────────────┬─────────────────────┬──────┬────────┬─────────────┤
│ Bucket      │ Description │ Created             │ Size │ Values │ Last Update │
├─────────────┼─────────────┼─────────────────────┼──────┼────────┼─────────────┤
│ SHOP_ORDERS │             │ 2023-10-12 15:29:40 │ 0 B  │ 0      │ never       │
╰─────────────┴─────────────┴─────────────────────┴──────┴────────┴─────────────╯
```

We can save values in a bucket by putting them using a key, which is `order-1` in our case. We can also retrieve the
saved value by its key:

[!code-csharp[](../../../../tests/NATS.Net.DocsExamples/KeyValueStore/IntroPage.cs#put)]
[!code-csharp[](../../../../tests/NATS.Net.DocsExamples/KeyValueStore/IntroPage.cs#order)]

We can also confirm that our value is persisted by using the NATS command line:

```shell
$ nats kv get SHOP_ORDERS order-1
SHOP_ORDERS > order-1 created @ 12 Oct 23 15:31 UTC

{"Id":1}
```

## Key/Value Store Watchers

Key/Value Store supports watchers that allow you to be notified when a value is added, updated or deleted from a
bucket. Let's see how we can use watchers to be notified when a value is added to our bucket:

[!code-csharp[](../../../../tests/NATS.Net.DocsExamples/KeyValueStore/IntroPage.cs#watch)]

## Change or refresh a key's TTL

On NATS Server 2.11 or later, enable per-key expiration by setting `LimitMarkerTTL` to at least one second.
This setting controls how long the server retains expiration markers. Supply the lifetime of the value
separately on each write, using whole seconds. Import `NATS.Client.KeyValueStore` for the TTL update overloads.

[!code-csharp[](../../../../tests/NATS.Net.DocsExamples/KeyValueStore/IntroPage.cs#update-ttl)]

JetStream checks the key's revision and writes the new value and TTL together. If another writer has
changed the key, `UpdateAsync` throws `NatsKVWrongLastRevisionException` and `TryUpdateAsync` returns
the error. The current value and its expiration stay unchanged.

For sliding expiration, republish the same value with its current revision and the desired TTL on each
access. The lifetime starts at the successful write. Each refresh creates a new revision and sends a
`Put` to watchers. Use the returned revision for the next update. Starting with NATS Server 2.11.2,
watchers also receive a `Purge` when the per-key TTL expires.

Omitting the TTL or passing `TimeSpan.Zero` removes the custom expiration. The bucket's `MaxAge` still applies.

Keep `History` at one. Expiring a newer revision can expose an older value if the bucket retains history.
Positive TTL updates check the store's cached history setting. After reconfiguring the bucket, call
`GetStatusAsync()` or reopen the store to refresh it. The server does not check the history setting as
part of the conditional write.
