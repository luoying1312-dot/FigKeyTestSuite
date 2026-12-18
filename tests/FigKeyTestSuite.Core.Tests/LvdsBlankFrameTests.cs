using FigKeyTestSuite.Core.Scripts;

namespace FigKeyTestSuite.Core.Tests;

/// <summary>LVDS 屏幕采集图片查找：按起始时间过滤历史残留旧图，仅展示本轮/本次会话新采集到的画面。</summary>
public sealed class LvdsBlankFrameTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "FigKeyLvdsFilterTest_" + Guid.NewGuid().ToString("N"));

    public LvdsBlankFrameTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void Touch(string fileName) => File.WriteAllBytes(Path.Combine(_dir, fileName), [1, 2, 3]);

    [Fact]
    public void Stale_images_before_since_are_ignored()
    {
        Touch("REF_20261215183040915.png");
        var since = new DateTime(2026, 12, 16, 14, 56, 24);
        Assert.Null(LvdsImageStore.LatestInDirectory(_dir, since));
    }

    [Fact]
    public void Fresh_image_at_or_after_since_is_returned()
    {
        Touch("REF_20261215183040915.png");
        Touch("REF_20261216145809123.png");
        var since = new DateTime(2026, 12, 16, 14, 56, 24);

        var latest = LvdsImageStore.LatestInDirectory(_dir, since);
        Assert.NotNull(latest);
        Assert.Equal("REF_20261216145809123.png", Path.GetFileName(latest.Path));
        Assert.False(latest.IsError);
    }

    [Fact]
    public void Latest_image_after_since_wins_including_error_frames()
    {
        Touch("REF_20261216145809123.png");
        Touch("ERR_20261216145815500.png");
        var since = new DateTime(2026, 12, 16, 14, 56, 24);

        var latest = LvdsImageStore.LatestInDirectory(_dir, since);
        Assert.NotNull(latest);
        Assert.Equal("ERR_20261216145815500.png", Path.GetFileName(latest.Path));
        Assert.True(latest.IsError);
    }

    [Fact]
    public void Without_since_returns_most_recent_image_for_compatibility()
    {
        Touch("REF_20261215183040915.png");
        var latest = LvdsImageStore.LatestInDirectory(_dir);
        Assert.NotNull(latest);
        Assert.Equal("REF_20261215183040915.png", Path.GetFileName(latest.Path));
    }
}
