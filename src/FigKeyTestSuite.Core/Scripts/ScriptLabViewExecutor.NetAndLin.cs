using System.Collections.Concurrent;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FigKeyTestSuite.Core.Comm.Can;
using FigKeyTestSuite.Core.Comm.Fengke;
using FigKeyTestSuite.Core.Comm.Rsu;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.Core.Scripts;

public sealed partial class ScriptLabViewExecutor
{
    private static void ExecuteLin(Match linMatch, string command, string minText, string frameText, bool violate,
        TestResult result, TestContext ctx, CancellationToken ct)
    {
        var chText = linMatch.Groups[1].Success
            ? linMatch.Groups[1].Value
            : linMatch.Groups[2].Success ? linMatch.Groups[2].Value : "1";
        if (!int.TryParse(chText, out var channel) || channel is < 1 or > 4)
            throw new TestSetupException($"Invalid LIN channel '{chText}' in '{linMatch.Value}'. Expected 1..4.");
        if (!ctx.Simulated)
        {
            if (ctx.Hub.Bench?.Station(ctx.StationIndex)?.LegacyLinChannels?.GetValueOrDefault(channel) is not { Master: false } ||
                string.IsNullOrWhiteSpace(frameText))
                throw new TestSetupException($"LIN{channel} requires a configured LIN slave channel and a CAN-Diag response frame.");
            var message = CanMessage.Parse(frameText);
            if (message.Id > 0x3F || message.Data.Length is < 1 or > 8)
                throw new TestSetupException($"Invalid slave response frame for LIN{channel}.");
            ct.ThrowIfCancellationRequested();
            var adapter = ctx.Hub.RequireScriptLin(channel, ctx.Project);
            var frame = new LinFrame((byte)message.Id, message.Data, MsgType: FkNative.LinMsgTypeSlaveWrite);
            if (!adapter.StartSchedule([(frame, 0u)]))
                throw new IOException($"LIN{channel} could not register the slave response with FKVCI.");
            result.Measurements.Add(Measurement.Text($"LIN{channel} configured", message.ToString(), null, true));
            result.JudgeFromMeasurements("LIN slave response registered");
            return;
        }
        var lin = ctx.Hub.RequireScriptLin(channel, ctx.Project);

        var idTokens = minText.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ids = new List<byte>();
        foreach (var tok in idTokens)
        {
            var clean = tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? tok[2..] : tok;
            if (byte.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id))
                ids.Add((byte)(id & 0x3F));
        }
        if (ids.Count == 0) ids.Add(0x20);

