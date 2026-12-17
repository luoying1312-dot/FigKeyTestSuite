using System.IO.Ports;

namespace FigKeyTestSuite.Core.Comm.Instruments;

/// <summary>
/// 循环测试的测试/休眠切换信号：由外部（温箱、水冷机等）给出的一路数字量输入决定软件当前应处于测试还是休眠。
/// </summary>
public interface IWorkSleepSignal
{
    /// <summary>写进日志的信号说明，例如 "Zhongsheng IO COM30 9600 slave 1 DI1 (high = test)"。</summary>
    string Description { get; }

    /// <summary>读取一次输入，true 表示测试（工作），false 表示休眠。通讯失败抛 <see cref="IOException"/>。</summary>
    Task<bool> ReadWorkAsync(CancellationToken ct = default);
}

/// <summary>
/// 中盛 RS485 IO 模块（Modbus RTU）：用 FC02 读离散输入，以一路 DI 的电平作为测试/休眠切换信号。
/// 默认 COM30 @ 9600 8N1、从站 1、输入地址 0（即 DI1）、高电平 = 测试。
/// 每次读取使用短串口会话，读完立即释放 COM 口；无应答、应答不符或异常应答时重试，仍失败则抛 <see cref="IOException"/>。
/// </summary>
public sealed class ZhongshengIoModule : IWorkSleepSignal
{
    private static readonly object SerialGate = new();

    public ZhongshengIoModule(string portName, int baudRate = 9600, int slaveId = 1, int inputAddress = 0, bool workWhenHigh = true,
        int timeoutMs = 500, int attempts = 3)
    {
        if (string.IsNullOrWhiteSpace(portName)) throw new ArgumentException("The IO module serial port is empty", nameof(portName));
        if (slaveId is < 1 or > 247) throw new ArgumentOutOfRangeException(nameof(slaveId), slaveId, "Modbus slave id must be 1-247");
        if (inputAddress is < 0 or > 0xFFFF) throw new ArgumentOutOfRangeException(nameof(inputAddress), inputAddress, "Input address must be 0-65535");
        PortName = portName.Trim();
        BaudRate = baudRate > 0 ? baudRate : 9600;
        SlaveId = (byte)slaveId;
        InputAddress = (ushort)inputAddress;
        WorkWhenHigh = workWhenHigh;
        TimeoutMs = Math.Max(100, timeoutMs);
        Attempts = Math.Max(1, attempts);
    }

    public string PortName { get; }
    public int BaudRate { get; }
    public byte SlaveId { get; }
    public ushort InputAddress { get; }
    /// <summary>true：输入为高电平时测试、低电平时休眠；false 反之。</summary>
    public bool WorkWhenHigh { get; }
    public int TimeoutMs { get; }
    public int Attempts { get; }

    public string Description =>
        $"Zhongsheng IO {PortName} {BaudRate} slave {SlaveId} DI{InputAddress + 1} ({(WorkWhenHigh ? "high" : "low")} = test)";

    public async Task<bool> ReadWorkAsync(CancellationToken ct = default)
    {
        var high = await ReadInputAsync(ct).ConfigureAwait(false);
        return high == WorkWhenHigh;
    }

    /// <summary>读取输入电平（true = 高电平 / 有信号）；失败按 <see cref="Attempts"/> 重试。</summary>
    public Task<bool> ReadInputAsync(CancellationToken ct = default)
    {
        var request = BuildReadDiscreteInputsFrame(SlaveId, InputAddress);
        return ExchangeAsync(request, response =>
            TryParseReadDiscreteInputsResponse(response, request, out var high, out var error) ? (true, high, error) : (false, false, error),
            Attempts, "could not read the input", ct);
    }

    // ============================ 可视化界面用：多路 DI / 继电器 ============================

    /// <summary>可读写的最大路数（一次 Modbus 读写）。</summary>
    public const int MaxChannels = 64;

    /// <summary>FC02 读 <paramref name="count"/> 路离散输入（DI），从 <paramref name="start"/> 起；true = 高电平。</summary>
    public Task<bool[]> ReadInputsAsync(int count, ushort start = 0, int? attempts = null, CancellationToken ct = default) =>
        ReadBitsAsync(0x02, start, count, attempts ?? Attempts, ct);

