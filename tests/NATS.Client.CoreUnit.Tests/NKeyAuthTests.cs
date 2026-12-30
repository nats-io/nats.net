using System.Text;
using NATS.Client.Core.Internal;
using NATS.NKeys;

namespace NATS.Client.Core.Tests;

public class NKeyAuthTests
{
    private const string Nonce = "PXoWU7zWAMt75FY";

    [Fact]
    public void Ed25519_seed_signs_nonce_without_context()
    {
        using var user = KeyPair.CreatePair(PrefixByte.User, NKeysAlgorithm.Ed25519);
        var credentials = new UserCredentials(new NatsAuthOpts { Seed = user.GetSeed() });

        var signature = Convert.FromBase64String(credentials.Sign(Nonce)!);

        Assert.Equal(64, signature.Length);
        Assert.True(user.Verify(Encoding.ASCII.GetBytes(Nonce), signature));
    }

    [Theory]
    [InlineData(NKeysAlgorithm.MLDsa44)]
    [InlineData(NKeysAlgorithm.MLDsa65)]
    [InlineData(NKeysAlgorithm.MLDsa87)]
    public void MLDsa_seed_signs_nonce_with_client_auth_context(NKeysAlgorithm algorithm)
    {
        Assert.SkipUnless(NKeysOptions.Default.MLDsaProvider.IsSupported, "ML-DSA is not available on this platform");

        using var user = KeyPair.CreatePair(PrefixByte.User, algorithm);
        var credentials = new UserCredentials(new NatsAuthOpts { Seed = user.GetSeed() });

        var signature = Convert.FromBase64String(credentials.Sign(Nonce)!);

        Assert.Equal(user.SignatureSize, signature.Length);
        Assert.True(user.Verify(Encoding.ASCII.GetBytes(Nonce), signature, NKeysContexts.ClientAuthNonceV1));
        Assert.False(user.Verify(Encoding.ASCII.GetBytes(Nonce), signature, NKeysContexts.LeafAuthNonceV1));
    }

    [Fact]
    public void NKeysOptions_are_used_to_read_the_seed_and_sign()
    {
        var provider = new RecordingMLDsa();
        var options = new NKeysOptions { MLDsaProvider = provider };
        using var user = KeyPair.CreatePair(PrefixByte.User, NKeysAlgorithm.MLDsa44, options);
        var credentials = new UserCredentials(new NatsAuthOpts { Seed = user.GetSeed(), NKeysOptions = options });

        var signature = Convert.FromBase64String(credentials.Sign(Nonce)!);

        Assert.Equal(user.SignatureSize, signature.Length);
        Assert.Equal(Nonce, provider.SignedMessage);
        Assert.Equal(NKeysContexts.ClientAuthNonceV1, provider.SignedContext);
    }

    // Stands in for an ML-DSA implementation, so the test runs where the platform has none.
    private sealed class RecordingMLDsa : IMLDsaProvider
    {
        public bool IsSupported => true;

        public string? SignedMessage { get; private set; }

        public string? SignedContext { get; private set; }

        public IMLDsaKey ImportSeed(NKeysAlgorithm algorithm, ReadOnlySpan<byte> seed) => new Key(this);

        public IMLDsaKey ImportPublicKey(NKeysAlgorithm algorithm, ReadOnlySpan<byte> publicKey) => new Key(this);

        private sealed class Key(RecordingMLDsa owner) : IMLDsaKey
        {
            public byte[] ExportPublicKey() => new byte[1312];

            public void Sign(ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, Span<byte> signature)
            {
                owner.SignedMessage = Encoding.ASCII.GetString(message.ToArray());
                owner.SignedContext = Encoding.ASCII.GetString(context.ToArray());
                signature.Fill(1);
            }

            public bool Verify(ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signature) => true;

            public void Dispose()
            {
            }
        }
    }
}
