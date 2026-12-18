namespace FigKeyTestSuite.Core.Comm.Rsu;

/// <summary>RSU 机箱板卡的大类，决定可视化界面用哪种控制面板。</summary>
public enum RsuCardKind
{
    Unknown,
    /// <summary>矩阵切换卡（通道 × 总线交叉点）。</summary>
    Matrix,
    /// <summary>负载切换卡（每通道 LOAD1 / LOAD2 与 PWR_NC / PWR_NO 组合）。</summary>
    Load,
    /// <summary>数字输入 / 输出卡。</summary>
    DigitalIo,
    /// <summary>PWM 采集卡。</summary>
    PwmInput,
    /// <summary>PWM 输出卡。</summary>
    PwmOutput,
    /// <summary>模拟量采集卡。</summary>
    AnalogInput,
    /// <summary>模拟量输出卡。</summary>
    AnalogOutput,
}

/// <summary>板卡规格：型号、类别、通道数、总线数、允许的负载状态字。</summary>
public sealed record RsuCardSpec(
    LxiCardType Type,
    string Model,
    RsuCardKind Kind,
    int Channels,
    int Buses,
    IReadOnlyList<LxiLoadMode> LoadModes,
    double? RatedCurrentA = null,
    bool HasBusResistor = false)
{
    public bool IsRelayCard => Kind is RsuCardKind.Matrix or RsuCardKind.Load;
}

/// <summary>LXI RSU 机箱支持的板卡目录（与 <see cref="LxiRsuClient"/> 和 FigKey RSU 步骤的校验规则一致）。</summary>
public static class RsuCardCatalog
{
    private static readonly LxiLoadMode[] NoLoadModes = [];

    public static IReadOnlyList<RsuCardSpec> All { get; } =
    [
        new(LxiCardType.M32X4, "M32X4", RsuCardKind.Matrix, 32, 4, NoLoadModes, HasBusResistor: true),
        new(LxiCardType.M48X2, "M48X2", RsuCardKind.Matrix, 48, 2, NoLoadModes),
        new(LxiCardType.L2402, "L2402", RsuCardKind.Load, 24, 0,
            [LxiLoadMode.LoadOff, LxiLoadMode.Load1OnPwrNc, LxiLoadMode.Load1OnPwrNo, LxiLoadMode.Load2OnPwrNc, LxiLoadMode.Load2OnPwrNo], 2),
        new(LxiCardType.L1606, "L1606", RsuCardKind.Load, 16, 0,
            [LxiLoadMode.LoadOff, LxiLoadMode.Load1OnPwrNc, LxiLoadMode.Load1OnPwrNo], 6),
        new(LxiCardType.L0812, "L0812", RsuCardKind.Load, 8, 0,
            [LxiLoadMode.LoadOff, LxiLoadMode.Load1OnPwrNc, LxiLoadMode.Load1OnPwrNo], 12),
        new(LxiCardType.L0430, "L0430", RsuCardKind.Load, 4, 0,
            [LxiLoadMode.LoadOff, LxiLoadMode.Load1OnPwrNc], 30),
        new(LxiCardType.DIO45, "DIO45", RsuCardKind.DigitalIo, 45, 0, NoLoadModes),
        new(LxiCardType.PWMI45, "PWMI45", RsuCardKind.PwmInput, 45, 0, NoLoadModes),
        new(LxiCardType.PWMO45, "PWMO45", RsuCardKind.PwmOutput, 45, 0, NoLoadModes),
        new(LxiCardType.AI45, "AI45", RsuCardKind.AnalogInput, 45, 0, NoLoadModes),
        new(LxiCardType.AO15, "AO15", RsuCardKind.AnalogOutput, 15, 0, NoLoadModes),
    ];

    public static RsuCardSpec? Find(LxiCardType type) => All.FirstOrDefault(s => s.Type == type);

    public static string ModelName(LxiCardType type) => Find(type)?.Model ?? $"0x{(byte)type:X2}";

