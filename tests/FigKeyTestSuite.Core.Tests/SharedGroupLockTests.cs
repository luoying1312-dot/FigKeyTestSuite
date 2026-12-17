using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>多工位共享仪器独占分组锁：跳过组内不可用步骤时不断锁，离开分组时及时释放。</summary>
public sealed class SharedGroupLockTests
{
    private sealed class RecordingExecutor(string key, Func<TestItemDefinition, TestContext, CancellationToken, Task> body) : ITestExecutor
    {
        public string Key => key;

        public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
        {
            await body(item, ctx, ct).ConfigureAwait(false);
            result.Status = TestStatus.Pass;
            result.Message = "OK";
        }
    }

    private static TestItemDefinition MakeItem(string id, string group, string executor, string sequence = "S", string? lvType = null)
    {
        var p = new JsonObject { [ScriptFormat.GroupSequenceParam] = sequence };
        if (lvType is not null) p["lv_type"] = lvType;
        return new TestItemDefinition { Id = id, Name = id, Group = group, Executor = executor, Params = p };
    }

    [Fact]
    public async Task Exclusive_group_keeps_lock_across_skipped_unavailable_step()
    {
        var bench = new SharedBenchCoordinator(null, null);
        bench.BeginRun([0, 1]);
        var trace = new ConcurrentQueue<string>();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredCount = 0;

        await using var hub0 = new DeviceHub { SharedBench = bench };
        await using var hub1 = new DeviceHub { SharedBench = bench };
        var reg0 = new ExecutorRegistry();
        var reg1 = new ExecutorRegistry();

        async Task RunStep(TestItemDefinition item, TestContext ctx, CancellationToken ct)
        {
            trace.Enqueue($"S{ctx.StationIndex}:{item.Id}");
            if (item.Id == "RF1" && Interlocked.Increment(ref enteredCount) == 1)
            {
                firstEntered.TrySetResult();
                await Task.Delay(80, ct);
            }
            else if (item.Id == "RF2")
            {
                await Task.Delay(40, ct);
            }
        }

        reg0.Register(new RecordingExecutor("test.rf", RunStep));
        reg1.Register(new RecordingExecutor("test.rf", RunStep));

        var items = new[]
        {
            MakeItem("RF1", "RF_TX_FAST", "test.rf"),
            MakeItem("BAD_UDS_500", "RF_TX_FAST", ScriptFormat.UnavailableExecutor),
            MakeItem("RF2", "RF_TX_FAST", "test.rf"),
        };

        var profile = ProfileFactory.CreateDvWorkbook();
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = false };
        var s0 = new StationConfig { Index = 0, Name = "Station 1", Enabled = true };
        var s1 = new StationConfig { Index = 1, Name = "Station 6", Enabled = true };

        var task0 = new TestEngine(hub0, reg0).RunAsync(profile, project, items, RunMode.DvPvAuto, s0);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // 确认第二个工位已经在等锁，如果第一个工位在 BAD_UDS_500 误释放锁，第二个工位会立刻插队
        var task1 = new TestEngine(hub1, reg1).RunAsync(profile, project, items, RunMode.DvPvAuto, s1);

        var runs = await Task.WhenAll(task0, task1).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(runs, r => Assert.Equal(TestStatus.Skipped, r.Results.Single(x => x.ItemId == "BAD_UDS_500").Status));

        var order = trace.ToArray();
        Assert.Equal(4, order.Length);
        // 同一工位的 RF1 与 RF2 必须连续执行，不能被另一工位插队拆开
        Assert.Equal(order[0][..2], order[1][..2]);
        Assert.Equal(order[2][..2], order[3][..2]);
        Assert.NotEqual(order[0][..2], order[2][..2]);
    }

    [Fact]
    public async Task Leaving_exclusive_group_into_skipped_other_group_releases_lock()
    {
        var bench = new SharedBenchCoordinator(null, null);
        bench.BeginRun([0, 1]);
        var s0EnteredOther = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseS0 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var hub0 = new DeviceHub { SharedBench = bench };
        await using var hub1 = new DeviceHub { SharedBench = bench };
        var reg0 = new ExecutorRegistry();
        var reg1 = new ExecutorRegistry();

        reg0.Register(new RecordingExecutor("test.rf", (_, _, _) => Task.CompletedTask));
        reg0.Register(new RecordingExecutor("test.block", async (_, _, ct) =>
        {
            s0EnteredOther.TrySetResult();
            await releaseS0.Task.WaitAsync(ct);
        }));
        reg1.Register(new RecordingExecutor("test.rf", (_, _, _) => Task.CompletedTask));

        var items0 = new[]
        {
            MakeItem("RF1", "RF_TX_FAST", "test.rf", "S"),
            MakeItem("SKIP_OTHER", "OTHER_GROUP", ScriptFormat.UnavailableExecutor, "P"),
            MakeItem("BLOCK_OTHER", "OTHER_GROUP", "test.block", "P"),
        };
        var items1 = new[]
        {
            MakeItem("RF1", "RF_TX_FAST", "test.rf", "S"),
        };

        var profile = ProfileFactory.CreateDvWorkbook();
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = false };

        var task0 = new TestEngine(hub0, reg0).RunAsync(profile, project, items0, RunMode.DvPvAuto,
            new StationConfig { Index = 0, Name = "Station 1", Enabled = true });
        await s0EnteredOther.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 工位 0 已离开 RF_TX_FAST 并停在 OTHER_GROUP，工位 1 必须能立刻拿到 RF_TX_FAST 锁完成
        var run1 = await new TestEngine(hub1, reg1).RunAsync(profile, project, items1, RunMode.DvPvAuto,
            new StationConfig { Index = 1, Name = "Station 6", Enabled = true }).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("PASS", run1.Overall);

        releaseS0.TrySetResult();
        await task0.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void ResolveSerialGroupLocks_unifies_custom_serial_group_with_rf_step()
    {
        var uds = MakeItem("S1", "CustomRfGroup", ScriptFormat.UdsExecutor, "S");
        var cmw = MakeItem("S2", "CustomRfGroup", ScriptFormat.LabViewExecutor, "S", "VS_W");
        var skip = MakeItem("S3", "CustomRfGroup", ScriptFormat.UnavailableExecutor, "S");
        var power = MakeItem("S4", "CustomRfGroup", ScriptFormat.LabViewExecutor, "S", "Power");
        var plainS = MakeItem("P1", "PlainSerial", ScriptFormat.UdsExecutor, "S");

        var locks = SharedBenchCoordinator.ResolveSerialGroupLocks([uds, cmw, skip, power, plainS]);

        Assert.Equal(SharedInstrumentLockKind.CmwRf, SharedBenchCoordinator.GetGroupLockKind(uds, locks));
        Assert.Equal(SharedInstrumentLockKind.CmwRf, SharedBenchCoordinator.GetGroupLockKind(cmw, locks));
        Assert.Equal(SharedInstrumentLockKind.CmwRf, SharedBenchCoordinator.GetGroupLockKind(skip, locks));
        Assert.Equal(SharedInstrumentLockKind.None, SharedBenchCoordinator.GetGroupLockKind(power, locks));
        Assert.Equal(SharedInstrumentLockKind.SerialGroup, SharedBenchCoordinator.GetGroupLockKind(plainS, locks));
    }
}
