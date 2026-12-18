using System.Globalization;
using System.Text.RegularExpressions;

namespace FigKeyTestSuite.Core.Comm.Rsu;

/// <summary>RsuIo.ini 里一个点位的用途，由板卡型号决定。</summary>
public enum RsuIoKind
{
    /// <summary>负载卡（L 卡）通道：接通时切到配置的 LOAD / PWR 组合，断开时 LoadOff。</summary>
    Load,
    /// <summary>DIO45 的 DO 输出：接通时输出有效电平（默认高电平）。</summary>
    Dio,
    /// <summary>PWMO45 输出通道：PWM 步骤按它输出频率 / 占空比。</summary>
    PwmOut,
    /// <summary>PWMI45 采集通道：PWM 步骤输出后从这里回读。</summary>
    PwmIn,
    /// <summary>AI45 模拟量采集通道：Voltage / DMM_DC 步骤从这里读电压，按倍率和偏移换算成工程值。</summary>
    AiIn,
    /// <summary>AO15 模拟量输出通道：Relay 步骤接通 / 断开时输出配置的电压，AO 步骤输出指定电压。</summary>
    AoOut,
}

/// <summary>
/// RsuIo.ini 的一个点位：某个 Module 的脚本信号对应负载卡 / DIO 卡 / PWM 卡（P 卡）/ AI 采集卡的一个通道。
/// </summary>
/// <param name="Card">5U.ini 里的板卡名，如 L2402-1、DIO45-1、PWMO45-1、AI45-1。</param>
/// <param name="Channel">通道号（从 1 开始）。</param>
/// <param name="Mode">负载卡接通时的状态字（只对负载卡有意义）。</param>
/// <param name="ActiveLow">DIO 输出低电平有效：接通时输出低电平、断开时输出高电平（只对 DIO 有意义）。</param>
/// <param name="Gain">AI 倍率：工程值 = 采集电压 × 倍率 + 偏移（只对 AI 有意义，例如分压 1/2.5 时写 2.5）。</param>
/// <param name="Offset">AI 偏移（工程值单位）。</param>
/// <param name="Unit">AI 工程值单位，空为 V。</param>
/// <param name="AoOn">AO 接通电压（Relay 步骤 -T、AO 步骤不写电压时输出），0–10 V。</param>
/// <param name="AoOff">AO 断开电压（Relay 步骤 -F 时输出），0–10 V。</param>
public readonly record struct RsuIoPoint(
    string SignalName,
    int SlotIndex,
    string Card,
    byte Channel,
    RsuIoKind Kind,
    LxiLoadMode Mode = LxiLoadMode.LoadOff,
    bool ActiveLow = false,
    double Gain = 1,
    double Offset = 0,
    string? Unit = null,
    double AoOn = 0,
    double AoOff = 0)
{
    public string CardName => (Card ?? "").Trim();

    /// <summary>AI 工程值单位（没写时为 V）。</summary>
    public string DisplayUnit => string.IsNullOrWhiteSpace(Unit) ? "V" : Unit.Trim();

    /// <summary>AI 采集电压换算成工程值：电压 × 倍率 + 偏移。</summary>
    public double Scale(double rawVolts) => rawVolts * Gain + Offset;

    /// <summary>
    /// RsuIo.ini 写法：<c>L2402-1:CH3=L1NO</c>、<c>DIO45-1:DO5</c>、<c>DIO45-1:DO6=LOW</c>、<c>PWMO45-1:CH1</c>、
    /// <c>AI45-1:CH3</c>、<c>AI45-1:CH3=x2.5+0.1@V</c>（倍率、偏移、单位都可省）。
    /// </summary>
    public override string ToString() => Kind switch
    {
        RsuIoKind.Load => $"{CardName}:CH{Channel}={RsuIoConfig.LoadModeText(Mode)}",
        RsuIoKind.Dio => ActiveLow ? $"{CardName}:DO{Channel}=LOW" : $"{CardName}:DO{Channel}",
        RsuIoKind.AiIn => $"{CardName}:CH{Channel}{RsuIoConfig.AiOptionText(Gain, Offset, Unit)}",
        RsuIoKind.AoOut => $"{CardName}:CH{Channel}{RsuIoConfig.AoOptionText(AoOn, AoOff)}",
        _ => $"{CardName}:CH{Channel}",
    };
}

