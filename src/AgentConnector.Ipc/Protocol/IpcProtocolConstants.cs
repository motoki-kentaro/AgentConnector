namespace AgentConnector.Ipc.Protocol;

public static class IpcProtocolConstants
{
    public const int ProtocolVersion = 1;
    public const string DefaultPipeName = "AgentConnector.Phase1.Ipc.v1";
    public const int MaxFrameBytes = 65_536;
    public const int MaxJsonDepth = 8;
    public const int MaxConfigBytes = 4_096;

    public const string TypeHello = "hello";
    public const string TypeHelloAck = "hello_ack";
    public const string TypePing = "ping";
    public const string TypePong = "pong";
    public const string TypeError = "error";

    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultPingTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultPingInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultErrorSendTimeout = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan DefaultMinReconnectDelay = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan DefaultMaxReconnectDelay = TimeSpan.FromSeconds(30);
}

public static class IpcErrorCode
{
    public const string InvalidFrame = "INVALID_FRAME";
    public const string InvalidJson = "INVALID_JSON";
    public const string UnsupportedVersion = "UNSUPPORTED_VERSION";
    public const string UnknownMessageType = "UNKNOWN_MESSAGE_TYPE";
    public const string InvalidRequestId = "INVALID_REQUEST_ID";
    public const string ProtocolViolation = "PROTOCOL_VIOLATION";
    public const string AuthFailed = "AUTH_FAILED";
    public const string SessionInvalid = "SESSION_INVALID";
    public const string Busy = "BUSY";

    private static readonly HashSet<string> KnownCodes = new(StringComparer.Ordinal)
    {
        InvalidFrame,
        InvalidJson,
        UnsupportedVersion,
        UnknownMessageType,
        InvalidRequestId,
        ProtocolViolation,
        AuthFailed,
        SessionInvalid,
        Busy
    };

    public static bool IsKnown(string? code) => code is not null && KnownCodes.Contains(code);
}
