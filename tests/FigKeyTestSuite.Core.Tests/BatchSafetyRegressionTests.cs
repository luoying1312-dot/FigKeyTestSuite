using System.Diagnostics;
using FigKeyTestSuite.Core.Bench;
using FigKeyTestSuite.Core.Comm.Can;
using FigKeyTestSuite.Core.Comm.Instruments;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Tests;

public sealed class BatchSafetyRegressionTests
{
    private sealed class Supply : IPowerSupply, ICurrentMeter
    {
        public List<bool> Outputs { get; } = [];
        public List<double> Voltages { get; } = [];
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockOutput { get; init; }
        public double? Reading { get; init; } = 14;
        public bool FailReading { get; init; }

        public Task SetVoltageAsync(double volts, CancellationToken ct = default)
        {
            Voltages.Add(volts);
            if (BlockOutput) return Task.CompletedTask;
            Entered.TrySetResult();
            return Resume.Task; // 模拟已进入底层驱动、无法取消的调用
        }

        public Task SetOutputAsync(bool on, CancellationToken ct = default)
        {
            Outputs.Add(on);
            if (!on || !BlockOutput) return Task.CompletedTask;
            Entered.TrySetResult();
            return Resume.Task;
        }

        public Task<double?> MeasureOutputVoltageAsync(CancellationToken ct = default) =>
            FailReading ? throw new IOException("readback failed") : Task.FromResult(Reading);

