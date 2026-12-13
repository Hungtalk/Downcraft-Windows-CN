using DownCraft.Core.Meta;

namespace DownCraft.Tests;

public class VersionChannelTests
{
    private static VersionSummary Version(string id, string type, int year = 2024) => new()
    {
        Id = id,
        Type = type,
        Url = "https://example.invalid/" + id + ".json",
        ReleaseTime = new DateTimeOffset(year, 6, 1, 12, 0, 0, TimeSpan.Zero),
    };

    private static VersionManifest Manifest(params VersionSummary[] versions) => new()
    {
        Latest = new LatestVersions
        {
            Release = versions.FirstOrDefault(v => string.Equals(v.Type, "release", StringComparison.Ordinal))?.Id,
            Snapshot = versions.FirstOrDefault(v => string.Equals(v.Type, "snapshot", StringComparison.Ordinal))?.Id,
        },
        Versions = [.. versions],
    };

    [Theory]
    [InlineData(VersionChannel.Release, "正式版")]
    [InlineData(VersionChannel.Snapshot, "快照版")]
    [InlineData(VersionChannel.AprilFools, "愚人节版")]
    [InlineData(VersionChannel.Legacy, "早期测试版")]
    [InlineData(VersionChannel.All, "全部版本")]
    public void DisplayNameUsesTheChineseLauncherVocabulary(VersionChannel channel, string expected) =>
        Assert.Equal(expected, VersionChannels.DisplayName(channel));

    [Theory]
    [InlineData("release", VersionChannel.Release)]
    [InlineData("RELEASE", VersionChannel.Release)]
    [InlineData("latest", VersionChannel.Release)]
    [InlineData("正式版", VersionChannel.Release)]
    [InlineData("snapshot", VersionChannel.Snapshot)]
    [InlineData("快照", VersionChannel.Snapshot)]
    [InlineData("april-fools", VersionChannel.AprilFools)]
    [InlineData("april_fools", VersionChannel.AprilFools)]
    [InlineData("愚人节版", VersionChannel.AprilFools)]
    [InlineData("legacy", VersionChannel.Legacy)]
    [InlineData("old", VersionChannel.Legacy)]
    [InlineData("早期测试版", VersionChannel.Legacy)]
    [InlineData("all", VersionChannel.All)]
    [InlineData("全部", VersionChannel.All)]
    public void TryParseAcceptsCliNamesAndChineseNames(string text, VersionChannel expected)
    {
        Assert.True(VersionChannels.TryParse(text, out var channel));
        Assert.Equal(expected, channel);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("banana")]
    public void TryParseRejectsUnknownValues(string? text) =>
        Assert.False(VersionChannels.TryParse(text, out _));

    [Fact]
    public void SelectableChannelsExcludeAll() =>
        Assert.Equal(
            [VersionChannel.Release, VersionChannel.Snapshot, VersionChannel.AprilFools, VersionChannel.Legacy],
            VersionChannels.Selectable);

    [Theory]
    [InlineData("release", VersionChannel.Release)]
    [InlineData("snapshot", VersionChannel.Snapshot)]
    [InlineData("old_beta", VersionChannel.Legacy)]
    [InlineData("old_alpha", VersionChannel.Legacy)]
    public void ClassifyUsesTheManifestTypeForOrdinaryVersions(string type, VersionChannel expected) =>
        Assert.Equal(expected, VersionChannels.Classify(Version("some-version", type)));

    [Theory]
    [InlineData("15w14a")]
    [InlineData("1.RV-Pre1")]
    [InlineData("3D Shareware v1.34")]
    [InlineData("20w14infinite")]
    [InlineData("22w13oneblockatatime")]
    [InlineData("23w13a_or_b")]
    [InlineData("24w14potato")]
    [InlineData("25w14craftmine")]
    [InlineData("26w14a")]
    public void ClassifyRecognisesEveryKnownAprilFoolsVersion(string id)
    {
        Assert.True(VersionChannels.IsAprilFools(id));
        Assert.Equal(VersionChannel.AprilFools, VersionChannels.Classify(Version(id, "snapshot")));
    }

    [Fact]
    public void AprilFoolsIdsAreCaseInsensitive()
    {
        Assert.True(VersionChannels.IsAprilFools("22W13ONEBLOCKATATIME"));
        Assert.Equal(VersionChannel.AprilFools, VersionChannels.Classify(Version("25W14CRAFTMINE", "snapshot")));
    }

    [Fact]
    public void RegularSnapshotsAreNotAprilFools()
    {
        Assert.False(VersionChannels.IsAprilFools("21w13a"));
        Assert.Equal(VersionChannel.Snapshot, VersionChannels.Classify(Version("21w13a", "snapshot")));
    }