    /// <summary>
    /// 从 5U.ini 里的板卡名推断板卡类型，例如 <c>M32X4-1</c>、<c>l2402_2</c>、<c>DIO45</c>。
    /// 名称必须以字母开头，取第一个 '-'、'_'、空格或 '#' 之前的部分与型号比较（不区分大小写）。
    /// </summary>
    public static bool TryParseCardName(string? name, out LxiCardType type)
    {
        type = default;
        var text = (name ?? "").Trim();
        if (text.Length == 0 || !char.IsLetter(text[0])) return false;
        var end = text.IndexOfAny(['-', '_', ' ', '#']);
        var model = end < 0 ? text : text[..end];
        var spec = All.FirstOrDefault(s => s.Model.Equals(model, StringComparison.OrdinalIgnoreCase));
        if (spec is null) return false;
        type = spec.Type;
        return true;
    }
}

/// <summary>机箱槽位的配置 / 扫描核对状态。</summary>
public enum RsuSlotState
{
    /// <summary>既没有配置也没有扫描到板卡。</summary>
    Empty,
    /// <summary>只在 5U.ini 里配置了，还没扫描。</summary>
    Configured,
    /// <summary>配置和扫描结果一致。</summary>
    Confirmed,
    /// <summary>扫描到了，但 5U.ini 里没有配置。</summary>
    Detected,
    /// <summary>配置了，但扫描时没有应答。</summary>
    Missing,
    /// <summary>配置的型号和扫描到的不一致，或同一槽位配置了多个板卡。</summary>
    Mismatch,
}

/// <summary>机箱一个槽位的显示信息。</summary>
public sealed record RsuSlotInfo(
    byte Position,
    string? ConfiguredName,
    LxiCardType? ConfiguredType,
    LxiDiscoveredCard? Detected,
    string IpAddress,
    RsuSlotState State)
{
    public LxiCardType? DetectedType => Detected?.CardType;

    /// <summary>控制时使用的板卡类型：扫描结果优先，其次是配置。</summary>
    public LxiCardType? EffectiveType => DetectedType ?? ConfiguredType;

    public RsuCardSpec? Spec => EffectiveType is { } t ? RsuCardCatalog.Find(t) : null;

    public bool IsEmpty => State == RsuSlotState.Empty;
}

/// <summary>把 5U.ini 槽位映射与广播扫描结果合成机箱槽位视图。</summary>
public static class RsuChassisLayout
{
    /// <summary>机箱至少显示的槽位数（0..7）。</summary>
    public const int DefaultMinSlots = 8;

    /// <summary>LXI 板卡槽位号上限（IP 末段 1..31，槽位 0 对应 .200）。</summary>
    public const int MaxContiguousPosition = 31;

    /// <summary>Configure.ini 矩阵信号固定落在这张矩阵卡上（与 <see cref="LxiRsuClient.ExecuteNamedSwitchAsync"/> 一致）。</summary>
    public const string PrimaryMatrixCardName = "M32X4-1";

    /// <param name="configured">板卡名 → 槽位号（5U.ini）。</param>
    /// <param name="detected">广播扫描结果；null 表示还没扫描过。</param>
    /// <param name="ipOf">槽位号 → 板卡 IP。</param>
    public static IReadOnlyList<RsuSlotInfo> Build(
        IReadOnlyDictionary<string, byte> configured,
        IReadOnlyList<LxiDiscoveredCard>? detected,
        Func<byte, string> ipOf,
        int minSlots = DefaultMinSlots)
    {
        var namesByPos = configured
            .GroupBy(kv => kv.Value)
            .ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList());
        var detectedByPos = new Dictionary<byte, LxiDiscoveredCard>();
        foreach (var card in detected ?? [])
            detectedByPos.TryAdd(card.Position, card);

