using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AgentConnector.Ipc.Security;

public sealed class PipeNameConflictException : IOException
{
    public PipeNameConflictException(string message, int win32Error)
        : base(message, new Win32Exception(win32Error))
    {
        Win32Error = win32Error;
    }

    public int Win32Error { get; }
}

internal static class NativePipeInterop
{
    private const uint PIPE_ACCESS_DUPLEX = 0x00000003;
    private const uint FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    private const uint PIPE_TYPE_BYTE = 0x00000000;
    private const uint PIPE_READMODE_BYTE = 0x00000000;
    private const uint PIPE_WAIT = 0x00000000;
    private const uint PIPE_REJECT_REMOTE_CLIENTS = 0x00000008;

    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_ALREADY_EXISTS = 183;
    private const int ERROR_PIPE_BUSY = 231;

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_CONFIG = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const int SC_STATUS_PROCESS_INFO = 0;
    internal const uint SERVICE_RUNNING = 0x00000004;

    private const int TokenStatisticsClass = 10;
    private const int TokenSessionIdClass = 12;
    private const int TokenElevationClass = 20;

    private const int WTSUserName = 5;
    private const int WTSDomainName = 7;
    private const int WTSClientProtocolType = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;

        public readonly ulong ToUInt64() => ((ulong)(uint)HighPart << 32) | LowPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_STATISTICS
    {
        public LUID TokenId;
        public LUID AuthenticationId;
        public long ExpirationTime;
        public int TokenType;
        public int ImpersonationLevel;
        public uint DynamicCharged;
        public uint DynamicAvailable;
        public uint GroupCount;
        public uint PrivilegeCount;
        public LUID ModifiedId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QUERY_SERVICE_CONFIGW
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public IntPtr lpBinaryPathName;
        public IntPtr lpLoadOrderGroup;
        public uint dwTagId;
        public IntPtr lpDependencies;
        public IntPtr lpServiceStartName;
        public IntPtr lpDisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFOW
    {
        public uint SessionId;
        public IntPtr pWinStationName;
        public int State;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        ref SECURITY_ATTRIBUTES lpSecurityAttributes);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle Pipe, out uint ClientProcessId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle Pipe, out uint ClientSessionId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle Pipe, out uint ServerProcessId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle Pipe, out uint ServerSessionId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        SafeAccessTokenHandle TokenHandle,
        int TokenInformationClass,
        IntPtr TokenInformation,
        uint TokenInformationLength,
        out uint ReturnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(
        IntPtr hService,
        int InfoLevel,
        ref SERVICE_STATUS_PROCESS lpBuffer,
        uint cbBufSize,
        out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(
        IntPtr hService,
        IntPtr lpServiceConfig,
        uint cbBufSize,
        out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateSessionsW(
        IntPtr hServer,
        uint Reserved,
        uint Version,
        out IntPtr ppSessionInfo,
        out uint pCount);

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(
        IntPtr hServer,
        uint SessionId,
        int WTSInfoClass,
        out IntPtr ppBuffer,
        out uint pBytesReturned);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    public static void ValidatePipeName(string pipeName)
    {
        if (string.IsNullOrWhiteSpace(pipeName) || pipeName.Length > 128)
            throw new ArgumentException("Pipe name must be 1..128 characters.", nameof(pipeName));

        foreach (char c in pipeName)
        {
            if (char.IsWhiteSpace(c) || c is '\\' or '/' or ':')
                throw new ArgumentException("Pipe name contains invalid characters.", nameof(pipeName));
        }
    }

    public static NamedPipeServerStream CreateServerPipe(
        string pipeName,
        PipeSecurity pipeSecurity,
        bool firstInstance,
        int maxInstances = 3,
        int bufferSize = 65_536)
    {
        ValidatePipeName(pipeName);
        ArgumentNullException.ThrowIfNull(pipeSecurity);

        byte[] sdBytes = pipeSecurity.GetSecurityDescriptorBinaryForm();
        var pinnedSd = GCHandle.Alloc(sdBytes, GCHandleType.Pinned);
        try
        {
            var attrs = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = pinnedSd.AddrOfPinnedObject(),
                bInheritHandle = false
            };

            uint openMode = PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | (firstInstance ? FILE_FLAG_FIRST_PIPE_INSTANCE : 0);
            uint pipeMode = PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS;
            string fullName = @"\\.\pipe\" + pipeName;

            SafePipeHandle handle = CreateNamedPipeW(
                fullName,
                openMode,
                pipeMode,
                (uint)maxInstances,
                (uint)bufferSize,
                (uint)bufferSize,
                0,
                ref attrs);

            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (firstInstance && err is ERROR_ACCESS_DENIED or ERROR_ALREADY_EXISTS or ERROR_PIPE_BUSY)
                    throw new PipeNameConflictException("Named pipe name is already owned or inaccessible.", err);
                throw new Win32Exception(err, "CreateNamedPipeW failed.");
            }

            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        finally
        {
            pinnedSd.Free();
        }
    }

    public static bool TryGetClientProcessId(SafePipeHandle pipe, out uint pid) =>
        GetNamedPipeClientProcessId(pipe, out pid);

    public static bool TryGetClientSessionId(SafePipeHandle pipe, out uint sessionId) =>
        GetNamedPipeClientSessionId(pipe, out sessionId);

    public static bool TryGetServerProcessId(SafePipeHandle pipe, out uint pid) =>
        GetNamedPipeServerProcessId(pipe, out pid);

    public static bool TryGetServerSessionId(SafePipeHandle pipe, out uint sessionId) =>
        GetNamedPipeServerSessionId(pipe, out sessionId);

    public static uint? GetActiveConsoleSessionId()
    {
        uint id = WTSGetActiveConsoleSessionId();
        return id == uint.MaxValue ? null : id;
    }

    public static ClientTokenSnapshot ReadCurrentThreadTokenSnapshot()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        if (identity.User is null)
            throw new InvalidOperationException("Token user SID is unavailable.");

        var token = identity.AccessToken;
        uint statsSize = (uint)Marshal.SizeOf<TOKEN_STATISTICS>();
        IntPtr statsBuf = Marshal.AllocHGlobal((int)statsSize);
        ulong logonLuid;
        try
        {
            if (!GetTokenInformation(token, TokenStatisticsClass, statsBuf, statsSize, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetTokenInformation(TokenStatistics) failed.");
            var stats = Marshal.PtrToStructure<TOKEN_STATISTICS>(statsBuf);
            logonLuid = stats.AuthenticationId.ToUInt64();
        }
        finally
        {
            Marshal.FreeHGlobal(statsBuf);
        }

        uint sessionId = ReadTokenUInt32(token, TokenSessionIdClass);
        bool isElevated = ReadTokenUInt32(token, TokenElevationClass) != 0;
        bool hasNetworkSid = false;
        if (identity.Groups is not null)
        {
            foreach (var g in identity.Groups)
            {
                if (g.Equals(ServiceSidHelper.NetworkSid))
                {
                    hasNetworkSid = true;
                    break;
                }
            }
        }

        return new ClientTokenSnapshot(
            identity.User,
            sessionId,
            logonLuid,
            isElevated,
            hasNetworkSid,
            identity.ImpersonationLevel);
    }

    private static uint ReadTokenUInt32(SafeAccessTokenHandle token, int infoClass)
    {
        IntPtr buf = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            if (!GetTokenInformation(token, infoClass, buf, sizeof(uint), out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"GetTokenInformation({infoClass}) failed.");
            return (uint)Marshal.ReadInt32(buf);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    internal readonly record struct ScmServiceInfo(uint State, uint ProcessId, string? StartName, string? BinaryPathName);

    public static bool TryQueryServiceInfo(string serviceName, out ScmServiceInfo info)
    {
        info = default;
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
            return false;

        try
        {
            IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG);
            if (svc == IntPtr.Zero)
                return false;

            try
            {
                var status = new SERVICE_STATUS_PROCESS();
                if (!QueryServiceStatusEx(svc, SC_STATUS_PROCESS_INFO, ref status, (uint)Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _))
                    return false;

                QueryServiceConfigW(svc, IntPtr.Zero, 0, out uint needed);
                if (needed == 0 || needed > 65_536)
                    return false;

                IntPtr cfgBuf = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (!QueryServiceConfigW(svc, cfgBuf, needed, out _))
                        return false;
                    var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIGW>(cfgBuf);
                    string? startName = Marshal.PtrToStringUni(cfg.lpServiceStartName);
                    string? binaryPath = Marshal.PtrToStringUni(cfg.lpBinaryPathName);
                    info = new ScmServiceInfo(status.dwCurrentState, status.dwProcessId, startName, binaryPath);
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(cfgBuf);
                }
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static WtsStateSnapshot ReadWtsSessions()
    {
        uint? activeConsoleId = GetActiveConsoleSessionId();
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out IntPtr buffer, out uint count))
            return new WtsStateSnapshot(false, activeConsoleId, Array.Empty<WtsSessionSnapshot>());

        try
        {
            if (buffer == IntPtr.Zero || count == 0 || count > 65_536)
                return new WtsStateSnapshot(false, activeConsoleId, Array.Empty<WtsSessionSnapshot>());

            int stride = Marshal.SizeOf<WTS_SESSION_INFOW>();
            var sessions = new List<WtsSessionSnapshot>((int)count);
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<WTS_SESSION_INFOW>(IntPtr.Add(buffer, checked(i * stride)));
                string state = item.State switch
                {
                    0 => "Active",
                    1 => "Connected",
                    2 => "ConnectQuery",
                    3 => "Shadow",
                    4 => "Disconnected",
                    5 => "Idle",
                    6 => "Listen",
                    7 => "Reset",
                    8 => "Down",
                    9 => "Init",
                    _ => "Unknown"
                };

                string? user = null;
                string? domain = null;
                string protocol = "Unknown";
                SecurityIdentifier? userSid = null;

                if (item.SessionId != 0 && item.State != 6)
                {
                    user = ReadWtsString(item.SessionId, WTSUserName);
                    if (!string.IsNullOrEmpty(user))
                    {
                        domain = ReadWtsString(item.SessionId, WTSDomainName);
                        protocol = ReadWtsProtocol(item.SessionId);
                        userSid = TryTranslateAccountSid(domain, user);
                    }
                }

                sessions.Add(new WtsSessionSnapshot(item.SessionId, state, domain, user, userSid, protocol));
            }

            return new WtsStateSnapshot(true, activeConsoleId, sessions);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private static string? ReadWtsString(uint sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out IntPtr buffer, out uint bytes))
            return null;

        try
        {
            if (buffer == IntPtr.Zero || bytes < 2)
                return null;
            return (Marshal.PtrToStringUni(buffer, checked((int)(bytes / 2))) ?? string.Empty).TrimEnd('\0');
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                WTSFreeMemory(buffer);
        }
    }

    private static string ReadWtsProtocol(uint sessionId)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTSClientProtocolType, out IntPtr buffer, out uint bytes))
            return "Unknown";

        try
        {
            if (buffer == IntPtr.Zero || bytes < 2)
                return "Unknown";
            ushort value = unchecked((ushort)Marshal.ReadInt16(buffer));
            return value == 0 ? "Console" : value == 2 ? "RDP" : $"Other({value})";
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                WTSFreeMemory(buffer);
        }
    }

    private static SecurityIdentifier? TryTranslateAccountSid(string? domain, string user)
    {
        try
        {
            var account = string.IsNullOrWhiteSpace(domain)
                ? new NTAccount(user)
                : new NTAccount(domain, user);
            return (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
        }
        catch
        {
            return null;
        }
    }
}
