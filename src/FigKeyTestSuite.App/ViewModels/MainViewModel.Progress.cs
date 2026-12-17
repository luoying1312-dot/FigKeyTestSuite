using System.Diagnostics;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using FigKeyTestSuite.App.Localization;
using FigKeyTestSuite.Core.Comm.Instruments;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.App.ViewModels;

public partial class MainViewModel
{
    private DispatcherTimer? _batchProgressTimer;
    private Stopwatch? _batchClock;
    private DateTime? _batchStartTime;
    private DateTime _screenDisplaySince = TruncateToSeconds(DateTime.Now);

    /// <summary>屏幕采集显示窗口只展示该时刻及之后生成的图片，避免把历史残留图或上一轮图像当成本次画面。</summary>
    public DateTime ScreenDisplaySince => _screenDisplaySince;

    /// <summary>当前工程中指定工位是否启用（未启用的工位在屏幕采集窗口不显示图像）。</summary>
    public bool IsStationEnabledForScreenDisplay(int stationIndex) =>
        IsDv
            ? stationIndex >= 0 && stationIndex < Stations.Count && Stations[stationIndex].Enabled
            : stationIndex == 0;

    private static DateTime TruncateToSeconds(DateTime t) =>
        new(t.Year, t.Month, t.Day, t.Hour, t.Minute, t.Second, t.Kind);
    private TimeSpan _batchDurationLimit;
    private int _batchRoundLimit;
    private int _batchRound;
    private int _batchSteps;
    private int _batchSingleDone;
    private bool _batchIsDv;