        var used = namesByPos.Keys.Concat(detectedByPos.Keys).ToList();
        var contiguousEnd = Math.Max(Math.Clamp(minSlots, 0, MaxContiguousPosition + 1) - 1,
            used.Where(p => p <= MaxContiguousPosition).Select(p => (int)p).DefaultIfEmpty(-1).Max());
        var positions = new SortedSet<byte>(used);
        for (var p = 0; p <= contiguousEnd; p++) positions.Add((byte)p);

        var slots = new List<RsuSlotInfo>(positions.Count);
        foreach (var pos in positions)
        {
            namesByPos.TryGetValue(pos, out var names);
            detectedByPos.TryGetValue(pos, out var card);
            var hasCard = detectedByPos.ContainsKey(pos);

            LxiCardType? configuredType = null;
            var conflict = false;
            if (names is not null)
            {
                foreach (var name in names)
                {
                    if (!RsuCardCatalog.TryParseCardName(name, out var t)) continue;
                    if (configuredType is null) configuredType = t;
                    else if (configuredType != t) conflict = true;
                }
                if (names.Count > 1) conflict = true;
            }

            var state = (names is not null, hasCard) switch
            {
                (false, false) => RsuSlotState.Empty,
                (false, true) => RsuSlotState.Detected,
                (true, false) => conflict ? RsuSlotState.Mismatch : detected is null ? RsuSlotState.Configured : RsuSlotState.Missing,
                (true, true) => conflict || configuredType != card.CardType ? RsuSlotState.Mismatch : RsuSlotState.Confirmed,
            };
            slots.Add(new RsuSlotInfo(
                pos,
                names is null ? null : string.Join(" / ", names),
                configuredType,
                hasCard ? card : null,
                hasCard && !string.IsNullOrWhiteSpace(card.IpAddress) ? card.IpAddress : ipOf(pos),
                state));
        }
        return slots;
    }

    /// <summary>该槽位是否承载 Configure.ini 信号映射的主矩阵卡。</summary>
    public static bool IsPrimaryMatrixSlot(RsuSlotInfo slot) =>
        slot.EffectiveType == LxiCardType.M32X4 &&
        (slot.ConfiguredName ?? "").Split('/', StringSplitOptions.TrimEntries)
            .Any(n => n.Equals(PrimaryMatrixCardName, StringComparison.OrdinalIgnoreCase));
}

/// <summary>工位对 FKVCI CAN / LIN 通道的使用（来自台架配置和工程的工位绑定）。</summary>
/// <param name="StationIndex">工位索引（0 起）。</param>
/// <param name="Role">用途，如 CAN1、CAN2、LIN。</param>
public sealed record VciChannelUse(int StationIndex, string Role, bool IsLin, int Channel);

/// <summary>机箱里的一张 FKVCI CAN / LIN 卡（设备索引 0..15 对应 192.168.201.130..145）。</summary>
public sealed record VciCardInfo(
    int DeviceIndex,
    string IpAddress,
    int CanChannels,
    int LinChannels,
    RsuSlotState State,
    IReadOnlyList<VciChannelUse> Uses)
{
    /// <summary>板卡型号（机箱面板上显示）。</summary>
    public string Model => VciChassisLayout.CardModel;

    public IEnumerable<VciChannelUse> CanUses(int channel) => Uses.Where(u => !u.IsLin && u.Channel == channel);
    public IEnumerable<VciChannelUse> LinUses(int channel) => Uses.Where(u => u.IsLin && u.Channel == channel);

    /// <summary>工位绑定里超出本卡通道数的引用（例如 FKVCI:0:7，而卡只有 6 路 CAN），界面上提示配置有误。</summary>
    public IReadOnlyList<VciChannelUse> OutOfRange => Uses.Where(u => u.Channel >= (u.IsLin ? LinChannels : CanChannels)).ToList();
}

/// <summary>把工位绑定里引用的 FKVCI 设备和扫描到的设备合成 CAN / LIN 卡列表。</summary>
public static class VciChassisLayout
{
    /// <summary>机箱里 CAN / LIN 卡的型号。</summary>
    public const string CardModel = "FKVCI";

