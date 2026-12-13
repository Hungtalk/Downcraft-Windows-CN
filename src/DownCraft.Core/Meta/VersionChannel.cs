namespace DownCraft.Core.Meta;

/// <summary>
/// The version categories the official launcher exposes, simplified into what DownCraft offers
/// in its "版本类型" picker. The names are the ones Chinese players know from the vanilla
/// launcher: 正式版 / 快照版 / 愚人节版 / 早期测试版.
/// </summary>
public enum VersionChannel
{
    /// <summary>正式版（manifest <c>type == "release"</c>）。</summary>
    Release = 0,

    /// <summary>快照版（普通快照，不含愚人节整活版本）。</summary>
    Snapshot = 1,

    /// <summary>愚人节版（Mojang 每年 4 月 1 日发布的整活快照）。</summary>
    AprilFools = 2,

    /// <summary>早期测试版（先前的 Beta 与 Alpha，manifest 的 <c>old_beta</c> / <c>old_alpha</c>）。</summary>
    Legacy = 3,

    /// <summary>全部版本（不做筛选）。</summary>
    All = 4,
}

/// <summary>
/// Classifies manifest entries into <see cref="VersionChannel"/> values and filters/selects
/// versions for the CLI and GUI.
/// </summary>
/// <remarks>
/// The version manifest only knows <c>release</c>, <c>snapshot</c>, <c>old_beta</c> and
/// <c>old_alpha</c>; Mojang does not mark April Fools' versions in any machine-readable way, so
/// they are recognised by id. The list below covers every joke version that is currently in the
/// manifest; a new one has to be added when Mojang publishes it (the next release of DownCraft
/// picks it up).
/// </remarks>
public static class VersionChannels
{
    /// <summary>Channels offered to users, in menu order (everything except <see cref="VersionChannel.All"/>).</summary>
    public static IReadOnlyList<VersionChannel> Selectable { get; } =
    [
        VersionChannel.Release,
        VersionChannel.Snapshot,
        VersionChannel.AprilFools,
        VersionChannel.Legacy,
    ];

