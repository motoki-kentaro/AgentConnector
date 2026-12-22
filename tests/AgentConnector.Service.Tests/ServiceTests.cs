using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using AgentConnector.Ipc.Client;
using AgentConnector.Ipc.Security;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Win32.SafeHandles;
using Xunit;
using Xunit.Abstractions;

namespace AgentConnector.Service.Tests;

public sealed class ServiceTests
{
    private readonly ITestOutputHelper _output;

    public ServiceTests(ITestOutputHelper output) => _output = output;

    private static IHostApplicationLifetime Lifetime(IHost host) =>
        host.Services.GetRequiredService<IHostApplicationLifetime>();

    private static Uri Endpoint(IHost host)
    {
        var server = host.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()!.Addresses;
        var address = new Uri(Assert.Single(addresses));
        Assert.Equal("127.0.0.1", address.Host);
        Assert.True(address.Port > 0);
        return address;
    }

    private static HttpClient Client(IHost host) =>
        new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = Endpoint(host),
            Timeout = TimeSpan.FromSeconds(5)
        };

    [Fact]
    public async Task T01_T02_T03_ReadyReturnsOnlyStatus()
    {
        using var host = ServiceHost.Build(0);
        Assert.Equal("starting", ServiceHost.Status(Lifetime(host)));
        await host.StartAsync();
        try
        {
            Assert.Equal("ready", ServiceHost.Status(Lifetime(host)));
            using var client = Client(host);
            using var response = await client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var property = Assert.Single(body.RootElement.EnumerateObject());
            Assert.Equal("status", property.Name);
            Assert.Equal("ready", property.Value.GetString());
        }
        finally { await host.StopAsync(); }
    }

    [Theory]
    [InlineData("GET", "/mcp", null, null, 404)]
    [InlineData("GET", "/health?x=1", null, null, 404)]
    [InlineData("GET", "/health/", null, null, 404)]
    [InlineData("POST", "/health", null, null, 405)]
    [InlineData("PUT", "/health", null, null, 405)]
    [InlineData("PATCH", "/health", null, null, 405)]
    [InlineData("DELETE", "/health", null, null, 405)]
    [InlineData("OPTIONS", "/health", null, null, 405)]
    [InlineData("HEAD", "/health", null, null, 405)]
    [InlineData("GET", "/health", "other.invalid", null, 403)]
    [InlineData("GET", "/health", "127.0.0.1:1", null, 403)]
    [InlineData("GET", "/health", null, "https://other.invalid", 403)]
    [InlineData("GET", "/health", null, "null", 403)]
    public async Task T04_T05_T06_T07_DeniesOtherRequests(
        string method, string path, string? authority, string? origin, int expected)
    {
        using var host = ServiceHost.Build(0);
        await host.StartAsync();
        try
        {
            using var client = Client(host);
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Headers.Host = authority;
            if (origin != null) request.Headers.Add("Origin", origin);
            using var response = await client.SendAsync(request);
            Assert.Equal(expected, (int)response.StatusCode);
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        }
        finally { await host.StopAsync(); }
    }

    [Fact]
    public async Task T08_LaunchSettingsCannotAddListeners()
    {
        // Use an invalid port so a regression fails without opening a second listener.
        string[] keys = ["ASPNETCORE_URLS", "DOTNET_URLS", "ASPNETCORE_PREFERHOSTINGURLS",
            "Kestrel__Endpoints__Extra__Url", "ASPNETCORE_Kestrel__Endpoints__Extra__Url"];
        var previous = keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in keys)
                Environment.SetEnvironmentVariable(key, key == "ASPNETCORE_PREFERHOSTINGURLS"
                    ? "true" : "http://127.0.0.1:99999");
            using var host = ServiceHost.Build(0);
            await host.StartAsync();
            try
            {
                using var client = Client(host);
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
            }
            finally { await host.StopAsync(); }
        }
        finally
        {
            foreach (var entry in previous)
                Environment.SetEnvironmentVariable(entry.Key, entry.Value);
        }
    }

    [Fact]
    public async Task T09_T12_StopRevokesReadyBeforeShutdownAndReleasesSocket()
    {
        using var host = ServiceHost.Build(0);
        await host.StartAsync();
        var lifetime = Lifetime(host);
        using var client = Client(host);
        try
        {
            lifetime.StopApplication();
            Assert.Equal("stopping", ServiceHost.Status(lifetime));
            using var response = await client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("{\"status\":\"stopping\"}", await response.Content.ReadAsStringAsync());
        }
        finally { await host.StopAsync(); }

        Assert.True(lifetime.ApplicationStopped.IsCancellationRequested);
        Assert.Equal("stopping", ServiceHost.Status(lifetime));
        using var socket = new TcpClient();
        var error = await Assert.ThrowsAsync<SocketException>(() =>
            socket.ConnectAsync(IPAddress.Loopback, client.BaseAddress!.Port));
        Assert.Equal(SocketError.ConnectionRefused, error.SocketErrorCode);
    }

    [Fact]
    public async Task T10_T11_ConflictFailsWithoutFallbackOrReady()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        using var host = ServiceHost.Build(port);
        var lifetime = Lifetime(host);
        await Assert.ThrowsAnyAsync<IOException>(() => host.StartAsync());
        Assert.False(lifetime.ApplicationStarted.IsCancellationRequested);
        Assert.NotEqual("ready", ServiceHost.Status(lifetime));
        using var probe = new TcpClient(AddressFamily.InterNetwork);
        await probe.ConnectAsync(IPAddress.Loopback, port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var accepted = await occupied.AcceptTcpClientAsync(timeout.Token);
        Assert.Equal(probe.Client.LocalEndPoint, accepted.Client.RemoteEndPoint);
    }

    [Fact]
    public async Task T13_UnconfiguredIpcDegradesGracefullyWithoutAffectingHealth()
    {
        string missingConfig = Path.Combine(Path.GetTempPath(), "ac-missing-" + Guid.NewGuid().ToString("N"), "target-user.json");
        var ipcOpts = new ServiceIpcOptions
        {
            ConfigPath = missingConfig,
            PipeName = "AgentConnector-SvcTest-" + Guid.NewGuid().ToString("N"),
            RequireServiceSid = false
        };
        using var host = ServiceHost.Build(0, ipcOpts);
        await host.StartAsync();
        try
        {
            var ipc = host.Services.GetRequiredService<PipeIpcHostedService>();
            Assert.Equal(ServiceIpcStatus.Disabled, ipc.Status);
            Assert.Equal(ConfigErrorCode.Missing, ipc.DisabledReason);

            using var client = Client(host);
            using var response = await client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("{\"status\":\"ready\"}", await response.Content.ReadAsStringAsync());
        }
        finally { await host.StopAsync(); }
    }

    [Fact]
    public async Task T14_PipeConflictDegradesGracefullyWithoutAffectingHealth()
    {
        var me = WindowsIdentity.GetCurrent(TokenAccessLevels.Query).User!;
        string pipeName = "AgentConnector-SvcConflict-" + Guid.NewGuid().ToString("N");
        string tempDir = Path.Combine(Path.GetTempPath(), "ac-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string cfgPath = Path.Combine(tempDir, "target-user.json");
        await File.WriteAllTextAsync(cfgPath, $"{{\"schemaVersion\":1,\"targetUserSid\":\"{me.Value}\",\"allowRdp\":false}}");

        try
        {
            using var squatter = NativePipeInterop.CreateServerPipe(pipeName, PipeSecurityBuilder.Build(me, me), firstInstance: true);
            var ipcOpts = new ServiceIpcOptions
            {
                ConfigPath = cfgPath,
                PipeName = pipeName,
                ServerPrincipalSid = me,
                RequireServiceSid = false,
                ConfigProtectionValidator = new AlwaysOkConfigValidator()
            };
            using var host = ServiceHost.Build(0, ipcOpts);
            await host.StartAsync();
            try
            {
                var ipc = host.Services.GetRequiredService<PipeIpcHostedService>();
                Assert.Equal(ServiceIpcStatus.Disabled, ipc.Status);
                Assert.Equal("IPC_DISABLED_PIPE_CONFLICT", ipc.DisabledReason);

                using var client = Client(host);
                using var response = await client.GetAsync("/health");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("{\"status\":\"ready\"}", await response.Content.ReadAsStringAsync());
            }
            finally { await host.StopAsync(); }
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task T15_ActiveIpcAndHealthCoexistAndStopCleanly()
    {
        var me = WindowsIdentity.GetCurrent(TokenAccessLevels.Query).User!;
        uint rawSessionId = (uint)System.Diagnostics.Process.GetCurrentProcess().SessionId;
        uint sessionId = rawSessionId == 0 ? 1u : rawSessionId;
        string pipeName = "AgentConnector-SvcLive-" + Guid.NewGuid().ToString("N");
        string tempDir = Path.Combine(Path.GetTempPath(), "ac-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string cfgPath = Path.Combine(tempDir, "target-user.json");
        await File.WriteAllTextAsync(cfgPath, $"{{\"schemaVersion\":1,\"targetUserSid\":\"{me.Value}\",\"allowRdp\":false}}");

        try
        {
            var wts = new StaticWtsReader(new WtsStateSnapshot(true, sessionId, [new WtsSessionSnapshot(sessionId, "Active", null, "test", me, "Console")]));
            var clientVerifier = new TestProcessRealTokenVerifier(wts, _output);
            var ipcOpts = new ServiceIpcOptions
            {
                ConfigPath = cfgPath,
                PipeName = pipeName,
                ServerPrincipalSid = me,
                RequireServiceSid = false,
                ConfigProtectionValidator = new AlwaysOkConfigValidator(),
                ClientVerifier = clientVerifier,
                WtsReader = wts,
                PingInterval = TimeSpan.FromSeconds(30)
            };

            using var host = ServiceHost.Build(0, ipcOpts);
            await host.StartAsync();
            try
            {
                var ipc = host.Services.GetRequiredService<PipeIpcHostedService>();
                Assert.Equal(ServiceIpcStatus.Listening, ipc.Status);

                await using var trayClient = new IpcPipeClient(new IpcPipeClientOptions
                {
                    PipeName = pipeName,
                    ServiceVerifier = new AllowLocalTestServiceVerifier()
                });
                trayClient.Start();

                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
                while (ipc.Status != ServiceIpcStatus.Connected && DateTimeOffset.UtcNow < deadline)
                    await Task.Delay(25);

                Assert.True(ipc.Status == ServiceIpcStatus.Connected,
                    $"Expected Connected, actual={ipc.Status}. {clientVerifier.LastDiagnostic ?? "Verifier was not invoked."}");
                Assert.True(await ipc.SendPingNowAsync());

                using var http = Client(host);
                using var response = await http.GetAsync("/health");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("{\"status\":\"ready\"}", await response.Content.ReadAsStringAsync());
            }
            finally { await host.StopAsync(); }

            Assert.Equal(ServiceIpcStatus.Disabled, host.Services.GetRequiredService<PipeIpcHostedService>().Status);
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task T16_IpcConstructorErrorDegradesGracefullyWithoutStoppingService()
    {
        var me = WindowsIdentity.GetCurrent(TokenAccessLevels.Query).User!;
        string tempDir = Path.Combine(Path.GetTempPath(), "ac-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string cfgPath = Path.Combine(tempDir, "target-user.json");
        await File.WriteAllTextAsync(cfgPath, $"{{\"schemaVersion\":1,\"targetUserSid\":\"{me.Value}\",\"allowRdp\":false}}");

        try
        {
            var ipcOpts = new ServiceIpcOptions
            {
                ConfigPath = cfgPath,
                PipeName = @"invalid\pipe:name", // triggers ArgumentException inside new IpcPipeServer(...)
                ServerPrincipalSid = me,
                RequireServiceSid = false,
                ConfigProtectionValidator = new AlwaysOkConfigValidator()
            };
            using var host = ServiceHost.Build(0, ipcOpts);
            await host.StartAsync();
            try
            {
                var ipc = host.Services.GetRequiredService<PipeIpcHostedService>();
                Assert.Equal(ServiceIpcStatus.Disabled, ipc.Status);
                Assert.Equal("IPC_DISABLED_INIT_ERROR", ipc.DisabledReason);

                using var client = Client(host);
                using var response = await client.GetAsync("/health");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("{\"status\":\"ready\"}", await response.Content.ReadAsStringAsync());
            }
            finally { await host.StopAsync(); }
        }
        finally { Directory.Delete(tempDir, true); }
    }

    private sealed class AlwaysOkConfigValidator : IConfigProtectionValidator
    {
        public TargetUserConfigLoadResult Validate(string filePath, SecurityIdentifier allowedServiceSid) =>
            TargetUserConfigLoadResult.Ok(new TargetUserConfig(1, allowedServiceSid, false));
    }

    private sealed class StaticWtsReader(WtsStateSnapshot snapshot) : IWtsSessionReader
    {
        public WtsStateSnapshot Read() => snapshot;
    }

    private sealed class AllowLocalTestServiceVerifier : IServiceAuthenticityVerifier
    {
        public VerificationResult VerifyBeforeSend(SafePipeHandle clientPipeHandle) =>
            VerificationResult.Allow((uint)Environment.ProcessId, 0, 0);
    }

    /// <summary>
    /// Two-stage test verifier for T15 same-process service/tray integration:
    /// 1. Acquires and asserts real OS pipe/token identity BEFORE any normalization
    ///    (PID, SessionId, synchronous RunAsClient(Identification), UserSid, TokenSessionId match,
    ///    non-zero LogonLuid, Identification impersonation level, no Network SID).
    /// 2. Normalizes ONLY test-host IsElevated (false) and Session 0 (1u, matching the test WTS stub)
    ///    before evaluating ClientAccessPolicy.Evaluate; all other security checks remain enforced.
    ///    Elevation and Session 0 rejection themselves remain verified by IpcSecurityTests.
    /// </summary>
    private sealed class TestProcessRealTokenVerifier(IWtsSessionReader wts, ITestOutputHelper output) : IClientConnectionVerifier
    {
        public string? LastDiagnostic { get; private set; }

        public VerificationResult VerifyAfterFirstRead(NamedPipeServerStream pipe, SecurityIdentifier targetUserSid)
        {
            // Stage 1: Real OS token & pipe identity acquisition and pre-normalization assertions.
            Assert.True(NativePipeInterop.TryGetClientProcessId(pipe.SafePipeHandle, out uint pid));
            Assert.True(NativePipeInterop.TryGetClientSessionId(pipe.SafePipeHandle, out uint rawPipeSessionId));
            Assert.Equal((uint)Environment.ProcessId, pid);
            Assert.Equal((uint)System.Diagnostics.Process.GetCurrentProcess().SessionId, rawPipeSessionId);

            ClientTokenSnapshot? snap = null;
            pipe.RunAsClient(() => snap = NativePipeInterop.ReadCurrentThreadTokenSnapshot());
            Assert.NotNull(snap);
            Assert.Equal(targetUserSid, snap.UserSid);
            Assert.Equal(rawPipeSessionId, snap.TokenSessionId);
            Assert.NotEqual(0UL, snap.LogonLuid);
            Assert.Equal(TokenImpersonationLevel.Identification, snap.ImpersonationLevel);
            Assert.False(snap.HasNetworkSid);

            // Stage 2: Policy evaluation with only host IsElevated / Session 0 normalized.
            uint effectiveSessionId = rawPipeSessionId == 0 ? 1u : rawPipeSessionId;
            var normalizedSnap = snap with { IsElevated = false, TokenSessionId = effectiveSessionId };
            var wtsSnapshot = wts.Read();
            var result = ClientAccessPolicy.Evaluate(targetUserSid, pid, effectiveSessionId, normalizedSnap, wtsSnapshot);

            string diag =
                $"IPC test verifier: rawSessionId={rawPipeSessionId}, effectiveSessionId={effectiveSessionId}, " +
                $"rawElevated={snap.IsElevated}, impLevel={snap.ImpersonationLevel}, " +
                $"hasNetworkSid={snap.HasNetworkSid}, logonLuidNonZero={snap.LogonLuid != 0}, " +
                $"wtsActiveConsole={wtsSnapshot.ActiveConsoleSessionId}, allowed={result.IsAllowed}, code={result.ErrorCode ?? "NONE"}";
            LastDiagnostic = diag;
            try { output.WriteLine(diag); } catch (InvalidOperationException) { }

            return result;
        }
    }
}
