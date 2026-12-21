using System.ComponentModel;
using System.IO.Pipes;
using System.Security.Principal;
using AgentConnector.Ipc;
using AgentConnector.Ipc.Protocol;
using AgentConnector.Ipc.Security;
using AgentConnector.Ipc.Server;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace AgentConnector.Service;

internal enum ServiceIpcStatus
{
    Disabled,
    Listening,
    Connected
}

internal sealed record ServiceIpcOptions
{
    public bool Enabled { get; init; } = true;
    public string ConfigPath { get; init; } = TargetUserConfigLoader.DefaultConfigPath;
    public string PipeName { get; init; } = IpcProtocolConstants.DefaultPipeName;
    public SecurityIdentifier ServerPrincipalSid { get; init; } = ServiceSidHelper.AgentConnectorServiceSid;
    public bool RequireServiceSid { get; init; } = WindowsServiceHelpers.IsWindowsService();
    public IConfigProtectionValidator? ConfigProtectionValidator { get; init; }
    public Func<bool, NamedPipeServerStream>? PipeStreamFactory { get; init; }
    public IClientConnectionVerifier? ClientVerifier { get; init; }
    public IWtsSessionReader? WtsReader { get; init; }
    public TimeSpan HandshakeTimeout { get; init; } = IpcProtocolConstants.DefaultHandshakeTimeout;
    public TimeSpan PingInterval { get; init; } = IpcProtocolConstants.DefaultPingInterval;
    public TimeSpan PingTimeout { get; init; } = IpcProtocolConstants.DefaultPingTimeout;

    public static ServiceIpcOptions CreateDefault() => new();
}

internal sealed class PipeIpcHostedService : IHostedService, IAsyncDisposable
{
    private readonly ServiceIpcOptions _options;
    private readonly ILogger<PipeIpcHostedService> _logger;
    private readonly IpcLoggerAdapter _ipcLogger;

    private IpcPipeServer? _server;
    private volatile ServiceIpcStatus _status = ServiceIpcStatus.Disabled;
    private string? _disabledReason;

    public PipeIpcHostedService(ServiceIpcOptions options, ILogger<PipeIpcHostedService> logger)
    {
        _options = options;
        _logger = logger;
        _ipcLogger = new IpcLoggerAdapter(logger);
    }

    public ServiceIpcStatus Status => _status;
    public string? DisabledReason => _disabledReason;
    public ConnectionGeneration? ActiveGeneration => _server?.ActiveGeneration;

    public Task<bool> SendPingNowAsync(CancellationToken cancellationToken = default) =>
        _server is null ? Task.FromResult(false) : _server.SendPingNowAsync(cancellationToken);

    /// <summary>
    /// Fail-closed for IPC, degraded-mode for Service: missing/invalid configuration,
    /// missing Service SID, or pipe name conflicts disable IPC only and keep the Service
    /// and HTTP /health endpoint running normally.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            Disable("IPC_DISABLED_BY_OPTION", "IPC is disabled by configuration.");
            return;
        }

        if (_options.RequireServiceSid && !ServiceSidHelper.CurrentProcessHasSid(_options.ServerPrincipalSid))
        {
            Disable("IPC_DISABLED_SERVICE_SID_ABSENT",
                "Dedicated AgentConnector Service SID is absent from process token; IPC remains disabled (no fallback).");
            return;
        }

        TargetUserConfigLoadResult configResult = TargetUserConfigLoader.Load(
            _options.ConfigPath,
            _options.ServerPrincipalSid,
            _options.ConfigProtectionValidator);

        if (!configResult.IsSuccess || configResult.Config is null)
        {
            Disable(configResult.ErrorCode ?? "IPC_DISABLED_CONFIG_INVALID",
                $"Target user configuration unavailable ({configResult.ErrorCode}): {configResult.SafeMessage}");
            return;
        }

        IpcPipeServer? server = null;
        try
        {
            server = new IpcPipeServer(new IpcPipeServerOptions
            {
                PipeName = _options.PipeName,
                ServerPrincipalSid = _options.ServerPrincipalSid,
                TargetUserSid = configResult.Config.TargetUserSid,
                HandshakeTimeout = _options.HandshakeTimeout,
                PingInterval = _options.PingInterval,
                PingTimeout = _options.PingTimeout,
                CreatePipeStreamFactory = _options.PipeStreamFactory,
                ClientVerifier = _options.ClientVerifier,
                WtsReader = _options.WtsReader,
                Logger = _ipcLogger
            });

            server.ClientConnected += _ => _status = ServiceIpcStatus.Connected;
            server.ClientDisconnected += (_, _) =>
            {
                if (_server is not null && !_server.HasActiveConnection)
                    _status = ServiceIpcStatus.Listening;
            };
            server.ServerFaulted += reason =>
            {
                _server = null;
                Disable(reason, "IPC server faulted while running; IPC disabled while Service continues.");
            };

            await server.StartAsync(cancellationToken).ConfigureAwait(false);
            _server = server;
            _disabledReason = null;
            _status = ServiceIpcStatus.Listening;
        }
        catch (PipeNameConflictException ex)
        {
            if (server is not null) await server.DisposeAsync().ConfigureAwait(false);
            Disable("IPC_DISABLED_PIPE_CONFLICT",
                $"Named pipe name conflict detected (Win32={ex.Win32Error}); IPC disabled while Service continues.");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException
            && ex is not IpcSecurityInvariantException)
        {
            if (server is not null) await server.DisposeAsync().ConfigureAwait(false);
            string code = server is null ? "IPC_DISABLED_INIT_ERROR" : "IPC_DISABLED_START_ERROR";
            Disable(code, "IPC server failed to initialize or start; IPC disabled while Service continues.", ex);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var server = _server;
        _server = null;
        _status = ServiceIpcStatus.Disabled;
        if (server is not null)
            await server.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private void Disable(string reasonCode, string message, Exception? exception = null)
    {
        _status = ServiceIpcStatus.Disabled;
        _disabledReason = reasonCode;
        if (exception is not null)
            _logger.LogError(exception, "AgentConnector IPC disabled [{Code}]: {Message}", reasonCode, message);
        else
            _logger.LogWarning("AgentConnector IPC disabled [{Code}]: {Message}", reasonCode, message);
    }

    private sealed class IpcLoggerAdapter : IIpcLogger
    {
        private readonly ILogger _logger;

        public IpcLoggerAdapter(ILogger logger) => _logger = logger;

        public void Log(IpcLogLevel level, string eventCode, string message, Exception? exception = null)
        {
            switch (level)
            {
                case IpcLogLevel.Information:
                    _logger.LogInformation("AgentConnector IPC [{Code}]: {Message}", eventCode, message);
                    break;
                case IpcLogLevel.Warning:
                    _logger.LogWarning(exception, "AgentConnector IPC [{Code}]: {Message}", eventCode, message);
                    break;
                default:
                    _logger.LogError(exception, "AgentConnector IPC [{Code}]: {Message}", eventCode, message);
                    break;
            }
        }
    }
}
