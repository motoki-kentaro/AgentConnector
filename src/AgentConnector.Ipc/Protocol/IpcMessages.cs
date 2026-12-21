using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentConnector.Ipc.Protocol;

public sealed class IpcProtocolException : Exception
{
    public IpcProtocolException(string errorCode, string safeReason, string? replyTo = null)
        : base(safeReason)
    {
        ErrorCode = errorCode;
        ReplyTo = replyTo;
    }

    public string ErrorCode { get; }
    public string? ReplyTo { get; }
}

public interface IIpcMessage
{
    int ProtocolVersion { get; }
    string Type { get; }
    string Id { get; }
}

public sealed record IpcHelloMessage(
    [property: JsonPropertyName("protocolVersion"), JsonRequired] int ProtocolVersion,
    [property: JsonPropertyName("type"), JsonRequired] string Type,
    [property: JsonPropertyName("id"), JsonRequired] string Id,
    [property: JsonPropertyName("clientInstanceId"), JsonRequired] string ClientInstanceId) : IIpcMessage;

public sealed record IpcHelloAckMessage(
    [property: JsonPropertyName("protocolVersion"), JsonRequired] int ProtocolVersion,
    [property: JsonPropertyName("type"), JsonRequired] string Type,
    [property: JsonPropertyName("id"), JsonRequired] string Id,
    [property: JsonPropertyName("replyTo"), JsonRequired] string ReplyTo,
    [property: JsonPropertyName("connectionId"), JsonRequired] string ConnectionId,
    [property: JsonPropertyName("serverInstanceId"), JsonRequired] string ServerInstanceId) : IIpcMessage;

public sealed record IpcPingMessage(
    [property: JsonPropertyName("protocolVersion"), JsonRequired] int ProtocolVersion,
    [property: JsonPropertyName("type"), JsonRequired] string Type,
    [property: JsonPropertyName("id"), JsonRequired] string Id,
    [property: JsonPropertyName("sentUtc"), JsonRequired] string SentUtc) : IIpcMessage;

public sealed record IpcPongMessage(
    [property: JsonPropertyName("protocolVersion"), JsonRequired] int ProtocolVersion,
    [property: JsonPropertyName("type"), JsonRequired] string Type,
    [property: JsonPropertyName("id"), JsonRequired] string Id,
    [property: JsonPropertyName("replyTo"), JsonRequired] string ReplyTo,
    [property: JsonPropertyName("receivedUtc"), JsonRequired] string ReceivedUtc) : IIpcMessage;

public sealed record IpcErrorMessage(
    [property: JsonPropertyName("protocolVersion"), JsonRequired] int ProtocolVersion,
    [property: JsonPropertyName("type"), JsonRequired] string Type,
    [property: JsonPropertyName("id"), JsonRequired] string Id,
    [property: JsonPropertyName("code"), JsonRequired] string Code,
    [property: JsonPropertyName("replyTo")] string? ReplyTo = null) : IIpcMessage;