    /// <summary>
    /// Ids of the Java Edition April Fools' versions that appear in <c>version_manifest_v2.json</c>.
    /// Ordered oldest to newest for readability; the set itself is order-independent.
    /// </summary>
    private static readonly HashSet<string> AprilFoolsIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "15w14a",               // 2015 Love and Hugs Update
        "1.RV-Pre1",            // 2016 Trendy Update
        "3D Shareware v1.34",   // 2019 Minecraft 3D
        "20w14infinite",        // 2020 20w14∞
        "22w13oneblockatatime", // 2022 One Block At A Time
        "23w13a_or_b",          // 2023 Vote Update
        "24w14potato",          // 2024 Poisonous Potato Update
        "25w14craftmine",       // 2025 Craftmine
        "26w14a",               // 2026 Herdcraft Update
    };

    /// <summary>The Chinese display name of a channel, for example <c>正式版</c>.</summary>
    public static string DisplayName(VersionChannel channel) => channel switch
    {
        VersionChannel.Release => "正式版",
        VersionChannel.Snapshot => "快照版",
        VersionChannel.AprilFools => "愚人节版",
        VersionChannel.Legacy => "早期测试版",
        _ => "全部版本",
    };

    /// <summary>The CLI spelling of a channel, for example <c>april-fools</c>.</summary>
    public static string CliName(VersionChannel channel) => channel switch
    {
        VersionChannel.Release => "release",
        VersionChannel.Snapshot => "snapshot",
        VersionChannel.AprilFools => "april-fools",
        VersionChannel.Legacy => "legacy",
        _ => "all",
    };

    /// <summary>
    /// Parses a user supplied channel name. Accepts the CLI names, common English synonyms and
    /// Chinese names (<c>正式版</c>、<c>快照</c>、<c>愚人节</c>、<c>早期测试版</c>、<c>全部</c>).
    /// </summary>
    public static bool TryParse(string? text, out VersionChannel channel)
    {
        channel = VersionChannel.Release;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim().ToLowerInvariant().Replace("_", "-").Replace(" ", string.Empty);
        switch (value)
        {
            case "release" or "releases" or "stable" or "latest" or "正式" or "正式版" or "稳定版":
                channel = VersionChannel.Release;
                return true;
            case "snapshot" or "snapshots" or "snap" or "快照" or "快照版":
                channel = VersionChannel.Snapshot;
                return true;
            case "april-fools" or "aprilfools" or "april" or "joke" or "fools" or "愚人节" or "愚人节版" or "整活" or "整活版":
                channel = VersionChannel.AprilFools;
                return true;
            case "legacy" or "old" or "beta" or "alpha" or "early" or "早期" or "早期测试版" or "测试版" or "旧版" or "远古版":
                channel = VersionChannel.Legacy;
                return true;
            case "all" or "any" or "全部" or "所有" or "全部版本":
                channel = VersionChannel.All;
                return true;
            default:
                return false;
        }
    }

    /// <summary>True when <paramref name="versionId"/> belongs to a known April Fools' version.</summary>
    public static bool IsAprilFools(string? versionId) =>
        !string.IsNullOrWhiteSpace(versionId) && AprilFoolsIds.Contains(versionId);

    /// <summary>Classifies one manifest entry. Never returns <see cref="VersionChannel.All"/>.</summary>
    public static VersionChannel Classify(VersionSummary version)
    {
        ArgumentNullException.ThrowIfNull(version);

        // April Fools' versions are plain snapshots in the manifest, so the id has to decide first.
        if (IsAprilFools(version.Id))
        {
            return VersionChannel.AprilFools;
        }

        var type = (version.Type ?? string.Empty).Trim().ToLowerInvariant().Replace('-', '_');
        return type switch
        {
            "release" => VersionChannel.Release,
            "snapshot" => VersionChannel.Snapshot,
            "old_beta" or "old_alpha" or "old" => VersionChannel.Legacy,
            _ => type.Contains("old", StringComparison.Ordinal)
                ? VersionChannel.Legacy
                : type.Contains("snapshot", StringComparison.Ordinal) ? VersionChannel.Snapshot : VersionChannel.Release,
        };
    }

    /// <summary>True when the entry belongs to <paramref name="channel"/> (any entry matches <see cref="VersionChannel.All"/>).</summary>
    public static bool Matches(VersionSummary version, VersionChannel channel) =>
        channel == VersionChannel.All || Classify(version) == channel;

    /// <summary>
    /// Filters the manifest version list, keeping the manifest's own order (newest first).
    /// </summary>
    public static IReadOnlyList<VersionSummary> Filter(IEnumerable<VersionSummary> versions, VersionChannel channel) =>
        versions.Where(version => Matches(version, channel)).ToList();

    /// <summary>Number of versions in the manifest per channel.</summary>
    public static int Count(VersionManifest manifest, VersionChannel channel)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Versions.Count(version => Matches(version, channel));
    }

    /// <summary>
    /// The version id that should be preselected for <paramref name="channel"/>: the newest entry of
    /// that channel, falling back to <c>latest.release</c> for <see cref="VersionChannel.All"/>.
    /// </summary>
    public static string? Latest(VersionManifest manifest, VersionChannel channel)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (channel == VersionChannel.All && !string.IsNullOrWhiteSpace(manifest.Latest.Release))
        {
            return manifest.Latest.Release;
        }

        var matching = Filter(manifest.Versions, channel);
        if (matching.Count > 0)
        {
            return matching[0].Id;
        }

        return channel == VersionChannel.Release ? manifest.Latest.Release : null;
    }

    /// <summary>
    /// A one line summary of the manifest counts, for example
    /// <c>正式版 104 · 快照版 758 · 愚人节版 9 · 早期测试版 61</c>.
    /// </summary>
    public static string DescribeCounts(VersionManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return string.Join(" · ", Selectable.Select(channel => $"{DisplayName(channel)} {Count(manifest, channel)}"));
    }
}