    /// <summary>每张 CAN / LIN 卡 6 路 CAN（CAN FD）。</summary>
    public const int CardCanChannels = 6;

    /// <summary>每张 CAN / LIN 卡 6 路 LIN。</summary>
    public const int CardLinChannels = 6;

    /// <param name="bindings">（工位索引，用途，通道名）。用途以 LIN 开头的算 LIN 通道，其余算 CAN。</param>
    /// <param name="scanned">扫描到的设备索引；null 表示还没扫描。</param>
    /// <param name="linChannelCount">按设备查 LIN 通道数；返回 0 或负数时按每卡 6 路。</param>
    public static IReadOnlyList<VciCardInfo> Build(
        IEnumerable<(int StationIndex, string Role, string Channel)> bindings,
        IReadOnlyCollection<int>? scanned,
        Func<int, int>? linChannelCount = null)
    {
        var uses = new Dictionary<int, List<VciChannelUse>>();
        foreach (var (station, role, channel) in bindings)
        {
            var name = (channel ?? "").Trim();
            if (!Fengke.FkVciCanAdapter.IsFkChannel(name)) continue;
            int device, ch;
            try { (device, ch, _) = Fengke.FkVciCanAdapter.ParseChannel(name); }
            catch (ArgumentException) { continue; }
            var isLin = (role ?? "").StartsWith("LIN", StringComparison.OrdinalIgnoreCase);
            if (!uses.TryGetValue(device, out var list)) uses[device] = list = [];
            var use = new VciChannelUse(station, role ?? "", isLin, ch);
            if (!list.Contains(use)) list.Add(use);
        }

        var devices = new SortedSet<int>(uses.Keys);
        foreach (var d in scanned ?? []) if (d is >= 0 and < 16) devices.Add(d);

        var cards = new List<VciCardInfo>();
        foreach (var device in devices)
        {
            var referenced = uses.TryGetValue(device, out var list);
            var found = scanned?.Contains(device);
            var state = (referenced, found) switch
            {
                (true, null) => RsuSlotState.Configured,
                (true, true) => RsuSlotState.Confirmed,
                (true, false) => RsuSlotState.Missing,
                _ => RsuSlotState.Detected,
            };
            var queried = linChannelCount?.Invoke(device) ?? 0;
            var lin = queried > 0 ? queried : CardLinChannels;
            cards.Add(new VciCardInfo(device, Fengke.FkVciCanAdapter.DeviceIps[device], CardCanChannels, lin, state,
                (IReadOnlyList<VciChannelUse>?)list?.OrderBy(u => u.IsLin).ThenBy(u => u.Channel).ThenBy(u => u.StationIndex).ToList() ?? []));
        }
        return cards;
    }
}

/// <summary>5U.ini 板卡槽位映射：把扫描到的板卡并入配置并写文件。</summary>
public static class RsuCardMap
{
    /// <summary>台架配置没有指定 5U.ini 时，新建在 Bench.json 同目录下的文件名。</summary>
    public const string DefaultFileName = "5U.ini";

    public sealed record MergeResult(IReadOnlyDictionary<string, byte> Map, IReadOnlyList<string> Added, IReadOnlyList<string> Conflicts);

