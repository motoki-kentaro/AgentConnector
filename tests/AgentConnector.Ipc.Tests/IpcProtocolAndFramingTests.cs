using System.Buffers.Binary;
using System.Text;
using AgentConnector.Ipc.Protocol;
using Xunit;

namespace AgentConnector.Ipc.Tests;

/// <summary>
/// Pure protocol / framing unit tests (no Windows ACL or cross-account proof).
/// </summary>
public sealed class IpcProtocolAndFramingTests
{
    [Fact]
    public void HandshakeAndPingPong_RoundTripSuccessfully()
    {
        var hello = new IpcHelloMessage(1, "hello", IpcMessageSerializer.NewId(), IpcMessageSerializer.NewId());
        var parsedHello = Assert.IsType<IpcHelloMessage>(IpcMessageSerializer.Deserialize(IpcMessageSerializer.Serialize(hello)));
        Assert.Equal(hello, parsedHello);

        var ack = new IpcHelloAckMessage(1, "hello_ack", IpcMessageSerializer.NewId(), hello.Id, IpcMessageSerializer.NewId(), IpcMessageSerializer.NewId());
        var parsedAck = Assert.IsType<IpcHelloAckMessage>(IpcMessageSerializer.Deserialize(IpcMessageSerializer.Serialize(ack)));
        Assert.Equal(ack, parsedAck);

        var ping = new IpcPingMessage(1, "ping", IpcMessageSerializer.NewId(), DateTimeOffset.UtcNow.ToString("O"));
        var parsedPing = Assert.IsType<IpcPingMessage>(IpcMessageSerializer.Deserialize(IpcMessageSerializer.Serialize(ping)));
        Assert.Equal(ping, parsedPing);

        var pong = new IpcPongMessage(1, "pong", IpcMessageSerializer.NewId(), ping.Id, DateTimeOffset.UtcNow.ToString("O"));
        var parsedPong = Assert.IsType<IpcPongMessage>(IpcMessageSerializer.Deserialize(IpcMessageSerializer.Serialize(pong)));
        Assert.Equal(pong, parsedPong);

        var err = new IpcErrorMessage(1, "error", IpcMessageSerializer.NewId(), IpcErrorCode.ProtocolViolation, ping.Id);
        var parsedErr = Assert.IsType<IpcErrorMessage>(IpcMessageSerializer.Deserialize(IpcMessageSerializer.Serialize(err)));
        Assert.Equal(err, parsedErr);
    }

    [Fact]
    public async Task Framing_ReassemblesOneByteChunks()
    {
        byte[] expected = Encoding.UTF8.GetBytes("{\"ok\":true}");
        using var wire = new MemoryStream();
        await IpcFraming.WriteFrameAsync(wire, expected, CancellationToken.None);
        byte[] raw = wire.ToArray();

        using var trickle = new OneByteReadStream(raw);
        byte[]? actual = await IpcFraming.ReadFrameAsync(trickle, IpcProtocolConstants.MaxFrameBytes, CancellationToken.None);
        Assert.NotNull(actual);
        Assert.Equal(expected, actual);
        Assert.Null(await IpcFraming.ReadFrameAsync(trickle, IpcProtocolConstants.MaxFrameBytes, CancellationToken.None));
    }

    [Fact]
    public async Task Framing_RejectsZeroAndOversizedLengths()
    {
        var zero = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(zero, 0);
        using (var ms = new MemoryStream(zero))
        {
            var ex = await Assert.ThrowsAsync<IpcProtocolException>(() =>
                IpcFraming.ReadFrameAsync(ms, IpcProtocolConstants.MaxFrameBytes));
            Assert.Equal(IpcErrorCode.InvalidFrame, ex.ErrorCode);
        }

        var oversized = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(oversized, IpcProtocolConstants.MaxFrameBytes + 1);
        using (var ms = new MemoryStream(oversized))
        {
            var ex = await Assert.ThrowsAsync<IpcProtocolException>(() =>
                IpcFraming.ReadFrameAsync(ms, IpcProtocolConstants.MaxFrameBytes));
            Assert.Equal(IpcErrorCode.InvalidFrame, ex.ErrorCode);
        }
    }

