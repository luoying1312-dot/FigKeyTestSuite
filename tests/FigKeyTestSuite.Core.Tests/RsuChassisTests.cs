using FigKeyTestSuite.Core.Comm.Rsu;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>RSU 机箱可视化：板卡目录、槽位合成、扫描应答解析和界面需要的状态读取接口。</summary>
public sealed class RsuChassisTests
{
    [Theory]
    [InlineData("M32X4-1", LxiCardType.M32X4)]
    [InlineData("m48x2_1", LxiCardType.M48X2)]
    [InlineData("L2402-2", LxiCardType.L2402)]
    [InlineData("DIO45", LxiCardType.DIO45)]
    [InlineData("PWMI45-1", LxiCardType.PWMI45)]
    [InlineData("AO15 #1", LxiCardType.AO15)]
    public void Card_names_from_5u_ini_map_to_card_types(string name, LxiCardType expected)
    {
        Assert.True(RsuCardCatalog.TryParseCardName(name, out var type));
        Assert.Equal(expected, type);
    }

    [Theory]
    [InlineData("")]
    [InlineData("195")]
    [InlineData("Broadcast")]
    [InlineData("M32X")]
    [InlineData("Foo-1")]
    public void Unknown_card_names_are_rejected(string name) =>
        Assert.False(RsuCardCatalog.TryParseCardName(name, out _));

    [Fact]
    public void Catalog_matches_driver_channel_limits_and_load_modes()
    {
        var m32 = RsuCardCatalog.Find(LxiCardType.M32X4)!;
        Assert.Equal((RsuCardKind.Matrix, 32, 4, true), (m32.Kind, m32.Channels, m32.Buses, m32.HasBusResistor));
        var m48 = RsuCardCatalog.Find(LxiCardType.M48X2)!;
        Assert.Equal((RsuCardKind.Matrix, 48, 2, false), (m48.Kind, m48.Channels, m48.Buses, m48.HasBusResistor));
        Assert.Equal(5, RsuCardCatalog.Find(LxiCardType.L2402)!.LoadModes.Count);
        Assert.Equal([LxiLoadMode.LoadOff, LxiLoadMode.Load1OnPwrNc], RsuCardCatalog.Find(LxiCardType.L0430)!.LoadModes);
        Assert.Equal(15, RsuCardCatalog.Find(LxiCardType.AO15)!.Channels);
        Assert.Null(RsuCardCatalog.Find(LxiCardType.Broadcast));

        // 每种负载卡允许的状态字都能构造出帧，通道上限与驱动一致
        foreach (var spec in RsuCardCatalog.All.Where(s => s.Kind == RsuCardKind.Load))
        {
            foreach (var mode in spec.LoadModes)
                LxiRsuClient.BuildLoadSwitchFrame(spec.Type, 1, (byte)spec.Channels, mode);
            Assert.Throws<ArgumentOutOfRangeException>(() => LxiRsuClient.BuildLoadSwitchFrame(spec.Type, 1, (byte)(spec.Channels + 1), LxiLoadMode.LoadOff));
        }
    }

    [Fact]
    public void Default_simulated_chassis_shows_eight_configured_cards()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        var slots = RsuChassisLayout.Build(rsu.GetCardPositionsSnapshot(), null, rsu.ResolveCardIp);