    /// <summary>
    /// 把扫描结果并入已有映射：已有条目全部保留；没有配置的槽位按「型号-序号」新增（序号取该型号未用过的最小值）；
    /// 配置型号和扫描不一致的槽位不改，只列入冲突，由人工确认。未识别型号的板卡跳过。
    /// </summary>
    public static MergeResult MergeDetected(IReadOnlyDictionary<string, byte> configured, IReadOnlyList<LxiDiscoveredCard> detected)
    {
        var map = new Dictionary<string, byte>(configured, StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        var conflicts = new List<string>();
        foreach (var card in detected.GroupBy(c => c.Position).Select(g => g.First()).OrderBy(c => c.Position))
        {
            var spec = RsuCardCatalog.Find(card.CardType);
            var atSlot = configured.Where(kv => kv.Value == card.Position).Select(kv => kv.Key).ToList();
            if (atSlot.Count > 0)
            {
                var same = atSlot.Any(n => RsuCardCatalog.TryParseCardName(n, out var t) && t == card.CardType);
                if (!same)
                    conflicts.Add($"{card.Position}: {string.Join(" / ", atSlot)} ≠ {RsuCardCatalog.ModelName(card.CardType)}");
                continue;
            }
            if (spec is null) continue;
            var n = 1;
            while (map.ContainsKey($"{spec.Model}-{n}")) n++;
            var name = $"{spec.Model}-{n}";
            map[name] = card.Position;
            added.Add($"{name}={card.Position}");
        }
        return new MergeResult(map, added, conflicts);
    }

    /// <summary>生成 5U.ini 文本（LoadCardPositionsFromIni 可直接读回）。</summary>
    public static string Format(IReadOnlyDictionary<string, byte> map, DateTime stamp)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("; 5U.ini - RSU chassis card slot map (CardName = Position)\r\n");
        sb.Append($"; Written by FigKey Test Suite RSU chassis view at {stamp:yyyy-MM-dd HH:mm:ss}\r\n");
        sb.Append("[Card]\r\n");
        foreach (var (name, pos) in map.OrderBy(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append($"{name}={pos}\r\n");
        return sb.ToString();
    }

    /// <summary>写入 5U.ini；文件已存在时先复制一份 <c>.bak-时间戳</c>，返回备份路径（没有旧文件时为 null）。</summary>
    public static string? Write(string path, IReadOnlyDictionary<string, byte> map, DateTime stamp)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string? backup = null;
        if (File.Exists(full))
        {
            backup = $"{full}.bak-{stamp:yyyyMMddHHmmss}";
            File.Copy(full, backup, overwrite: true);
        }
        var tmp = full + ".tmp";
        File.WriteAllText(tmp, Format(map, stamp), new System.Text.UTF8Encoding(false));
        File.Move(tmp, full, overwrite: true);
        return backup;
    }

    /// <summary>台架配置里的 5U.ini 路径（相对路径相对 Bench.json）；未配置时返回 Bench.json 同目录下的 5U.ini。</summary>
    public static (string FullPath, bool AlreadyConfigured) ResolvePath(string? configuredPath, string benchFilePath) =>
        ResolvePath(configuredPath, benchFilePath, DefaultFileName);

    /// <summary>台架配置里的 RSU 映射文件路径（相对路径相对 Bench.json）；未配置时返回 Bench.json 同目录下的 <paramref name="defaultFileName"/>。</summary>
    public static (string FullPath, bool AlreadyConfigured) ResolvePath(string? configuredPath, string benchFilePath, string defaultFileName)
    {
        var benchDir = Path.GetDirectoryName(Path.GetFullPath(benchFilePath))!;
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var p = configuredPath.Trim();
            return (Path.IsPathRooted(p) ? p : Path.Combine(benchDir, p), true);
        }
        return (Path.Combine(benchDir, defaultFileName), false);
    }

    /// <summary>
    /// 在 Bench.json 里把 <c>rsu.cardMapIniPath</c> 设为 <paramref name="value"/>，其余内容原样保留（会重新缩进）。
    /// 写入前复制一份 <c>.bak-时间戳</c>，返回备份路径。
    /// </summary>
    public static string SetBenchCardMapPath(string benchFilePath, string value, DateTime stamp) =>
        SetBenchRsuPath(benchFilePath, "cardMapIniPath", value, stamp);