    [Fact]
    public async Task Framing_RejectsTruncatedHeaderAndBody()
    {
        using (var ms = new MemoryStream(new byte[] { 0x05, 0x00 }))
        {
            var ex = await Assert.ThrowsAsync<IpcProtocolException>(() =>
                IpcFraming.ReadFrameAsync(ms, IpcProtocolConstants.MaxFrameBytes));
            Assert.Equal(IpcErrorCode.InvalidFrame, ex.ErrorCode);
        }

        var header = new byte[6];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 10);
        using (var ms = new MemoryStream(header))
        {
            var ex = await Assert.ThrowsAsync<IpcProtocolException>(() =>
                IpcFraming.ReadFrameAsync(ms, IpcProtocolConstants.MaxFrameBytes));
            Assert.Equal(IpcErrorCode.InvalidFrame, ex.ErrorCode);
        }
    }

    [Fact]
    public void Serializer_RejectsInvalidUtf8()
    {
        byte[] badUtf8 = [0x7B, 0x22, 0xFF, 0xFE, 0x22, 0x7D];
        var ex = Assert.Throws<IpcProtocolException>(() => IpcMessageSerializer.Deserialize(badUtf8));
        Assert.Equal(IpcErrorCode.InvalidJson, ex.ErrorCode);
    }

    [Theory]
    [InlineData("{invalid")]
    [InlineData("[]")]
    [InlineData("{\"protocolVersion\":1,\"type\":\"hello\",\"id\":\"11111111-1111-1111-1111-111111111111\",\"clientInstanceId\":\"22222222-2222-2222-2222-222222222222\",\"extra\":1}")]
    [InlineData("{\"protocolVersion\":1,\"type\":\"hello\",\"id\":\"11111111-1111-1111-1111-111111111111\",\"clientInstanceId\":\"22222222-2222-2222-2222-222222222222\",\"id\":\"33333333-3333-3333-3333-333333333333\"}")]
    [InlineData("{\"protocolVersion\":1,\"type\":\"hello\",\"id\":\"not-a-guid\",\"clientInstanceId\":\"22222222-2222-2222-2222-222222222222\"}")]
    [InlineData("{\"protocolVersion\":1,\"type\":\"pong\",\"id\":\"11111111-1111-1111-1111-111111111111\",\"replyTo\":\"bad\",\"receivedUtc\":\"2026-12-21T00:00:00Z\"}")]
    [InlineData("{\"protocolVersion\":1,\"type\":\"hello\",\"id\":\"00000000-0000-0000-0000-000000000000\",\"clientInstanceId\":\"22222222-2222-2222-2222-222222222222\"}")]
    public void Serializer_RejectsMalformedDuplicateUnknownFieldAndBadIds(string json)
    {
        var ex = Assert.Throws<IpcProtocolException>(() => IpcMessageSerializer.Deserialize(Encoding.UTF8.GetBytes(json)));
        Assert.Contains(ex.ErrorCode, new[] { IpcErrorCode.InvalidJson, IpcErrorCode.InvalidRequestId });
    }

    [Fact]
    public void Serializer_RejectsUnknownMessageTypeAndUnsupportedVersion()
    {
        string unknownType = "{\"protocolVersion\":1,\"type\":\"exec\",\"id\":\"11111111-1111-1111-1111-111111111111\"}";
        var exType = Assert.Throws<IpcProtocolException>(() => IpcMessageSerializer.Deserialize(Encoding.UTF8.GetBytes(unknownType)));
        Assert.Equal(IpcErrorCode.UnknownMessageType, exType.ErrorCode);

        string badVersion = "{\"protocolVersion\":2,\"type\":\"hello\",\"id\":\"11111111-1111-1111-1111-111111111111\",\"clientInstanceId\":\"22222222-2222-2222-2222-222222222222\"}";
        var exVer = Assert.Throws<IpcProtocolException>(() => IpcMessageSerializer.Deserialize(Encoding.UTF8.GetBytes(badVersion)));
        Assert.Equal(IpcErrorCode.UnsupportedVersion, exVer.ErrorCode);
    }

    [Fact]
    public void Serializer_RejectsDuplicatePropertyWithDifferentValuesOnErrorMessage()
    {
        string dup = "{\"protocolVersion\":1,\"type\":\"error\",\"id\":\"11111111-1111-1111-1111-111111111111\",\"code\":\"BUSY\",\"code\":\"AUTH_FAILED\"}";
        var ex = Assert.Throws<IpcProtocolException>(() => IpcMessageSerializer.Deserialize(Encoding.UTF8.GetBytes(dup)));
        Assert.Equal(IpcErrorCode.InvalidJson, ex.ErrorCode);
    }

    private sealed class OneByteReadStream : Stream
    {
        private readonly byte[] _data;
        private int _pos;

        public OneByteReadStream(byte[] data) => _data = data;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _data.Length)
                return 0;
            buffer[offset] = _data[_pos++];
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= _data.Length)
                return ValueTask.FromResult(0);
            buffer.Span[0] = _data[_pos++];
            return ValueTask.FromResult(1);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
