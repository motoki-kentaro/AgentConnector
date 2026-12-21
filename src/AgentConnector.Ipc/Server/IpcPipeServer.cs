using System.IO.Pipes;
using System.Security.Principal;
using AgentConnector.Ipc.Protocol;
using AgentConnector.Ipc.Security;

namespace AgentConnector.Ipc.Server;

public sealed record IpcPipeServerOptions
{
    public string PipeName { get; init; } = IpcProtocolConstants.DefaultPipeName;
    public required SecurityIdentifier ServerPrincipalSid { get; init; }
    public required SecurityIdentifier TargetUserSid { get; init; }
    public TimeSpan HandshakeTimeout { get; init; } = IpcProtocolConstants.DefaultHandshakeTimeout;
    public TimeSpan PingInterval { get; init; } = IpcProtocolConstants.DefaultPingInterval;
    public TimeSpan PingTimeout { get; init; } = IpcProtocolConstants.DefaultPingTimeout;
    public TimeSpan ErrorSendTimeout { get; init; } = IpcProtocolConstants.DefaultErrorSendTimeout;
    public Func<bool, NamedPipeServerStream>? CreatePipeStreamFactory { get; init; }
    public IClientConnectionVerifier? ClientVerifier { get; init; }
    public IWtsSessionReader? WtsReader { get; init; }
    public IIpcLogger? Logger { get; init; }

    internal PipeSecurity BuildPipeSecurity() =>
        PipeSecurityBuilder.Build(ServerPrincipalSid, TargetUserSid);
}

public sealed class IpcPipeServer : IAsyncDisposable
{
    private readonly IpcPipeServerOptions _options;
    private readonly IClientConnectionVerifier _verifier;
    private readonly IWtsSessionReader _wtsReader;
    private readonly IIpcLogger _log;
    private readonly string _serverInstanceId = IpcMessageSerializer.NewId();
    private readonly object _activeLock = new();
    private readonly List<Task> _clientTasks = new();

    private CancellationTokenSource? _cts;
    private TrackedPipe? _standbyPipe;
    private TrackedPipe? _listeningPipe;
    private Task? _acceptLoop;
    private ActiveConnection? _activeConnection;
    private int _openPipeHandles;
    private bool _started;

    public IpcPipeServer(IpcPipeServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        NativePipeInterop.ValidatePipeName(options.PipeName);
        _options = options;
        _wtsReader = options.WtsReader ?? WindowsWtsSessionReader.Instance;
        _verifier = options.ClientVerifier ?? new WindowsClientConnectionVerifier(_wtsReader);
        _log = options.Logger ?? NullIpcLogger.Instance;
    }

    public ConnectionGeneration? ActiveGeneration
    {
        get
        {
            lock (_activeLock)
            {
                return _activeConnection?.Generation;
            }
        }
    }

    public bool HasActiveConnection => ActiveGeneration is not null;

    public event Action<ConnectionGeneration>? ClientConnected;
    public event Action<ConnectionGeneration, string>? ClientDisconnected;
    public event Action<string>? ServerFaulted;

    /// <summary>
    /// Synchronously claims the first pipe instance (FILE_FLAG_FIRST_PIPE_INSTANCE) before launching
    /// the background accept loop. Throws PipeNameConflictException if the name is already taken.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_started)
            throw new InvalidOperationException("IpcPipeServer is already started.");

        PipeSecurity? cachedSecurity = _options.CreatePipeStreamFactory is null
            ? _options.BuildPipeSecurity()
            : null;

        NamedPipeServerStream CreateInstance(bool firstInstance) =>
            _options.CreatePipeStreamFactory is not null
                ? _options.CreatePipeStreamFactory(firstInstance)
                : NativePipeInterop.CreateServerPipe(_options.PipeName, cachedSecurity!, firstInstance);