        var simFail = ctx.Simulated && violate;
        foreach (var id in ids)
        {
            var tx = new LinFrame(id, [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08], EnhancedChecksum: true);
            var rx = lin.Transmit(tx);
            result.Raw.Add(new RawExchange
            {
                Channel = $"LIN{channel}",
                Request = $"ID=0x{tx.LinId:X2} PID=0x{tx.Pid:X2} CS=0x{tx.Checksum:X2}",
                Response = simFail ? " (error)" : $"RX {ScriptFormat.Hex(rx.Data)} (PID=0x{rx.Pid:X2})",
            });
            result.Measurements.Add(Measurement.Text($"{(command.Length > 0 ? command : "LIN")} 0x{id:X2}", ScriptFormat.Hex(rx.Data), null, !simFail));
        }
        result.JudgeFromMeasurements($"LIN{channel} exchanged {ids.Count} frame(s)");
    }

    private static void ExecuteSsh(Match sshMatch, string command, TestResult result, TestContext ctx)
    {
        var slot = int.TryParse(sshMatch.Groups[1].Value, out var s) ? s : 1;
        var op = sshMatch.Groups[2].Value.ToUpperInvariant();
        var ssh = ctx.Hub.RequireScriptSsh(slot);

        if (op == "INIT")
        {
            var host = slot switch
            {
                1 => ResolveSwitchIp(ctx),
                2 => ctx.Project.Uts.Eth2SwitchIp,
                3 => ctx.Project.Uts.Eth3SwitchIp,
                4 => ctx.Project.Uts.Eth4SwitchIp,
                _ => ctx.Project.Uts.PcIp1,
            };
            if (!ctx.Simulated && string.IsNullOrWhiteSpace(host))
                throw new TestSetupException($"SSH{slot} target IP is not configured");
            var user = ctx.Project.Uts.SshUsername;
            if (string.IsNullOrWhiteSpace(user))
            {
                if (!ctx.Simulated) throw new TestSetupException($"SSH{slot} user is not configured");
                user = "simulator";
            }
            var password = ctx.Simulated ? "" : AppPaths.GetEnv(AppPaths.LabViewSshPasswordEnvVar) ?? "";
            var ok = ssh.Connect(host, 22, user, password, Math.Max(1000, ctx.Project.Uts.SshTimeoutMs) / 1000);
            result.Measurements.Add(Measurement.Text($"SSH{slot} Connect", host, null, ok));
        }
        else if (op == "STOP")
        {
            ssh.StopAsyncCommand();
            ssh.Close();
            result.Measurements.Add(Measurement.Text($"SSH{slot} Stop", "Closed", null, true));
        }
        else
        {
            if (!ctx.Simulated && !ssh.IsConnected)
                throw new TestSetupException($"SSH{slot} is not connected (run SSH{slot}_Init first)");
            if (!ctx.Simulated && string.IsNullOrWhiteSpace(command))
                throw new TestSetupException($"SSH{slot}_W command is empty");
            var outText = ssh.ExecuteCommand(command);
            var shown = outText.Length > 80 ? outText[..80] + "…" : outText;
            result.Measurements.Add(Measurement.Text($"SSH{slot} Cmd", string.IsNullOrWhiteSpace(shown) ? command : shown.Replace('\n', ' '), null, true));
        }
        result.JudgeFromMeasurements();
    }

    /// <summary>TSN (1000M T1 交换机 iperf3) 实测打流吞吐量与丢包率上报数据。</summary>
    public sealed record TsnTrafficReport(
        int StationIndex,
        int Slot,
        string Label,
        DateTime StartedAt,
        DateTime FinishedAt,
        bool IsRunning,
        double TargetMbps,
        double AvgMbps,
        double LossPct,
        IReadOnlyList<(double OffsetSec, double Mbps)> Samples);

    /// <summary>当 TSNS 启动打流或 TSNR 下载解析完 iperf3 逐秒吞吐量日志时触发，供实时监控面板绘制通道以太网打流曲线。</summary>
    public static event Action<TsnTrafficReport>? TsnTrafficReported;

    private static readonly ConcurrentDictionary<(int Station, int Slot), (string Endpoint, string RemoteLog, DateTime StartedAt, string Label, double TargetMbps)> TsnActiveLogs = new();
    private static readonly object SwitchAccessLock = new();

    internal static void ClearTsnActiveLogs(int stationIndex)
    {
        foreach (var key in TsnActiveLogs.Keys)
        {
            if (key.Station == stationIndex)
                TsnActiveLogs.TryRemove(key, out _);
        }
    }

    internal static (List<(double OffsetSec, double Mbps)> Samples, double AvgMbps) ParseIperf3Throughput(string content)
    {
        var samples = new List<(double OffsetSec, double Mbps)>();
        if (string.IsNullOrWhiteSpace(content)) return (samples, double.NaN);

        var intervalRegex = new Regex(
            @"\[\s*\d+\s*\]\s+(\d+(?:\.\d+)?)\s*-\s*(\d+(?:\.\d+)?)\s*sec\s+\S+\s+\S+\s+(\d+(?:\.\d+)?)\s+(G|M|K)?bits/sec(.*)$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);

        double? receiverMbps = null;
        double? senderMbps = null;
        foreach (Match m in intervalRegex.Matches(content))
        {
            if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t0) ||
                !double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t1) ||
                !double.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                continue;

            var prefix = m.Groups[4].Value.ToUpperInvariant();
            var mbps = prefix switch
            {
                "G" => val * 1000.0,
                "M" => val,
                "K" => val / 1000.0,
                _ => val / 1_000_000.0,
            };
            var tail = m.Groups[5].Value;
            if (tail.Contains("receiver", StringComparison.OrdinalIgnoreCase))
            {
                receiverMbps = mbps;
                continue;
            }
            if (tail.Contains("sender", StringComparison.OrdinalIgnoreCase))
            {
                senderMbps = mbps;
                continue;
            }
            // 逐秒区间行（如 0.00-1.00 sec, 1.00-2.00 sec），排除总汇总行（如 0.00-10.00 sec）
            var span = t1 - t0;
            if (span is > 0.1 and <= 2.5)
                samples.Add((t1, mbps));
        }

        var avg = receiverMbps ?? senderMbps ?? (samples.Count > 0 ? samples.Average(s => s.Mbps) : double.NaN);
        return (samples, avg);
    }

    private static double ParseTargetBandwidthMbps(string cmd)
    {
        var m = Regex.Match(cmd, @"-b\s+(\d+(?:\.\d+)?)\s*([GMK])?", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            return double.NaN;
        return m.Groups[2].Value.ToUpperInvariant() switch
        {
            "G" => val * 1000.0,
            "K" => val / 1000.0,
            _ => val,
        };
    }

    private static async Task ExecuteEthernetOrSwitchAsync(string lvType, string command, string tsnCmd, double? min, double? max, string unit, bool violate, TestResult result, TestContext ctx, CancellationToken ct)
    {
        if (lvType.StartsWith("Eth", StringComparison.OrdinalIgnoreCase) && !lvType.StartsWith("ETH_", StringComparison.OrdinalIgnoreCase) && IpRegex().Match(command) is { Success: true } ipMatch)
        {
            var ip = ipMatch.Value;
            var isBoolUnit = unit.Equals("bool", StringComparison.OrdinalIgnoreCase);
            if (!ctx.Simulated)
            {
                var countMatch = Regex.Match(command, @"-(?:n|c)\s+(\d+)", RegexOptions.IgnoreCase);
                var timeoutMatch = Regex.Match(command, @"-w\s+(\d+)", RegexOptions.IgnoreCase);
                var attempts = countMatch.Success && int.TryParse(countMatch.Groups[1].Value, out var n) ? Math.Clamp(n, 2, 10) : 3;
                var pingTimeoutMs = timeoutMatch.Success && int.TryParse(timeoutMatch.Groups[1].Value, out var w) ? Math.Clamp(w, 200, 3000) : 1000;
                attempts = Math.Max(attempts, 3);
                pingTimeoutMs = Math.Max(pingTimeoutMs, 500);

                var (ok, rttMs, detail) = await ExecuteMultiHomedPingAsync(
                    lvType, ip, ctx.StationIndex, attempts, pingTimeoutMs, ct,
                    ctx.Project.Uts.TxIpEndP7, ctx.Project.Uts.TxIpEndP8, ctx.Project.Uts.Tuning).ConfigureAwait(false);
                if (isBoolUnit)
                    result.Measurements.Add(Measurement.Number(command, ok ? 1 : 0, "bool", min ?? 1, max ?? 1, format: "0"));
                else
                    result.Measurements.Add(Measurement.Number($"Ping {ip}", ok ? rttMs : -1, "ms", 0, 1500));
                if (!ok)
                {
                    result.Status = TestStatus.Fail;
                    result.Message = $"Ping {ip} failed ({detail})";
                    return;
                }
                result.JudgeFromMeasurements($"Ping {ip} succeeded ({detail})");
                return;
            }
            else
            {
                if (isBoolUnit)
                    result.Measurements.Add(Measurement.Number(command, violate ? 0 : 1, "bool", min ?? 1, max ?? 1, format: "0"));
                else
                    result.Measurements.Add(Measurement.Number($"Ping {ip}", violate ? 9999 : 0.8, "ms", 0, 1000));
            }
            result.JudgeFromMeasurements($"Ping {ip} succeeded");
            return;
        }

        if (!ctx.Simulated)
        {
            var tsnStartMatch = Regex.Match(lvType, @"^TSNS(\d+)$", RegexOptions.IgnoreCase);
            var tsnReadMatch = Regex.Match(lvType, @"^TSNR(\d+)$", RegexOptions.IgnoreCase);
            var endpoints = ctx.Hub.Bench?.Station(ctx.StationIndex)?.LegacySwitchEndpoints;
            if (tsnStartMatch.Success && endpoints is { Count: > 0 })
            {
                var slot = int.Parse(tsnStartMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                var key = $"TestIP_{slot}";
                if (!endpoints.TryGetValue(key, out var endpoint))
                    throw new TestSetupException($"{lvType} requires '{key}' in SwitchConfig.");
                var rawCmd = !string.IsNullOrWhiteSpace(tsnCmd) ? tsnCmd : command;
                if (string.IsNullOrWhiteSpace(rawCmd))
                    throw new TestSetupException($"{lvType} command is empty.");
                var safeTag = Regex.Replace(command.Length > 0 ? command : lvType, @"[^A-Za-z0-9_\-]", "_");
                var remoteLog = $"/tmp/Module{ctx.StationIndex + 1}_{DateTime.Now:yyyy-MM-dd_HHmmss}_{safeTag}.txt";
                var fullCmd = rawCmd.Contains("--logfile", StringComparison.OrdinalIgnoreCase)
                    ? rawCmd
                    : $"{rawCmd} --logfile {remoteLog}";
                // 进程内调用与 worker 共用同一套实例复用逻辑：每个地址一个实例，TSNR 和在线探测接着用
                // 先在 SwitchSend 之前登记 TsnActiveLogs，消除 1.3~6.8s 下发窗口内被后台探活撞上同端口的竞态；失败时回滚。
                var startedAt = DateTime.Now;
                var label = command.Length > 0 ? command : lvType;
                var targetMbps = ParseTargetBandwidthMbps(rawCmd);
                TsnActiveLogs[(ctx.StationIndex, slot)] = (endpoint, remoteLog, startedAt, label, targetMbps);
                try
                {
                    // 先置位 TsnActiveLogs 阻止新探活进入，再通过 SwitchAccessLock 等待至多一个在途探活彻底结束，
                    // 并释放 NwSwitchProbe 独立子进程持有的全部后台探活长连接（打流结束后下次轮询自动重连），
                    // 确保打流期间交换机上只有 NwSwitch 这一条连接，零额外 SSH 会话干扰 iperf3。
                    lock (SwitchAccessLock)
                    {
                        if (NativeWorkerProxy.IsSupported)
                        {
                            try { NativeWorkerProxy.NwSwitchProbe.DisposeCurrentWorker(); } catch { }
                            NativeWorkerProxy.NwSwitch.SwitchSend(endpoint, fullCmd);
                        }
                        else
                        {
                            NativeWorkerHost.SwitchSend(FkSwitchInstanceCache.Shared, endpoint, fullCmd);
                        }
                    }
                }
                catch
                {
                    TsnActiveLogs.TryRemove((ctx.StationIndex, slot), out _);
                    throw;
                }
                TsnTrafficReported?.Invoke(new TsnTrafficReport(
                    ctx.StationIndex, slot, label, startedAt, startedAt, IsRunning: true,
                    targetMbps, double.NaN, double.NaN, Array.Empty<(double, double)>()));
                result.Measurements.Add(Measurement.Text(label, "1", null, true));
                result.JudgeFromMeasurements($"{lvType} sent to {endpoint}");
                return;
            }
            if (tsnReadMatch.Success && endpoints is { Count: > 0 })
            {
                var slot = int.Parse(tsnReadMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                if (!TsnActiveLogs.TryGetValue((ctx.StationIndex, slot), out var job))
                    throw new TestSetupException($"{lvType} requires TSNS{slot} to be executed first.");
                var localTmp = Path.Combine(Path.GetTempPath(), $"tsn_m{ctx.StationIndex + 1}_s{slot}_{Guid.NewGuid():N}.txt");
                try
                {
                    lock (SwitchAccessLock)
                    {
                        if (NativeWorkerProxy.IsSupported)
                            NativeWorkerProxy.NwSwitch.SwitchDownload(job.Endpoint, job.RemoteLog, localTmp);
                        else
                            NativeWorkerHost.SwitchDownload(FkSwitchInstanceCache.Shared, job.Endpoint, job.RemoteLog, localTmp);
                    }
                    var content = File.Exists(localTmp) ? await File.ReadAllTextAsync(localTmp, ct).ConfigureAwait(false) : "";
                    // 原始打流输出随结果带回，测试数据目录按 CCU 模板存到 Module{N}\Module{N}_{命令}\（解析失败也保留，便于排查）
                    result.Raw.Add(new RawExchange
                    {
                        Time = DateTime.Now,
                        Channel = Cycle.FigKeyLog.IperfLogChannel,
                        Request = Path.GetFileName(job.RemoteLog),
                        Response = content.Length > 0 ? content : $"(no iperf3 output downloaded from {job.RemoteLog})",
                    });
                    var lossMatches = Regex.Matches(content, @"\(\s*(\d+(?:\.\d+)?)%\s*\)");
                    if (lossMatches.Count == 0 || !double.TryParse(lossMatches[^1].Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var lossPct))
                        throw new InvalidDataException($"Could not parse iperf3 packet loss from {job.RemoteLog}.");
                    var (samples, avgMbps) = ParseIperf3Throughput(content);
                    TsnTrafficReported?.Invoke(new TsnTrafficReport(
                        ctx.StationIndex, slot, job.Label, job.StartedAt, DateTime.Now, IsRunning: false,
                        job.TargetMbps, avgMbps, lossPct, samples));
                    if (!double.IsNaN(avgMbps))
                    {
                        var stallSecs = samples.Count(s => s.Mbps <= 0.001);
                        var stallNote = stallSecs > 0 ? $", {stallSecs}s zero-byte stall" : "";
                        result.Raw.Add(new RawExchange
                        {
                            Channel = $"ETH-P{slot + 4}",
                            Request = job.Label,
                            Response = $"Avg {avgMbps:0.0} Mbps, Loss {lossPct:0.##}% ({samples.Count} samples{stallNote})",
                        });
                    }
                    var lbl = command.Length > 0 ? $"{command} ({lvType})" : lvType;
                    result.Measurements.Add(Measurement.Number(lbl, lossPct, unit.Length > 0 ? unit : "%", min, max, format: "0.##"));
                    result.JudgeFromMeasurements();
                    return;
                }
                finally
                {
                    TsnActiveLogs.TryRemove((ctx.StationIndex, slot), out _);
                    try { if (File.Exists(localTmp)) File.Delete(localTmp); } catch { }
                }
            }
            throw new TestSetupException($"{lvType} has no verified hardware acquisition or command completion interface");
        }

        if (lvType.Equals("ETH_Result", StringComparison.OrdinalIgnoreCase) ||
            lvType.StartsWith("TSNR", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("iperf result", StringComparison.OrdinalIgnoreCase))
        {
            var nominal = unit.Contains("Mbits", StringComparison.OrdinalIgnoreCase) ? 940.0 : 0.0;
            var val = ComputeSimValue(min, max, nominal, violate);
            var label = command.Length > 0 ? $"{command} ({lvType})" : lvType;
            result.Measurements.Add(Measurement.Number(label, val, unit, min, max, format: "0.##"));
            result.JudgeFromMeasurements();
            return;
        }

        result.Measurements.Add(Measurement.Text(lvType, command.Length > 0 ? command : "Started", null, !violate));
        result.JudgeFromMeasurements($"{lvType} completed");
    }

    private static readonly ConcurrentDictionary<int, byte> SleepQuietStations = new();

    /// <summary>
    /// 标记/解除指定工位进入休眠静音态：静音期间暂停主界面后台 4s 以太网 Ping 探测，
    /// 避免周期性 ICMP/以太网帧持续唤醒处于休眠等待中的 DUT。
    /// </summary>
    public static void SetStationSleepQuiet(int stationIndex, bool quiet)
    {
        if (quiet) SleepQuietStations[stationIndex] = 1;
        else SleepQuietStations.TryRemove(stationIndex, out _);
    }

    public static bool IsStationSleepQuiet(int stationIndex) =>
        SleepQuietStations.ContainsKey(stationIndex);

    public static void ClearAllSleepQuiet() => SleepQuietStations.Clear();

    /// <summary>查询指定工位 T1 交换机通道当前是否正在执行 TSNS/iperf3 后台任务（避免在线探测干扰测速）。</summary>
    public static bool IsTsnJobActive(int stationIndex, int slot) =>
        TsnActiveLogs.ContainsKey((stationIndex, slot));

    /// <summary>查询当前是否有任意工位正在执行 TSN/iperf3 后台任务。</summary>
    public static bool IsAnyTsnJobActive() => !TsnActiveLogs.IsEmpty;

    /// <summary>探测指定工位 100M TX 以太网（EthP7 绑定源网口）是否在线。</summary>
    public static async Task<bool> ProbeStationTxOnlineAsync(
        string targetIp, int stationIndex, int timeoutMs = 300, CancellationToken ct = default,
        IReadOnlyList<string>? txIpEndP7 = null, IReadOnlyList<string>? txIpEndP8 = null, RuntimeTuning? tuning = null)
    {
        if (string.IsNullOrWhiteSpace(targetIp)) return false;
        var (ok, _, _) = await ExecuteMultiHomedPingAsync("EthP7", targetIp, stationIndex, 1, timeoutMs, ct, txIpEndP7, txIpEndP8, tuning).ConfigureAwait(false);
        return ok;
    }

    /// <summary>
    /// 通过交换机端口探测指定工位 1000M T1 以太网目标 IP 是否在线。
    /// 若当前有任意工位正在执行 TSNS/iperf3 打流或正在下发/拉取交换机命令，立即返回 null（跳过探测，保持界面原状态），
    /// 彻底避免与打流并发干扰。
    /// </summary>
    public static bool? TryProbeStationSwitchT1Online(string switchEndpoint, string targetIp)
    {
        if (string.IsNullOrWhiteSpace(switchEndpoint) || string.IsNullOrWhiteSpace(targetIp))
            return false;
        if (IsAnyTsnJobActive())
            return null;
        if (!Monitor.TryEnter(SwitchAccessLock, 0))
            return null;
        try
        {
            if (IsAnyTsnJobActive())
                return null;
            return NativeWorkerProxy.IsSupported
                ? NativeWorkerProxy.NwSwitchProbe.SwitchPing(switchEndpoint, targetIp)
                : NativeWorkerHost.SwitchPing(FkSwitchInstanceCache.Shared, switchEndpoint, targetIp);
        }
        catch
        {
            return false;
        }
        finally
        {
            Monitor.Exit(SwitchAccessLock);
        }
    }

    /// <summary>通过交换机端口探测指定工位 1000M T1 以太网目标 IP 是否在线。</summary>
    public static bool ProbeStationSwitchT1Online(string switchEndpoint, string targetIp) =>
        TryProbeStationSwitchT1Online(switchEndpoint, targetIp) == true;

    /// <summary>本机一个 IPv4 地址及所在网卡的连接名称（例如 DUT6VLAN16、DUT6TX）。</summary>
    internal readonly record struct LocalIpv4Nic(string Address, string Name, bool IsUp)
    {
        public override string ToString() => string.IsNullOrEmpty(Name) ? Address : $"{Address} ({Name})";
    }

    /// <summary>
    /// 以太网 ping 的源地址选择结果。<see cref="Error"/> 不为空时不能 ping：
    /// 本工位的网卡没连通或找不到，而别的工位的网卡不能借用。
    /// </summary>
    internal sealed record PingSourcePlan(IReadOnlyList<LocalIpv4Nic> Sources, string? Error);

    private enum EthNicRole { Tx, Vlan }

    // 多工位台架上每个工位有自己的网卡，连接名称固定为 DUT{n}TX（EthP7，100M TX 直连）和 DUT{n}VLAN1{n}（EthP8，T1 交换机 VLAN）。
    [GeneratedRegex(@"^DUT(\d+)(TX|VLAN\d*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StationNicNameRegex();

    private static (int Station, EthNicRole Role)? IdentifyStationNicByName(LocalIpv4Nic nic)
    {
        var m = StationNicNameRegex().Match(nic.Name ?? "");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var n) && n >= 1)
            return (n - 1, m.Groups[2].Value.Equals("TX", StringComparison.OrdinalIgnoreCase) ? EthNicRole.Tx : EthNicRole.Vlan);
        return null;
    }

    /// <summary>
    /// 识别网卡属于哪个工位（从 0 开始）、哪种角色。名字符合 DUT{n}TX / DUT{n}VLAN 时只看名字；
    /// 没按约定命名的网卡按末位地址识别：TX 为 .231～.236，VLAN 为 .241～.246（pc-134）、.191～.196（台架4）、.221～.226（台架10）。
    /// </summary>
    private static (int Station, EthNicRole Role)? IdentifyStationNic(LocalIpv4Nic nic, RuntimeTuning? tuning = null)
    {
        if (IdentifyStationNicByName(nic) is { } byName) return byName;
        var lastDot = nic.Address.LastIndexOf('.');
        if (lastDot < 0 || !int.TryParse(nic.Address.AsSpan(lastDot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var octet))
            return null;
        // 末段规则可在「高级参数」修改；默认 TX 起始 231，VLAN 起始 241 / 191 / 221
        var txStart = tuning?.TxNicOctetStart ?? 231;
        if (octet >= txStart && octet < txStart + TestProject.StationCount) return (octet - txStart, EthNicRole.Tx);
        foreach (var vlanStart in tuning?.VlanOctetStartList() ?? [241, 191, 221])
            if (octet >= vlanStart && octet < vlanStart + TestProject.StationCount) return (octet - vlanStart, EthNicRole.Vlan);
        return null;
    }

    private static bool MatchesConfiguredTxIp(string localIp, string? configured, out bool isFullIp)
    {
        var spec = (configured ?? "").Trim();
        isFullIp = spec.Contains('.');
        if (spec.Length == 0) return false;
        if (isFullIp)
            return string.Equals(localIp, spec, StringComparison.Ordinal);
        if (!int.TryParse(spec, NumberStyles.None, CultureInfo.InvariantCulture, out var wantedOctet) || wantedOctet is < 0 or > 255)
            return false;
        var lastDot = localIp.LastIndexOf('.');
        return lastDot >= 0 &&
               int.TryParse(localIp.AsSpan(lastDot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var actualOctet) &&
               actualOctet == wantedOctet;
    }

    private static bool MatchesStationConfiguredNic(LocalIpv4Nic nic, int stationIndex, EthNicRole role, string? configured)
    {
        if (!MatchesConfiguredTxIp(nic.Address, configured, out var isFullIp)) return false;
        if (isFullIp) return true;
        // 仅填尾号时，不抢占显式命名为其他工位或其他角色的网卡（如 DUT1VLAN11）。
        return IdentifyStationNicByName(nic) is not { } byName || (byName.Station == stationIndex && byName.Role == role);
    }

    private static bool IsClaimedByOtherConfiguredStation(
        LocalIpv4Nic nic, int stationIndex, EthNicRole role,
        IReadOnlyList<string>? txIpEndP7, IReadOnlyList<string>? txIpEndP8)
    {
        bool MatchesOther(IReadOnlyList<string>? list, EthNicRole listRole)
        {
            if (list is null) return false;
            for (var i = 0; i < list.Count; i++)
            {
                if (i == stationIndex && listRole == role) continue;
                if (MatchesStationConfiguredNic(nic, i, listRole, list[i])) return true;
            }
            return false;
        }
        return MatchesOther(txIpEndP7, EthNicRole.Tx) || MatchesOther(txIpEndP8, EthNicRole.Vlan);
    }

    /// <summary>
    /// 选 ping 的源地址。EthP7 / EthP8 只用本工位的网卡：各工位 DUT 的地址相同（都是 172.20.20.33），
    /// 借用别的工位的网卡会 ping 到别的 DUT，得到假通过（2026-12-15 台架10 工位6 的 Ethernet-R004 就是用 DUT1 的 VLAN 通过的）。
    /// 优先匹配 Module IP 中配置的本工位 TX IP（支持尾号或完整 IP）与本工位命名/约定网卡；
    /// 本工位的网卡没连通时直接报错；只有没按工位命名、配置或编址的普通网卡可以代用。其他类型按同网段网卡的枚举顺序返回。
    /// </summary>
    internal static PingSourcePlan ResolvePingSources(
        string lvType, string targetIp, int stationIndex, IReadOnlyList<LocalIpv4Nic> nics,
        IReadOnlyList<string>? txIpEndP7 = null, IReadOnlyList<string>? txIpEndP8 = null, RuntimeTuning? tuning = null)
    {
        var lastDot = targetIp.LastIndexOf('.');
        if (lastDot <= 0) return new([], null);
        var subnetPrefix = targetIp[..(lastDot + 1)];
        var sameSubnet = nics.Where(n => n.Address.StartsWith(subnetPrefix, StringComparison.Ordinal))
            .DistinctBy(n => n.Address, StringComparer.Ordinal)
            .ToList();
        var up = sameSubnet.Where(n => n.IsUp).ToList();

        EthNicRole? role = lvType.Equals("EthP7", StringComparison.OrdinalIgnoreCase) ? EthNicRole.Tx
            : lvType.Equals("EthP8", StringComparison.OrdinalIgnoreCase) ? EthNicRole.Vlan
            : null;
        if (role is null || sameSubnet.Count == 0) return new(up, null);

        var roleList = role == EthNicRole.Tx ? txIpEndP7 : txIpEndP8;
        var ownSpec = roleList is not null && stationIndex >= 0 && stationIndex < roleList.Count ? roleList[stationIndex] : null;
        var configuredOwn = string.IsNullOrWhiteSpace(ownSpec)
            ? new List<LocalIpv4Nic>()
            : sameSubnet.Where(n => MatchesStationConfiguredNic(n, stationIndex, role.Value, ownSpec)).ToList();
        var configuredOwnUp = configuredOwn.Where(n => n.IsUp).OrderBy(n => StationNicNameRegex().IsMatch(n.Name ?? "") ? 0 : 1).ToList();
        if (configuredOwnUp.Count > 0) return new(configuredOwnUp, null);

        var identifiedOwn = sameSubnet.Where(n => IdentifyStationNic(n, tuning) is { } id && id.Station == stationIndex && id.Role == role).ToList();
        var identifiedOwnUp = identifiedOwn.Where(n => n.IsUp).OrderBy(n => StationNicNameRegex().IsMatch(n.Name ?? "") ? 0 : 1).ToList();
        if (identifiedOwnUp.Count > 0) return new(identifiedOwnUp, null);

        var roleText = role == EthNicRole.Tx ? "TX (EthP7)" : "T1 VLAN (EthP8)";
        var own = configuredOwn.Concat(identifiedOwn).DistinctBy(n => n.Address, StringComparer.Ordinal).ToList();
        if (own.Count > 0)
            return new([], $"station {stationIndex + 1} {roleText} NIC {string.Join(", ", own)} is not connected");

        var generic = up.Where(n =>
            IdentifyStationNic(n, tuning) is null &&
            !IsClaimedByOtherConfiguredStation(n, stationIndex, role.Value, txIpEndP7, txIpEndP8)).ToList();
        if (generic.Count > 0) return new(generic, null);

        var seen = string.Join(", ", sameSubnet.Take(6)) + (sameSubnet.Count > 6 ? ", ..." : "");
        return new([], $"no local {roleText} NIC for station {stationIndex + 1} in {subnetPrefix}x; NICs of other stations are not used ({seen})");
    }

    /// <summary>只有地址、没有网卡名时的选源，地址都视为已连通。</summary>
    internal static List<string> ResolvePingSourceCandidates(string lvType, string targetIp, int stationIndex, IReadOnlyList<string> localIpv4s) =>
        ResolvePingSources(lvType, targetIp, stationIndex, localIpv4s.Select(ip => new LocalIpv4Nic(ip, "", true)).ToList())
            .Sources.Select(n => n.Address).ToList();

    private static async Task<(bool Ok, double RttMs, string Detail)> ExecuteMultiHomedPingAsync(
        string lvType, string targetIp, int stationIndex, int attempts, int timeoutMs, CancellationToken ct,
        IReadOnlyList<string>? txIpEndP7 = null, IReadOnlyList<string>? txIpEndP8 = null, RuntimeTuning? tuning = null)
    {
        // 不用 NetworkInterface.GetAllNetworkInterfaces：网卡多的台架上每次泄漏约 800 KB，见 LocalNetworkAddresses
        var nics = FigKeyTestSuite.Core.Comm.LocalNetworkAddresses.GetUnicastAddresses(System.Net.Sockets.AddressFamily.InterNetwork)
            .Where(a => !a.IsLoopback)
            .Select(a => new LocalIpv4Nic(a.Address.ToString(), a.Name, a.IsUp))
            .ToList();

        var plan = ResolvePingSources(lvType, targetIp, stationIndex, nics, txIpEndP7, txIpEndP8, tuning);
        if (plan.Error is not null) return (false, -1, plan.Error);
        var sources = plan.Sources;
        if (sources.Count > 0 && OperatingSystem.IsWindows())
        {
            // 同一个 /24 网段里有多块网卡（各工位的 TX、VLAN 网卡）时，用 ping -S 固定源地址。
            var maxSources = sources.Count > 1 && (lvType.Equals("EthP7", StringComparison.OrdinalIgnoreCase) || lvType.Equals("EthP8", StringComparison.OrdinalIgnoreCase))
                ? Math.Min(sources.Count, 2)
                : 1;
            var errors = new List<string>();
            for (var sIdx = 0; sIdx < maxSources; sIdx++)
            {
                var src = sources[sIdx];
                var (ok, rtt, note) = await RunWindowsSourcePingAsync(src.Address, targetIp, attempts, timeoutMs, ct).ConfigureAwait(false);
                if (ok) return (true, rtt, $"src={src}, {note}");
                errors.Add($"src={src}: {note}");
            }
            return (false, -1, string.Join("; ", errors));
        }

        using var ping = new Ping();
        PingReply? lastReply = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            lastReply = await ping.SendPingAsync(targetIp, timeoutMs).ConfigureAwait(false);
            if (lastReply.Status == IPStatus.Success)
                return (true, lastReply.RoundtripTime, $"RTT={lastReply.RoundtripTime}ms");
            if (attempt < attempts) await Task.Delay(200, ct).ConfigureAwait(false);
        }
        return (false, -1, $"{attempts} attempts: {lastReply?.Status}");
    }

    private static async Task<(bool Ok, double RttMs, string Note)> RunWindowsSourcePingAsync(
        string sourceIp, string targetIp, int attempts, int timeoutMs, CancellationToken ct)
    {
        using var proc = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ping.exe",
                Arguments = $"-S {sourceIp} -n {attempts} -w {timeoutMs} {targetIp}",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        };
        proc.Start();
        using var killCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        killCts.CancelAfter(Math.Max(4000, attempts * (timeoutMs + 1000) + 2000));
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(killCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(killCts.Token);
        try
        {
            await proc.WaitForExitAsync(killCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
            return (false, -1, "ping.exe timeout");
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
            throw;
        }
        var output = await stdoutTask.ConfigureAwait(false);
        _ = await stderrTask.ConfigureAwait(false);
        var ttlMatch = Regex.Match(output, @"TTL\s*=\s*\d+", RegexOptions.IgnoreCase);
        if (ttlMatch.Success)
        {
            var timeMatch = Regex.Match(output, @"(?:time|时间)\s*[=<]\s*(\d+)\s*ms", RegexOptions.IgnoreCase);
            var rtt = timeMatch.Success && double.TryParse(timeMatch.Groups[1].Value, out var ms) ? ms : 1.0;
            return (true, rtt, $"RTT={rtt:0}ms");
        }
        return (false, -1, $"exit={proc.ExitCode}");
    }
}