/// <summary>
/// RsuIo.ini：负载卡（L 卡）、DIO 卡、PWM 卡（P 卡）的脚本信号配置，格式与 Configure.ini 相同（<c>Slot=N</c> 开始一个 Module）。
/// <code>
/// Slot=1
/// BT=L2402-1:CH1=L1NO            ; Relay 步骤 BT-T 把 L2402-1 CH1 切到 LOAD1 + PWR_NO，BT-F 断开
/// ActiveH=DIO45-1:DO1            ; ActiveH-T 输出高电平，ActiveH-F 输出低电平
/// ActiveL=DIO45-1:DO2=LOW        ; 低电平有效：ActiveL-T 输出低电平
/// ICAN=L2402-1:CH5=L1NC,DIO45-1:DO9   ; 一个信号可以同时动几个通道
/// PWM=PWMO45-1:CH1,PWMI45-1:CH1  ; PWM 步骤（命令 200|50）用的输出 / 回读通道；命令 200|50|PWM2 用信号 PWM2
/// Voltage=AI45-1:CH1             ; Voltage / DMM_DC 步骤命令没单独配置 AI 时读这个通道
/// VBAT=AI45-1:CH7=x2.5@V         ; Voltage 步骤命令 VBAT：读 AI45-1 CH7，工程值 = 电压 × 2.5（可再加偏移，如 x2.5+0.1）
/// VREF=AO15-1:CH2=5              ; Relay 步骤 VREF-T 输出 5 V、VREF-F 输出 0 V；AO 步骤命令 VREF|3.3 输出 3.3 V
/// VSENSE=AO15-1:CH3=2.5/0.5,AI45-1:CH9   ; 同名 AO + AI：AO 步骤写了上下限时输出后从 AI 回读判定
/// </code>
/// 矩阵卡点位写在 Configure.ini，不放在这里。脚本信号在两个文件里都有时，Relay 步骤两边一起切换。
/// </summary>
public static class RsuIoConfig
{
    /// <summary>台架配置没有指定 RsuIo.ini 时，新建在 Bench.json 同目录下的文件名。</summary>
    public const string DefaultFileName = "RsuIo.ini";

    /// <summary>PWM 步骤命令里没写信号名时用的信号。</summary>
    public const string DefaultPwmSignal = "PWM";

    /// <summary>Voltage / DMM_DC 步骤的命令在本 Module 没有配置 AI 通道时，再找这个信号。</summary>
    public const string DefaultAiSignal = "Voltage";

    /// <summary>Module 号范围（Slot = 1..6）。</summary>
    public const int MaxSlot = RsuMatrixConfig.MaxSlot;

    private static readonly Regex TokenPattern = new(
        @"^(?<card>[A-Za-z][\w\-#]*):(?:(?:CH|DO)\s*)?(?<ch>\d{1,3})(?:\s*=\s*(?<opt>[A-Za-z0-9_.+\-@%/]+))?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex AiOptionPattern = new(
        @"^(?:[xX](?<g>[+-]?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?))?(?<o>[+-]\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)?(?:@(?<u>[A-Za-z%]{1,8}))?$",
        RegexOptions.CultureInvariant);

    /// <summary>AI 点位的选项文本：<c>=x2.5+0.1@V</c>；倍率 1、偏移 0、单位为空时省略对应部分，全省略时返回空串。</summary>
    public static string AiOptionText(double gain, double offset, string? unit)
    {
        var text = "";
        if (gain != 1) text += "x" + gain.ToString("0.######", CultureInfo.InvariantCulture);
        if (offset != 0) text += (offset > 0 ? "+" : "") + offset.ToString("0.######", CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(unit)) text += "@" + unit.Trim();
        return text.Length == 0 ? "" : "=" + text;
    }

    /// <summary>AO15 输出电压范围上限（V）。</summary>
    public const double AoMaxVolts = 10;

    private static readonly Regex AoOptionPattern = new(@"^(?<on>\d+(?:\.\d+)?)(?:/(?<off>\d+(?:\.\d+)?))?$", RegexOptions.CultureInvariant);

    /// <summary>AO 点位的选项文本：<c>=5</c>（接通 5 V、断开 0 V）、<c>=5/0.5</c>；都为 0 时返回空串。</summary>
    public static string AoOptionText(double on, double off)
    {
        if (on == 0 && off == 0) return "";
        var text = "=" + on.ToString("0.###", CultureInfo.InvariantCulture);
        if (off != 0) text += "/" + off.ToString("0.###", CultureInfo.InvariantCulture);
        return text;
    }