    /// <summary>在 Bench.json 的 <c>rsu</c> 节里设置一个路径字段（如 cardMapIniPath、matrixIniPath），其余内容保留；先备份，返回备份路径。</summary>
    public static string SetBenchRsuPath(string benchFilePath, string field, string value, DateTime stamp)
    {
        var text = File.ReadAllText(benchFilePath);
        var root = System.Text.Json.Nodes.JsonNode.Parse(text, documentOptions: new System.Text.Json.JsonDocumentOptions
        {
            CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) as System.Text.Json.Nodes.JsonObject ?? throw new InvalidDataException($"Bench configuration is not a JSON object: {benchFilePath}");
        var rsuKey = root.Select(kv => kv.Key).FirstOrDefault(k => k.Equals("rsu", StringComparison.OrdinalIgnoreCase)) ?? "rsu";
        if (root[rsuKey] is not System.Text.Json.Nodes.JsonObject rsu)
            root[rsuKey] = rsu = new System.Text.Json.Nodes.JsonObject();
        var pathKey = rsu.Select(kv => kv.Key).FirstOrDefault(k => k.Equals(field, StringComparison.OrdinalIgnoreCase)) ?? field;
        rsu[pathKey] = value;
        var backup = $"{benchFilePath}.bak-{stamp:yyyyMMddHHmmss}";
        File.Copy(benchFilePath, backup, overwrite: true);
        var tmp = benchFilePath + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }), new System.Text.UTF8Encoding(false));
        File.Move(tmp, benchFilePath, overwrite: true);
        return backup;
    }
}

/// <summary>
/// Configure.ini 矩阵信号配置：脚本里 Relay / ADO 步骤的命令（如 <c>A7_FL+-T</c> / <c>Current_N_F</c>）按当前 Module 和信号名查这里的点位来切换矩阵卡。
/// <code>
/// Slot=1
/// A7_FL+=2C5
/// Current_N=1C1,2C2          ; 一个信号多个点位，一起接通 / 断开
/// SPK_C+=M32X4-2:3C9         ; 指定矩阵卡（5U.ini 里的板卡名），不写时为主矩阵卡 M32X4-1
/// </code>
/// 点位写法 <c>总线C通道</c>。不是点位格式的行（LabVIEW 配置里的其他项）原样跳过。
/// </summary>
public static class RsuMatrixConfig
{
    /// <summary>台架配置没有指定 Configure.ini 时，新建在 Bench.json 同目录下的文件名。</summary>
    public const string DefaultFileName = "Configure.ini";

    /// <summary>Module 号范围（Slot = 1..6）。</summary>
    public const int MaxSlot = 6;