        // Claim ownership with FILE_FLAG_FIRST_PIPE_INSTANCE.
        _standbyPipe = CreateTrackedPipe(CreateInstance, firstInstance: true);
        _cts = new CancellationTokenSource();
        _started = true;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(CreateInstance, _cts.Token), CancellationToken.None);
        _log.Log(IpcLogLevel.Information, "IPC_SERVER_STARTED", "IPC pipe server listening.");
        return Task.CompletedTask;
    }

    public async Task<bool> SendPingNowAsync(CancellationToken cancellationToken = default)
    {
        ActiveConnection? conn;
        lock (_activeLock)
        {
            conn = _activeConnection;
        }

        if (conn is null)
            return false;

        return await SendPingCoreAsync(conn, cancellationToken).ConfigureAwait(false) == PingAttemptResult.Succeeded;
    }

    public async Task StopAsync()
    {
        if (!_started)
            return;

        _started = false;
        _cts?.Cancel();

        TrackedPipe? standby;
        TrackedPipe? listening;
        lock (_activeLock)
        {
            standby = _standbyPipe;
            _standbyPipe = null;
            listening = _listeningPipe;
            _listeningPipe = null;
        }
        standby?.Dispose();
        listening?.Dispose();

        ActiveConnection? active = TakeActiveConnection();
        if (active is not null)
            await CloseConnectionAsync(active, "SERVER_STOPPING").ConfigureAwait(false);

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        Task[] pending;
        lock (_activeLock)
        {
            pending = _clientTasks.ToArray();
            _clientTasks.Clear();
        }
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch { }

        _cts?.Dispose();
        _cts = null;
        _log.Log(IpcLogLevel.Information, "IPC_SERVER_STOPPED", "IPC pipe server stopped.");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private TrackedPipe CreateTrackedPipe(Func<bool, NamedPipeServerStream> createInstance, bool firstInstance)
    {
        NamedPipeServerStream stream = createInstance(firstInstance);
        lock (_activeLock)
        {
            _openPipeHandles++;
        }
        return new TrackedPipe(stream, () =>
        {
            lock (_activeLock)
            {
                _openPipeHandles--;
            }
        });
    }

    private async Task AcceptLoopAsync(Func<bool, NamedPipeServerStream> createInstance, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TrackedPipe? current;
            bool needExclusiveReclaim;
            lock (_activeLock)
            {
                current = _standbyPipe;
                _standbyPipe = null;
                needExclusiveReclaim = current is null && _openPipeHandles == 0;
            }

            if (current is null)
            {
                try
                {
                    current = CreateTrackedPipe(createInstance, firstInstance: needExclusiveReclaim);
                }
                catch (PipeNameConflictException ex) when (needExclusiveReclaim && !ct.IsCancellationRequested)
                {
                    _log.Log(IpcLogLevel.Error, "IPC_PIPE_RECLAIM_CONFLICT",
                        $"Failed to exclusively reclaim pipe name (Win32={ex.Win32Error}); disabling IPC without joining unknown pipe.");
                    lock (_activeLock) { _started = false; }
                    ServerFaulted?.Invoke("IPC_DISABLED_PIPE_CONFLICT");
                    break;
                }
                catch (UnauthorizedAccessException ex) when (needExclusiveReclaim && !ct.IsCancellationRequested)
                {
                    _log.Log(IpcLogLevel.Error, "IPC_PIPE_RECLAIM_CONFLICT",
                        "Access denied while exclusively reclaiming pipe name; disabling IPC without joining unknown pipe.", ex);
                    lock (_activeLock) { _started = false; }
                    ServerFaulted?.Invoke("IPC_DISABLED_PIPE_CONFLICT");
                    break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _log.Log(IpcLogLevel.Error, "IPC_PIPE_CREATE_FAILED", "Failed to create standby pipe instance.", ex);
                    await DelayQuietlyAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                    continue;
                }
            }

            lock (_activeLock)
            {
                if (!ct.IsCancellationRequested)
                    _listeningPipe = current;
            }
            if (ct.IsCancellationRequested)
            {
                current.Dispose();
                break;
            }

            try
            {
                await current.Stream.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                ClearListeningPipe(current);
                current.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                ClearListeningPipe(current);
                current.Dispose();
                break;
            }
            catch (Exception ex)
            {
                ClearListeningPipe(current);
                current.Dispose();
                _log.Log(IpcLogLevel.Warning, "IPC_ACCEPT_ERROR", "Error waiting for pipe connection.", ex);
                await DelayQuietlyAsync(TimeSpan.FromMilliseconds(200), ct).ConfigureAwait(false);
                continue;
            }
            ClearListeningPipe(current);

            // Immediately allocate the next standby instance BEFORE serving or closing the accepted one
            // so open server handles do not drop to zero during normal operation.
            try
            {
                var next = CreateTrackedPipe(createInstance, firstInstance: false);
                lock (_activeLock)
                {
                    if (!ct.IsCancellationRequested)
                        _standbyPipe = next;
                    else
                        next.Dispose();
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.Log(IpcLogLevel.Error, "IPC_STANDBY_CREATE_FAILED", "Failed to maintain standby pipe instance.", ex);
            }

            var accepted = current;
            var task = Task.Run(() => HandleAcceptedConnectionAsync(accepted, ct), CancellationToken.None);
            lock (_activeLock)
            {
                _clientTasks.RemoveAll(t => t.IsCompleted);
                _clientTasks.Add(task);
            }
        }
    }

    private async Task HandleAcceptedConnectionAsync(TrackedPipe trackedPipe, CancellationToken serverCt)
    {
        NamedPipeServerStream pipe = trackedPipe.Stream;
        ActiveConnection? promoted = null;
        string disconnectReason = "DISCONNECTED";

        try
        {
            // Phase 1: Handshake (read hello, verify client, send hello_ack).
            // Never touch _activeConnection until authentication and session checks pass!
            IpcHelloMessage hello;
            using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt))
            {
                handshakeCts.CancelAfter(_options.HandshakeTimeout);
                byte[]? frame;
                try
                {
                    frame = await IpcFraming.ReadFrameAsync(pipe, IpcProtocolConstants.MaxFrameBytes, handshakeCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!serverCt.IsCancellationRequested)
                {
                    await TrySendErrorAndCloseAsync(trackedPipe, IpcErrorCode.ProtocolViolation, null).ConfigureAwait(false);
                    _log.Log(IpcLogLevel.Warning, "IPC_HANDSHAKE_TIMEOUT", "Client failed to send hello within timeout.");
                    return;
                }
                catch (IpcProtocolException pex)
                {
                    await TrySendErrorAndCloseAsync(trackedPipe, pex.ErrorCode, pex.ReplyTo).ConfigureAwait(false);
                    _log.Log(IpcLogLevel.Warning, "IPC_HANDSHAKE_FRAME_ERROR", $"Handshake frame rejected ({pex.ErrorCode}).");
                    return;
                }

                if (frame is null)
                {
                    trackedPipe.Dispose();
                    return;
                }

                IIpcMessage msg;
                try
                {
                    msg = IpcMessageSerializer.Deserialize(frame);
                }
                catch (IpcProtocolException pex)
                {
                    await TrySendErrorAndCloseAsync(trackedPipe, pex.ErrorCode, pex.ReplyTo).ConfigureAwait(false);
                    _log.Log(IpcLogLevel.Warning, "IPC_HANDSHAKE_PROTOCOL_ERROR", $"Handshake message rejected ({pex.ErrorCode}).");
                    return;
                }

                if (msg is not IpcHelloMessage h)
                {
                    await TrySendErrorAndCloseAsync(trackedPipe, IpcErrorCode.ProtocolViolation, msg.Id).ConfigureAwait(false);
                    _log.Log(IpcLogLevel.Warning, "IPC_HANDSHAKE_UNEXPECTED_TYPE", "Expected hello as first message.");
                    return;
                }

                hello = h;
            }

            // First message has been read: verify client PID, Session ID, token (Identification), and WTS.
            VerificationResult auth = _verifier.VerifyAfterFirstRead(pipe, _options.TargetUserSid);
            if (!auth.IsAllowed)
            {
                string code = auth.ErrorCode ?? IpcErrorCode.AuthFailed;
                await TrySendErrorAndCloseAsync(trackedPipe, code, hello.Id).ConfigureAwait(false);
                _log.Log(IpcLogLevel.Warning, "IPC_CLIENT_REJECTED", $"Client rejected ({code}): {auth.SafeReason}");
                return;
            }

            var generation = new ConnectionGeneration(
                ConnectionId: IpcMessageSerializer.NewId(),
                UserSid: _options.TargetUserSid,
                SessionId: auth.SessionId,
                LogonLuid: auth.LogonLuid,
                ClientPid: auth.ClientPid,
                ConnectedUtc: DateTimeOffset.UtcNow);

            var ack = new IpcHelloAckMessage(
                IpcProtocolConstants.ProtocolVersion,
                IpcProtocolConstants.TypeHelloAck,
                IpcMessageSerializer.NewId(),
                hello.Id,
                generation.ConnectionId,
                _serverInstanceId);

            using (var ackCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt))
            {
                ackCts.CancelAfter(_options.HandshakeTimeout);
                await IpcFraming.WriteFrameAsync(pipe, IpcMessageSerializer.Serialize(ack), ackCts.Token)
                    .ConfigureAwait(false);
            }

            // Promote new verified generation and retire any stale active generation.
            promoted = new ActiveConnection(generation, trackedPipe, serverCt);
            ActiveConnection? replaced;
            lock (_activeLock)
            {
                replaced = _activeConnection;
                _activeConnection = promoted;
            }

            if (replaced is not null)
            {
                _log.Log(IpcLogLevel.Information, "IPC_GENERATION_REPLACED",
                    $"Replaced stale connection {replaced.Generation.ConnectionId} (Session={replaced.Generation.SessionId}) with {generation.ConnectionId} (Session={generation.SessionId}).");
                await CloseConnectionAsync(replaced, "GENERATION_REPLACED").ConfigureAwait(false);
            }

            _log.Log(IpcLogLevel.Information, "IPC_CLIENT_CONNECTED",
                $"Client connected: ConnectionId={generation.ConnectionId} PID={generation.ClientPid} SessionId={generation.SessionId}");
            ClientConnected?.Invoke(generation);

            // Phase 2: Service-initiated Ping loop with continuous WTS session validation.
            var connCt = promoted.Cts.Token;
            while (!connCt.IsCancellationRequested)
            {
                await Task.Delay(_options.PingInterval, connCt).ConfigureAwait(false);
                PingAttemptResult result = await SendPingCoreAsync(promoted, connCt).ConfigureAwait(false);
                if (result == PingAttemptResult.Failed)
                {
                    disconnectReason = promoted.LastFailureReason ?? "PING_FAILED";
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            disconnectReason = promoted?.LastFailureReason ?? "CANCELLED";
        }
        catch (IOException)
        {
            disconnectReason = "IO_ERROR";
        }
        catch (ObjectDisposedException)
        {
            disconnectReason = promoted?.LastFailureReason ?? "DISPOSED";
        }
        catch (Exception ex)
        {
            disconnectReason = "INTERNAL_ERROR";
            _log.Log(IpcLogLevel.Error, "IPC_CONNECTION_ERROR", "Unexpected connection error.", ex);
        }
        finally
        {
            if (promoted is not null)
            {
                bool wasActive = false;
                lock (_activeLock)
                {
                    if (ReferenceEquals(_activeConnection, promoted))
                    {
                        _activeConnection = null;
                        wasActive = true;
                    }
                }
                promoted.Dispose();
                if (wasActive)
                {
                    _log.Log(IpcLogLevel.Information, "IPC_CLIENT_DISCONNECTED",
                        $"Client disconnected: ConnectionId={promoted.Generation.ConnectionId} Reason={disconnectReason}");
                    ClientDisconnected?.Invoke(promoted.Generation, disconnectReason);
                }
            }
            else
            {
                trackedPipe.Dispose();
            }
        }
    }

    private enum PingAttemptResult
    {
        Succeeded,
        SkippedBusy,
        Failed
    }

    private async Task<PingAttemptResult> SendPingCoreAsync(ActiveConnection conn, CancellationToken cancellationToken)
    {
        // Re-validate session before sending any message to this generation.
        WtsStateSnapshot wts;
        try
        {
            wts = _wtsReader.Read();
        }
        catch (Exception)
        {
            conn.LastFailureReason = "WTS_UNAVAILABLE";
            await CloseConnectionAsync(conn, "WTS_UNAVAILABLE").ConfigureAwait(false);
            return PingAttemptResult.Failed;
        }

        var sessionCheck = ClientAccessPolicy.EvaluateActiveConsoleSession(
            conn.Generation.UserSid,
            conn.Generation.SessionId,
            wts,
            conn.Generation.ClientPid,
            conn.Generation.LogonLuid);
        if (!sessionCheck.IsAllowed)
        {
            _log.Log(IpcLogLevel.Warning, "IPC_SESSION_INVALIDATED",
                $"Active connection {conn.Generation.ConnectionId} invalidated: {sessionCheck.SafeReason}");
            conn.LastFailureReason = IpcErrorCode.SessionInvalid;
            await TrySendErrorAsync(conn.Pipe, IpcErrorCode.SessionInvalid, null).ConfigureAwait(false);
            await CloseConnectionAsync(conn, IpcErrorCode.SessionInvalid).ConfigureAwait(false);
            return PingAttemptResult.Failed;
        }

        // Single in-flight request per connection: skip periodic ping cleanly if another request is active.
        if (!await conn.InFlightLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return PingAttemptResult.SkippedBusy;

        try
        {
            if (conn.Cts.IsCancellationRequested)
                return PingAttemptResult.Failed;

            using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(conn.Cts.Token, cancellationToken);
            pingCts.CancelAfter(_options.PingTimeout);

            var ping = new IpcPingMessage(
                IpcProtocolConstants.ProtocolVersion,
                IpcProtocolConstants.TypePing,
                IpcMessageSerializer.NewId(),
                DateTimeOffset.UtcNow.ToString("O"));

            await IpcFraming.WriteFrameAsync(conn.Pipe, IpcMessageSerializer.Serialize(ping), pingCts.Token)
                .ConfigureAwait(false);

            byte[]? frame = await IpcFraming.ReadFrameAsync(conn.Pipe, IpcProtocolConstants.MaxFrameBytes, pingCts.Token)
                .ConfigureAwait(false);
            if (frame is null)
            {
                conn.LastFailureReason = "EOF";
                await CloseConnectionAsync(conn, "EOF").ConfigureAwait(false);
                return PingAttemptResult.Failed;
            }

            IIpcMessage response = IpcMessageSerializer.Deserialize(frame);
            if (response is not IpcPongMessage pong || pong.ReplyTo != ping.Id)
            {
                conn.LastFailureReason = IpcErrorCode.ProtocolViolation;
                await TrySendErrorAsync(conn.Pipe, IpcErrorCode.ProtocolViolation, response.Id).ConfigureAwait(false);
                await CloseConnectionAsync(conn, IpcErrorCode.ProtocolViolation).ConfigureAwait(false);
                return PingAttemptResult.Failed;
            }

            return PingAttemptResult.Succeeded;
        }
        catch (IpcProtocolException pex)
        {
            conn.LastFailureReason = pex.ErrorCode;
            await TrySendErrorAsync(conn.Pipe, pex.ErrorCode, pex.ReplyTo).ConfigureAwait(false);
            await CloseConnectionAsync(conn, pex.ErrorCode).ConfigureAwait(false);
            return PingAttemptResult.Failed;
        }
        catch (OperationCanceledException)
        {
            conn.LastFailureReason = "PING_TIMEOUT";
            await CloseConnectionAsync(conn, "PING_TIMEOUT").ConfigureAwait(false);
            return PingAttemptResult.Failed;
        }
        catch (Exception)
        {
            conn.LastFailureReason = "IO_ERROR";
            await CloseConnectionAsync(conn, "IO_ERROR").ConfigureAwait(false);
            return PingAttemptResult.Failed;
        }
        finally
        {
            conn.InFlightLock.Release();
        }
    }

    private void ClearListeningPipe(TrackedPipe pipe)
    {
        lock (_activeLock)
        {
            if (ReferenceEquals(_listeningPipe, pipe))
                _listeningPipe = null;
        }
    }

    private ActiveConnection? TakeActiveConnection()
    {
        lock (_activeLock)
        {
            var c = _activeConnection;
            _activeConnection = null;
            return c;
        }
    }

    private Task CloseConnectionAsync(ActiveConnection conn, string reason)
    {
        conn.LastFailureReason ??= reason;
        bool notify = false;
        lock (_activeLock)
        {
            if (ReferenceEquals(_activeConnection, conn))
            {
                _activeConnection = null;
                notify = true;
            }
        }
        conn.CancelAndDisposePipe();
        if (notify)
        {
            _log.Log(IpcLogLevel.Information, "IPC_CLIENT_DISCONNECTED",
                $"Client disconnected: ConnectionId={conn.Generation.ConnectionId} Reason={reason}");
            ClientDisconnected?.Invoke(conn.Generation, reason);
        }
        return Task.CompletedTask;
    }

    private async Task TrySendErrorAsync(Stream pipe, string code, string? replyTo)
    {
        try
        {
            using var cts = new CancellationTokenSource(_options.ErrorSendTimeout);
            var err = new IpcErrorMessage(
                IpcProtocolConstants.ProtocolVersion,
                IpcProtocolConstants.TypeError,
                IpcMessageSerializer.NewId(),
                code,
                replyTo);
            await IpcFraming.WriteFrameAsync(pipe, IpcMessageSerializer.Serialize(err), cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort structured error notification before closing.
        }
    }

    private async Task TrySendErrorAndCloseAsync(TrackedPipe trackedPipe, string code, string? replyTo)
    {
        await TrySendErrorAsync(trackedPipe.Stream, code, replyTo).ConfigureAwait(false);
        trackedPipe.Dispose();
    }

    private static async Task DelayQuietlyAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private sealed class TrackedPipe : IDisposable
    {
        private readonly Action _onDisposed;
        private int _disposed;

        public TrackedPipe(NamedPipeServerStream stream, Action onDisposed)
        {
            Stream = stream;
            _onDisposed = onDisposed;
        }

        public NamedPipeServerStream Stream { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { Stream.Dispose(); }
                finally { _onDisposed(); }
            }
        }
    }

    private sealed class ActiveConnection : IDisposable
    {
        private readonly TrackedPipe _trackedPipe;

        public ActiveConnection(ConnectionGeneration generation, TrackedPipe trackedPipe, CancellationToken parentCt)
        {
            Generation = generation;
            _trackedPipe = trackedPipe;
            Cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
            InFlightLock = new SemaphoreSlim(1, 1);
        }

        public ConnectionGeneration Generation { get; }
        public NamedPipeServerStream Pipe => _trackedPipe.Stream;
        public CancellationTokenSource Cts { get; }
        public SemaphoreSlim InFlightLock { get; }
        public string? LastFailureReason { get; set; }

        public void CancelAndDisposePipe()
        {
            try { Cts.Cancel(); } catch (ObjectDisposedException) { }
            _trackedPipe.Dispose();
        }

        public void Dispose()
        {
            CancelAndDisposePipe();
            InFlightLock.Dispose();
            Cts.Dispose();
        }
    }
}
