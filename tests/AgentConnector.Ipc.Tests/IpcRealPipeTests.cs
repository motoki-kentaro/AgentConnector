using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using AgentConnector.Ipc.Client;
using AgentConnector.Ipc.Protocol;
using AgentConnector.Ipc.Security;
using AgentConnector.Ipc.Server;
using AgentConnector.Tray;
using Microsoft.Win32.SafeHandles;
using Xunit;
using Xunit.Abstractions;

namespace AgentConnector.Ipc.Tests;

/// <summary>
/// Real Windows Named Pipe, Win32 API (CreateNamedPipeW / PIPE_REJECT_REMOTE_CLIENTS /
/// FILE_FLAG_FIRST_PIPE_INSTANCE / GetNamedPipe*ProcessId / SessionId / RunAsClient Identification),
/// and Windows session Mutex tests executed under the current test host process.
/// Note: cross-account LocalService + Service SID isolation still requires real SCM smoke testing.
/// </summary>
public sealed class IpcRealPipeTests
{
    private readonly ITestOutputHelper _output;

    public IpcRealPipeTests(ITestOutputHelper output) => _output = output;

    private static string UniquePipeName() => $"AgentConnector-Test-{Guid.NewGuid():N}";

    private static uint NormalizedTestSessionId()
    {
        uint actual = (uint)System.Diagnostics.Process.GetCurrentProcess().SessionId;
        return actual == 0 ? 1u : actual;
    }

    private static IpcHelloAckMessage AssertHelloAck(byte[]? frame, string expectedReplyTo)
    {
        Assert.NotNull(frame);
        IIpcMessage msg = IpcMessageSerializer.Deserialize(frame);
        if (msg is IpcErrorMessage err)
            Assert.Fail($"Expected hello_ack, but server returned error code={err.Code}.");
        var ack = Assert.IsType<IpcHelloAckMessage>(msg);
        Assert.Equal(expectedReplyTo, ack.ReplyTo);
        return ack;
    }

    private static SecurityIdentifier CurrentUserSid()
    {
        using var id = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        return id.User!;
    }

    private static WtsStateSnapshot MakeActiveConsoleWts(SecurityIdentifier userSid, uint sessionId) =>
        new(true, sessionId, [new WtsSessionSnapshot(sessionId, "Active", null, "test", userSid, "Console")]);

    [Fact]
    public async Task RealPipe_ClientAllowedRightsConnectsAndPipeDirectionInOutIsDenied()
    {
        string pipeName = UniquePipeName();
        var me = CurrentUserSid();
        var clientOnlySecurity = PipeSecurityBuilder.BuildClientOnlyForTesting(me);
        using var server = NativePipeInterop.CreateServerPipe(pipeName, clientOnlySecurity, firstInstance: true, maxInstances: 2);

        // PipeDirection.InOut requests GENERIC_WRITE (includes FILE_CREATE_PIPE_INSTANCE) -> must be denied by kernel.
        using (var badClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => badClient.ConnectAsync(1000));
        }