    private static readonly System.Text.RegularExpressions.Regex PointPattern =
        new(@"^(?:(?<card>[A-Za-z][\w\-#]*):)?(?<bus>\d{1,3})[Cc](?<ch>\d{1,3})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>解析一个点位（如 <c>1C1</c>、<c>M48X2-1:2C40</c>）；格式不对返回 false，不做范围检查。</summary>
    public static bool TryParsePoint(string token, string signal, int slot, out RsuMatrixPoint point)
    {
        point = default;
        var m = PointPattern.Match((token ?? "").Trim());
        if (!m.Success || !byte.TryParse(m.Groups["bus"].Value, out var bus) || !byte.TryParse(m.Groups["ch"].Value, out var ch)) return false;
        point = new RsuMatrixPoint(signal, slot, bus, ch, m.Groups["card"].Success ? m.Groups["card"].Value : null);
        return true;
    }

    /// <summary>把一行的点位文本（逗号 / 分号 / 空格分隔）拆成点位；不是点位格式的返回 null，部分是点位部分不是时抛出。</summary>
    public static List<RsuMatrixPoint>? ParsePoints(string text, string signal, int slot)
    {
        // 行尾注释（; 或 # 之后）不算点位
        var body = text ?? "";
        var comment = body.IndexOfAny([';', '#']);
        if (comment >= 0) body = body[..comment];
        var tokens = body.Trim().Trim('"').Split([',', ' ', '\t', '|'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return null;
        var points = new List<RsuMatrixPoint>();
        var bad = new List<string>();
        foreach (var token in tokens)
        {
            if (TryParsePoint(token, signal, slot, out var p)) points.Add(p);
            else bad.Add(token);
        }
        if (points.Count == 0) return null;
        if (bad.Count > 0)
            throw new InvalidDataException($"Invalid RSU matrix point for slot {slot}, '{signal}': {string.Join(", ", bad)}");
        return points;
    }

    /// <summary>解析 Configure.ini 全文并校验（范围、同一 Module 信号重名、同一信号重复占用同一通道）；有错抛 <see cref="InvalidDataException"/>。</summary>
    public static List<RsuMatrixPoint> Parse(IEnumerable<string> lines)
    {
        var points = new List<RsuMatrixPoint>();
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
                if (int.TryParse(val, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var slot))
                    currentSlot = slot;
                continue;
            }
            if (currentSlot is < 1 or > MaxSlot) continue;
            var parsed = ParsePoints(val, key, currentSlot);
            if (parsed is null) continue;
            if (!seen.Add((currentSlot, key.ToUpperInvariant())))
                throw new InvalidDataException($"Ambiguous RSU matrix mapping for slot {currentSlot}, '{key}'");
            points.AddRange(parsed);
        }
        var errors = Validate(points);
        if (errors.Count > 0) throw new InvalidDataException(string.Join("; ", errors));
        return points;
    }

    /// <summary>
    /// 校验点位：Module 1..6、信号名不为空、矩阵卡名是 M32X4 / M48X2、总线和通道在该卡范围内、
    /// 同一 Module 的同一信号不能两个点位占同一张卡的同一通道（一个通道同时只能接一条总线）。返回错误说明（英文，进日志）。
    /// </summary>
    public static List<string> Validate(IEnumerable<RsuMatrixPoint> points)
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
                if (!RsuCardCatalog.TryParseCardName(p.CardName, out var type) || RsuCardCatalog.Find(type) is not { Kind: RsuCardKind.Matrix } spec)
                {
                    errors.Add($"Invalid RSU matrix point for {label}: {p.CardName} is not a matrix card");
                    continue;
                }
                if (p.Bus < 1 || p.Bus > spec.Buses || p.Channel < 1 || p.Channel > spec.Channels)
                    errors.Add($"Invalid RSU matrix point for {label}: {p} (bus 1-{spec.Buses}, channel 1-{spec.Channels})");
                if (!used.Add((p.CardName.ToUpperInvariant(), p.Channel)))
                    errors.Add($"Matrix point conflict for {label}: {p.CardName} CH{p.Channel} is used twice");
            }
        }
        return errors;
    }

    /// <summary>生成 Configure.ini 文本（按 Module、信号名排序；同一信号多个点位用逗号连接）。</summary>
    public static string Format(IEnumerable<RsuMatrixPoint> points, DateTime stamp)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("; Configure.ini - RSU matrix signal map: Signal = Bus C Channel[,more]; Card:BusCChannel for other matrix cards\r\n");
        sb.Append($"; Written by FigKey Test Suite matrix configuration at {stamp:yyyy-MM-dd HH:mm:ss}\r\n");
        foreach (var slot in points.GroupBy(p => p.SlotIndex).OrderBy(g => g.Key))
        {
            sb.Append($"Slot={slot.Key}\r\n");
            foreach (var sig in slot.GroupBy(p => p.SignalName.Trim(), StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                sb.Append($"{sig.Key}={string.Join(",", sig.Select(p => p.ToString()))}\r\n");
        }
        return sb.ToString();
    }

    /// <summary>写入 Configure.ini；已存在时先备份为 <c>.bak-时间戳</c>，返回备份路径（没有旧文件时为 null）。</summary>
    public static string? Write(string path, IEnumerable<RsuMatrixPoint> points, DateTime stamp)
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
}