    /// <summary>FC01 读 <paramref name="count"/> 路继电器（线圈）状态；true = 吸合。</summary>
    public Task<bool[]> ReadCoilsAsync(int count, ushort start = 0, int? attempts = null, CancellationToken ct = default) =>
        ReadBitsAsync(0x01, start, count, attempts ?? Attempts, ct);

    /// <summary>FC05 单路继电器吸合 / 断开（地址从 0 起，0 = DO1）。</summary>
    public Task WriteCoilAsync(ushort address, bool on, CancellationToken ct = default)
    {
        var request = BuildWriteSingleCoilFrame(SlaveId, address, on);
        return ExchangeAsync(request, response =>
            TryParseWriteResponse(response, request, out var error) ? (true, true, error) : (false, false, error),
            Attempts, $"could not switch DO{address + 1}", ct);
    }

    /// <summary>FC0F 从 <paramref name="start"/> 起连续写多路继电器。</summary>
    public Task WriteCoilsAsync(ushort start, IReadOnlyList<bool> states, CancellationToken ct = default)
    {
        var request = BuildWriteMultipleCoilsFrame(SlaveId, start, states);
        return ExchangeAsync(request, response =>
            TryParseWriteResponse(response, request, out var error) ? (true, true, error) : (false, false, error),
            Attempts, $"could not write {states.Count} DO", ct);
    }

    /// <summary>
    /// 识别模块的 DI 和继电器路数：先读 1 路确认在线（不在线抛 <see cref="IOException"/>），再从大到小试读，
    /// 第一个成功的路数即为结果。模块不报越界异常时可能识别偏大，界面可手动改。没有继电器时线圈路数为 0。
    /// </summary>
    public async Task<(int Inputs, int Coils)> ProbeChannelCountsAsync(CancellationToken ct = default)
    {
        int[] candidates = [32, 16, 8, 4, 2];
        await ReadBitsAsync(0x02, 0, 1, Attempts, ct).ConfigureAwait(false);
        var inputs = 1;
        foreach (var n in candidates)
        {
            try { await ReadBitsAsync(0x02, 0, n, 1, ct).ConfigureAwait(false); inputs = n; break; }
            catch (IOException) { }
        }
        var coils = 0;
        foreach (var n in candidates.Append(1))
        {
            try { await ReadBitsAsync(0x01, 0, n, 1, ct).ConfigureAwait(false); coils = n; break; }
            catch (IOException) { }
        }
        return (inputs, coils);
    }

    private Task<bool[]> ReadBitsAsync(byte function, ushort start, int count, int attempts, CancellationToken ct)
    {
        var request = BuildReadBitsFrame(SlaveId, function, start, count);
        return ExchangeAsync(request, response =>
            TryParseReadBitsResponse(response, request, count, out var bits, out var error) ? (true, bits, error) : (false, Array.Empty<bool>(), error),
            attempts, $"could not read {count} {(function == 0x01 ? "DO" : "DI")}", ct);
    }