        // M-01: Even as pipe owner, implicit WRITE_DAC (ChangePermissions) must be denied by OWNER RIGHTS (S-1-3-4).
        using (var writeDacClient = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeAccessRights.ReadData | PipeAccessRights.ChangePermissions,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification,
            HandleInheritability.None))
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => writeDacClient.ConnectAsync(1000));
        }

        // Exact ClientAllowedRights (without CreateNewInstance) -> must succeed and transfer data.
        var waitTask = server.WaitForConnectionAsync();
        using var goodClient = new NamedPipeClientStream(".", pipeName, IpcPipeRights.ClientAllowedRights, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        await goodClient.ConnectAsync(1000);
        await waitTask;

        byte[] payload = Encoding.UTF8.GetBytes("{\"ok\":true}");
        await IpcFraming.WriteFrameAsync(goodClient, payload, CancellationToken.None);
        byte[]? received = await IpcFraming.ReadFrameAsync(server, IpcProtocolConstants.MaxFrameBytes);
        Assert.Equal(payload, received);
    }

    [Fact]
    public async Task RealPipe_FirstPipeInstanceDetectsSquatting()
    {
        string pipeName = UniquePipeName();
        var me = CurrentUserSid();
        var sec = PipeSecurityBuilder.Build(me, me);

        using var squatter = NativePipeInterop.CreateServerPipe(pipeName, sec, firstInstance: true);
        await using var server = new IpcPipeServer(new IpcPipeServerOptions
        {
            PipeName = pipeName,
            ServerPrincipalSid = me,
            TargetUserSid = me
        });

        await Assert.ThrowsAsync<PipeNameConflictException>(() => server.StartAsync());
    }

    [Fact]
    public async Task RealPipe_HandshakeAndServiceInitiatedPingPong_WithRealTokenVerification()
    {
        string pipeName = UniquePipeName();
        var me = CurrentUserSid();
        var wtsNow = NativePipeInterop.ReadWtsSessions();
        Assert.True(wtsNow.IsAvailable);

        uint mySessionId = NormalizedTestSessionId();

        var fakeWts = new StubWtsReader(MakeActiveConsoleWts(me, mySessionId));
        var verifier = new SameUserRealTokenVerifier(fakeWts, _output);
        var connected = new TaskCompletionSource<ConnectionGeneration>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new IpcPipeServer(new IpcPipeServerOptions
        {
            PipeName = pipeName,
            ServerPrincipalSid = me,
            TargetUserSid = me,
            PingInterval = TimeSpan.FromSeconds(30),
            PingTimeout = TimeSpan.FromSeconds(2),
            ClientVerifier = verifier,
            WtsReader = fakeWts
        });
        server.ClientConnected += gen => connected.TrySetResult(gen);
        await server.StartAsync();

        await using var client = new IpcPipeClient(new IpcPipeClientOptions
        {
            PipeName = pipeName,
            ServiceVerifier = new AllowVerifier(),
            MinReconnectDelay = TimeSpan.FromMilliseconds(100),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(300)
        });
        client.Start();

        var gen = await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((uint)Environment.ProcessId, gen.ClientPid);
        Assert.Equal(me, gen.UserSid);
        Assert.NotEqual(0UL, gen.LogonLuid);
        await WaitUntilAsync(() => client.State == IpcClientState.Connected, TimeSpan.FromSeconds(2));

        bool pingOk = await server.SendPingNowAsync();
        Assert.True(pingOk);
        await WaitUntilAsync(() => client.PingsAnswered >= 1, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RealPipe_FakeServiceRejectedBeforeSendingAnyBytes()
    {
        string pipeName = UniquePipeName();
        var me = CurrentUserSid();
        using var fakeServer = NativePipeInterop.CreateServerPipe(pipeName, PipeSecurityBuilder.Build(me, me), firstInstance: true);
        var serverWait = fakeServer.WaitForConnectionAsync();

        var rejected = new TaskCompletionSource<IpcClientState>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = new IpcPipeClient(new IpcPipeClientOptions
        {
            PipeName = pipeName,
            ServiceVerifier = new DenyVerifier("FAKE_SERVICE"),
            MinReconnectDelay = TimeSpan.FromSeconds(5),
            MaxReconnectDelay = TimeSpan.FromSeconds(5)
        });
        client.StateChanged += s => { if (s == IpcClientState.Rejected) rejected.TrySetResult(s); };
        client.Start();

        await serverWait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(IpcClientState.Rejected, await rejected.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Verify the client closed the pipe WITHOUT sending even 1 byte.
        var buf = new byte[16];
        int bytesRead = await fakeServer.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, bytesRead);
    }

    [Fact]
    public async Task RealPipe_UnauthenticatedClientDoesNotEvictLegitimateClient()
    {
        string pipeName = UniquePipeName();
        var me = CurrentUserSid();
        uint sessionId = NormalizedTestSessionId();
        var wts = new StubWtsReader(MakeActiveConsoleWts(me, sessionId));
        var verifier = new ConditionalVerifier(allowFirstOnly: true);
        var connected = new TaskCompletionSource<ConnectionGeneration>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new IpcPipeServer(new IpcPipeServerOptions
        {
            PipeName = pipeName,
            ServerPrincipalSid = me,
            TargetUserSid = me,
            PingInterval = TimeSpan.FromSeconds(30),
            ClientVerifier = verifier,
            WtsReader = wts
        });
        server.ClientConnected += g => connected.TrySetResult(g);
        await server.StartAsync();

        await using var goodClient = new IpcPipeClient(new IpcPipeClientOptions
        {
            PipeName = pipeName,
            ServiceVerifier = new AllowVerifier()
        });
        goodClient.Start();
        var gen1 = await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second client connects and sends valid hello, but fails server auth.
        using (var badClient = new NamedPipeClientStream(".", pipeName, IpcPipeRights.ClientAllowedRights, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None))
        {
            await badClient.ConnectAsync(2000);
            var hello = new IpcHelloMessage(1, "hello", IpcMessageSerializer.NewId(), IpcMessageSerializer.NewId());
            await IpcFraming.WriteFrameAsync(badClient, IpcMessageSerializer.Serialize(hello), CancellationToken.None);
            byte[]? errFrame = await IpcFraming.ReadFrameAsync(badClient, IpcProtocolConstants.MaxFrameBytes);
            Assert.NotNull(errFrame);
            var errMsg = Assert.IsType<IpcErrorMessage>(IpcMessageSerializer.Deserialize(errFrame));
            Assert.Equal(IpcErrorCode.AuthFailed, errMsg.Code);
        }

        // Legitimate client generation MUST remain active and responsive.
        Assert.Equal(gen1.ConnectionId, server.ActiveGeneration?.ConnectionId);
        Assert.True(await server.SendPingNowAsync());
    }

    [Fact]
    public async Task RealPipe_StaleGenerationInvalidatedOnSessionSwitchAndReplacedByNewValidGeneration()
    {
        string pipeName = UniquePipeName();
        var me = CurrentUserSid();
        var other = new SecurityIdentifier("S-1-5-21-1000000000-2000000000-3000000000-1002");
        uint sessionId = NormalizedTestSessionId();
        var wts = new StubWtsReader(MakeActiveConsoleWts(me, sessionId));
        var verifier = new SameUserRealTokenVerifier(wts, _output);
        var generations = new List<ConnectionGeneration>();
        var firstConn = new TaskCompletionSource<ConnectionGeneration>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondConn = new TaskCompletionSource<ConnectionGeneration>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new IpcPipeServer(new IpcPipeServerOptions
        {
            PipeName = pipeName,
            ServerPrincipalSid = me,
            TargetUserSid = me,
            PingInterval = TimeSpan.FromSeconds(30),
            ClientVerifier = verifier,
            WtsReader = wts
        });
        server.ClientConnected += g =>
        {
            lock (generations)
            {
                generations.Add(g);
                if (generations.Count == 1) firstConn.TrySetResult(g);
                if (generations.Count == 2) secondConn.TrySetResult(g);
            }
        };
        await server.StartAsync();

        await using var c1 = new IpcPipeClient(new IpcPipeClientOptions { PipeName = pipeName, ServiceVerifier = new AllowVerifier(), MinReconnectDelay = TimeSpan.FromSeconds(5), MaxReconnectDelay = TimeSpan.FromSeconds(5) });
        c1.Start();
        var g1 = await firstConn.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second legitimate connection replaces g1.
        await using var c2 = new IpcPipeClient(new IpcPipeClientOptions { PipeName = pipeName, ServiceVerifier = new AllowVerifier(), MinReconnectDelay = TimeSpan.FromSeconds(5), MaxReconnectDelay = TimeSpan.FromSeconds(5) });
        c2.Start();
        var g2 = await secondConn.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(g1.ConnectionId, g2.ConnectionId);
        Assert.Equal(g2.ConnectionId, server.ActiveGeneration?.ConnectionId);
        Assert.True(await server.SendPingNowAsync());

        // Simulate fast user switching away from target user -> active connection invalidated before sending ping.
        wts.Current = new WtsStateSnapshot(true, 99, [new WtsSessionSnapshot(99, "Active", null, "other", other, "Console")]);
        Assert.False(await server.SendPingNowAsync());
        Assert.Null(server.ActiveGeneration);
    }

    [Fact]
    public async Task RealPipe_DisconnectReconnectAndServiceRestartReconnect()
    {
        string pipeName = UniquePipeName();
        var me = CurrentUserSid();
        uint sessionId = NormalizedTestSessionId();
        var wts = new StubWtsReader(MakeActiveConsoleWts(me, sessionId));
        var verifier = new SameUserRealTokenVerifier(wts, _output);
        var serverConnCount = 0;
        var c1Ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var c2Ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server1 = new IpcPipeServer(new IpcPipeServerOptions
        {
            PipeName = pipeName,
            ServerPrincipalSid = me,
            TargetUserSid = me,
            PingInterval = TimeSpan.FromSeconds(30),
            ClientVerifier = verifier,
            WtsReader = wts
        });
        server1.ClientConnected += _ => { if (Interlocked.Increment(ref serverConnCount) == 1) c1Ready.TrySetResult(true); };
        await server1.StartAsync();

        await using var client = new IpcPipeClient(new IpcPipeClientOptions
        {
            PipeName = pipeName,
            ServiceVerifier = new AllowVerifier(),
            MinReconnectDelay = TimeSpan.FromMilliseconds(100),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(200)
        });
        client.Start();
        await c1Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Stop server1 -> client drops -> start server2 on same pipe name -> client auto-reconnects.
        await server1.StopAsync();
        await WaitUntilAsync(() => client.State != IpcClientState.Connected, TimeSpan.FromSeconds(5));

        await using var server2 = new IpcPipeServer(new IpcPipeServerOptions
        {
            PipeName = pipeName,
            ServerPrincipalSid = me,
            TargetUserSid = me,
            PingInterval = TimeSpan.FromSeconds(30),
            ClientVerifier = verifier,
            WtsReader = wts
        });
        server2.ClientConnected += _ => c2Ready.TrySetResult(true);
        await server2.StartAsync();

        await c2Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => client.State == IpcClientState.Connected, TimeSpan.FromSeconds(2));
        Assert.True(await server2.SendPingNowAsync());
    }

    [Fact]
    public async Task RealPipe_HandshakeTimeoutAndPingTimeout()
    {
        string pipeName = UniquePipeName();
        var me = CurrentUserSid();
        uint sessionId = NormalizedTestSessionId();
        var wts = new StubWtsReader(MakeActiveConsoleWts(me, sessionId));
        var verifier = new SameUserRealTokenVerifier(wts, _output);
        var connected = new TaskCompletionSource<ConnectionGeneration>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new IpcPipeServer(new IpcPipeServerOptions
        {
            PipeName = pipeName,
            ServerPrincipalSid = me,
            TargetUserSid = me,
            HandshakeTimeout = TimeSpan.FromMilliseconds(300),
            PingInterval = TimeSpan.FromSeconds(30),
            PingTimeout = TimeSpan.FromMilliseconds(300),
            ClientVerifier = verifier,
            WtsReader = wts
        });
        server.ClientConnected += g => connected.TrySetResult(g);
        server.ClientDisconnected += (_, r) => disconnected.TrySetResult(r);
        await server.StartAsync();

        // 1. Handshake timeout: connect and send nothing -> server sends error/closes.
        using (var silent = new NamedPipeClientStream(".", pipeName, IpcPipeRights.ClientAllowedRights, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None))
        {
            await silent.ConnectAsync(2000);
            byte[]? frame = await IpcFraming.ReadFrameAsync(silent, IpcProtocolConstants.MaxFrameBytes).WaitAsync(TimeSpan.FromSeconds(5));
            if (frame is not null)
            {
                var err = Assert.IsType<IpcErrorMessage>(IpcMessageSerializer.Deserialize(frame));
                Assert.Equal(IpcErrorCode.ProtocolViolation, err.Code);
            }
        }

        // 2. Ping timeout: complete handshake then ignore ping -> server times out and disconnects.
        using (var stalled = new NamedPipeClientStream(".", pipeName, IpcPipeRights.ClientAllowedRights, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None))
        {
            await stalled.ConnectAsync(2000);
            var hello = new IpcHelloMessage(1, "hello", IpcMessageSerializer.NewId(), IpcMessageSerializer.NewId());
            await IpcFraming.WriteFrameAsync(stalled, IpcMessageSerializer.Serialize(hello), CancellationToken.None);
            _ = AssertHelloAck(await IpcFraming.ReadFrameAsync(stalled, IpcProtocolConstants.MaxFrameBytes).WaitAsync(TimeSpan.FromSeconds(2)), hello.Id);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(await server.SendPingNowAsync());
            string reason = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("PING_TIMEOUT", reason);
        }
    }

    [Fact]
    public void TraySingleInstanceGuard_PreventsDuplicateInSameSession()
    {
        string name = @"Local\AgentConnector-Test-Mutex-" + Guid.NewGuid().ToString("N");
        using var first = new TraySingleInstanceGuard(name);
        Assert.True(first.IsPrimaryInstance);
        using var second = new TraySingleInstanceGuard(name);
        Assert.False(second.IsPrimaryInstance);
    }

    [Fact]
    public void M02_TrayApplicationContext_EstablishesWinFormsContextAndHandlesBackgroundAndPostDisposeCallbacks()
    {
        Exception? failure = null;
        string? observedStatus = null;
        bool hadWinFormsContext = false;

        var staThread = new Thread(() =>
        {
            var previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(null);
                using var ctx = new TrayApplicationContext(startClient: false);
                hadWinFormsContext = SynchronizationContext.Current is WindowsFormsSynchronizationContext;

                using var timer = new System.Windows.Forms.Timer { Interval = 5000 };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    failure ??= new TimeoutException("STA UI pump timed out.");
                    ctx.ExitThread();
                };
                timer.Start();

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(50);
                        ctx.NotifyStateForTesting(IpcClientState.Connected);
                        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
                        while (ctx.CurrentStatusText != TrayApplicationContext.FormatStatusText(IpcClientState.Connected)
                               && DateTimeOffset.UtcNow < deadline)
                        {
                            await Task.Delay(15);
                        }
                        observedStatus = ctx.CurrentStatusText;
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        try { ctx.ExitThread(); } catch { }
                    }
                });

                System.Windows.Forms.Application.Run(ctx);
                timer.Stop();
                ctx.Dispose();

                // Late callback from background thread after dispose must be safely ignored.
                Task.Run(() => ctx.NotifyStateForTesting(IpcClientState.Disconnected)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(10)), "STA UI test thread did not exit in time.");
        Assert.Null(failure);
        Assert.True(hadWinFormsContext);
        Assert.Equal(TrayApplicationContext.FormatStatusText(IpcClientState.Connected), observedStatus);
    }

    [Fact]
    public async Task M02_IpcPipeClient_StateChangedExceptionDoesNotBreakCommunicationLoop()
    {
        string pipeName = UniquePipeName();
        var me = CurrentUserSid();
        uint sessionId = NormalizedTestSessionId();
        var wts = new StubWtsReader(MakeActiveConsoleWts(me, sessionId));
        var verifier = new SameUserRealTokenVerifier(wts, _output);
        var connected = new TaskCompletionSource<ConnectionGeneration>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new IpcPipeServer(new IpcPipeServerOptions
        {
            PipeName = pipeName,
            ServerPrincipalSid = me,
            TargetUserSid = me,
            PingInterval = TimeSpan.FromSeconds(30),
            ClientVerifier = verifier,
            WtsReader = wts
        });
        server.ClientConnected += g => connected.TrySetResult(g);
        await server.StartAsync();

        await using var client = new IpcPipeClient(new IpcPipeClientOptions
        {
            PipeName = pipeName,
            ServiceVerifier = new AllowVerifier()
        });
        client.StateChanged += _ => throw new InvalidOperationException("Simulated UI listener failure");
        client.Start();

        await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => client.State == IpcClientState.Connected, TimeSpan.FromSeconds(2));
        Assert.True(await server.SendPingNowAsync());
        await WaitUntilAsync(() => client.PingsAnswered >= 1, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task L01_PeriodicPingContentionSkipsCycleWithoutDisconnecting()
    {
        string pipeName = UniquePipeName();
        var me = CurrentUserSid();
        uint sessionId = NormalizedTestSessionId();
        var wts = new StubWtsReader(MakeActiveConsoleWts(me, sessionId));
        var verifier = new SameUserRealTokenVerifier(wts, _output);
        var connected = new TaskCompletionSource<ConnectionGeneration>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new IpcPipeServer(new IpcPipeServerOptions
        {
            PipeName = pipeName,
            ServerPrincipalSid = me,
            TargetUserSid = me,
            PingInterval = TimeSpan.FromMilliseconds(80),
            PingTimeout = TimeSpan.FromSeconds(2),
            ClientVerifier = verifier,
            WtsReader = wts
        });
        server.ClientConnected += g => connected.TrySetResult(g);
        server.ClientDisconnected += (_, r) => disconnected.TrySetResult(r);
        await server.StartAsync();

        using var delayedClient = new NamedPipeClientStream(".", pipeName, IpcPipeRights.ClientAllowedRights, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        await delayedClient.ConnectAsync(2000);
        var hello = new IpcHelloMessage(1, "hello", IpcMessageSerializer.NewId(), IpcMessageSerializer.NewId());
        await IpcFraming.WriteFrameAsync(delayedClient, IpcMessageSerializer.Serialize(hello), CancellationToken.None);
        _ = AssertHelloAck(await IpcFraming.ReadFrameAsync(delayedClient, IpcProtocolConstants.MaxFrameBytes).WaitAsync(TimeSpan.FromSeconds(2)), hello.Id);
        var gen = await connected.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Hold InFlightLock with an explicit SendPingNowAsync while periodic PingInterval (80ms) fires.
        var pingTask = server.SendPingNowAsync();
        byte[]? pingFrame = await IpcFraming.ReadFrameAsync(delayedClient, IpcProtocolConstants.MaxFrameBytes).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(pingFrame);
        var ping1 = Assert.IsType<IpcPingMessage>(IpcMessageSerializer.Deserialize(pingFrame));

        await Task.Delay(250); // spans multiple 80ms periodic ping cycles
        var pong1 = new IpcPongMessage(1, "pong", IpcMessageSerializer.NewId(), ping1.Id, DateTimeOffset.UtcNow.ToString("O"));
        await IpcFraming.WriteFrameAsync(delayedClient, IpcMessageSerializer.Serialize(pong1), CancellationToken.None);
        Assert.True(await pingTask);

        // Connection generation must still be intact and not disconnected.
        Assert.False(disconnected.Task.IsCompleted);
        Assert.Equal(gen.ConnectionId, server.ActiveGeneration?.ConnectionId);
    }

    [Fact]
    public async Task L02_ZeroOpenHandlesReclaimsExclusivelyAndFaultsOnSquatting()
    {
        var me = CurrentUserSid();
        var sec = PipeSecurityBuilder.Build(me, me);
        uint sessionId = NormalizedTestSessionId();
        var wts = new StubWtsReader(MakeActiveConsoleWts(me, sessionId));
        var verifier = new SameUserRealTokenVerifier(wts, _output);
        NamedPipeServerStream? squatter = null;

        try
        {
            // Case A: After standby failure and client disconnect (open handle count drops to 0),
            // server MUST reclaim the pipe name with firstInstance == true and recover.
            string reclaimPipe = UniquePipeName();
            var reclaimCalls = new List<bool>();
            var connA = new TaskCompletionSource<ConnectionGeneration>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reclaimed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int ac = 0;

            await using (var serverA = new IpcPipeServer(new IpcPipeServerOptions
            {
                PipeName = reclaimPipe,
                ServerPrincipalSid = me,
                TargetUserSid = me,
                PingInterval = TimeSpan.FromMilliseconds(100),
                PingTimeout = TimeSpan.FromMilliseconds(500),
                ClientVerifier = verifier,
                WtsReader = wts,
                CreatePipeStreamFactory = first =>
                {
                    lock (reclaimCalls) { reclaimCalls.Add(first); }
                    int n = Interlocked.Increment(ref ac);
                    if (n == 1)
                        return NativePipeInterop.CreateServerPipe(reclaimPipe, sec, firstInstance: true);
                    if (n == 2)
                        throw new IOException("Simulated standby pipe creation failure.");
                    if (!first)
                        throw new IOException("Still holding accepted handle.");
                    var stream = NativePipeInterop.CreateServerPipe(reclaimPipe, sec, firstInstance: true);
                    reclaimed.TrySetResult(true);
                    return stream;
                }
            }))
            {
                serverA.ClientConnected += g => connA.TrySetResult(g);
                await serverA.StartAsync();

                using (var c1 = new NamedPipeClientStream(".", reclaimPipe, IpcPipeRights.ClientAllowedRights, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None))
                {
                    await c1.ConnectAsync(2000);
                    var hello = new IpcHelloMessage(1, "hello", IpcMessageSerializer.NewId(), IpcMessageSerializer.NewId());
                    await IpcFraming.WriteFrameAsync(c1, IpcMessageSerializer.Serialize(hello), CancellationToken.None);
                    _ = AssertHelloAck(await IpcFraming.ReadFrameAsync(c1, IpcProtocolConstants.MaxFrameBytes).WaitAsync(TimeSpan.FromSeconds(2)), hello.Id);
                    await connA.Task.WaitAsync(TimeSpan.FromSeconds(2));
                }

                Assert.False(await serverA.SendPingNowAsync());
                await WaitUntilAsync(() => !serverA.HasActiveConnection, TimeSpan.FromSeconds(3));
                Assert.True(await reclaimed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                lock (reclaimCalls)
                {
                    Assert.True(reclaimCalls[^1]);
                }
            }

            // Case B: When a squatter takes the pipe name while open handle count is 0,
            // exclusive reclaim fails with PipeNameConflictException and fires ServerFaulted
            // WITHOUT falling back to firstInstance == false.
            string faultPipe = UniquePipeName();
            var faultCalls = new List<bool>();
            var faultedB = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connB = new TaskCompletionSource<ConnectionGeneration>(TaskCreationOptions.RunContinuationsAsynchronously);
            int fc = 0;

            await using var serverB = new IpcPipeServer(new IpcPipeServerOptions
            {
                PipeName = faultPipe,
                ServerPrincipalSid = me,
                TargetUserSid = me,
                PingInterval = TimeSpan.FromMilliseconds(100),
                PingTimeout = TimeSpan.FromMilliseconds(500),
                ClientVerifier = verifier,
                WtsReader = wts,
                CreatePipeStreamFactory = first =>
                {
                    lock (faultCalls) { faultCalls.Add(first); }
                    int n = Interlocked.Increment(ref fc);
                    if (n == 1)
                        return NativePipeInterop.CreateServerPipe(faultPipe, sec, firstInstance: true);
                    if (n == 2)
                        throw new IOException("Standby failure.");
                    if (!first)
                        throw new IOException("Still retrying.");
                    // On exclusive reclaim (first == true), simulate squatter owning the name!
                    squatter = NativePipeInterop.CreateServerPipe(faultPipe, sec, firstInstance: true);
                    return NativePipeInterop.CreateServerPipe(faultPipe, sec, firstInstance: true);
                }
            });
            serverB.ClientConnected += g => connB.TrySetResult(g);
            serverB.ServerFaulted += reason => faultedB.TrySetResult(reason);
            await serverB.StartAsync();

            using (var c2 = new NamedPipeClientStream(".", faultPipe, IpcPipeRights.ClientAllowedRights, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None))
            {
                await c2.ConnectAsync(2000);
                var hello = new IpcHelloMessage(1, "hello", IpcMessageSerializer.NewId(), IpcMessageSerializer.NewId());
                await IpcFraming.WriteFrameAsync(c2, IpcMessageSerializer.Serialize(hello), CancellationToken.None);
                _ = AssertHelloAck(await IpcFraming.ReadFrameAsync(c2, IpcProtocolConstants.MaxFrameBytes).WaitAsync(TimeSpan.FromSeconds(2)), hello.Id);
                await connB.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }

            Assert.False(await serverB.SendPingNowAsync());
            string reason = await faultedB.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("IPC_DISABLED_PIPE_CONFLICT", reason);
            lock (faultCalls)
            {
                Assert.True(faultCalls[^1]);
            }
        }
        finally
        {
            squatter?.Dispose();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var start = DateTimeOffset.UtcNow;
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow - start > timeout)
                throw new TimeoutException("Condition not met within timeout.");
            await Task.Delay(25);
        }
    }

    private sealed class StubWtsReader : IWtsSessionReader
    {
        public StubWtsReader(WtsStateSnapshot initial) => Current = initial;
        public WtsStateSnapshot Current { get; set; }
        public WtsStateSnapshot Read() => Current;
    }

    private sealed class AllowVerifier : IServiceAuthenticityVerifier
    {
        public VerificationResult VerifyBeforeSend(SafePipeHandle clientPipeHandle)
        {
            Assert.True(NativePipeInterop.TryGetServerProcessId(clientPipeHandle, out uint pid));
            Assert.Equal((uint)Environment.ProcessId, pid);
            Assert.True(NativePipeInterop.TryGetServerSessionId(clientPipeHandle, out _));
            return VerificationResult.Allow(pid, 0, 0);
        }
    }

    private sealed class DenyVerifier(string reason) : IServiceAuthenticityVerifier
    {
        public VerificationResult VerifyBeforeSend(SafePipeHandle clientPipeHandle) =>
            VerificationResult.Deny(IpcErrorCode.AuthFailed, reason);
    }

    private sealed class ConditionalVerifier(bool allowFirstOnly) : IClientConnectionVerifier
    {
        private int _count;

        public VerificationResult VerifyAfterFirstRead(NamedPipeServerStream pipe, SecurityIdentifier targetUserSid)
        {
            int n = Interlocked.Increment(ref _count);
            if (allowFirstOnly && n == 1)
            {
                Assert.True(NativePipeInterop.TryGetClientProcessId(pipe.SafePipeHandle, out uint pid));
                return VerificationResult.Allow(pid, NormalizedTestSessionId(), 0x100UL);
            }
            return VerificationResult.Deny(IpcErrorCode.AuthFailed, "Rejected by test policy.");
        }
    }

    /// <summary>
    /// Two-stage test verifier for same-process real-pipe integration tests:
    /// 1. Acquires and asserts real OS pipe/token identity BEFORE any normalization
    ///    (GetNamedPipeClientProcessId, GetNamedPipeClientSessionId, synchronous RunAsClient(Identification),
    ///    GetTokenInformation, UserSid, TokenSessionId consistency, non-zero LogonLuid, Identification level, no Network SID).
    /// 2. Normalizes ONLY test-host elevation (IsElevated = false) and Session 0 (mapped to 1u to match
    ///    NormalizedTestSessionId() in the test WTS stub) before delegating to ClientAccessPolicy.Evaluate.
    ///    All other policy checks remain enforced unchanged. Rejection of elevated tokens and Session 0
    ///    themselves is covered directly by IpcSecurityTests.ClientAccessPolicy_EnforcesSidElevationSessionAndUniqueness.
    /// </summary>
    private sealed class SameUserRealTokenVerifier(IWtsSessionReader wts, ITestOutputHelper? output = null) : IClientConnectionVerifier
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
            try { output?.WriteLine(diag); } catch (InvalidOperationException) { }

            return result;
        }
    }
}
