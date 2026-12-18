using System.Text.Json.Nodes;
using FigKeyTestSuite.Core.Comm.Uds;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;
using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>UDS RoutineControl(31 03) 遇到字节 4 = 0x05（执行中）时持续轮询等待完成，不提前消耗重试次数。</summary>
public sealed class UdsRoutinePollingTests
{
    private sealed class SequenceUdsTransport(params byte[][] replies) : IUdsTransport
    {
        private readonly Queue<byte[]> _replies = new(replies);
        public List<string> Sent { get; } = new();
        public string Name => "SequenceStub";
        public bool IsConnected => true;
        public event Action<bool>? ConnectionChanged { add { } remove { } }

        public Task SendAsync(byte[] uds, bool functional, CancellationToken ct)
        {
            Sent.Add(ScriptFormat.Hex(uds));
            return Task.CompletedTask;
        }

        public Task<byte[]> ReceiveAsync(int timeoutMs, CancellationToken ct) =>
            _replies.Count > 0
                ? Task.FromResult(_replies.Dequeue())
                : Task.FromException<byte[]>(new TimeoutException("No more stub replies"));

        public void DiscardPending() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void IsRoutineInProgress_matches_only_31_03_with_same_rid_and_status_05()
    {
        var req = ScriptFormat.ParseHex("31 03 C0 09");
        Assert.True(ScriptUdsExecutor.IsRoutineInProgress(req, ScriptFormat.ParseHex("71 03 C0 09 05 29 01")));
        Assert.False(ScriptUdsExecutor.IsRoutineInProgress(req, ScriptFormat.ParseHex("71 03 C0 09 04 29 01 01 32")));
        Assert.False(ScriptUdsExecutor.IsRoutineInProgress(req, ScriptFormat.ParseHex("71 03 C1 F2 05 23 05")));
        Assert.False(ScriptUdsExecutor.IsRoutineInProgress(ScriptFormat.ParseHex("31 01 C0 09 29 01"), ScriptFormat.ParseHex("71 03 C0 09 05 29 01")));
    }

    [Fact]
    public async Task StartThenResult_keeps_polling_past_retryCount_while_ecu_replies_05_in_progress()
    {
        // 模拟 GNSS_PPS_1P8 PWM_Read (3|UDS): 前 5 次 31 03 返回 05（超过 retry_count=3），第 6 次返回 04 完成
        var transport = new SequenceUdsTransport(
            ScriptFormat.ParseHex("71 01 C0 09"),
            ScriptFormat.ParseHex("71 03 C0 09 05 29 01"),
            ScriptFormat.ParseHex("71 03 C0 09 05 29 01"),
            ScriptFormat.ParseHex("71 03 C0 09 05 29 01"),
            ScriptFormat.ParseHex("71 03 C0 09 05 29 01"),
            ScriptFormat.ParseHex("71 03 C0 09 05 29 01"),
            ScriptFormat.ParseHex("71 03 C0 09 04 29 01 00 01 32")
        );
        await using var uds = new UdsClient(transport) { P2ClientMs = 500 };
        await using var hub = new DeviceHub { Uds = uds };

        var item = new TestItemDefinition
        {
            Id = "GNSS_Test-R019",
            Name = "DCAN(U)::GNSS_PPS_1P8 PWM_Read",
            Group = "GNSS_Test",
            Executor = ScriptFormat.UdsExecutor,
            Params = new JsonObject
            {
                ["request"] = "31 01 C0 09 29 01",
                ["expect"] = "71 03 C0 09 04 29 01",
                ["uds_start_then_result"] = true,
                ["result_request"] = "31 03 C0 09",
                ["start_expect"] = "71 01 C0 09",
                ["retry_count"] = 3,
                ["retry_delay_ms"] = 10,
                ["judges"] = new JsonArray
                {
                    new JsonObject { ["kind"] = "F", ["name"] = "Fre", ["data"] = "Byte;8,2", ["factor"] = 1, ["offset"] = 0, ["min"] = 1, ["max"] = 1 },
                    new JsonObject { ["kind"] = "F", ["name"] = "Duty", ["data"] = "Byte;10,1", ["factor"] = 1, ["offset"] = 0, ["min"] = 25, ["max"] = 75 },
                },
            },
        };

        var result = new TestResult { ItemId = item.Id, Name = item.Name };
        var ctx = new TestContext { Hub = hub, Profile = ProfileFactory.CreateDvWorkbook(), Project = new TestProject(), Run = new RunRecord(), Log = _ => { } };
        await new ScriptUdsExecutor().ExecuteAsync(item, result, ctx, CancellationToken.None);

        Assert.Equal(TestStatus.Pass, result.Status);
        // 1 次 31 01 + 6 次 31 03
        Assert.Equal(7, transport.Sent.Count);
        Assert.Equal("31 01 C0 09 29 01", transport.Sent[0]);
        Assert.All(transport.Sent.Skip(1), s => Assert.Equal("31 03 C0 09", s));
    }

    [Fact]
    public async Task StartThenResult_also_polls_05_when_expect_is_only_4_bytes_like_ReadGNSS()
    {
        // ReadGNSS 的 expect 只有 "71 03 C1 F2"（不含 04），7 字节 05 响应虽然前 4 字节匹配但字节长度不够导致 judges 失败
        var transport = new SequenceUdsTransport(
            ScriptFormat.ParseHex("71 01 C1 F2"),
            ScriptFormat.ParseHex("71 03 C1 F2 05 23 05"),
            ScriptFormat.ParseHex("71 03 C1 F2 05 23 05"),
            ScriptFormat.ParseHex("71 03 C1 F2 05 23 05"),
            ScriptFormat.ParseHex("71 03 C1 F2 05 23 05"),
            ScriptFormat.ParseHex("71 03 C1 F2 04 23 05 01 0C 08 00 01")
        );
        await using var uds = new UdsClient(transport) { P2ClientMs = 500 };
        await using var hub = new DeviceHub { Uds = uds };

        var item = new TestItemDefinition
        {
            Id = "GNSS_Test-R003",
            Name = "DCAN(U)::ReadGNSS",
            Group = "GNSS_Test",
            Executor = ScriptFormat.UdsExecutor,
            Params = new JsonObject
            {
                ["request"] = "31 01 C1 F2 23 05",
                ["expect"] = "71 03 C1 F2",
                ["uds_start_then_result"] = true,
                ["result_request"] = "31 03 C1 F2",
                ["start_expect"] = "71 01 C1 F2",
                ["retry_count"] = 3,
                ["retry_delay_ms"] = 10,
                ["judges"] = new JsonArray
                {
                    new JsonObject { ["kind"] = "F", ["name"] = "GPS", ["data"] = "Byte;8,1", ["factor"] = 1, ["offset"] = 0, ["min"] = 1, ["max"] = 1 },
                    new JsonObject { ["kind"] = "F", ["name"] = "BD", ["data"] = "Byte;9,1", ["factor"] = 1, ["offset"] = 0, ["min"] = 5, ["max"] = 23 },
                },
            },
        };

        var result = new TestResult { ItemId = item.Id, Name = item.Name };
        var ctx = new TestContext { Hub = hub, Profile = ProfileFactory.CreateDvWorkbook(), Project = new TestProject(), Run = new RunRecord(), Log = _ => { } };
        await new ScriptUdsExecutor().ExecuteAsync(item, result, ctx, CancellationToken.None);

        Assert.Equal(TestStatus.Pass, result.Status);
        Assert.Equal(6, transport.Sent.Count);
    }
}