    /// <summary>解析 AO 选项（不含等号）：<c>5</c>、<c>5/0.5</c>；空串为接通、断开都 0 V。</summary>
    public static bool TryParseAoOption(string? text, out double on, out double off)
    {
        on = 0;
        off = 0;
        var opt = (text ?? "").Trim();
        if (opt.Length == 0) return true;
        var m = AoOptionPattern.Match(opt);
        if (!m.Success || !double.TryParse(m.Groups["on"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out on)) return false;
        return !m.Groups["off"].Success || double.TryParse(m.Groups["off"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out off);
    }

    /// <summary>解析 AI 选项（不含等号）：<c>x2.5</c>、<c>x2.5+0.1</c>、<c>-0.2</c>、<c>x10@A</c>、<c>@mA</c>。</summary>
    public static bool TryParseAiOption(string? text, out double gain, out double offset, out string? unit)
    {
        gain = 1;
        offset = 0;
        unit = null;
        var opt = (text ?? "").Trim();
        if (opt.Length == 0) return true;
        var m = AiOptionPattern.Match(opt);
        if (!m.Success) return false;
        if (m.Groups["g"].Success && !double.TryParse(m.Groups["g"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out gain)) return false;
        if (m.Groups["o"].Success && !double.TryParse(m.Groups["o"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out offset)) return false;
        if (m.Groups["u"].Success) unit = m.Groups["u"].Value;
        return true;
    }

    /// <summary>负载卡状态字的简写：L1NC = LOAD1 + PWR_NC，L1NO = LOAD1 + PWR_NO，L2NC、L2NO 同理。</summary>
    public static string LoadModeText(LxiLoadMode mode) => mode switch
    {
        LxiLoadMode.Load1OnPwrNc => "L1NC",
        LxiLoadMode.Load1OnPwrNo => "L1NO",
        LxiLoadMode.Load2OnPwrNc => "L2NC",
        LxiLoadMode.Load2OnPwrNo => "L2NO",
        _ => "OFF",
    };

    public static bool TryParseLoadMode(string? text, out LxiLoadMode mode)
    {
        mode = (text ?? "").Trim().ToUpperInvariant() switch
        {
            "L1NC" or "LOAD1NC" or "LOAD1ONPWRNC" or "0X10" or "10" => LxiLoadMode.Load1OnPwrNc,
            "L1NO" or "LOAD1NO" or "LOAD1ONPWRNO" or "0X11" or "11" => LxiLoadMode.Load1OnPwrNo,
            "L2NC" or "LOAD2NC" or "LOAD2ONPWRNC" or "0X20" or "20" => LxiLoadMode.Load2OnPwrNc,
            "L2NO" or "LOAD2NO" or "LOAD2ONPWRNO" or "0X21" or "21" => LxiLoadMode.Load2OnPwrNo,
            _ => LxiLoadMode.LoadOff,
        };
        return mode != LxiLoadMode.LoadOff;
    }

    /// <summary>板卡型号对应的点位用途；矩阵卡、AO 卡等不能写在 RsuIo.ini 里，返回 null。</summary>
    public static RsuIoKind? KindOf(LxiCardType type) => RsuCardCatalog.Find(type)?.Kind switch
    {
        RsuCardKind.Load => RsuIoKind.Load,
        RsuCardKind.DigitalIo => RsuIoKind.Dio,
        RsuCardKind.PwmOutput => RsuIoKind.PwmOut,
        RsuCardKind.PwmInput => RsuIoKind.PwmIn,
        RsuCardKind.AnalogInput => RsuIoKind.AiIn,
        RsuCardKind.AnalogOutput => RsuIoKind.AoOut,
        _ => null,
    };

    /// <summary>
    /// 解析一个点位（如 <c>L2402-1:CH3=L1NO</c>、<c>DIO45-1:DO5=LOW</c>、<c>PWMI45-1:CH2</c>、<c>AI45-1:CH3=x2.5@V</c>）。
    /// 板卡名必须是负载卡 / DIO45 / PWMO45 / PWMI45 / AI45；不做通道范围检查（见 <see cref="Validate"/>）。
    /// 负载卡不写状态时取该卡第一个接通状态。
    /// </summary>
    public static bool TryParseToken(string token, string signal, int slot, out RsuIoPoint point, out string? error)
    {
        point = default;
        error = null;
        var m = TokenPattern.Match((token ?? "").Trim());
        if (!m.Success || !byte.TryParse(m.Groups["ch"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ch))
        {
            error = $"'{token}' is not CARD:CHn[=option]";
            return false;
        }
        var card = m.Groups["card"].Value;
        if (!RsuCardCatalog.TryParseCardName(card, out var type) || KindOf(type) is not { } kind)
        {
            error = $"{card} is not a load / DIO45 / PWMO45 / PWMI45 / AI45 / AO15 card";
            return false;
        }
        var opt = m.Groups["opt"].Success ? m.Groups["opt"].Value : "";
        var mode = LxiLoadMode.LoadOff;
        var activeLow = false;
        double gain = 1, offset = 0, aoOn = 0, aoOff = 0;
        string? unit = null;
        switch (kind)
        {
            case RsuIoKind.Load:
                if (opt.Length == 0)
                    mode = RsuCardCatalog.Find(type)!.LoadModes.FirstOrDefault(x => x != LxiLoadMode.LoadOff);
                else if (!TryParseLoadMode(opt, out mode))
                {
                    error = $"'{opt}' is not a load mode (L1NC / L1NO / L2NC / L2NO)";
                    return false;
                }
                break;
            case RsuIoKind.Dio:
                if (opt.Equals("LOW", StringComparison.OrdinalIgnoreCase) || opt.Equals("L", StringComparison.OrdinalIgnoreCase) || opt == "0")
                    activeLow = true;
                else if (opt.Length > 0 && !opt.Equals("HIGH", StringComparison.OrdinalIgnoreCase) && !opt.Equals("H", StringComparison.OrdinalIgnoreCase) && opt != "1")
                {
                    error = $"'{opt}' is not a DIO level (HIGH / LOW)";
                    return false;
                }
                break;
            case RsuIoKind.AiIn:
                if (!TryParseAiOption(opt, out gain, out offset, out unit))
                {
                    error = $"'{opt}' is not an AI option (x<gain>[+/-<offset>][@<unit>], e.g. x2.5+0.1@V)";
                    return false;
                }
                break;
            case RsuIoKind.AoOut:
                if (!TryParseAoOption(opt, out aoOn, out aoOff))
                {
                    error = $"'{opt}' is not an AO option (<on volts>[/<off volts>], e.g. 5 or 5/0.5)";
                    return false;
                }
                break;
            default:
                if (opt.Length > 0)
                {
                    error = $"PWM channel '{token}' takes no option";
                    return false;
                }
                break;
        }
        point = new RsuIoPoint(signal, slot, card, ch, kind, mode, activeLow, gain, offset, unit, aoOn, aoOff);
        return true;
    }

    /// <summary>把一行的点位文本（逗号 / 空格分隔，行尾 ; 或 # 后为注释）拆成点位；有一个不合法就抛出。</summary>
    public static List<RsuIoPoint> ParseTokens(string text, string signal, int slot)
    {
        var body = text ?? "";
        var comment = body.IndexOfAny([';', '#']);
        if (comment >= 0) body = body[..comment];
        var points = new List<RsuIoPoint>();
        foreach (var token in body.Trim().Trim('"').Split([',', ' ', '\t', '|'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryParseToken(token, signal, slot, out var p, out var error))
                throw new InvalidDataException($"Invalid RSU IO point for slot {slot}, '{signal}': {error}");
            points.Add(p);
        }
        return points;
    }

    /// <summary>解析 RsuIo.ini 全文并校验；有错抛 <see cref="InvalidDataException"/>。</summary>
    public static List<RsuIoPoint> Parse(IEnumerable<string> lines)
    {
        var points = new List<RsuIoPoint>();
        var seen = new HashSet<(int, string)>();
        var currentSlot = 0;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#') || line.StartsWith('/') || line.StartsWith('[')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            if (key.Equals("Slot", StringComparison.OrdinalIgnoreCase))
            {
                currentSlot = int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot) ? slot : 0;
                continue;
            }
            if (currentSlot is < 1 or > MaxSlot) continue;
            var parsed = ParseTokens(val, key, currentSlot);
            if (parsed.Count == 0) continue;
            if (!seen.Add((currentSlot, key.ToUpperInvariant())))
                throw new InvalidDataException($"Ambiguous RSU IO mapping for slot {currentSlot}, '{key}'");
            points.AddRange(parsed);
        }
        var errors = Validate(points);
        if (errors.Count > 0) throw new InvalidDataException(string.Join("; ", errors));
        return points;
    }

    /// <summary>
    /// 校验：Module 1..6、信号名不为空、板卡是负载卡 / DIO45 / PWMO45 / PWMI45 / AI45、通道在该卡范围内、负载状态是该卡支持的；
    /// 同一信号不能两次用同一张卡的同一通道；PWM 通道不能和其他点位混在一个信号里，一个 PWM 信号最多一个输出和一个回读通道、必须有输出；
    /// 一个信号最多一个 AI 通道（可以和负载 / DIO 同名：Relay 切换、Voltage 读数），AI 倍率不能为 0，倍率 / 偏移必须是有限数。
    /// 返回错误说明（英文，进日志）。
    /// </summary>
    public static List<string> Validate(IEnumerable<RsuIoPoint> points)
    {
        var errors = new List<string>();
        foreach (var group in points.GroupBy(p => (p.SlotIndex, Signal: (p.SignalName ?? "").Trim().ToUpperInvariant())))
        {
            var first = group.First();
            var label = $"slot {first.SlotIndex}, '{first.SignalName}'";
            if (first.SlotIndex is < 1 or > MaxSlot) errors.Add($"Invalid module for {label}: must be 1-{MaxSlot}");
            if (string.IsNullOrWhiteSpace(first.SignalName)) errors.Add($"Empty signal name in slot {first.SlotIndex}");
            var used = new HashSet<(string, byte)>();
            foreach (var p in group)
            {
                if (!RsuCardCatalog.TryParseCardName(p.CardName, out var type) || KindOf(type) != p.Kind || RsuCardCatalog.Find(type) is not { } spec)
                {
                    errors.Add($"Invalid RSU IO point for {label}: {p.CardName} does not match {p.Kind}");
                    continue;
                }
                if (p.Channel < 1 || p.Channel > spec.Channels)
                    errors.Add($"Invalid RSU IO point for {label}: {p} (channel 1-{spec.Channels})");
                if (p.Kind == RsuIoKind.Load && (p.Mode == LxiLoadMode.LoadOff || !spec.LoadModes.Contains(p.Mode)))
                    errors.Add($"Invalid RSU IO point for {label}: {spec.Model} does not support {LoadModeText(p.Mode)}");
                if (p.Kind == RsuIoKind.AiIn)
                {
                    if (!double.IsFinite(p.Gain) || p.Gain == 0 || Math.Abs(p.Gain) > 10_000)
                        errors.Add($"Invalid AI gain for {label}: {p.Gain} (must be non-zero, |gain| <= 10000)");
                    if (!double.IsFinite(p.Offset) || Math.Abs(p.Offset) > 1_000_000)
                        errors.Add($"Invalid AI offset for {label}: {p.Offset}");
                    if (p.Unit is { } u && (u.Trim().Length > 8 || u.Trim().Any(c => !(char.IsAsciiLetter(c) || c == '%'))))
                        errors.Add($"Invalid AI unit for {label}: '{u}' (letters or %, up to 8)");
                }
                if (p.Kind == RsuIoKind.AoOut &&
                    (!double.IsFinite(p.AoOn) || !double.IsFinite(p.AoOff) || p.AoOn is < 0 or > AoMaxVolts || p.AoOff is < 0 or > AoMaxVolts))
                    errors.Add($"Invalid AO voltage for {label}: {p} (0-{AoMaxVolts} V)");
                if (!used.Add((p.CardName.ToUpperInvariant(), p.Channel)))
                    errors.Add($"RSU IO point conflict for {label}: {p.CardName} CH{p.Channel} is used twice");
            }
            if (group.Count(p => p.Kind == RsuIoKind.AiIn) > 1)
                errors.Add($"Signal {label} has more than one AI45 channel");
            var pwm = group.Where(p => p.Kind is RsuIoKind.PwmOut or RsuIoKind.PwmIn).ToList();
            if (pwm.Count > 0)
            {
                if (pwm.Count != group.Count())
                    errors.Add($"PWM channels for {label} cannot be mixed with load / DIO / AI / AO points");
                if (pwm.Count(p => p.Kind == RsuIoKind.PwmOut) != 1)
                    errors.Add($"PWM signal {label} needs exactly one PWMO45 output channel");
                if (pwm.Count(p => p.Kind == RsuIoKind.PwmIn) > 1)
                    errors.Add($"PWM signal {label} has more than one PWMI45 readback channel");
            }
        }
        return errors;
    }

    /// <summary>生成 RsuIo.ini 文本（按 Module、信号名排序；同一信号多个点位用逗号连接）。</summary>
    public static string Format(IEnumerable<RsuIoPoint> points, DateTime stamp)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("; RsuIo.ini - RSU load (L) / DIO / PWM (P) / AI / AO card signal map: Signal = Card:CHn[=L1NC|L1NO|L2NC|L2NO], Card:DOn[=LOW], PWMO45-x:CHn[,PWMI45-x:CHn], AI45-x:CHn[=x<gain>+<offset>@<unit>], AO15-x:CHn[=<on V>/<off V>]\r\n");
        sb.Append($"; Written by FigKey Test Suite card IO configuration at {stamp:yyyy-MM-dd HH:mm:ss}\r\n");
        foreach (var slot in points.GroupBy(p => p.SlotIndex).OrderBy(g => g.Key))
        {
            sb.Append($"Slot={slot.Key}\r\n");
            foreach (var sig in slot.GroupBy(p => p.SignalName.Trim(), StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                sb.Append($"{sig.Key}={string.Join(",", sig.OrderBy(p => p.Kind).Select(p => p.ToString()))}\r\n");
        }
        return sb.ToString();
    }

    /// <summary>写入 RsuIo.ini（先校验）；已存在时先备份为 <c>.bak-时间戳</c>，返回备份路径（没有旧文件时为 null）。</summary>
    public static string? Write(string path, IEnumerable<RsuIoPoint> points, DateTime stamp)
    {
        var list = points.ToList();
        var errors = Validate(list);
        if (errors.Count > 0) throw new InvalidDataException(string.Join("; ", errors));
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string? backup = null;
        if (File.Exists(full))
        {
            backup = $"{full}.bak-{stamp:yyyyMMddHHmmss}";
            File.Copy(full, backup, overwrite: true);
        }
        var tmp = full + ".tmp";
        File.WriteAllText(tmp, Format(list, stamp), new System.Text.UTF8Encoding(false));
        File.Move(tmp, full, overwrite: true);
        return backup;
    }

    /// <summary>
    /// 示例配置（与仿真里内置的逻辑点位一致）：每个 Module 的 ActiveH / ActiveL 用 DIO45-1 的 DO(2m-1) / DO(2m)，
    /// BT 用 L2402-1 CHm（LOAD1 + PWR_NO），ETH0 / ETH1 用 L2402-1 CH13 / CH14，PWM 用 PWMO45-1 / PWMI45-1 的 CHm，
    /// Voltage 用 AI45-1 的 CHm（倍率 1，与没配置时 Voltage 步骤读的通道相同），VREF 用 AO15-1 的 CHm（接通 5 V）。只是起点，按台架实际接线修改后再保存。
    /// </summary>
    public static List<RsuIoPoint> Example(int modules = MaxSlot)
    {
        var points = new List<RsuIoPoint>();
        for (var slot = 1; slot <= Math.Clamp(modules, 1, MaxSlot); slot++)
        {
            points.Add(new RsuIoPoint("ActiveH", slot, "DIO45-1", (byte)(slot * 2 - 1), RsuIoKind.Dio));
            points.Add(new RsuIoPoint("ActiveL", slot, "DIO45-1", (byte)(slot * 2), RsuIoKind.Dio));
            points.Add(new RsuIoPoint("BT", slot, "L2402-1", (byte)slot, RsuIoKind.Load, LxiLoadMode.Load1OnPwrNo));
            points.Add(new RsuIoPoint("ETH0", slot, "L2402-1", 13, RsuIoKind.Load, LxiLoadMode.Load1OnPwrNo));
            points.Add(new RsuIoPoint("ETH1", slot, "L2402-1", 14, RsuIoKind.Load, LxiLoadMode.Load1OnPwrNo));
            points.Add(new RsuIoPoint(DefaultPwmSignal, slot, "PWMO45-1", (byte)slot, RsuIoKind.PwmOut));
            points.Add(new RsuIoPoint(DefaultPwmSignal, slot, "PWMI45-1", (byte)slot, RsuIoKind.PwmIn));
            points.Add(new RsuIoPoint(DefaultAiSignal, slot, "AI45-1", (byte)slot, RsuIoKind.AiIn));
            points.Add(new RsuIoPoint("VREF", slot, "AO15-1", (byte)slot, RsuIoKind.AoOut, AoOn: 5));
        }
        return points;
    }
}
