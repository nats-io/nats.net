using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.Logging;

#if NETSTANDARD2_0
using System.Runtime.InteropServices;
#pragma warning disable CS1998 // Async method lacks 'await' operators and will run synchronously
#endif

namespace NATS.Client.Core.Internal;

internal sealed class SslStreamConnection : INatsSocketConnection
{
    // Time to wait for in-flight reads and writes to end after cancellation,
    // before the socket is closed under them. On netstandard2.0 (.NET Framework)
    // cancellation does not end a read already in progress, and the reader always
    // has one pending, so close the socket under it straight away.
#if NETSTANDARD2_0
    private static readonly TimeSpan DrainTimeout = TimeSpan.Zero;
#else
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(1);
#endif

    // Time for the TLS close to be written once nothing else is in flight.
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(1);

    // Time for whatever is still in progress to end once the socket has been
    // closed under it. The three waits add up to less than the 5 seconds
    // NatsConnection gives a socket dispose.
    private static readonly TimeSpan ForcedDrainTimeout = TimeSpan.FromSeconds(2.5);

    private readonly INatsTlsUpgradeableSocketConnection _socketConnection;
    private readonly NatsTlsOpts _tlsOpts;
    private readonly CancellationTokenSource _closeCts = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ReadCompletion _readCompletion;
    private int _disposed;

    // Reads and writes in progress, plus one held until dispose. It reaches
    // zero only after dispose, when the last call has left.
    private int _inFlight = 1;
    private SslStream? _sslStream;

    public SslStreamConnection(INatsTlsUpgradeableSocketConnection socketConnection, NatsTlsOpts tlsOpts)
    {
        _socketConnection = socketConnection;
        _tlsOpts = tlsOpts;
        _readCompletion = new ReadCompletion(this);
    }