        Assert.Equal(8, slots.Count);
        Assert.All(slots, s => Assert.Equal(RsuSlotState.Configured, s.State));
        Assert.Equal(LxiCardType.L2402, slots[0].EffectiveType);
        Assert.Equal("192.168.201.200", slots[0].IpAddress);
        Assert.Equal(LxiCardType.M32X4, slots[2].EffectiveType);
        Assert.True(RsuChassisLayout.IsPrimaryMatrixSlot(slots[2]));
        Assert.False(RsuChassisLayout.IsPrimaryMatrixSlot(slots[0]));
        Assert.Equal(LxiCardType.AO15, slots[7].EffectiveType);
    }

    [Fact]
    public void Scan_results_are_merged_with_the_configured_slots()
    {
        var configured = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase)
        {
            ["M32X4-1"] = 2,
            ["L2402-1"] = 3,
            ["DIO45-1"] = 4,
            ["AI45-1"] = 5,
            ["AO15-1"] = 6,
            ["PWMO45-1"] = 6,
        };
        LxiDiscoveredCard Card(LxiCardType t, byte p) => new(t, p, 1, 2, $"10.0.0.{p}");
        var detected = new[]
        {
            Card(LxiCardType.M32X4, 2),
            Card(LxiCardType.L1606, 3),
            Card(LxiCardType.DIO45, 4),
            Card(LxiCardType.M48X2, 12),
        };

        var slots = RsuChassisLayout.Build(configured, detected, p => $"ip{p}").ToDictionary(s => s.Position);

        Assert.Equal(RsuSlotState.Empty, slots[0].State);
        Assert.Equal("ip0", slots[0].IpAddress);
        Assert.Equal(RsuSlotState.Confirmed, slots[2].State);
        Assert.Equal("10.0.0.2", slots[2].IpAddress);
        Assert.Equal(RsuSlotState.Mismatch, slots[3].State);
        Assert.Equal(LxiCardType.L1606, slots[3].EffectiveType); // 控制按扫描到的型号
        Assert.Equal(RsuSlotState.Confirmed, slots[4].State);
        Assert.Equal(RsuSlotState.Missing, slots[5].State);
        Assert.Equal(RsuSlotState.Mismatch, slots[6].State); // 同一槽位配置了两张卡
        Assert.Equal("AO15-1 / PWMO45-1", slots[6].ConfiguredName);
        Assert.Equal(RsuSlotState.Detected, slots[12].State);
        Assert.Equal(LxiCardType.M48X2, slots[12].EffectiveType);
        Assert.Equal(13, slots.Count); // 0..12 连续显示
    }

    [Fact]
    public void Positions_beyond_the_contiguous_range_are_listed_without_filling_gaps()
    {
        var configured = new Dictionary<string, byte> { ["DIO45-1"] = 1, ["AI45-1"] = 40 };
        var slots = RsuChassisLayout.Build(configured, null, p => $"ip{p}");
        Assert.Equal(9, slots.Count); // 0..7 加 40
        Assert.Equal(40, slots[^1].Position);
        Assert.Equal(RsuSlotState.Configured, slots[^1].State);
    }

    [Fact]
    public void Discovery_parser_reads_every_valid_frame_in_a_datagram()
    {
        static byte[] Reply(LxiCardType type, byte pos, byte hw, byte sw)
        {
            var f = LxiRsuClient.BuildRsuFrame(type, pos, 0xFF, 0x01, hw, sw);
            f[0] = 0x55;
            f[1] = 0xAA;
            f[^1] = LxiRsuClient.ComputeChecksum(f.AsSpan(0, f.Length - 1));
            return f;
        }
        var bad = Reply(LxiCardType.AI45, 6, 0, 0);
        bad[^1] ^= 0xFF;
        var datagram = Reply(LxiCardType.M32X4, 2, 3, 7).Concat(bad).Concat(Reply(LxiCardType.DIO45, 4, 1, 1)).ToArray();

        var cards = LxiRsuClient.ParseDiscoveryReplies(datagram, "192.168.201.2");

        Assert.Equal(2, cards.Count);
        Assert.Equal(new LxiDiscoveredCard(LxiCardType.M32X4, 2, 3, 7, "192.168.201.2"), cards[0]);
        Assert.Equal(LxiCardType.DIO45, cards[1].CardType);
        Assert.Equal(4, cards[1].Position);
    }

    [Fact]
    public async Task Simulated_scan_returns_the_configured_cards()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        var cards = await rsu.ScanCardsAsync();
        Assert.Equal(8, cards.Count);
        Assert.Equal(LxiCardType.M32X4, cards.Single(c => c.Position == 2).CardType);
        Assert.Equal(0xFF, rsu.SentFrames[^1][2]);

        var slots = RsuChassisLayout.Build(rsu.GetCardPositionsSnapshot(), cards, rsu.ResolveCardIp);
        Assert.All(slots, s => Assert.Equal(RsuSlotState.Confirmed, s.State));
    }

    [Fact]
    public async Task M48x2_matrix_frames_use_their_own_channel_and_bus_limits()
    {
        var frame = LxiRsuClient.BuildMatrixSwitchFrame(LxiCardType.M48X2, 9, 48, 2);
        Assert.Equal(new byte[] { 0xAA, 0x55, 0xC2, 9, 0xA0, 0x01, 0x00, 0x0B, 48, 2 }, frame[..10]);
        Assert.Throws<ArgumentOutOfRangeException>(() => LxiRsuClient.BuildMatrixSwitchFrame(LxiCardType.M48X2, 9, 49, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => LxiRsuClient.BuildMatrixSwitchFrame(LxiCardType.M48X2, 9, 1, 3));
        Assert.Throws<ArgumentException>(() => LxiRsuClient.BuildMatrixSwitchFrame(LxiCardType.L2402, 9, 1, 1));
        Assert.Equal(LxiRsuClient.BuildMatrixSwitchFrame(LxiCardType.M32X4, 2, 5, 3), LxiRsuClient.BuildMatrixSwitchFrame(2, 5, 3));

        using var rsu = new LxiRsuClient(simulated: true);
        await rsu.SetMatrixChannelAsync(LxiCardType.M48X2, 9, 40, 2);
        Assert.Equal(2, rsu.GetMatrixChannelBus(9, 40));
        await rsu.ReleaseAllRelaysAsync(LxiCardType.M48X2, 9);
        Assert.Equal(0, rsu.GetMatrixChannelBus(9, 40));
    }

    [Fact]
    public async Task Output_state_getters_reflect_what_was_sent()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        Assert.Equal(0, rsu.GetMatrixBusResistorMask(2));
        await rsu.SetMatrixBusResistorAsync(2, 0x05);
        Assert.Equal(0x05, rsu.GetMatrixBusResistorMask(2));

        Assert.Null(rsu.GetAoVoltage(7, 3));
        await rsu.SetAoVoltageAsync(7, 3, 2.5);
        Assert.Equal(2.5, rsu.GetAoVoltage(7, 3));

        Assert.Null(rsu.GetPwmOutputState(5, 10));
        await rsu.SetPwmOutputAsync(5, 10, 1000, 25);
        Assert.Equal((1000d, 25d, true), rsu.GetPwmOutputState(5, 10));
        await rsu.ClearAllPwmOutputsAsync(5);
        Assert.Null(rsu.GetPwmOutputState(5, 10));
        Assert.Equal(new byte[] { 0xAA, 0x55, 0xD6, 5, 0xA1, 0xCE, 0x00, 0x0A, 0x00 }, rsu.SentFrames[^1][..9]);
        // 仿真回读跟着清零
        Assert.Equal(0, (await rsu.ReadPwmInputAsync(4, 10)).FrequencyHz);
    }

    [Fact]
    public async Task Dio_output_readback_and_reset_keep_the_cache_in_step()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        await rsu.SetDioOutputPinAsync(3, 17, true);
        await rsu.SetDioOutputPinAsync(3, 45, true);

        var group2 = await rsu.ReadDioOutputGroupAsync(3, 0xB2);
        Assert.True(group2[1]);
        Assert.Equal(1, group2.Count(b => b));
        var group3 = await rsu.ReadDioOutputGroupAsync(3, 0xB3);
        Assert.True(group3[14]);

        await rsu.ResetDioOutputsAsync(3);
        Assert.False(rsu.GetDioOutputPin(3, 17));
        Assert.False(rsu.GetDioOutputPin(3, 45));
        Assert.All(await rsu.ReadDioOutputGroupAsync(3, 0xB2), Assert.False);
        // 三组各写一帧 15 个 0
        var writes = rsu.SentFrames.Where(f => f.Length == 25 && f[4] == 0xA1 && f[5] == 0x01).TakeLast(3).ToList();
        Assert.Equal(new byte[] { 0xB1, 0xB2, 0xB3 }, writes.Select(f => f[8]).ToArray());
        Assert.All(writes, f => Assert.All(f[9..24], b => Assert.Equal(0, b)));
    }

    [Fact]
    public void Snapshots_are_copies()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        var positions = rsu.GetCardPositionsSnapshot();
        rsu.CardPositions["NEW-1"] = 20;
        Assert.False(positions.ContainsKey("NEW-1"));

        var map = rsu.GetMatrixMapSnapshot();
        Assert.Equal(rsu.MatrixMap.Count, map.Count);
        Assert.Equal(1, map[0].SlotIndex);
    }

    [Fact]
    public void Vci_cards_come_from_station_bindings_and_scan_results()
    {
        var bindings = new[]
        {
            (0, "CAN1", "FKVCI:0:0"), (0, "CAN2", "FKVCI:0:1"), (0, "LIN", "FKVCI:0:0"),
            (1, "CAN1", "FKVCI:192.168.201.131:2"), (1, "LIN", "FKVCI:1:3"),
            (2, "CAN1", "PCAN_USBBUS1"), (3, "CAN1", "FKVCI:bad"), (4, "LIN", ""),
        };

        var before = VciChassisLayout.Build(bindings, null);
        Assert.Equal([0, 1], before.Select(c => c.DeviceIndex));
        Assert.All(before, c => Assert.Equal(RsuSlotState.Configured, c.State));
        Assert.Equal("192.168.201.130", before[0].IpAddress);
        // 每张 CAN / LIN 卡固定 6 路 CAN、6 路 LIN，型号 FKVCI
        Assert.All(before, c => Assert.Equal((6, 6, "FKVCI"), (c.CanChannels, c.LinChannels, c.Model)));
        Assert.Empty(before[0].OutOfRange);
        Assert.Equal("CAN2", Assert.Single(before[0].CanUses(1)).Role);
        Assert.Equal(0, Assert.Single(before[0].LinUses(0)).StationIndex);
        Assert.Equal(1, Assert.Single(before[1].CanUses(2)).StationIndex);

        var after = VciChassisLayout.Build(bindings, [0, 5]).ToDictionary(c => c.DeviceIndex);
        Assert.Equal(RsuSlotState.Confirmed, after[0].State);
        Assert.Equal(RsuSlotState.Missing, after[1].State);
        Assert.Equal(RsuSlotState.Detected, after[5].State);
        Assert.Empty(after[5].Uses);
    }

    [Fact]
    public void Merging_a_scan_adds_unconfigured_slots_and_reports_conflicts()
    {
        var configured = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase) { ["M32X4-1"] = 2, ["L2402-1"] = 0, ["L2402-2"] = 3 };
        LxiDiscoveredCard Card(LxiCardType t, byte p) => new(t, p, 0, 0, $"ip{p}");
        var detected = new[]
        {
            Card(LxiCardType.L2402, 0), Card(LxiCardType.M32X4, 2), Card(LxiCardType.DIO45, 3),
            Card(LxiCardType.L2402, 5), Card(LxiCardType.DIO45, 6), Card((LxiCardType)0xEA, 7),
        };

        var merge = RsuCardMap.MergeDetected(configured, detected);

        Assert.Equal(["L2402-3=5", "DIO45-1=6"], merge.Added);
        Assert.Single(merge.Conflicts);
        Assert.Contains("L2402-2", merge.Conflicts[0]);
        Assert.Equal(3, merge.Map["L2402-2"]); // 冲突的槽位不改
        Assert.Equal(5, merge.Map["L2402-3"]);
        Assert.Equal(5, merge.Map.Count);
    }

    [Fact]
    public void Written_card_map_reads_back_and_keeps_a_backup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fk-rsu-map-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "5U.ini");
            var map = new Dictionary<string, byte> { ["M32X4-1"] = 2, ["DIO45-1"] = 3, ["L2402-1"] = 0 };
            var stamp = new DateTime(2026, 12, 16, 21, 30, 0);
            Assert.Null(RsuCardMap.Write(path, map, stamp));

            using var rsu = new LxiRsuClient(simulated: false);
            rsu.LoadCardPositionsFromIni(path);
            Assert.Equal(map.OrderBy(kv => kv.Key), rsu.GetCardPositionsSnapshot().OrderBy(kv => kv.Key));

            var backup = RsuCardMap.Write(path, new Dictionary<string, byte> { ["AI45-1"] = 6 }, stamp.AddMinutes(1));
            Assert.Equal(path + ".bak-20261216213100", backup);
            Assert.Contains("M32X4-1=2", File.ReadAllText(backup!));
            Assert.DoesNotContain("M32X4-1", File.ReadAllText(path));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Setting_the_card_map_path_keeps_the_rest_of_the_bench_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fk-rsu-bench-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var bench = Path.Combine(dir, "Bench.json");
            File.WriteAllText(bench, """
                {
                  "note": "现场台架",
                  "canBitrate": 250000,
                  "rsu": { "enabled": true, "subnetPrefix": "192.168.201", "port": 8080, "cardMapIniPath": "" },
                  "stations": [ { "dut": "DUT1", "canChannels": [ "FKVCI:0:0" ] } ]
                }
                """);

            Assert.Equal((Path.Combine(dir, "5U.ini"), false), RsuCardMap.ResolvePath("", bench));
            Assert.Equal((Path.Combine(dir, "maps", "a.ini"), true), RsuCardMap.ResolvePath("maps\\a.ini", bench));

            var backup = RsuCardMap.SetBenchCardMapPath(bench, "5U.ini", new DateTime(2026, 12, 16, 22, 0, 0));
            Assert.True(File.Exists(backup));

            var loaded = FigKeyTestSuite.Core.Bench.BenchConfig.LoadOrCreate(bench);
            Assert.Equal("5U.ini", loaded.Rsu.CardMapIniPath);
            Assert.True(loaded.Rsu.Enabled);
            Assert.Equal(250000, loaded.CanBitrate);
            Assert.Equal("现场台架", loaded.Note);
            Assert.Equal("FKVCI:0:0", Assert.Single(loaded.Stations).CanChannels.Single());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Station_bindings_beyond_six_channels_are_reported_out_of_range()
    {
        var cards = VciChassisLayout.Build([(3, "CAN2", "FKVCI:0:7"), (3, "CAN1", "FKVCI:0:5"), (5, "LIN", "FKVCI:0:6")], null);
        var card = Assert.Single(cards);
        Assert.Equal(["CAN2", "LIN"], card.OutOfRange.Select(u => u.Role).OrderBy(r => r));
        Assert.Equal("CAN1", Assert.Single(card.CanUses(5)).Role);
    }

    [Fact]
    public async Task Switching_between_simulation_and_hardware_clears_output_caches()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        await rsu.SetDioOutputPinAsync(3, 1, true);
        await rsu.SetMatrixChannelAsync(2, 4, 1);
        await rsu.SetLoadChannelAsync(LxiCardType.L2402, 0, 2, LxiLoadMode.Load1OnPwrNo);
        await rsu.SetAoVoltageAsync(7, 1, 2.5);
        await rsu.SetPwmOutputAsync(5, 1, 1000, 50);
        await rsu.ExecuteNamedSwitchAsync("BT_T", 0);
        rsu.Simulated = true; // 不变时不清
        Assert.True(rsu.GetDioOutputPin(3, 1));

        rsu.Simulated = false;

        // 仿真里点出的状态不能带到实机：否则下一次实机组写入会把仿真 DO 一并写高
        Assert.False(rsu.GetDioOutputPin(3, 1));
        Assert.Equal(0, rsu.GetMatrixChannelBus(2, 4));
        Assert.Equal(LxiLoadMode.LoadOff, rsu.GetLoadChannelMode(LxiCardType.L2402, 0, 2));
        Assert.Null(rsu.GetAoVoltage(7, 1));
        Assert.Null(rsu.GetPwmOutputState(5, 1));
        Assert.Empty(rsu.GetNamedRelayStates());
        Assert.NotEmpty(rsu.GetCardPositionsSnapshot()); // 槽位映射不受影响
    }

    [Fact]
    public void No_fkvci_devices_are_open_by_default() =>
        Assert.Empty(FigKeyTestSuite.Core.Comm.Fengke.FkVciCanAdapter.OpenDevices());
}