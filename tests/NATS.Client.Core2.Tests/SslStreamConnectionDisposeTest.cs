using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using NATS.Client.Core.Internal;
using NATS.Client.Core.Tests;

namespace NATS.Client.Core2.Tests;

public class SslStreamConnectionDisposeTest(ITestOutputHelper output)
{
    [Fact]
    public async Task Dispose_with_a_read_pending_and_no_data_is_prompt()
    {
        // The connection's reader always has a read pending, so this is what every dispose
        // of an idle connection looks like. Dispose must end that read rather than wait it out.
        using var certs = new TestCertificates();
        await using var server = new TlsServer(certs.CreateServerCert(["localhost"], [IPAddress.Loopback]));

        var times = new List<TimeSpan>();
        for (var i = 0; i < 5; i++)
        {
            var conn = await ConnectAsync(certs, server.Port);
            var read = conn.ReceiveAsync(new byte[4096]).AsTask();
            var clock = Stopwatch.StartNew();
            await conn.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            times.Add(clock.Elapsed);

            // the read ends with an error or, where the socket is closed under it, with no data
            (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(read);
        }

        output.WriteLine($"dispose with a read pending: {string.Join(", ", times.Select(t => $"{t.TotalMilliseconds:0} ms"))}");

        // the median, so that one stall on a busy machine does not fail the test
        times.OrderBy(t => t).ElementAt(times.Count / 2).Should().BeLessThan(TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task Dispose_when_the_server_has_stopped_reading_is_bounded()
    {
        using var certs = new TestCertificates();
        await using var server = new TlsServer(certs.CreateServerCert(["localhost"], [IPAddress.Loopback]), read: false);
        var conn = await ConnectAsync(certs, server.Port);

        // write until the socket buffers are full and a write stops completing
        var chunk = new byte[64 * 1024];
        var filling = Stopwatch.StartNew();
        Task<int> write;
        do
        {
            filling.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
            write = conn.SendAsync(chunk).AsTask();
        }
        while (await Task.WhenAny(write, Task.Delay(TimeSpan.FromMilliseconds(500))) == write);

        var clock = Stopwatch.StartNew();
        await conn.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        output.WriteLine($"dispose with the server not reading: {clock.ElapsedMilliseconds} ms");

        (await Task.WhenAny(write, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(write);
    }

    private static async Task<SslStreamConnection> ConnectAsync(TestCertificates certs, int port)
    {
        var url = $"tls://127.0.0.1:{port}";
        var tcp = new TcpConnection(NatsOpts.Default);
        await tcp.ConnectAsync(new Uri(url), CancellationToken.None);
        var conn = new SslStreamConnection(tcp, new NatsTlsOpts { CaFile = certs.CaFile });
        await conn.AuthenticateAsClientAsync(new NatsUri(url, isSeed: true), TimeSpan.FromSeconds(10));
        return conn;
    }

    /// <summary>
    /// Accepts TLS connections one at a time and reads and discards what the client sends until it goes away,
    /// or holds the connection open without reading.
    /// </summary>
    private sealed class TlsServer : IAsyncDisposable
    {
        private readonly X509Certificate2 _cert;
        private readonly bool _read;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accept;

        public TlsServer(X509Certificate2 cert, bool read = true)
        {
            _cert = cert;
            _read = read;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accept = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            await _accept.WaitAsync(TimeSpan.FromSeconds(10));
            _cert.Dispose();
            _stop.Dispose();
        }

        private static bool ClientWentAway(Exception ex) => ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException or System.Security.Authentication.AuthenticationException;

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await _listener.AcceptSocketAsync();
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    return; // listener stopped
                }

                // one client at a time is all the test needs
                await ServeAsync(socket);
            }
        }

        private async Task ServeAsync(Socket socket)
        {
            var ssl = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
            try
            {
                await ssl.AuthenticateAsServerAsync(_cert);
                if (!_read)
                    await Task.Delay(Timeout.Infinite, _stop.Token);

                var buffer = new byte[16384];
                while (await ssl.ReadAsync(buffer, 0, buffer.Length, _stop.Token) > 0)
                {
                }
            }
            catch (Exception ex) when (ClientWentAway(ex))
            {
                // the client went away
            }
            finally
            {
                ssl.Dispose();
            }
        }
    }
}
