using System.IO.Pipes;
using System.Security.Principal;
using AgentConnector.Ipc.Protocol;
using AgentConnector.Ipc.Security;

namespace AgentConnector.Ipc.Client;

public enum IpcClientState
{
    Disconnected,
    Connecting,
    VerifyingService,
    Handshaking,
    Connected,
    Rejected,
    Stopped
}

public sealed record IpcPipeClientOptions
{
    public string PipeName { get; init; } = IpcProtocolConstants.DefaultPipeName;
    public TimeSpan ConnectTimeout { get; init; } = IpcProtocolConstants.DefaultConnectTimeout;
    public TimeSpan HandshakeTimeout { get; init; } = IpcProtocolConstants.DefaultHandshakeTimeout;
    public TimeSpan MinReconnectDelay { get; init; } = IpcProtocolConstants.DefaultMinReconnectDelay;
    public TimeSpan MaxReconnectDelay { get; init; } = IpcProtocolConstants.DefaultMaxReconnectDelay;
    public IServiceAuthenticityVerifier? ServiceVerifier { get; init; }
    public IIpcLogger? Logger { get; init; }
}

public sealed class IpcPipeClient : IAsyncDisposable
{
    private readonly IpcPipeClientOptions _options;
    private readonly IServiceAuthenticityVerifier _verifier;
    private readonly IIpcLogger _log;
    private readonly string _clientInstanceId = IpcMessageSerializer.NewId();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private volatile IpcClientState _state = IpcClientState.Disconnected;
    private int _pingsAnswered;

    public IpcPipeClient(IpcPipeClientOptions? options = null)
    {
        _options = options ?? new IpcPipeClientOptions();
        NativePipeInterop.ValidatePipeName(_options.PipeName);
        _verifier = _options.ServiceVerifier ?? new WindowsServiceAuthenticityVerifier();
        _log = _options.Logger ?? NullIpcLogger.Instance;
    }

    public IpcClientState State => _state;
    public string? ActiveConnectionId { get; private set; }
    public int PingsAnswered => Volatile.Read(ref _pingsAnswered);

    public event Action<IpcClientState>? StateChanged;

