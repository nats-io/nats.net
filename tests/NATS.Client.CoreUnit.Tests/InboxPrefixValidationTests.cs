namespace NATS.Client.CoreUnit.Tests;

public class InboxPrefixValidationTests
{
    [Theory]
    [InlineData(".")]
    [InlineData(".prefix")]
    [InlineData("my.prefix.")]
    [InlineData("bad..prefix")]
    [InlineData("*")]
    [InlineData(">")]
    [InlineData("prefix.*")]
    [InlineData("prefix.*.inbox")]
    [InlineData("prefix.>")]
    [InlineData("prefix.>.inbox")]
    [InlineData(" ")]
    [InlineData(" prefix")]
    [InlineData("prefix ")]
    [InlineData("bad prefix")]
    [InlineData("bad\tprefix")]
    [InlineData("bad\rprefix")]
    [InlineData("bad\nprefix")]
    [InlineData("long.custom.inbox.prefix\t")]
    public async Task Constructor_InvalidInboxPrefix_ThrowsImmediately(string prefix)
    {
        NatsConnection? connection = null;
        try
        {
            Action action = () =>
            {
                connection = new NatsConnection(NatsOpts.Default with { InboxPrefix = prefix });
            };

            var exception = action.Should().Throw<NatsException>();
            exception.Which.Message.Should().Contain(prefix);
        }
        finally
        {
            if (connection != null)
            {
                await connection.DisposeAsync();
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("_INBOX")]
    [InlineData("a")]
    [InlineData("my.prefix")]
    [InlineData("a*b.c>d")]
    [InlineData("*suffix.prefix>")]
    [InlineData("$private.inbox-1_2")]
    [InlineData("应用.收件箱")]
    [InlineData("long-custom-inbox-prefix-above-the-stackalloc-limit-of-sixty-four-characters")]
    public async Task Constructor_ValidInboxPrefix_PreservesPrefix(string prefix)
    {
        await using var connection = new NatsConnection(NatsOpts.Default with { InboxPrefix = prefix });

        var inbox = connection.NewInbox();

        connection.ConnectionState.Should().Be(NatsConnectionState.Closed);
        connection.Opts.InboxPrefix.Should().Be(prefix);
        inbox.Should().StartWith(prefix.Length == 0 ? string.Empty : prefix + ".");
        inbox.Should().NotContain("..");
        inbox.Should().NotStartWith(".");
    }
}