    // Dispose in order: stop new calls, cancel the ones in flight, wait for
    // them to end, then close the TLS session and the socket. If they do not
    // end, or the TLS close itself stalls, close the socket under them.
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Increment(ref _disposed) == 1)
        {
            try
            {
#if NET8_0_OR_GREATER
                await _closeCts.CancelAsync().ConfigureAwait(false);
#else
                _closeCts.Cancel();
#endif
            }
            catch
            {
                // ignored
            }

            Exit();

            if (_sslStream != null)
                await CloseStreamAsync(_sslStream).ConfigureAwait(false);

            await _socketConnection.DisposeAsync().ConfigureAwait(false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public async ValueTask<int> SendAsync(ReadOnlyMemory<byte> buffer)
    {
        Enter();
        try
        {
#if NETSTANDARD2_0
            if (MemoryMarshal.TryGetArray(buffer, out var segment) == false)
            {
                segment = new ArraySegment<byte>(buffer.ToArray());
            }

            await _sslStream!.WriteAsync(segment.Array, segment.Offset, segment.Count, _closeCts.Token).ConfigureAwait(false);
#else
            await _sslStream!.WriteAsync(buffer, _closeCts.Token).ConfigureAwait(false);
#endif
            return buffer.Length;
        }
        finally
        {
            Exit();
        }
    }

    // Only one read may be in progress at a time, as with SslStream itself.
    public ValueTask<int> ReceiveAsync(Memory<byte> buffer)
    {
        Enter();
        ValueTask<int> read;
        try
        {
#if NETSTANDARD2_0
            if (MemoryMarshal.TryGetArray(buffer, out ArraySegment<byte> segment) == false)
            {
                ThrowHelper.ThrowInvalidOperationException("Can't get underlying array");
            }

            read = new ValueTask<int>(_sslStream!.ReadAsync(segment.Array!, segment.Offset, segment.Count, _closeCts.Token));
#else
            read = _sslStream!.ReadAsync(buffer, _closeCts.Token);
#endif
        }
        catch
        {
            Exit();
            throw;
        }

        if (read.IsCompletedSuccessfully)
        {
#pragma warning disable VSTHRD103 // the read has completed
            var count = read.Result;
#pragma warning restore VSTHRD103
            Exit();
            return new ValueTask<int>(count);
        }

        return _readCompletion.WaitAsync(read);
    }

    public ValueTask AbortConnectionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Close the socket under any read or write in progress. The stream
        // is left alone until dispose. Throws ObjectDisposedException after
        // dispose, when the socket is gone.
        _socketConnection.Socket.Shutdown(SocketShutdown.Both);
        return default;
    }

    public async Task AuthenticateAsClientAsync(NatsUri uri, TimeSpan timeout)
    {
        var options = await _tlsOpts.AuthenticateAsClientOptionsAsync(uri.Uri).ConfigureAwait(true);

#if NETSTANDARD2_0
        if (_sslStream != null)
            _sslStream.Dispose();

        _sslStream = new SslStream(
            innerStream: new NetworkStream(_socketConnection.Socket, true),
            leaveInnerStreamOpen: false,
            userCertificateSelectionCallback: options.LocalCertificateSelectionCallback,
            userCertificateValidationCallback: options.RemoteCertificateValidationCallback);
        try
        {
            await _sslStream.AuthenticateAsClientAsync(
                targetHost: options.TargetHost,
                clientCertificates: options.ClientCertificates,
                enabledSslProtocols: options.EnabledSslProtocols,
                checkCertificateRevocation: options.CertificateRevocationCheckMode != X509RevocationMode.NoCheck).ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            throw new NatsException("TLS authentication failed", ex);
        }
#else
        if (_sslStream != null)
            await _sslStream.DisposeAsync().ConfigureAwait(false);

        _sslStream = new SslStream(innerStream: new NetworkStream(_socketConnection.Socket, true));
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await _sslStream.AuthenticateAsClientAsync(options, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new NatsException("TLS authentication timed out");
        }
        catch (AuthenticationException ex)
        {
            throw new NatsException("TLS authentication failed", ex);
        }
#endif
    }

    private static async Task ShutdownAsync(SslStream sslStream)
    {
        try
        {
#if NETSTANDARD2_0
            sslStream.Close();
#else
            await sslStream.ShutdownAsync().ConfigureAwait(false);
#endif
        }
        catch
        {
            // ignored
        }
    }

    private static async Task DisposeAfterAsync(Task pending, SslStream sslStream)
    {
        await pending.ConfigureAwait(false);
        try
        {
#if NETSTANDARD2_0
            sslStream.Dispose();
#else
            await sslStream.DisposeAsync().ConfigureAwait(false);
#endif
        }
        catch
        {
            // ignored
        }
    }

    private static async Task<bool> WaitAsync(Task pending, TimeSpan timeout)
    {
        if (pending.IsCompleted)
            return true;

        await Task.WhenAny(pending, Task.Delay(timeout)).ConfigureAwait(false);
        return pending.IsCompleted;
    }

    private void Enter()
    {
        Interlocked.Increment(ref _inFlight);
        if (Volatile.Read(ref _disposed) != 0)
        {
            Exit();
            throw new ObjectDisposedException(nameof(SslStreamConnection));
        }
    }

    private void Exit()
    {
        if (Interlocked.Decrement(ref _inFlight) == 0)
            _drained.TrySetResult();
    }

    private async ValueTask CloseStreamAsync(SslStream sslStream)
    {
        var pending = _drained.Task;
        var ended = await WaitAsync(pending, DrainTimeout).ConfigureAwait(false);
        if (ended)
        {
            // The TLS close is a write and can stall like one, so it gets
            // a bounded wait as well.
            pending = ShutdownAsync(sslStream);
            ended = await WaitAsync(pending, ShutdownTimeout).ConfigureAwait(false);
        }

        if (!ended)
        {
            try
            {
                _socketConnection.Socket.Shutdown(SocketShutdown.Both);
            }
            catch
            {
                // ignored
            }

            // Still in progress: dispose the stream once it has ended.
            if (!await WaitAsync(pending, ForcedDrainTimeout).ConfigureAwait(false))
            {
                _ = DisposeAfterAsync(pending, sslStream);
                return;
            }
        }

#if NETSTANDARD2_0
        sslStream.Dispose();
#else
        await sslStream.DisposeAsync().ConfigureAwait(false);
#endif
    }

    // Completes a read that did not finish at once and releases its in-flight
    // count when it ends. Reads are serial, so one instance is reused for the
    // life of the connection rather than an async state machine per read.
    private sealed class ReadCompletion : IValueTaskSource<int>
    {
        private readonly SslStreamConnection _connection;
        private readonly Action _onReadEnded;
        private ManualResetValueTaskSourceCore<int> _core;
        private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter _awaiter;

        public ReadCompletion(SslStreamConnection connection)
        {
            _connection = connection;
            _onReadEnded = OnReadEnded;
        }

        public ValueTask<int> WaitAsync(ValueTask<int> read)
        {
            _core.Reset();
            var version = _core.Version;
            _awaiter = read.ConfigureAwait(false).GetAwaiter();
            _awaiter.UnsafeOnCompleted(_onReadEnded);
            return new ValueTask<int>(this, version);
        }

        public int GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

        private void OnReadEnded()
        {
            int count;
            try
            {
                count = _awaiter.GetResult();
            }
            catch (Exception ex)
            {
                _connection.Exit();
                _core.SetException(ex);
                return;
            }

            _connection.Exit();

            // Last: the reader may continue inline and start the next read
            // on this instance before SetResult returns.
            _core.SetResult(count);
        }
    }
}