    [Fact]
    public void ClassifyFallsBackForUnknownTypePrefixes()
    {
        // Unknown future "old_*" types still land in the legacy channel; everything else defaults
        // to a regular version rather than being dropped from every list.
        Assert.Equal(VersionChannel.Legacy, VersionChannels.Classify(Version("x1", "old_custom")));
        Assert.Equal(VersionChannel.Release, VersionChannels.Classify(Version("x2", "weird")));
    }

    [Fact]
    public void FilterKeepsManifestOrderAndOnlyMatchingChannels()
    {
        var manifest = Manifest(
            Version("26w14a", "snapshot", 2026),
            Version("1.21.8-rc-1", "snapshot", 2025),
            Version("1.21.8", "release", 2025),
            Version("1.20.1", "release", 2023),
            Version("b1.7.3", "old_beta", 2011),
            Version("a1.2.6", "old_alpha", 2010));

        Assert.Equal(
            ["26w14a"],
            VersionChannels.Filter(manifest.Versions, VersionChannel.AprilFools).Select(v => v.Id));
        Assert.Equal(
            ["1.21.8-rc-1"],
            VersionChannels.Filter(manifest.Versions, VersionChannel.Snapshot).Select(v => v.Id));
        Assert.Equal(
            ["1.21.8", "1.20.1"],
            VersionChannels.Filter(manifest.Versions, VersionChannel.Release).Select(v => v.Id));
        Assert.Equal(
            ["b1.7.3", "a1.2.6"],
            VersionChannels.Filter(manifest.Versions, VersionChannel.Legacy).Select(v => v.Id));
        Assert.Equal(6, VersionChannels.Filter(manifest.Versions, VersionChannel.All).Count);
    }

    [Fact]
    public void LatestPicksTheNewestEntryOfTheRequestedChannel()
    {
        var manifest = Manifest(
            Version("26w14a", "snapshot", 2026),
            Version("1.21.9-pre1", "snapshot", 2025),
            Version("1.21.8", "release", 2025),
            Version("1.20.1", "release", 2023),
            Version("b1.7.3", "old_beta", 2011));

        Assert.Equal("1.21.8", VersionChannels.Latest(manifest, VersionChannel.Release));
        Assert.Equal("1.21.9-pre1", VersionChannels.Latest(manifest, VersionChannel.Snapshot));
        Assert.Equal("26w14a", VersionChannels.Latest(manifest, VersionChannel.AprilFools));
        Assert.Equal("b1.7.3", VersionChannels.Latest(manifest, VersionChannel.Legacy));
        Assert.Equal("1.21.8", VersionChannels.Latest(manifest, VersionChannel.All));
    }

    [Fact]
    public void LatestReturnsNullWhenTheChannelIsEmpty()
    {
        var manifest = Manifest(Version("1.21.8", "release", 2025));
        Assert.Null(VersionChannels.Latest(manifest, VersionChannel.AprilFools));
        Assert.Null(VersionChannels.Latest(manifest, VersionChannel.Legacy));
    }

    [Fact]
    public void LatestFallsBackToTheManifestReleasePointerForRelease()
    {
        var manifest = Manifest(Version("1.21.8", "release", 2025));
        manifest.Latest.Release = "1.21.8";
        manifest.Versions.Clear();

        Assert.Equal("1.21.8", VersionChannels.Latest(manifest, VersionChannel.Release));
    }

    [Fact]
    public void CountAndDescribeReportEveryChannel()
    {
        var manifest = Manifest(
            Version("26w14a", "snapshot", 2026),
            Version("1.21.8-rc-1", "snapshot", 2025),
            Version("1.21.8", "release", 2025),
            Version("b1.7.3", "old_beta", 2011));

        Assert.Equal(1, VersionChannels.Count(manifest, VersionChannel.Release));
        Assert.Equal(1, VersionChannels.Count(manifest, VersionChannel.Snapshot));
        Assert.Equal(1, VersionChannels.Count(manifest, VersionChannel.AprilFools));
        Assert.Equal(1, VersionChannels.Count(manifest, VersionChannel.Legacy));
        Assert.Equal(4, VersionChannels.Count(manifest, VersionChannel.All));
        Assert.Equal("正式版 1 · 快照版 1 · 愚人节版 1 · 早期测试版 1", VersionChannels.DescribeCounts(manifest));
    }

    [Fact]
    public void MatchesTreatsAllAsAWildcard()
    {
        var isRelease = Version("1.21.8", "release");
        Assert.True(VersionChannels.Matches(isRelease, VersionChannel.All));
        Assert.True(VersionChannels.Matches(isRelease, VersionChannel.Release));
        Assert.False(VersionChannels.Matches(isRelease, VersionChannel.Snapshot));
    }

    [Fact]
    public void CliNamesRoundTripThroughTryParse()
    {
        foreach (var channel in VersionChannels.Selectable.Append(VersionChannel.All))
        {
            Assert.True(VersionChannels.TryParse(VersionChannels.CliName(channel), out var parsed));
            Assert.Equal(channel, parsed);
        }
    }
}
