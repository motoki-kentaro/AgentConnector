using System.IO.Pipes;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AgentConnector.Ipc.Security;

public sealed class IpcSecurityInvariantException : InvalidOperationException
{
    public IpcSecurityInvariantException(string message) : base(message)
    {
    }
}

public sealed record ClientTokenSnapshot(
    SecurityIdentifier UserSid,
    uint TokenSessionId,
    ulong LogonLuid,
    bool IsElevated,
    bool HasNetworkSid,
    TokenImpersonationLevel ImpersonationLevel);

public sealed record WtsSessionSnapshot(
    uint SessionId,
    string State,
    string? Domain,
    string? UserName,
    SecurityIdentifier? UserSid,
    string Protocol);

public sealed record WtsStateSnapshot(
    bool IsAvailable,
    uint? ActiveConsoleSessionId,
    IReadOnlyList<WtsSessionSnapshot> Sessions);

public sealed record ConnectionGeneration(
    string ConnectionId,
    SecurityIdentifier UserSid,
    uint SessionId,
    ulong LogonLuid,
    uint ClientPid,
    DateTimeOffset ConnectedUtc);

public sealed record VerificationResult(
    bool IsAllowed,
    string? ErrorCode,
    string SafeReason,
    uint ClientPid = 0,
    uint SessionId = 0,
    ulong LogonLuid = 0)
{
    public static VerificationResult Allow(uint clientPid, uint sessionId, ulong logonLuid) =>
        new(true, null, "Allowed.", clientPid, sessionId, logonLuid);

    public static VerificationResult Deny(string errorCode, string safeReason) =>
        new(false, errorCode, safeReason);
}

public interface IWtsSessionReader
{
    WtsStateSnapshot Read();
}

public sealed class WindowsWtsSessionReader : IWtsSessionReader
{
    public static readonly WindowsWtsSessionReader Instance = new();

    public WtsStateSnapshot Read() => NativePipeInterop.ReadWtsSessions();
}

public interface IClientConnectionVerifier
{
    VerificationResult VerifyAfterFirstRead(NamedPipeServerStream pipe, SecurityIdentifier targetUserSid);
}

public interface IServiceAuthenticityVerifier
{
    VerificationResult VerifyBeforeSend(SafePipeHandle clientPipeHandle);
}

public static class ClientAccessPolicy
{
    public static VerificationResult Evaluate(
        SecurityIdentifier targetUserSid,
        uint pipeClientPid,
        uint pipeClientSessionId,
        ClientTokenSnapshot token,
        WtsStateSnapshot wts,
        bool requireIdentificationLevel = true)
    {
        if (pipeClientPid == 0)
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Client PID is zero.");

        if (pipeClientSessionId == 0 || token.TokenSessionId == 0)
            return VerificationResult.Deny(Protocol.IpcErrorCode.SessionInvalid, "Session 0 client rejected.");

        if (pipeClientSessionId != token.TokenSessionId)
            return VerificationResult.Deny(Protocol.IpcErrorCode.SessionInvalid, "Pipe session ID does not match token session ID.");

        if (requireIdentificationLevel && token.ImpersonationLevel != TokenImpersonationLevel.Identification)
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Client impersonation level must be Identification.");

        if (token.HasNetworkSid)
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Remote network client rejected.");

        if (token.IsElevated)
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Elevated client token rejected.");

        if (!token.UserSid.Equals(targetUserSid))
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Client user SID does not match registered target user.");

        if (token.LogonLuid == 0)
            return VerificationResult.Deny(Protocol.IpcErrorCode.SessionInvalid, "Client logon generation LUID is invalid.");

        return EvaluateActiveConsoleSession(targetUserSid, token.TokenSessionId, wts, pipeClientPid, token.LogonLuid);
    }

    public static VerificationResult EvaluateActiveConsoleSession(
        SecurityIdentifier targetUserSid,
        uint expectedSessionId,
        WtsStateSnapshot wts,
        uint clientPid = 0,
        ulong logonLuid = 0)
    {
        if (!wts.IsAvailable)
            return VerificationResult.Deny(Protocol.IpcErrorCode.SessionInvalid, "WTS session state unavailable.");

        if (wts.ActiveConsoleSessionId is null || wts.ActiveConsoleSessionId.Value != expectedSessionId)
            return VerificationResult.Deny(Protocol.IpcErrorCode.SessionInvalid, "Client session is not the active console session.");

        var activeForTarget = wts.Sessions
            .Where(s => s.State == "Active" && s.UserSid is not null && s.UserSid.Equals(targetUserSid))
            .ToList();

        if (activeForTarget.Count != 1)
            return VerificationResult.Deny(Protocol.IpcErrorCode.SessionInvalid, "Target user active session is absent or ambiguous.");

        var match = activeForTarget[0];
        if (match.SessionId != expectedSessionId)
            return VerificationResult.Deny(Protocol.IpcErrorCode.SessionInvalid, "Target user active session ID mismatch.");

        if (match.Protocol != "Console")
            return VerificationResult.Deny(Protocol.IpcErrorCode.SessionInvalid, "Non-console (e.g. RDP) session rejected.");

        return VerificationResult.Allow(clientPid, expectedSessionId, logonLuid);
    }
}