    /// <summary>每次收发使用短串口会话并持有全局串口锁（与循环测试的测试/休眠轮询共用），失败按次数重试。</summary>
    private Task<T> ExchangeAsync<T>(byte[] request, Func<byte[], (bool Ok, T Value, string Error)> parse, int attempts, string what,
        CancellationToken ct) => Task.Run(() =>
    {
        attempts = Math.Max(1, attempts);
        string lastError = "";
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                lock (SerialGate)
                {
                    using var serial = new SerialPort(PortName, BaudRate, Parity.None, 8, StopBits.One)
                    {
                        ReadTimeout = TimeoutMs,
                        WriteTimeout = TimeoutMs,
                    };
                    serial.Open();
                    serial.DiscardInBuffer();
                    serial.Write(request, 0, request.Length);
                    var response = ReadResponse(serial, TimeoutMs);
                    var (ok, value, error) = parse(response);
                    if (ok) return value;
                    lastError = error;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or ArgumentException)
            {
                lastError = e.Message;
            }
            if (attempt < attempts) Thread.Sleep(100);
        }
        throw new IOException($"{Description}: {what} after {attempts} attempt(s): {lastError}");
    }, ct);

    /// <summary>构造 FC01（读线圈）/ FC02（读离散输入）请求帧。</summary>
    public static byte[] BuildReadBitsFrame(byte slaveId, byte function, ushort start, int count)
    {
        if (function is not (0x01 or 0x02)) throw new ArgumentOutOfRangeException(nameof(function), function, "Function must be 0x01 or 0x02");
        if (count is < 1 or > MaxChannels) throw new ArgumentOutOfRangeException(nameof(count), count, $"Count must be 1-{MaxChannels}");
        var frame = new byte[8];
        frame[0] = slaveId;
        frame[1] = function;
        frame[2] = (byte)(start >> 8);
        frame[3] = (byte)(start & 0xFF);
        frame[4] = (byte)(count >> 8);
        frame[5] = (byte)(count & 0xFF);
        AppendCrc(frame, 6);
        return frame;
    }

    /// <summary>构造 FC05 写单个线圈请求帧（吸合 0xFF00，断开 0x0000）。</summary>
    public static byte[] BuildWriteSingleCoilFrame(byte slaveId, ushort address, bool on)
    {
        var frame = new byte[8];
        frame[0] = slaveId;
        frame[1] = 0x05;
        frame[2] = (byte)(address >> 8);
        frame[3] = (byte)(address & 0xFF);
        frame[4] = on ? (byte)0xFF : (byte)0x00;
        frame[5] = 0x00;
        AppendCrc(frame, 6);
        return frame;
    }

    /// <summary>构造 FC0F 写多个线圈请求帧（状态按位打包，低位在前）。</summary>
    public static byte[] BuildWriteMultipleCoilsFrame(byte slaveId, ushort start, IReadOnlyList<bool> states)
    {
        if (states.Count is < 1 or > MaxChannels) throw new ArgumentOutOfRangeException(nameof(states), states.Count, $"Count must be 1-{MaxChannels}");
        var byteCount = (states.Count + 7) / 8;
        var frame = new byte[9 + byteCount];
        frame[0] = slaveId;
        frame[1] = 0x0F;
        frame[2] = (byte)(start >> 8);
        frame[3] = (byte)(start & 0xFF);
        frame[4] = (byte)(states.Count >> 8);
        frame[5] = (byte)(states.Count & 0xFF);
        frame[6] = (byte)byteCount;
        for (var i = 0; i < states.Count; i++)
            if (states[i]) frame[7 + i / 8] |= (byte)(1 << (i % 8));
        AppendCrc(frame, 7 + byteCount);
        return frame;
    }

    /// <summary>解析 FC01 / FC02 应答：从站号、功能码、字节数、数据（低位在前）、CRC。</summary>
    public static bool TryParseReadBitsResponse(ReadOnlySpan<byte> response, ReadOnlySpan<byte> request, int count, out bool[] bits, out string error)
    {
        bits = [];
        if (TryParseException(response, request, out error)) return false;
        var byteCount = (count + 7) / 8;
        if (response.Length < 5 + byteCount)
        {
            error = response.Length == 0 ? "no reply" : $"short reply ({response.Length} byte(s))";
            return false;
        }
        if (response[0] != request[0] || response[1] != request[1] || response[2] != byteCount)
        {
            error = "unexpected reply: " + Convert.ToHexString(response[..Math.Min(response.Length, 5 + byteCount)]);
            return false;
        }
        var crc = ModbusTempSensor.ComputeCrc16(response[..(3 + byteCount)]);
        if ((ushort)(response[3 + byteCount] | (response[4 + byteCount] << 8)) != crc)
        {
            error = "reply CRC mismatch: " + Convert.ToHexString(response[..(5 + byteCount)]);
            return false;
        }
        bits = new bool[count];
        for (var i = 0; i < count; i++) bits[i] = (response[3 + i / 8] & (1 << (i % 8))) != 0;
        return true;
    }

    /// <summary>解析 FC05 / FC0F 应答：前 6 字节与请求一致（FC05 为原样回显，FC0F 回显起始地址和数量），CRC 正确。</summary>
    public static bool TryParseWriteResponse(ReadOnlySpan<byte> response, ReadOnlySpan<byte> request, out string error)
    {
        if (TryParseException(response, request, out error)) return false;
        if (response.Length < 8)
        {
            error = response.Length == 0 ? "no reply" : $"short reply ({response.Length} byte(s))";
            return false;
        }
        if (!response[..6].SequenceEqual(request[..6]))
        {
            error = "unexpected reply: " + Convert.ToHexString(response[..8]);
            return false;
        }
        var crc = ModbusTempSensor.ComputeCrc16(response[..6]);
        if ((ushort)(response[6] | (response[7] << 8)) != crc)
        {
            error = "reply CRC mismatch: " + Convert.ToHexString(response[..8]);
            return false;
        }
        return true;
    }

    private static bool TryParseException(ReadOnlySpan<byte> response, ReadOnlySpan<byte> request, out string error)
    {
        error = "";
        if (response.Length < 5 || response[0] != request[0] || response[1] != (request[1] | 0x80)) return false;
        var crc = ModbusTempSensor.ComputeCrc16(response[..3]);
        error = (ushort)(response[3] | (response[4] << 8)) == crc
            ? $"Modbus exception code 0x{response[2]:X2}"
            : "Modbus exception reply with a bad CRC";
        return true;
    }

    private static void AppendCrc(byte[] frame, int length)
    {
        var crc = ModbusTempSensor.ComputeCrc16(frame.AsSpan(0, length));
        frame[length] = (byte)(crc & 0xFF);
        frame[length + 1] = (byte)(crc >> 8);
    }

    /// <summary>构造 FC02 读离散输入请求帧（8 字节，读 1 路，CRC 低字节在前）。</summary>
    public static byte[] BuildReadDiscreteInputsFrame(byte slaveId, ushort inputAddress)
    {
        var frame = new byte[8];
        frame[0] = slaveId;
        frame[1] = 0x02;
        frame[2] = (byte)(inputAddress >> 8);
        frame[3] = (byte)(inputAddress & 0xFF);
        frame[4] = 0x00;
        frame[5] = 0x01;
        var crc = ModbusTempSensor.ComputeCrc16(frame.AsSpan(0, 6));
        frame[6] = (byte)(crc & 0xFF);
        frame[7] = (byte)(crc >> 8);
        return frame;
    }

    /// <summary>
    /// 解析 FC02 应答：从站号、功能码、字节数 1、数据 1 字节、CRC，共 6 字节；数据最低位是所读输入的电平。
    /// 功能码 0x82 为异常应答。
    /// </summary>
    public static bool TryParseReadDiscreteInputsResponse(ReadOnlySpan<byte> response, ReadOnlySpan<byte> request, out bool high, out string error)
    {
        high = false;
        error = "";
        if (response.Length >= 5 && response[0] == request[0] && response[1] == 0x82)
        {
            var exCrc = ModbusTempSensor.ComputeCrc16(response[..3]);
            error = (ushort)(response[3] | (response[4] << 8)) == exCrc
                ? $"Modbus exception code 0x{response[2]:X2}"
                : "Modbus exception reply with a bad CRC";
            return false;
        }
        if (response.Length < 6)
        {
            error = response.Length == 0 ? "no reply" : $"short reply ({response.Length} byte(s))";
            return false;
        }
        if (response[0] != request[0] || response[1] != 0x02 || response[2] != 0x01)
        {
            error = "unexpected reply: " + Convert.ToHexString(response[..6]);
            return false;
        }
        var crc = ModbusTempSensor.ComputeCrc16(response[..4]);
        if ((ushort)(response[4] | (response[5] << 8)) != crc)
        {
            error = "reply CRC mismatch: " + Convert.ToHexString(response[..6]);
            return false;
        }
        high = (response[3] & 0x01) != 0;
        return true;
    }

    private static byte[] ReadResponse(SerialPort serial, int timeoutMs)
    {
        var buf = new byte[80];
        var total = 0;
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            var avail = serial.BytesToRead;
            if (avail > 0)
            {
                total += serial.Read(buf, total, Math.Min(avail, buf.Length - total));
                // 异常应答 5 字节；FC01 / FC02 应答 5 + 字节数；FC05 / FC0F 应答 8 字节
                if (total >= 5 && (buf[1] & 0x80) != 0) break;
                if (total >= 8 && buf[1] is 0x05 or 0x0F) break;
                if (total >= 3 && buf[1] is 0x01 or 0x02 && total >= 5 + buf[2]) break;
            }
            else
            {
                Thread.Sleep(10);
            }
        }
        return buf[..total];
    }
}