    [ObservableProperty] private double _batchPercent;
    [ObservableProperty] private string _batchPercentText = "0.0 %";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BottomStatusText))]
    private string _batchProgressText = Loc.T("Status.Ready");

    [ObservableProperty] private string _testStartText = "—";
    [ObservableProperty] private string _estimatedEndText = "—";
    [ObservableProperty] private string _stepTotalTimeText = "00:00:00";
    [ObservableProperty] private string _stepRemainingTimeText = "00:00:00";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ProgressCaption), nameof(TimerCaption), nameof(CounterCaption))]
    private bool _showingPowerProgress;
    public string ProgressCaption => Loc.T(ShowingPowerProgress ? "Main.Telemetry.BatchProgress" : "Main.Telemetry.ElapsedTime");
    public string TimerCaption => Loc.T(ShowingPowerProgress ? "Main.Telemetry.StepTotalTime" : "Main.Telemetry.Elapsed");
    public string CounterCaption => Loc.T(ShowingPowerProgress ? "Main.Telemetry.StepRemaining" : "Main.Cycle.CurrentRound");
    [ObservableProperty] private string _currentStepTotalTimeText = "—";
    [ObservableProperty] private string _currentStepRemainingTimeText = "—";
    [ObservableProperty] private string _liveVoltText = "—";
    [ObservableProperty] private string _liveCurrText = "—";
    [ObservableProperty] private string _liveTempText = "—";
    [ObservableProperty] private string _liveMaxTempText = "—";
    [ObservableProperty] private string _liveChamberTempText = "—";
    [ObservableProperty] private string _liveHumidityText = "—";
    [ObservableProperty] private string _liveCoolingTempText = "NaN";
    [ObservableProperty] private string _liveCoolingFlowText = "NaN";
    [ObservableProperty] private string _currentStepCounterText = "0 / 0";

    private double? _latestBusVolt;
    private double? _latestTempC;
    private double? _latestCabinetTempC;
    private double? _maxTempC;
    private double? _latestCurrA;
    private double? _latestChamberTempC;
    private double? _latestHumidity;
    private double? _latestCoolingTempC;
    private double? _latestCoolingFlow;
    private int _telemetryPollInFlight;
    private long _lastTelemetryPollTick;

    private void ResetLiveTelemetry(bool pollSensors = true)
    {
        _latestBusVolt = null;
        _latestTempC = null;
        _latestCabinetTempC = null;
        _maxTempC = null;
        _latestCurrA = null;
        _latestChamberTempC = null;
        _latestHumidity = null;
        _latestCoolingTempC = null;
        _latestCoolingFlow = null;
        _lastTelemetryPollTick = 0;
        ShowingPowerProgress = false;
        CurrentStepTotalTimeText = "—";
        CurrentStepRemainingTimeText = "—";
        LiveVoltText = "—";
        LiveCurrText = "—";
        LiveMaxTempText = "—";
        LiveHumidityText = "—";
        LiveCoolingTempText = "NaN";
        LiveCoolingFlowText = "NaN";
        if (_latestChamberTempC is null) LiveChamberTempText = "—";
        if (_latestCabinetTempC is null) LiveTempText = "—";
        if (pollSensors) _ = PollTempSensorsAsync();
    }

    private void PrimeSimulationTelemetry()
    {
    }

    internal double? EffectiveTraceVolt() => _latestBusVolt;

    internal double? EffectiveTraceTempC() =>
        _latestChamberTempC ?? _latestCabinetTempC ?? ParseLiveNumeric(LiveTempText) ?? _latestTempC;

    internal double? EffectiveTraceHumidity() =>
        _latestHumidity ?? ParseLiveNumeric(LiveHumidityText);

    private static double? ParseLiveNumeric(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;
    }

    private void BeginBatchProgress(Stopwatch clock, int rounds, TimeSpan duration, int steps, bool dv, int startRound = 1)
    {
        _batchClock = clock;
        _batchStartTime = DateTime.Now;
        _screenDisplaySince = TruncateToSeconds(_batchStartTime.Value);
        _batchRoundLimit = rounds;
        _batchDurationLimit = duration;
        _batchSteps = steps;
        _batchRound = Math.Max(1, startRound);
        _batchSingleDone = 0;
        _batchIsDv = dv;
        ResetLiveTelemetry();
        PrimeSimulationTelemetry();
        TestStartText = _batchStartTime.Value.ToString("yyyy/MM/dd HH:mm:ss");
        EstimatedEndText = duration > TimeSpan.Zero ? (_batchStartTime.Value + duration).ToString("yyyy/MM/dd HH:mm:ss") : "—";
        _batchProgressTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal,
            (_, _) => UpdateBatchProgress(), _ui);
        UpdateBatchProgress();
    }

    private void UpdateBatchProgress(bool completed = false)
    {
        if (_batchClock is null) return;
        var elapsed = _batchClock.Elapsed;
        var elapsedText = FormatElapsed(elapsed);
        var hasTimeLimit = _batchDurationLimit > TimeSpan.Zero;
        var durationText = hasTimeLimit ? FormatElapsed(_batchDurationLimit) : "";
        var timeText = hasTimeLimit ? Loc.F("Progress.ElapsedOfTotal", elapsedText, durationText) : Loc.F("Progress.Elapsed", elapsedText);
        var roundText = _batchRoundLimit > 0 ? Loc.F("Progress.RoundOfTotal", _batchRound, _batchRoundLimit) : Loc.F("Progress.Round", _batchRound);
        var done = _batchSingleDone;
        var total = _batchSteps;
        if (_batchIsDv)
        {
            foreach (var station in _runStations)
            {
                station.BatchPercent = CalculatePercent(station.Done, station.Total);
                station.BatchPercentText = $"{station.BatchPercent:0}%";
                var time = hasTimeLimit ? $"{elapsedText}/{durationText}" : elapsedText;
                var round = _batchRoundLimit > 0 ? $"{_batchRound}/{_batchRoundLimit}" : Loc.F("Progress.Round", _batchRound);
                station.BatchProgressText = Loc.F("Progress.StationSteps", time, round, station.Done, station.Total);
            }
            done = _runStations.Sum(s => s.Done);
            total = _batchSteps * _runStations.Count;
        }
        BatchPercent = CalculatePercent(done, total);
        BatchPercentText = $"{BatchPercent:0.0} %";
        BatchProgressText = Loc.F("Progress.BatchStep", timeText, roundText, done, total);
        CurrentStepTotalTimeText = FormatHourMin(elapsed);
        CurrentStepRemainingTimeText = _batchRoundLimit > 0 ? $"{_batchRound} / {_batchRoundLimit}" : $"{_batchRound}";
        // “当前步骤”显示右侧“当前测试 Module”这一路的步数（如 78 / 916），
        // 不再把 6 个 Module 的步数相加（原来显示 468 / 5496，和脚本步数对不上）。
        CurrentStepCounterText = !_batchIsDv ? $"{done} / {total}"
            : SelectedStation is { } selected && _runStations.Contains(selected)
                ? $"{selected.Done} / {selected.Total}" : "—";
        StepTotalTimeText = hasTimeLimit ? FormatHourMin(_batchDurationLimit) : FormatHourMin(elapsed);
        if (hasTimeLimit)
        {
            if (completed)
            {
                EstimatedEndText = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss");
                StepRemainingTimeText = "00:00:00";
            }
            else
            {
                if (_batchStartTime is DateTime st)
                    EstimatedEndText = (st + _batchDurationLimit).ToString("yyyy/MM/dd HH:mm:ss");
                var rem = _batchDurationLimit - elapsed;
                StepRemainingTimeText = FormatHourMin(rem > TimeSpan.Zero ? rem : TimeSpan.Zero);
            }
        }
        else
        {
            // 按次数（轮次）测试没有固定时长上限，按进度外推会导致预计结束时间大幅跳动，统一不显示
            EstimatedEndText = "—";
            StepRemainingTimeText = "—";
        }

        if (!completed && IsRunning)
            _ = PollLiveTelemetryAsync();

        // 进度条按测试项判断：本轮已完成步数 / 本轮总步数（与“第 x / y 步”一致），每轮从 0 开始
        double CalculatePercent(int doneSteps, int totalSteps)
        {
            if (completed) return 100;
            return totalSteps > 0 ? Math.Clamp((double)doneSteps / totalSteps * 100, 0, 99.9) : 0;
        }
    }

    private void UpdateLiveTelemetryFromResult(TestResult result)
    {
        StationViewModel.ExtractTelemetrySnapshot(result, out var volt, out var temp, out var currMa,
            out var chamberTemp, out var humidity, out var coolingTemp, out var coolingFlow);
        if (volt is double v)
        {
            _latestBusVolt = v;
            LiveVoltText = $"{v:0.00}";
        }
        if (temp is double t)
        {
            _latestTempC = t;
            if (_maxTempC is null || t > _maxTempC.Value) _maxTempC = t;
            LiveMaxTempText = $"{_maxTempC.Value:0.0}";
        }
        if (MeasurementTraceRow.ExtractCabinetTemp(result) is double cabinetTemp)
        {
            _latestCabinetTempC = cabinetTemp;
            LiveTempText = $"{cabinetTemp:0.0}";
        }
        if (currMa is double ma)
        {
            _latestCurrA = ma / 1000.0;
            LiveCurrText = $"{_latestCurrA.Value:0.00}";
        }
        if (chamberTemp is double ct)
        {
            _latestChamberTempC = ct;
            LiveChamberTempText = $"{ct:0.0}";
        }
        if (humidity is double hm)
        {
            _latestHumidity = hm;
            LiveHumidityText = $"{hm:0.0}";
        }
        if (coolingTemp is double clt)
        {
            _latestCoolingTempC = clt;
            LiveCoolingTempText = $"{clt:0.0}";
        }
        if (coolingFlow is double clf)
        {
            _latestCoolingFlow = clf;
            LiveCoolingFlowText = $"{clf:0.0}";
        }
    }

    /// <summary>周期回读程控电源输出电流，并刷新温箱传感器温度与机柜温度遥测。</summary>
    internal async Task PollLiveTelemetryAsync(bool force = false)
    {
        if (!IsRunning) return;
        var nowTick = Environment.TickCount64;
        if (!force && nowTick - _lastTelemetryPollTick < 750) return;
        if (Interlocked.CompareExchange(ref _telemetryPollInFlight, 1, 0) != 0) return;

        _lastTelemetryPollTick = nowTick;
        try
        {
            var psu = _stationManager?.Bench.PowerSupply ?? StationHub(SelectedStation)?.PowerSupply ?? Hub.PowerSupply;
            double? measuredAmps = null;
            // 查询不带超时取消，读完之前不发下一次（_telemetryPollInFlight）；"写命令可能没送到"记错误日志，其他失败忽略
            if (psu is not null)
                measuredAmps = await Task.Run(() => InstrumentCommands.PollOutputCurrentAsync(psu, Info)).ConfigureAwait(false);

            await _ui.InvokeAsync(() =>
            {
                if (!IsRunning) return;
                if (measuredAmps is double a)
                {
                    _latestCurrA = a;
                    LiveCurrText = $"{a:0.00}";
                }
                if (Project.UseSimulation)
                    PrimeSimulationTelemetry();
            }, DispatcherPriority.Background);
        }
        finally
        {
            Volatile.Write(ref _telemetryPollInFlight, 0);
        }
    }

    private DispatcherTimer? _tempPollTimer;
    private int _tempPollInFlight;

    internal void StartTempPolling()
    {
        if (_tempPollTimer is not null) return;
        _tempPollTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => _ = PollTempSensorsAsync(), _ui);
        _tempPollTimer.Start();
        _ = PollTempSensorsAsync();
    }

    internal void StopTempPolling()
    {
        _tempPollTimer?.Stop();
        _tempPollTimer = null;
    }

    internal async Task PollTempSensorsAsync()
    {
        if (IsShuttingDown || Project.UseSimulation) return;
        if (Interlocked.CompareExchange(ref _tempPollInFlight, 1, 0) != 0) return;
        try
        {
            var uts = Project.Uts;
            var port = uts.TempSerial;
            var baud = uts.TempBaudRate > 0 ? uts.TempBaudRate : 9600;
            var chamberSlave = uts.ChamberTempSlaveId;
            var cabinetSlave = uts.CabinetTempSlaveId;
            var regAddr = (ushort)Math.Clamp(uts.TempRegisterAddress, 0, ushort.MaxValue);
            var offset = double.IsFinite(uts.TemperatureOffset) ? uts.TemperatureOffset : 0.0;

            var reading = await Task.Run(() =>
                ModbusTempSensor.ReadDualTemperatures(port, chamberSlave, cabinetSlave, regAddr, offset, baud))
                .ConfigureAwait(false);

            if (reading.ChamberTempC is null && reading.CabinetTempC is null)
                return;

            await _ui.InvokeAsync(() =>
            {
                if (IsShuttingDown) return;
                if (reading.ChamberTempC is double ch)
                {
                    _latestChamberTempC = ch;
                    LiveChamberTempText = $"{ch:0.0}";
                }
                if (reading.CabinetTempC is double cab)
                {
                    _latestCabinetTempC = cab;
                    LiveTempText = $"{cab:0.0}";
                }
            }, DispatcherPriority.Background);
        }
        catch { /* 后台温度轮询异常不影响主流程 */ }
        finally
        {
            Volatile.Write(ref _tempPollInFlight, 0);
        }
    }

    private DispatcherTimer? _ethStatusTimer;
    private Task _ethPollTask = Task.CompletedTask;
    private int _ethPollPaused;

    internal void StartEthStatusPolling()
    {
        if (_ethStatusTimer is not null) return;
        _ethStatusTimer = new DispatcherTimer(EthProbeInterval(), DispatcherPriority.Background, (_, _) => OnEthStatusTick(), _ui);
        if (Volatile.Read(ref _ethPollPaused) == 0)
        {
            _ethStatusTimer.Start();
            _ = PollStationEthernetStatusAsync();
        }
    }

    private TimeSpan EthProbeInterval() => TimeSpan.FromSeconds((Project.Uts.Tuning ?? new RuntimeTuning()).EthProbeIntervalSec);

    /// <summary>每次触发时按「高级参数」的探测间隔更新定时器，改了间隔不用重启软件。</summary>
    private void OnEthStatusTick()
    {
        var interval = EthProbeInterval();
        if (_ethStatusTimer is not null && _ethStatusTimer.Interval != interval) _ethStatusTimer.Interval = interval;
        _ = PollStationEthernetStatusAsync();
    }

    internal void StopEthStatusPolling()
    {
        Volatile.Write(ref _ethPollPaused, 1);
        _ethStatusTimer?.Stop();
        _ethStatusTimer = null;
    }

    /// <summary>
    /// 测试运行期间暂停后台 4s 以太网探活（尤其是独立的 NwSwitchProbe 进程对交换机端口执行 ping/StopAndClear），
    /// 彻底避免探活抢占交换机或向正在打流的 iperf3 客户端发中断信号；测试结束后自动恢复待机状态刷新。
    /// </summary>
    internal void SetEthStatusPollingPaused(bool paused)
    {
        Volatile.Write(ref _ethPollPaused, paused ? 1 : 0);
        if (paused)
        {
            _ethStatusTimer?.Stop();
            return;
        }
        if (_ethStatusTimer is not null && !IsShuttingDown)
        {
            _ethStatusTimer.Start();
            _ = PollStationEthernetStatusAsync();
        }
    }

    private (string T1P5Ip, string T1P6Ip, string TxIp) ResolveScriptEthernetTargets()
    {
        var tuning = Project.Uts.Tuning ?? new RuntimeTuning();   // 「高级参数」：脚本没写地址时的默认目标
        var t1P5 = tuning.T1P5TargetIp;
        var t1P6 = tuning.T1P6TargetIp;
        var tx = tuning.DutIp;
        if (_script is null) return (t1P5, t1P6, tx);
        foreach (var item in _script.Items)
        {
            var lvType = item.Params.GetString("lv_type");
            if (lvType.Equals("TSNS1", StringComparison.OrdinalIgnoreCase))
            {
                var m = System.Text.RegularExpressions.Regex.Match(item.Params.GetString("tsn_cmd"), @"\b\d{1,3}(?:\.\d{1,3}){3}\b");
                if (m.Success) t1P5 = m.Value;
            }
            else if (lvType.Equals("TSNS2", StringComparison.OrdinalIgnoreCase))
            {
                var m = System.Text.RegularExpressions.Regex.Match(item.Params.GetString("tsn_cmd"), @"\b\d{1,3}(?:\.\d{1,3}){3}\b");
                if (m.Success) t1P6 = m.Value;
            }
            else if (lvType.Equals("EthP7", StringComparison.OrdinalIgnoreCase))
            {
                var m = System.Text.RegularExpressions.Regex.Match(item.Params.GetString("lv_command"), @"\b\d{1,3}(?:\.\d{1,3}){3}\b");
                if (m.Success) tx = m.Value;
            }
        }
        return (t1P5, t1P6, tx);
    }

    // 定时器与测试入口都由 UI 线程调用，重复的 Tick 不能覆盖尚未结束的探测任务。
    internal Task PollStationEthernetStatusAsync()
    {
        if (!_ethPollTask.IsCompleted || IsShuttingDown || !IsDv || Stations.Count == 0 || Volatile.Read(ref _ethPollPaused) != 0)
            return _ethPollTask;
        return _ethPollTask = PollStationEthernetCoreAsync();
    }

    private async Task PollStationEthernetCoreAsync()
    {
        try
        {
            var simulated = Project.UseSimulation;
            var txIpEndP7 = Project.Uts.TxIpEndP7.ToArray();
            var txIpEndP8 = Project.Uts.TxIpEndP8.ToArray();
            var probeTuning = Project.Uts.Tuning ?? new RuntimeTuning();
            var probeTimeoutMs = probeTuning.EthProbeTimeoutMs;
            var pingTimeoutMs = probeTuning.EthPingTimeoutMs;
            var (t1P5Ip, t1P6Ip, defaultTxIp) = ResolveScriptEthernetTargets();
            var snapshot = Stations.Select(s =>
            {
                var sw = _bench.Station(s.Index)?.LegacySwitchEndpoints;
                var ep1 = sw is not null && sw.TryGetValue("TestIP_1", out var v1) ? v1 : $"192.168.246.201/{s.Index + 1}";
                var ep2 = sw is not null && sw.TryGetValue("TestIP_2", out var v2) ? v2 : $"192.168.246.202/{s.Index + 1}";
                var txIp = !string.IsNullOrWhiteSpace(s.EcuIp) && System.Net.IPAddress.TryParse(s.EcuIp.Trim(), out _)
                    ? s.EcuIp.Trim()
                    : defaultTxIp;
                return (Station: s, Index: s.Index, Enabled: s.Enabled, EcuConnected: s.EcuConnected,
                    Ep1: ep1, Ep2: ep2, TxIp: txIp);
            }).ToArray();

            var results = new (StationViewModel Station, bool? T1P5, bool? T1P6, bool? Tx, string L1, string L2, string Ltx)[snapshot.Length];
            await Task.Run(async () =>
            {
                for (var i = 0; i < snapshot.Length; i++)
                {
                    if (Volatile.Read(ref _ethPollPaused) != 0 || IsShuttingDown) return;
                    var item = snapshot[i];
                    var l1 = $"{item.Ep1} → {t1P5Ip}";
                    var l2 = $"{item.Ep2} → {t1P6Ip}";
                    var ltx = item.TxIp;
                    if (!item.Enabled)
                    {
                        results[i] = (item.Station, false, false, false, l1, l2, ltx);
                        continue;
                    }
                    if (simulated)
                    {
                        results[i] = (item.Station, item.EcuConnected, item.EcuConnected, item.EcuConnected, l1, l2, ltx);
                        continue;
                    }
                    if (ScriptLabViewExecutor.IsStationSleepQuiet(item.Index))
                    {
                        // 休眠静音期禁止发送任何以太网 Ping / 交换机探活帧，避免周期网络包唤醒休眠中的 DUT
                        results[i] = (item.Station, false, false, false, l1, l2, ltx);
                        continue;
                    }
                    if (ScriptLabViewExecutor.IsAnyTsnJobActive())
                    {
                        // 任意工位正在执行 TSNS/iperf3 后台打流期间，禁止发送任何交换机/DUT 探活包，
                        // 保留当前在线灯状态（并由 TSNS/TSNR/EthP7 步骤结果实时被动刷新）。
                        results[i] = (item.Station, null, null, null, l1, l2, ltx);
                        continue;
                    }
                    using var cts = new CancellationTokenSource(probeTimeoutMs);
                    bool? txOk = false;
                    try { txOk = await ScriptLabViewExecutor.ProbeStationTxOnlineAsync(item.TxIp, item.Index, pingTimeoutMs, cts.Token, txIpEndP7, txIpEndP8, probeTuning).ConfigureAwait(false); }
                    catch { txOk = false; }

                    if (Volatile.Read(ref _ethPollPaused) != 0 || IsShuttingDown) return;
                    bool? t1P5Ok = ScriptLabViewExecutor.TryProbeStationSwitchT1Online(item.Ep1, t1P5Ip);

                    if (Volatile.Read(ref _ethPollPaused) != 0 || IsShuttingDown) return;
                    bool? t1P6Ok = ScriptLabViewExecutor.TryProbeStationSwitchT1Online(item.Ep2, t1P6Ip);

                    results[i] = (item.Station, t1P5Ok, t1P6Ok, txOk, l1, l2, ltx);
                }
            }).ConfigureAwait(false);

            if (Volatile.Read(ref _ethPollPaused) != 0 || IsShuttingDown) return;

            await _ui.InvokeAsync(() =>
            {
                foreach (var r in results)
                {
                    if (r.Station is null) continue;
                    r.Station.EthT1P5Endpoint = r.L1;
                    r.Station.EthT1P6Endpoint = r.L2;
                    r.Station.EthTxEndpoint = r.Ltx;
                    if (r.T1P5 is bool p5) r.Station.EthT1P5Online = p5;
                    if (r.T1P6 is bool p6) r.Station.EthT1P6Online = p6;
                    if (r.Tx is bool tx) r.Station.EthTxOnline = tx;
                }
            }, DispatcherPriority.Background);
        }
        catch { /* 后台探测异常不影响主流程 */ }
    }

    private void EndBatchProgress(bool completed)
    {
        _batchProgressTimer?.Stop();
        _batchProgressTimer = null;
        _batchClock?.Stop();
        UpdateBatchProgress(completed);
        _batchClock = null;
    }

    private static string FormatHourMin(TimeSpan d)
    {
        if (d < TimeSpan.Zero) d = TimeSpan.Zero;
        return $"{(long)d.TotalHours:00}:{d.Minutes:00}:{d.Seconds:00}";
    }

    // 剩余不足一秒仍显示一秒，仅在阶段结束时归零。
    private static string FormatPhaseTime(TimeSpan d)
    {
        var seconds = d <= TimeSpan.Zero ? 0 : (d.Ticks - 1) / TimeSpan.TicksPerSecond + 1;
        return $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
    }

    private static string FormatElapsed(TimeSpan duration)
    {
        if (duration.TotalSeconds < 60) return $"{duration.TotalSeconds:0.#}s";
        return $"{(long)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
    }

    private static string RoundLabel(TestCycle cycle) => cycle.TotalRounds > 0
        ? Loc.F("Progress.RoundOfTotal", cycle.Round, cycle.TotalRounds)
        : Loc.F("Progress.Round", cycle.Round);

    private static string RunModeLabel(RunMode mode, string testKind) => mode switch
    {
        RunMode.EeBatch => Loc.T(testKind == nameof(TestKind.EMC) ? "RunMode.EmcBatch" : "RunMode.EeBatch"),
        RunMode.PtBatch => Loc.T("RunMode.PtBatch"),
        RunMode.DvPvAuto => Loc.T("RunMode.DvPvAuto"),
        _ => Loc.T("RunMode.Selected"),
    };
}
