using System.Buffers.Binary;

namespace AgentConnector.Ipc.Protocol;

public static class IpcFraming
{
    public const int HeaderLength = 4;

    public static async Task WriteFrameAsync(
        Stream stream,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        if (payload.Length <= 0 || payload.Length > IpcProtocolConstants.MaxFrameBytes)
            throw new IpcProtocolException(IpcErrorCode.InvalidFrame, "Outbound frame length out of bounds.");

        var header = new byte[HeaderLength];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<byte[]?> ReadFrameAsync(
        Stream stream,
        int maxFrameBytes = IpcProtocolConstants.MaxFrameBytes,
        CancellationToken cancellationToken = default)
    {
        var header = new byte[HeaderLength];
        int headerRead = 0;
        while (headerRead < HeaderLength)
        {
            int n = await stream.ReadAsync(header.AsMemory(headerRead, HeaderLength - headerRead), cancellationToken)
                .ConfigureAwait(false);
            if (n == 0)
            {
                if (headerRead == 0)
                    return null;
                throw new IpcProtocolException(IpcErrorCode.InvalidFrame, "Truncated frame header.");
            }
            headerRead += n;
        }

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length == 0 || length > (uint)maxFrameBytes)
            throw new IpcProtocolException(IpcErrorCode.InvalidFrame, "Frame length is zero or exceeds maximum.");

        var payload = new byte[(int)length];
        int bodyRead = 0;
        while (bodyRead < payload.Length)
        {
            int n = await stream.ReadAsync(payload.AsMemory(bodyRead, payload.Length - bodyRead), cancellationToken)
                .ConfigureAwait(false);
            if (n == 0)
                throw new IpcProtocolException(IpcErrorCode.InvalidFrame, "Truncated frame payload.");
            bodyRead += n;
        }

        return payload;
    }
}
