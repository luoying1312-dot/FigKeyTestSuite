using FigKeyTestSuite.Core.Comm.Rsu;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>矩阵卡配置（Configure.ini）：多点位信号、指定矩阵卡、校验，以及脚本 Relay 命令按配置切换。</summary>
public sealed class RsuMatrixConfigTests
{
    private const string Sample = """
        ; 酷翼台架矩阵
        [Matrix]
        Name = Kuyi CCU
        Slot=1
        A7_FL+=2C5
        Current_N=1C1, 2C2   ; 一组两个点位
        SPK_C+=M32X4-2:3C9
        Slot = 2
        a7_fl+ = 2C13
        BigCard=M48X2-1:2C40
        """;

    [Fact]
    public void Parser_reads_multi_point_signals_card_prefixes_and_skips_other_keys()
    {
        var points = RsuMatrixConfig.Parse(Sample.Split('\n'));

        Assert.Equal(6, points.Count);
        var group = points.Where(p => p.SlotIndex == 1 && p.SignalName == "Current_N").ToList();
        Assert.Equal(["1C1", "2C2"], group.Select(p => p.ToString()));
        var spk = points.Single(p => p.SignalName == "SPK_C+");
        Assert.Equal(("M32X4-2", (byte)3, (byte)9), (spk.CardName, spk.Bus, spk.Channel));
        Assert.Equal("M32X4-2:3C9", spk.ToString());
        Assert.Equal("M32X4-1", group[0].CardName);
        Assert.Equal((byte)40, points.Single(p => p.SignalName == "BigCard").Channel);
    }

    [Theory]
    [InlineData("Slot=1\nX=5C1", "bus 1-4")]                       // M32X4 只有 4 条总线
    [InlineData("Slot=1\nX=1C33", "channel 1-32")]
    [InlineData("Slot=1\nX=M48X2-1:3C1", "bus 1-2")]
    [InlineData("Slot=1\nX=L2402-1:1C1", "not a matrix card")]
    [InlineData("Slot=1\nX=1C1,2C1", "used twice")]                // 同一信号两个点位抢同一通道
    [InlineData("Slot=1\nX=1C1\nx=2C2", "Ambiguous")]              // 同一 Module 信号重名（不分大小写）
    [InlineData("Slot=1\nX=1C1,abc", "Invalid RSU matrix point")]
    public void Parser_rejects_bad_points(string text, string message)
    {
        var ex = Assert.Throws<InvalidDataException>(() => RsuMatrixConfig.Parse(text.Split('\n')));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void Written_config_round_trips_through_the_driver()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fk-matrix-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "Configure.ini");
            var points = RsuMatrixConfig.Parse(Sample.Split('\n'));
            Assert.Null(RsuMatrixConfig.Write(path, points, new DateTime(2026, 12, 16, 22, 0, 0)));

            using var rsu = new LxiRsuClient(simulated: false);
            rsu.LoadMatrixMapFromIni(path);
            Assert.Equal(points.OrderBy(p => p.SlotIndex).ThenBy(p => p.ToString()), rsu.GetMatrixMapSnapshot().OrderBy(p => p.SlotIndex).ThenBy(p => p.ToString()));
            Assert.Equal(2, rsu.FindMatrixRoutes(1, "current_n").Count);
            Assert.Equal((byte)1, rsu.MatrixMap[(1, "Current_N")].Bus); // 兼容单点调用方：取第一个点位

            var backup = RsuMatrixConfig.Write(path, points.Take(1), new DateTime(2026, 12, 16, 22, 1, 0));
            Assert.Equal(path + ".bak-20261216220100", backup);
            Assert.Throws<InvalidDataException>(() => RsuMatrixConfig.Write(path, [new RsuMatrixPoint("X", 1, 9, 1)], DateTime.Now));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Script_relay_command_switches_every_point_of_the_signal_on_its_card()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        rsu.CardPositions["M32X4-2"] = 9;
        rsu.ApplyMatrixPoints(RsuMatrixConfig.Parse(Sample.Split('\n')));

        // Module 1：Current_N 一组两个点位都接通
        var on = await rsu.ExecuteNamedSwitchAsync("Current_N_T", slotIndex: 0);
        Assert.Contains("BUS1", on);
        Assert.Equal(1, rsu.GetMatrixChannelBus(2, 1));
        Assert.Equal(2, rsu.GetMatrixChannelBus(2, 2));
        Assert.True(rsu.GetNamedRelayStates()["Current_N_T"]);

        // 指定矩阵卡的点位发到那张卡；信号名不分大小写
        await rsu.ExecuteNamedSwitchAsync("spk_c+-T", slotIndex: 0);
        Assert.Equal(3, rsu.GetMatrixChannelBus(9, 9));

        // 断开
        await rsu.ExecuteNamedSwitchAsync("Current_N-F", slotIndex: 0);
        Assert.Equal(0, rsu.GetMatrixChannelBus(2, 1));
        Assert.Equal(0, rsu.GetMatrixChannelBus(2, 2));

        // Module 2 用自己的点位
        await rsu.ExecuteNamedSwitchAsync("A7_FL+_T", slotIndex: 1);
        Assert.Equal(2, rsu.GetMatrixChannelBus(2, 13));
    }

    [Fact]
    public async Task Hardware_switch_with_an_unconfigured_card_sends_nothing()
    {
        using var rsu = new LxiRsuClient(simulated: false) { TimeoutMs = 50 };
        rsu.CardPositions["M32X4-1"] = 2;
        rsu.ApplyMatrixPoints([new RsuMatrixPoint("Grp", 1, 1, 1), new RsuMatrixPoint("Grp", 1, 2, 5, "M32X4-2")]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rsu.ExecuteNamedSwitchAsync("Grp-T", 0));
        Assert.Contains("M32X4-2", ex.Message);
        Assert.Empty(rsu.SentFrames); // 先解析全部点位，缺板卡时一帧都不发
    }
}