        public Task<double> MeasureCurrentmAAsync(CancellationToken ct = default) => Task.FromResult(100d);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_during_voltage_change_never_enables_after_cancel_and_rolls_back_in_flight_on(bool duringOn)
    {
        var psu = new Supply { BlockOutput = duringOn };
        var bench = new SharedBenchCoordinator(psu, null);
        using var stop = new CancellationTokenSource();
        bench.BeginRun([0], stop.Token);
        var step = bench.SetSharedVoltageAsync(0, 14, CancellationToken.None);
        await psu.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        psu.Resume.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => step);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bench.WaitForOperationsAsync());
        if (duringOn) Assert.Equal([true, false], psu.Outputs);
        else Assert.Empty(psu.Outputs);
    }

    [Fact]
    public async Task Step_timeout_while_blocked_in_voltage_driver_cancels_pending_output()
    {
        var psu = new Supply();
        var bench = new SharedBenchCoordinator(psu, null);
        using var timeout = new CancellationTokenSource();
        bench.BeginRun([0]);
        var step = bench.SetSharedVoltageAsync(0, 14, timeout.Token);
        await psu.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        timeout.Cancel();
        psu.Resume.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => step);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bench.WaitForOperationsAsync());
        Assert.Empty(psu.Outputs);
    }

    [Fact]
    public async Task Cancel_while_queued_for_power_lock_never_writes_the_supply()
    {
        var psu = new Supply();
        var bench = new SharedBenchCoordinator(psu, null);
        using var stop = new CancellationTokenSource();
        bench.BeginRun([0], stop.Token);
        Task step;
        using (await bench.AcquireSharedPowerLockAsync(-1, default))
        {
            step = bench.SetSharedVoltageAsync(0, 8, stop.Token);
            stop.Cancel();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => step);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bench.WaitForOperationsAsync());
        Assert.Empty(psu.Voltages);
        Assert.Empty(psu.Outputs);
    }

    [Fact]
    public async Task Canceled_sweep_only_restores_the_original_voltage()
    {
        var psu = new Supply();
        var bench = new SharedBenchCoordinator(psu, psu);
        using var stop = new CancellationTokenSource();
        bench.BeginRun([0], stop.Token);
        var sweep = bench.MeasureSweepAsync(0, [9, 16], 0, 14, CancellationToken.None);
        await psu.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        psu.Resume.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bench.WaitForOperationsAsync());
        Assert.Equal([9d, 14d], psu.Voltages);
    }

    [Theory]
    [InlineData(false, TestStatus.Fail)]
    [InlineData(true, TestStatus.Error)]
    public async Task Wrong_or_unreadable_voltage_aborts_dependent_steps(bool failReading, TestStatus expected)
    {
        var supply = new Supply { FailReading = failReading };
        supply.Resume.SetResult();
        await using var hub = new DeviceHub { SharedBench = new SharedBenchCoordinator(supply, null) };
        var step = new TestItemDefinition
        {
            Id = "POWER", Executor = ScriptFormat.LabViewExecutor, TimeoutMs = 10000,
            Params = new() { ["lv_type"] = "Power", ["lv_command"] = "8", ["retry_count"] = 3 }
        };
        var next = new TestItemDefinition { Id = "NEXT", Executor = ScriptFormat.WaitExecutor };
        var run = await new TestEngine(hub).RunAsync(ProfileFactory.Create(ProfileFactory.ProductA),
            new TestProject { UseSimulation = false }, [step, next], RunMode.DvPvAuto);
        Assert.Equal(expected, run.Results[0].Status);
        Assert.Equal(TestStatus.Aborted, run.Results[1].Status);
        Assert.Equal([true, false], supply.Outputs);
        Assert.True(run.Aborted);
        if (!failReading) Assert.Contains(run.Results[0].Measurements, m => m.Numeric == 14 && m.Pass == false);
    }

    [Fact]
    public async Task Pending_shutdown_survives_simulation_and_restart_until_retry_succeeds()
    {
        var directory = Directory.CreateTempSubdirectory("figkey-pending-").FullName;
        var file = Path.Combine(directory, "pending.json");
        var tracker = new SafeShutdownTracker(file);
        var targets = new HardwareShutdownTargets("test.fk", [new("TEST", "OFF", "", "")],
            new Dictionary<int, DmcManualConfig> { [2] = new() { Port = "TEST", ModuleId = 3 } }, null);
        tracker.RecordAttempt(false, true, true, "failed", targets: targets);
        tracker.RecordAttempt(true, true, true, "", simulated: true);
        Assert.True(tracker.HasPendingFailure);
        tracker.RecordAttempt(true, true, true, "", targets: targets with { Project = "other.fk" });
        Assert.True(tracker.HasPendingFailure);
        var restarted = new SafeShutdownTracker(file);
        Assert.Equal("TEST", restarted.Pending!.Targets!.Supplies.Single().Address);
        Assert.Equal(3, restarted.Pending.Targets.RelayBoards[2].ModuleId);
        await restarted.EnsureHardwareShutdownBeforeExitAsync(null, () => { }, _ => Task.FromResult(true));
        Assert.False(new SafeShutdownTracker(file).HasPendingFailure);
        Directory.Delete(directory);
    }

    [Fact]
    public async Task Pending_shutdown_is_not_lost_when_another_failure_arrives_during_retry()
    {
        var tracker = new SafeShutdownTracker();
        tracker.RecordAttempt(false, true, false, "first");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tracker.EnsureHardwareShutdownBeforeExitAsync(null, () => { }, _ =>
            {
                tracker.RecordAttempt(false, false, true, "second");
                return Task.FromResult(true);
            }));
        Assert.Equal("second", tracker.Pending!.Reason);
    }

    [Fact]
    public void Relay_switch_failure_invalidates_old_route()
    {
        var dmc = new DmcManualConfig { ModuleId = 1, CanRelays = new() { ["A"] = new(1, 3), ["B"] = new(1, 4) } };
        var bits = new string('0', 48).ToCharArray();
        string Read() => new(bits);
        string Send(string command)
        {
            if (command.Contains("DOC04")) return "REJECTED";
            bits[2] = command[^1];
            return command + ",OK";
        }
        Assert.True(dmc.OperateCanRelay("A", true, default, Read, Send));
        Assert.Throws<InvalidOperationException>(() => dmc.OperateCanRelay("B", true, default, Read, Send));
        Assert.Equal('0', bits[2]);
        Assert.False(dmc.HasRecentCanRelay("A", 1));
    }

    [Fact]
    public void Loading_legacy_profiles_adds_only_new_optional_definitions_in_memory()
    {
        var directory = Directory.CreateTempSubdirectory("figkey-profiles-").FullName;
        var path = Path.Combine(directory, "ProductA.profile.json");
        var profile = ProfileFactory.Create(ProfileFactory.ProductA);
        profile.Items.RemoveAll(item => item.Id is "DV-PC-12V" or "DV-BOOT-03" or "DV-BC-03" or "DV-PWR-01");
        profile.FindItem("DV-BOOT-01")!.TimeoutMs = 4321;
        ConfigStore.SaveProfile(profile, path);
        var original = File.ReadAllBytes(path);
        var loaded = Assert.Single(ConfigStore.LoadProfiles(directory));
        Assert.Equal(4321, loaded.FindItem("DV-BOOT-01")!.TimeoutMs);
        Assert.Null(loaded.FindItem("DV-PWR-01"));
        foreach (var id in new[] { "DV-PC-12V", "DV-BOOT-03", "DV-BC-03" })
            Assert.False(loaded.FindItem(id)!.DefaultSelected);
        Assert.Equal(original, File.ReadAllBytes(path));
        File.Delete(path);
        Directory.Delete(directory);
    }

    [Fact]
    public async Task Forwarding_deadline_never_adds_extra_retries_after_timeout()
    {
        using var bus = new ScriptCanBus(_ => (new VirtualCanAdapter(), new CanBusConfig { Channel = Guid.NewGuid().ToString() }));
        using var listener = bus.Listen(1, _ => true);
        var retries = 0;
        var response = await ScriptCanExecutor.WaitForForwardedResponseAsync(listener, 40, Stopwatch.StartNew(), _ => retries++, default);
        Assert.Null(response);
        Assert.Equal(0, retries);
    }

    [Fact]
    public async Task Response_in_forwarding_interval_prevents_duplicate_send()
    {
        using var bus = new ScriptCanBus(_ => (new VirtualCanAdapter(), new CanBusConfig { Channel = Guid.NewGuid().ToString() }));
        using var listener = bus.Listen(1, _ => true);
        var retries = 0;
        var wait = ScriptCanExecutor.WaitForForwardedResponseAsync(listener, 1000, Stopwatch.StartNew(), _ => retries++, default);
        listener.Offer(new CanFrame(0x123, [1, 2]));
        var frame = await wait;
        Assert.Equal(0x123u, frame!.Value.Id);
        Assert.Equal(0, retries);
    }

    [Fact]
    public async Task Selected_missing_bench_step_is_reported_as_partial_in_dv()
    {
        await using var hub = new DeviceHub();
        var project = new TestProject { ReportExcel = false, ReportPdf = false };
        var profile = ProfileFactory.Create(ProfileFactory.ProductA);
        await hub.StartSimulationAsync(profile);
        var run = await new TestEngine(hub).RunAsync(profile, project,
            [new() { Id = "TEST", Executor = ScriptFormat.WaitExecutor },
             new() { Id = "UNAVAILABLE", Executor = ScriptFormat.UnavailableExecutor }], RunMode.DvPvAuto);
        Assert.Equal("PARTIAL", run.Overall);
        Assert.Equal(1, run.UnavailableSteps);
        Assert.Equal(TestStatus.Skipped, run.Results[1].Status);
    }
}