public static class IpcMessageSerializer
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowDuplicateProperties = false,
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = IpcProtocolConstants.MaxJsonDepth
    };

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = IpcProtocolConstants.MaxJsonDepth,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string NewId() => Guid.NewGuid().ToString("D");

    public static bool IsValidId(string? value) =>
        value is not null && Guid.TryParseExact(value, "D", out var guid) && guid != Guid.Empty;

    public static byte[] Serialize<T>(T message) where T : IIpcMessage
    {
        ValidateMessage(message);
        return JsonSerializer.SerializeToUtf8Bytes(message, SerializerOptions);
    }

    public static IIpcMessage Deserialize(ReadOnlySpan<byte> utf8Payload)
    {
        if (utf8Payload.IsEmpty || utf8Payload.Length > IpcProtocolConstants.MaxFrameBytes)
            throw new IpcProtocolException(IpcErrorCode.InvalidFrame, "Frame size out of bounds.");

        // Validate strict UTF-8 before JSON parsing so invalid byte sequences never silently become U+FFFD.
        try
        {
            _ = StrictUtf8.GetCharCount(utf8Payload);
        }
        catch (DecoderFallbackException)
        {
            throw new IpcProtocolException(IpcErrorCode.InvalidJson, "Invalid UTF-8 byte sequence.");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8Payload.ToArray(), DocumentOptions);
        }
        catch (JsonException)
        {
            throw new IpcProtocolException(IpcErrorCode.InvalidJson, "Malformed or duplicate-property JSON payload.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new IpcProtocolException(IpcErrorCode.InvalidJson, "Root JSON value must be an object.");

            if (!root.TryGetProperty("protocolVersion", out var versionProp) ||
                versionProp.ValueKind != JsonValueKind.Number ||
                !versionProp.TryGetInt32(out var version))
            {
                throw new IpcProtocolException(IpcErrorCode.InvalidJson, "Missing or invalid protocolVersion.");
            }

            if (version != IpcProtocolConstants.ProtocolVersion)
                throw new IpcProtocolException(IpcErrorCode.UnsupportedVersion, "Unsupported protocol version.");

            if (!root.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
                throw new IpcProtocolException(IpcErrorCode.InvalidJson, "Missing or invalid message type.");

            var type = typeProp.GetString();
            string? candidateId = null;
            if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                candidateId = idProp.GetString();

            IIpcMessage? parsed;
            try
            {
                parsed = type switch
                {
                    IpcProtocolConstants.TypeHello => JsonSerializer.Deserialize<IpcHelloMessage>(utf8Payload, SerializerOptions),
                    IpcProtocolConstants.TypeHelloAck => JsonSerializer.Deserialize<IpcHelloAckMessage>(utf8Payload, SerializerOptions),
                    IpcProtocolConstants.TypePing => JsonSerializer.Deserialize<IpcPingMessage>(utf8Payload, SerializerOptions),
                    IpcProtocolConstants.TypePong => JsonSerializer.Deserialize<IpcPongMessage>(utf8Payload, SerializerOptions),
                    IpcProtocolConstants.TypeError => JsonSerializer.Deserialize<IpcErrorMessage>(utf8Payload, SerializerOptions),
                    _ => throw new IpcProtocolException(IpcErrorCode.UnknownMessageType, "Unknown message type.",
                        IsValidId(candidateId) ? candidateId : null)
                };
            }
            catch (IpcProtocolException)
            {
                throw;
            }
            catch (JsonException)
            {
                throw new IpcProtocolException(IpcErrorCode.InvalidJson, "JSON schema mismatch or unexpected field.",
                    IsValidId(candidateId) ? candidateId : null);
            }

            if (parsed is null)
                throw new IpcProtocolException(IpcErrorCode.InvalidJson, "Empty JSON message.");

            ValidateMessage(parsed);
            return parsed;
        }
    }

    public static void ValidateMessage(IIpcMessage message)
    {
        if (message.ProtocolVersion != IpcProtocolConstants.ProtocolVersion)
            throw new IpcProtocolException(IpcErrorCode.UnsupportedVersion, "Unsupported protocol version.");

        if (!IsValidId(message.Id))
            throw new IpcProtocolException(IpcErrorCode.InvalidRequestId, "Invalid or empty message id.");

        switch (message)
        {
            case IpcHelloMessage hello:
                if (hello.Type != IpcProtocolConstants.TypeHello)
                    throw new IpcProtocolException(IpcErrorCode.UnknownMessageType, "Message type mismatch.", hello.Id);
                if (!IsValidId(hello.ClientInstanceId))
                    throw new IpcProtocolException(IpcErrorCode.InvalidRequestId, "Invalid clientInstanceId.", hello.Id);
                break;

            case IpcHelloAckMessage ack:
                if (ack.Type != IpcProtocolConstants.TypeHelloAck)
                    throw new IpcProtocolException(IpcErrorCode.UnknownMessageType, "Message type mismatch.", ack.Id);
                if (!IsValidId(ack.ReplyTo) || !IsValidId(ack.ConnectionId) || !IsValidId(ack.ServerInstanceId))
                    throw new IpcProtocolException(IpcErrorCode.InvalidRequestId, "Invalid hello_ack identifier.", ack.Id);
                break;

            case IpcPingMessage ping:
                if (ping.Type != IpcProtocolConstants.TypePing)
                    throw new IpcProtocolException(IpcErrorCode.UnknownMessageType, "Message type mismatch.", ping.Id);
                if (!DateTimeOffset.TryParse(ping.SentUtc, out _))
                    throw new IpcProtocolException(IpcErrorCode.InvalidJson, "Invalid sentUtc timestamp.", ping.Id);
                break;

            case IpcPongMessage pong:
                if (pong.Type != IpcProtocolConstants.TypePong)
                    throw new IpcProtocolException(IpcErrorCode.UnknownMessageType, "Message type mismatch.", pong.Id);
                if (!IsValidId(pong.ReplyTo))
                    throw new IpcProtocolException(IpcErrorCode.InvalidRequestId, "Invalid pong replyTo identifier.", pong.Id);
                if (!DateTimeOffset.TryParse(pong.ReceivedUtc, out _))
                    throw new IpcProtocolException(IpcErrorCode.InvalidJson, "Invalid receivedUtc timestamp.", pong.Id);
                break;

            case IpcErrorMessage err:
                if (err.Type != IpcProtocolConstants.TypeError)
                    throw new IpcProtocolException(IpcErrorCode.UnknownMessageType, "Message type mismatch.", err.Id);
                if (err.ReplyTo is not null && !IsValidId(err.ReplyTo))
                    throw new IpcProtocolException(IpcErrorCode.InvalidRequestId, "Invalid error replyTo identifier.", err.Id);
                if (!IpcErrorCode.IsKnown(err.Code))
                    throw new IpcProtocolException(IpcErrorCode.ProtocolViolation, "Unknown error code.", err.Id);
                break;

            default:
                throw new IpcProtocolException(IpcErrorCode.UnknownMessageType, "Unsupported message type.");
        }
    }
}
