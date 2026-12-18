using System.Globalization;
using System.Text.RegularExpressions;
using FigKeyTestSuite.Core.Engine;
using FigKeyTestSuite.Core.Models;

namespace FigKeyTestSuite.Core.Scripts
{
    /// <summary>
    /// 原始 LabVIEW CameraPara 相机时序脚本命令的最小解析结果。
    /// </summary>
    internal sealed record LegacyCameraTiming(
        int CardIndex,
        int Channel,
        int Width,
        int Height,
        int FramesPerSecond)
    {
        private static readonly Regex CommandPattern = new Regex(
            @"^867[68]CamSettingJ([56])_CH([12])\[([0-9]+)_([0-9]+)_([0-9]+)_([0-9]+)_([0-9]+)\]$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static bool IsSupportedTiming(int width, int height, int fps) =>
            (width, height, fps) is (1920, 1080, 30) or (1920, 1080, 60) or (1920, 2160, 30);

        /// <summary>
        /// 解析单条 8676CamSetting / 8678CamSetting 脚本命令。
        /// </summary>
        public static LegacyCameraTiming Parse(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                throw new FormatException("Camera timing command cannot be null or whitespace.");
            }

            var match = CommandPattern.Match(command.Trim());
            if (!match.Success)
            {
                throw new FormatException($"Invalid legacy camera timing command: '{command}'.");
            }

            var jNumber = ParseInvariantInt(match.Groups[1].Value, command);
            var physicalChannel = ParseInvariantInt(match.Groups[2].Value, command);
            var cardIndex = ParseInvariantInt(match.Groups[3].Value, command);
            var zeroBasedChannel = ParseInvariantInt(match.Groups[4].Value, command);
            var width = ParseInvariantInt(match.Groups[5].Value, command);
            var height = ParseInvariantInt(match.Groups[6].Value, command);
            var framesPerSecond = ParseInvariantInt(match.Groups[7].Value, command);

            if (cardIndex != jNumber - 1)
            {
                throw new FormatException(
                    $"Card index {cardIndex} does not match J{jNumber} in command: '{command}'.");
            }

            if (zeroBasedChannel != physicalChannel - 1)
            {
                throw new FormatException(
                    $"Script channel {zeroBasedChannel} does not match CH{physicalChannel} in command: '{command}'.");
            }

            if (!IsSupportedTiming(width, height, framesPerSecond))
            {
                throw new FormatException(
                    $"Unsupported timing {width}x{height}@{framesPerSecond}; only 1920x1080@30, 1920x1080@60, and 1920x2160@30 are supported.");
            }

            return new LegacyCameraTiming(
                CardIndex: cardIndex,
                Channel: physicalChannel,
                Width: width,
                Height: height,
                FramesPerSecond: framesPerSecond);
        }

        private static int ParseInvariantInt(string value, string command)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                throw new FormatException($"Invalid integer '{value}' in command: '{command}'.");
            }

            return parsed;
        }

        internal async Task ExecuteAsync(TestContext ctx, TestItemDefinition item, TestResult result, CancellationToken ct)
        {
            var label = $"J{CardIndex + 1} CH{Channel} · {Width}×{Height}@{FramesPerSecond}";
            if (ctx.Simulated)
            {
                var passed = ctx.Hub.SimulateFailure?.Invoke(item) != true;
                result.Measurements.Add(Measurement.Text(label, "Simulated camera timing", null, passed));
                result.JudgeFromMeasurements();
                return;
            }

            var station = ctx.Hub.Bench?.Station(ctx.StationIndex);
            if (station is null || !station.LegacyCameraTimingCards.TryGetValue(CardIndex, out var route))
                throw new TestSetupException($"Configure the verified J{CardIndex + 1} camera timing board for this module.");

            var channel = $"LVDS {label} · {route.ServerIp}:5555";
            using var client = LegacyLvdsBoardTransport.Open(route, channel);
            var version = await LegacyLvdsBoardTransport.ExchangeAsync(client, channel, Convert.FromHexString("08000000400100B6"), result, ct).ConfigureAwait(false);
            if (version.Length != 12 ||
                !version.AsSpan(0, 7).SequenceEqual(Convert.FromHexString("0C000000400100")) ||
                Checksum(version.AsSpan(0, version.Length - 1)) != version[^1])
                throw new IOException("Camera timing board returned an invalid software-version reply.");

            var timing = BuildSetFrame();
            var configured = await LegacyLvdsBoardTransport.ExchangeAsync(client, channel, timing, result, ct).ConfigureAwait(false);
            if (!configured.AsSpan().SequenceEqual(timing))
                throw new IOException("Camera board did not echo the requested video timing. No save was sent.");

            var save = Convert.FromHexString("08000000510400A2");
            var saved = await LegacyLvdsBoardTransport.ExchangeAsync(client, channel, save, result, ct).ConfigureAwait(false);
            if (!saved.AsSpan().SequenceEqual(save))
                throw new IOException("Camera board did not acknowledge saving the video timing.");

            result.Measurements.Add(Measurement.Text(label, "Timing set and saved", null, true));
            result.JudgeFromMeasurements();
        }

        internal byte[] BuildSetFrame()
        {
            // Verified against live LabVIEW LvdsLog captures for 1920×1080@30 (8676),
            // 1920×1080@60 (8678 CH1), and 1920×2160@30 (8678 CH2): all share the same
            // porch/sync/polarity values (HFP=88, HSW=44, HBP=148, HPol=1, VFP=4, VSW=5, VBP=36, VPol=1).
            var frame = Convert.FromHexString("1B000000510201800738041E58002C009400010400050024000168");
            frame[6] = checked((byte)Channel);
            frame[7] = (byte)(Width & 0xFF);
            frame[8] = (byte)((Width >> 8) & 0xFF);
            frame[9] = (byte)(Height & 0xFF);
            frame[10] = (byte)((Height >> 8) & 0xFF);
            frame[11] = checked((byte)FramesPerSecond);
            frame[^1] = Checksum(frame.AsSpan(0, frame.Length - 1));
            return frame;
        }

        private static byte Checksum(ReadOnlySpan<byte> bytes)
        {
            var sum = 0;
            foreach (var value in bytes) sum += value;
            return (byte)(0xFF - (sum & 0xFF));
        }
    }
}
