using FigKeyTestSuite.Core.Comm.Instruments;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>中盛 IO 可视化：多路 DI / 继电器的 Modbus RTU 帧构造与应答解析。</summary>
public sealed class ZhongshengIoRelayTests
{
    private static byte[] WithCrc(params byte[] body)
    {
        var frame = new byte[body.Length + 2];
        body.CopyTo(frame, 0);
        var crc = ModbusTempSensor.ComputeCrc16(body);
        frame[^2] = (byte)(crc & 0xFF);
        frame[^1] = (byte)(crc >> 8);
        return frame;
    }

    [Fact]
    public void Read_and_write_frames_match_modbus_references()
    {
        // 读 1 路 DI 与原有单路读帧一致（台架10 在用）
        Assert.Equal("010200000001B9CA", Convert.ToHexString(ZhongshengIoModule.BuildReadBitsFrame(1, 0x02, 0, 1)));
        Assert.Equal("0101000000083DCC", Convert.ToHexString(ZhongshengIoModule.BuildReadBitsFrame(1, 0x01, 0, 8)));
        Assert.Equal("01050000FF008C3A", Convert.ToHexString(ZhongshengIoModule.BuildWriteSingleCoilFrame(1, 0, true)));
        Assert.Equal("010500000000CDCA", Convert.ToHexString(ZhongshengIoModule.BuildWriteSingleCoilFrame(1, 0, false)));
    }

    [Fact]
    public void Write_multiple_coils_packs_bits_low_first()
    {
        bool[] states = [true, false, true, true, false, false, false, false, true, false];
        var frame = ZhongshengIoModule.BuildWriteMultipleCoilsFrame(2, 0x10, states);
        Assert.Equal(WithCrc(0x02, 0x0F, 0x00, 0x10, 0x00, 0x0A, 0x02, 0x0D, 0x01), frame);

        var allOff = ZhongshengIoModule.BuildWriteMultipleCoilsFrame(1, 0, new bool[8]);
        Assert.Equal(WithCrc(0x01, 0x0F, 0x00, 0x00, 0x00, 0x08, 0x01, 0x00), allOff);
    }

    [Fact]
    public void Frame_builders_reject_out_of_range_arguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ZhongshengIoModule.BuildReadBitsFrame(1, 0x03, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ZhongshengIoModule.BuildReadBitsFrame(1, 0x01, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ZhongshengIoModule.BuildReadBitsFrame(1, 0x02, 0, ZhongshengIoModule.MaxChannels + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ZhongshengIoModule.BuildWriteMultipleCoilsFrame(1, 0, []));
    }

    [Fact]
    public void Read_bits_parser_maps_bits_low_first_and_rejects_bad_replies()
    {
        var request = ZhongshengIoModule.BuildReadBitsFrame(1, 0x02, 0, 10);
        var reply = WithCrc(0x01, 0x02, 0x02, 0b0000_0101, 0b0000_0010);
        Assert.True(ZhongshengIoModule.TryParseReadBitsResponse(reply, request, 10, out var bits, out _));
        Assert.Equal([true, false, true, false, false, false, false, false, false, true], bits);

        // 字节数不对
        Assert.False(ZhongshengIoModule.TryParseReadBitsResponse(WithCrc(0x01, 0x02, 0x01, 0x05), request, 10, out _, out var short1));
        Assert.NotEmpty(short1);
        // 功能码不对（线圈应答回到了读 DI 请求）
        Assert.False(ZhongshengIoModule.TryParseReadBitsResponse(WithCrc(0x01, 0x01, 0x02, 0x00, 0x00), request, 10, out _, out var wrongFn));
        Assert.Contains("unexpected", wrongFn);
        // 异常应答：非法数据地址（路数超过模块实际路数时，识别路数靠它回退）
        Assert.False(ZhongshengIoModule.TryParseReadBitsResponse(WithCrc(0x01, 0x82, 0x02), request, 10, out _, out var ex));
        Assert.Contains("0x02", ex);
        // CRC 错
        var bad = (byte[])reply.Clone();
        bad[^1] ^= 0xFF;
        Assert.False(ZhongshengIoModule.TryParseReadBitsResponse(bad, request, 10, out _, out var crc));
        Assert.Contains("CRC", crc);
        Assert.False(ZhongshengIoModule.TryParseReadBitsResponse([], request, 10, out _, out var none));
        Assert.Equal("no reply", none);
    }

    [Fact]
    public void Write_reply_parser_accepts_echoes_and_rejects_mismatches()
    {
        var single = ZhongshengIoModule.BuildWriteSingleCoilFrame(1, 3, true);
        Assert.True(ZhongshengIoModule.TryParseWriteResponse(single, single, out _));

        var multi = ZhongshengIoModule.BuildWriteMultipleCoilsFrame(1, 0, new bool[8]);
        var multiReply = WithCrc(0x01, 0x0F, 0x00, 0x00, 0x00, 0x08);
        Assert.True(ZhongshengIoModule.TryParseWriteResponse(multiReply, multi, out _));

        var otherCoil = ZhongshengIoModule.BuildWriteSingleCoilFrame(1, 4, true);
        Assert.False(ZhongshengIoModule.TryParseWriteResponse(otherCoil, single, out var mismatch));
        Assert.Contains("unexpected", mismatch);

        Assert.False(ZhongshengIoModule.TryParseWriteResponse(WithCrc(0x01, 0x85, 0x03), single, out var ex));
        Assert.Contains("0x03", ex);
        Assert.False(ZhongshengIoModule.TryParseWriteResponse(single[..5], single, out var shortReply));
        Assert.Contains("short", shortReply);
    }
}