    public void Start()
    {
        if (_loopTask is not null)
            throw new InvalidOperationException("IpcPipeClient is already started.");

        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token), CancellationToken.None);
    }

    public async Task StopAsync()
    {
        if (_cts is null)
            return;

        _cts.Cancel();
        if (_loopTask is not null)
        {
            try { await _loopTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            _loopTask = null;
        }

        _cts.Dispose();
        _cts = null;
        ActiveConnectionId = null;
        SetState(IpcClientState.Stopped);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private void SetState(IpcClientState next)
    {
        if (_state == next)
            return;
        _state = next;
        try
        {
            StateChanged?.Invoke(next);
        }
        catch (Exception ex)
        {
            // Never allow UI/subscriber exceptions to break the IPC communication loop.
            _log.Log(IpcLogLevel.Warning, "IPC_CLIENT_STATE_CALLBACK_ERROR", "StateChanged listener threw an exception.", ex);
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        TimeSpan backoff = _options.MinReconnectDelay;

        while (!ct.IsCancellationRequested)
        {
            bool connectedOnce = false;
            try
            {
                connectedOnce = await RunSingleSessionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Log(IpcLogLevel.Warning, "IPC_CLIENT_ERROR", "IPC client session error.", ex);
            }

            if (ct.IsCancellationRequested)
                break;

            ActiveConnectionId = null;
            if (_state != IpcClientState.Rejected)
                SetState(IpcClientState.Disconnected);

            backoff = connectedOnce ? _options.MinReconnectDelay : NextBackoff(backoff);
            try
            {
                await Task.Delay(backoff, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<bool> RunSingleSessionAsync(CancellationToken ct)
    {
        SetState(IpcClientState.Connecting);

        using var pipe = new NamedPipeClientStream(
            serverName: ".",
            pipeName: _options.PipeName,
            desiredAccessRights: IpcPipeRights.ClientAllowedRights,
            options: PipeOptions.Asynchronous,
            impersonationLevel: TokenImpersonationLevel.Identification,
            inheritability: HandleInheritability.None);

        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(_options.ConnectTimeout);
            try
            {
                await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                SetState(IpcClientState.Rejected);
                _log.Log(IpcLogLevel.Warning, "IPC_CLIENT_ACCESS_DENIED", "Named pipe access denied.");
                return false;
            }
            catch (TimeoutException)
            {
                return false;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
            catch (IOException)
            {
                return false;
            }
        }

        // Pre-send service authenticity gate: verify server PID / Session 0 / SCM BEFORE sending a single byte!
        SetState(IpcClientState.VerifyingService);
        VerificationResult serviceCheck = _verifier.VerifyBeforeSend(pipe.SafePipeHandle);
        if (!serviceCheck.IsAllowed)
        {
            SetState(IpcClientState.Rejected);
            _log.Log(IpcLogLevel.Warning, "IPC_CLIENT_SERVICE_REJECTED",
                $"Server rejected before sending hello: {serviceCheck.SafeReason}");
            return false;
        }

        // Handshake: send hello, receive matching hello_ack.
        SetState(IpcClientState.Handshaking);
        var hello = new IpcHelloMessage(
            IpcProtocolConstants.ProtocolVersion,
            IpcProtocolConstants.TypeHello,
            IpcMessageSerializer.NewId(),
            _clientInstanceId);

        using (var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            hsCts.CancelAfter(_options.HandshakeTimeout);
            await IpcFraming.WriteFrameAsync(pipe, IpcMessageSerializer.Serialize(hello), hsCts.Token)
                .ConfigureAwait(false);

            byte[]? ackFrame = await IpcFraming.ReadFrameAsync(pipe, IpcProtocolConstants.MaxFrameBytes, hsCts.Token)
                .ConfigureAwait(false);
            if (ackFrame is null)
                return false;

            IIpcMessage ackMsg = IpcMessageSerializer.Deserialize(ackFrame);
            if (ackMsg is IpcErrorMessage err)
            {
                SetState(IpcClientState.Rejected);
                _log.Log(IpcLogLevel.Warning, "IPC_CLIENT_HANDSHAKE_ERROR", $"Server rejected handshake ({err.Code}).");
                return false;
            }

            if (ackMsg is not IpcHelloAckMessage ack || ack.ReplyTo != hello.Id)
            {
                _log.Log(IpcLogLevel.Warning, "IPC_CLIENT_HANDSHAKE_MISMATCH", "Invalid hello_ack received.");
                return false;
            }

            ActiveConnectionId = ack.ConnectionId;
        }

        SetState(IpcClientState.Connected);
        _log.Log(IpcLogLevel.Information, "IPC_CLIENT_CONNECTED", $"Connected to service: ConnectionId={ActiveConnectionId}");

        // Receive loop: answer service-initiated ping frames with pong.
        while (!ct.IsCancellationRequested)
        {
            byte[]? frame = await IpcFraming.ReadFrameAsync(pipe, IpcProtocolConstants.MaxFrameBytes, ct)
                .ConfigureAwait(false);
            if (frame is null)
                return true;

            IIpcMessage incoming = IpcMessageSerializer.Deserialize(frame);
            if (incoming is IpcPingMessage ping)
            {
                var pong = new IpcPongMessage(
                    IpcProtocolConstants.ProtocolVersion,
                    IpcProtocolConstants.TypePong,
                    IpcMessageSerializer.NewId(),
                    ping.Id,
                    DateTimeOffset.UtcNow.ToString("O"));
                await IpcFraming.WriteFrameAsync(pipe, IpcMessageSerializer.Serialize(pong), ct)
                    .ConfigureAwait(false);
                Interlocked.Increment(ref _pingsAnswered);
            }
            else if (incoming is IpcErrorMessage err)
            {
                _log.Log(IpcLogLevel.Warning, "IPC_CLIENT_SERVER_ERROR", $"Server sent error ({err.Code}); closing connection.");
                return true;
            }
            else
            {
                _log.Log(IpcLogLevel.Warning, "IPC_CLIENT_PROTOCOL_VIOLATION", "Unexpected message type from server; closing connection.");
                return true;
            }
        }

        return true;
    }

    private TimeSpan NextBackoff(TimeSpan current)
    {
        double nextMs = Math.Min(current.TotalMilliseconds * 2.0, _options.MaxReconnectDelay.TotalMilliseconds);
        if (nextMs <= 0)
            return _options.MaxReconnectDelay;
        return TimeSpan.FromMilliseconds(nextMs);
    }
}