public sealed class WindowsClientConnectionVerifier : IClientConnectionVerifier
{
    private readonly IWtsSessionReader _wtsReader;

    public WindowsClientConnectionVerifier(IWtsSessionReader? wtsReader = null)
    {
        _wtsReader = wtsReader ?? WindowsWtsSessionReader.Instance;
    }

    public VerificationResult VerifyAfterFirstRead(NamedPipeServerStream pipe, SecurityIdentifier targetUserSid)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        ArgumentNullException.ThrowIfNull(targetUserSid);

        if (!NativePipeInterop.TryGetClientProcessId(pipe.SafePipeHandle, out uint clientPid))
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Failed to obtain pipe client PID.");

        if (!NativePipeInterop.TryGetClientSessionId(pipe.SafePipeHandle, out uint clientSessionId))
            return VerificationResult.Deny(Protocol.IpcErrorCode.SessionInvalid, "Failed to obtain pipe client Session ID.");

        TokenImpersonationLevel preLevel;
        using (var pre = WindowsIdentity.GetCurrent(TokenAccessLevels.Query))
        {
            preLevel = pre.ImpersonationLevel;
        }

        // Synchronous-only minimal impersonation: NO await, NO logging, NO file/network I/O inside RunAsClient.
        ClientTokenSnapshot? tokenSnapshot = null;
        Exception? captureError = null;
        try
        {
            pipe.RunAsClient(() =>
            {
                try
                {
                    tokenSnapshot = NativePipeInterop.ReadCurrentThreadTokenSnapshot();
                }
                catch (Exception ex)
                {
                    captureError = ex;
                }
            });
        }
        catch (Exception)
        {
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Impersonation for client identification failed.");
        }
        finally
        {
            // Verify impersonation reverted cleanly; fail hard if the thread token did not revert.
            using var post = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            if (post.ImpersonationLevel != preLevel)
                throw new IpcSecurityInvariantException("Thread failed to revert impersonation after RunAsClient.");
        }

        if (captureError is not null || tokenSnapshot is null)
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Failed to read client token snapshot.");

        WtsStateSnapshot wts;
        try
        {
            wts = _wtsReader.Read();
        }
        catch (Exception)
        {
            return VerificationResult.Deny(Protocol.IpcErrorCode.SessionInvalid, "Failed to query WTS sessions.");
        }

        return ClientAccessPolicy.Evaluate(targetUserSid, clientPid, clientSessionId, tokenSnapshot, wts);
    }
}

public sealed class WindowsServiceAuthenticityVerifier : IServiceAuthenticityVerifier
{
    private readonly string _serviceName;
    private readonly string _expectedStartName;

    public WindowsServiceAuthenticityVerifier(
        string serviceName = ServiceSidHelper.DefaultServiceName,
        string expectedStartName = @"NT AUTHORITY\LocalService")
    {
        _serviceName = serviceName;
        _expectedStartName = expectedStartName;
    }

    public VerificationResult VerifyBeforeSend(SafePipeHandle clientPipeHandle)
    {
        ArgumentNullException.ThrowIfNull(clientPipeHandle);

        if (!NativePipeInterop.TryQueryServiceInfo(_serviceName, out var beforeInfo))
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Failed to query SCM service status.");

        if (beforeInfo.State != NativePipeInterop.SERVICE_RUNNING || beforeInfo.ProcessId == 0)
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Target Windows service is not running.");

        if (!string.Equals(beforeInfo.StartName, _expectedStartName, StringComparison.OrdinalIgnoreCase))
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Service start account mismatch.");

        if (string.IsNullOrWhiteSpace(beforeInfo.BinaryPathName))
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Service binary path unavailable.");

        if (!NativePipeInterop.TryGetServerSessionId(clientPipeHandle, out uint serverSessionId) || serverSessionId != 0)
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Pipe server is not running in Session 0.");

        if (!NativePipeInterop.TryGetServerProcessId(clientPipeHandle, out uint serverPid) || serverPid != beforeInfo.ProcessId)
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Pipe server PID does not match SCM service PID.");

        if (!NativePipeInterop.TryQueryServiceInfo(_serviceName, out var afterInfo) ||
            afterInfo.State != NativePipeInterop.SERVICE_RUNNING ||
            afterInfo.ProcessId != beforeInfo.ProcessId)
        {
            return VerificationResult.Deny(Protocol.IpcErrorCode.AuthFailed, "Service PID changed during authenticity check.");
        }

        return VerificationResult.Allow(serverPid, serverSessionId, 0);
    }
}
