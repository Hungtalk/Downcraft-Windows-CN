using System.Text.Json;
using System.Text.Json.Serialization;
using DownCraft.Core.Diagnostics;
using DownCraft.Core.Install;
using DownCraft.Core.Meta;
using DownCraft.Core.Net;
using DownCraft.Core.Sources;
using DownCraft.Core.Util;

namespace DownCraft.Core.Java;

/// <summary>One build of a Mojang Java runtime component (<c>all.json</c> entry).</summary>
public sealed class JavaRuntimeEntry
{
    [JsonPropertyName("manifest")]
    public Artifact? Manifest { get; set; }

    [JsonPropertyName("version")]
    public JavaRuntimeVersion? Version { get; set; }
}

public sealed class JavaRuntimeVersion
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("released")]
    public string? Released { get; set; }
}

/// <summary>A file inside a Java runtime component manifest.</summary>
public sealed class JavaRuntimeFileEntry
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("executable")]
    public bool Executable { get; set; }

    [JsonPropertyName("downloads")]
    public JavaRuntimeDownloads? Downloads { get; set; }
}

public sealed class JavaRuntimeDownloads
{
    [JsonPropertyName("raw")]
    public Artifact? Raw { get; set; }

    [JsonPropertyName("lzma")]
    public Artifact? Lzma { get; set; }
}

public sealed class JavaRuntimeComponentManifest
{
    [JsonPropertyName("files")]
    public Dictionary<string, JavaRuntimeFileEntry> Files { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Finds a usable JVM and, when none is installed, provisions Mojang's own Java runtime into
/// <c>&lt;gameDir&gt;/runtime/&lt;component&gt;/&lt;platform&gt;/&lt;component&gt;</c>. That layout is what
/// launchers expect and is what the Forge/NeoForge installers are executed with.
/// </summary>
public sealed class JavaRuntimeManager
{
    private readonly GamePaths _paths;
    private readonly Downloader _downloader;
    private readonly IReporter _reporter;
    private readonly JavaScanner _scanner;
    private Dictionary<string, List<JavaRuntimeEntry>>? _platformComponents;

    public JavaRuntimeManager(GamePaths paths, Downloader downloader, IReporter reporter)
    {
        _paths = paths;
        _downloader = downloader;
        _reporter = reporter;
        _scanner = new JavaScanner(paths.RuntimeDir);
    }

    /// <summary>Lists every JVM found on this machine (used by <c>downcraft java --detect</c> and doctor).</summary>
    public Task<IReadOnlyList<JavaInstallation>> DetectAllAsync(int minimumMajor = 8, CancellationToken cancellationToken = default) =>
        _scanner.ScanAsync(minimumMajor, reporter: _reporter, cancellationToken: cancellationToken);

    /// <summary>
    /// Searches bundled runtimes, JAVA_HOME, PATH and the usual install roots, then returns the
    /// smallest installation that satisfies <paramref name="requiredMajor"/> (see <see cref="JavaScanner.SelectBest"/>).
    /// </summary>
    public async Task<JavaInstallation?> FindAsync(int requiredMajor, string? explicitPath = null, CancellationToken cancellationToken = default)
    {
        var installations = await _scanner
            .ScanAsync(requiredMajor, explicitPath, reporter: _reporter, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        // A java.exe the user configured explicitly wins as long as it is new enough.
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            foreach (var installation in installations)
            {
                if (SamePath(installation.Path, explicitPath))
                {
                    return installation;
                }
            }
        }

        return JavaScanner.SelectBest(installations, requiredMajor);
    }

    /// <summary>
    /// Ensures a JVM of at least <paramref name="requiredMajor"/> exists, provisioning one when
    /// allowed. Returns <c>null</c> when nothing suitable is available and provisioning is off.
    /// </summary>
    public async Task<JavaInstallation?> EnsureAsync(
        string? component,
        int requiredMajor,
        bool allowProvision,
        string? explicitPath = null,
        CancellationToken cancellationToken = default)
    {
        var found = await FindAsync(requiredMajor, explicitPath, cancellationToken).ConfigureAwait(false);
        if (found is not null)
        {
            _reporter.Info($"使用 {found}", "java");
            return found;
        }

        if (!allowProvision)
        {
            _reporter.Warn($"未找到 Java {requiredMajor}+，且已禁用自动配置", "java");
            return null;
        }

        _reporter.Info($"未找到 Java {requiredMajor}+，开始下载 Mojang Java 运行时…", "java");
        return await ProvisionAsync(component, requiredMajor, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Downloads and unpacks a Mojang Java runtime component.</summary>
    public async Task<JavaInstallation> ProvisionAsync(string? component, int requiredMajor, CancellationToken cancellationToken = default)
    {
        var platform = PlatformContext.Current.RuntimePlatformKey;
        var components = await GetPlatformComponentsAsync(cancellationToken).ConfigureAwait(false);
        if (components.Count == 0)
        {
            throw new InstallFailedException($"Mojang Java 运行时清单里没有平台 {platform} 的组件");
        }

        var chosen = ChooseComponent(components, component, requiredMajor)
            ?? throw new InstallFailedException($"找不到满足 Java {requiredMajor}+ 的 Mojang 运行时组件");

        if (chosen.Manifest?.Url is null)
        {
            throw new InstallFailedException($"运行时 {chosen.Name} 缺少清单地址");
        }

        _reporter.Info($"准备 Java 运行时 {chosen.Name} {chosen.VersionName}（{platform}）", "java");

        var manifestBytes = await _downloader
            .GetBytesAsync(
                ArtifactKind.JavaRuntimeManifest,
                new SourceContext(
                    Component: chosen.Name,
                    Platform: platform,
                    Sha1: chosen.Manifest.Sha1,
                    OriginalUrl: chosen.Manifest.Url),
                required: true,
                cancellationToken)
            .ConfigureAwait(false);

        var manifest = MinecraftJson.Deserialize<JavaRuntimeComponentManifest>(manifestBytes!)
            ?? throw new InstallFailedException($"运行时 {chosen.Name} 清单解析失败");

        var baseDir = Path.Combine(_paths.RuntimeDir, chosen.Name, platform, chosen.Name);
        Directory.CreateDirectory(baseDir);

        var tasks = new List<DownloadTask>();
        foreach (var entry in manifest.Files)
        {
            var name = entry.Key;
            var file = entry.Value;
            if (string.Equals(file.Type, "directory", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var raw = file.Downloads?.Raw;
            if (raw?.Url is null || !PathEx.IsSafeRelative(name))
            {
                // "link" entries only exist on Linux/macOS runtime images.
                continue;
            }

            tasks.Add(new DownloadTask
            {
                TargetPath = PathEx.SafeCombine(baseDir, name),
                Kind = ArtifactKind.JavaRuntimeFile,
                Context = new SourceContext(
                    Component: chosen.Name,
                    Platform: platform,
                    FileName: name,
                    Sha1: raw.Sha1,
                    OriginalUrl: raw.Url),
                Sha1 = raw.Sha1,
                Size = raw.Size,
                DisplayName = "java/" + name,
            });
        }

        if (tasks.Count == 0)
        {
            throw new InstallFailedException($"运行时 {chosen.Name} 的清单中没有可下载文件");
        }

        var result = await _downloader
            .RunAsync(tasks, InstallPhase.ProvisioningJava, Math.Min(8, tasks.Count), cancellationToken)
            .ConfigureAwait(false);

        if (result.Failed > 0)
        {
            throw new InstallFailedException(
                $"Java 运行时下载失败（{result.Failed}/{result.Total} 个文件）",
                result.Errors.Take(5).Select(e => $"{e.Task}: {e.Error}").ToList());
        }

        var executable = OperatingSystem.IsWindows() ? "java.exe" : "java";
        var javaExe = Path.Combine(baseDir, "bin", executable);
        if (!File.Exists(javaExe))
        {
            var javaw = Path.Combine(baseDir, "bin", OperatingSystem.IsWindows() ? "javaw.exe" : "java");
            javaExe = File.Exists(javaw)
                ? javaw
                : throw new InstallFailedException($"运行时 {chosen.Name} 解压后缺少 bin/java");
        }

        var major = ParseMajor(chosen.VersionName) ?? requiredMajor;
        _reporter.Info($"Java 运行时就绪：{javaExe}", "java");
        return new JavaInstallation(javaExe, major, chosen.VersionName, IsBundled: true);
    }

    /// <summary>Reads the Mojang <c>all.json</c> runtime index (cached per manager instance).</summary>
    public async Task<IReadOnlyDictionary<string, List<JavaRuntimeEntry>>> GetPlatformComponentsAsync(CancellationToken cancellationToken = default)
    {
        if (_platformComponents is not null)
        {
            return _platformComponents;
        }

        var bytes = await _downloader
            .GetBytesAsync(ArtifactKind.JavaRuntimeManifest, new SourceContext(), required: true, cancellationToken)
            .ConfigureAwait(false);

        var document = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, List<JavaRuntimeEntry>>>>(
            bytes!, MinecraftJson.Options)
            ?? throw new InstallFailedException("Java 运行时清单解析失败");

        var platform = PlatformContext.Current.RuntimePlatformKey;
        if (!document.TryGetValue(platform, out var components) || components.Count == 0)
        {
            components = document.TryGetValue("windows-x64", out var win) ? win : document.Values.FirstOrDefault() ?? [];
            if (components.Count > 0)
            {
                _reporter.Warn($"运行时清单没有平台 {platform}，改用 {document.Keys.First()}", "java");
            }
        }

        _platformComponents = components;
        return components;
    }

    /// <summary>Lists every runtime component with its Java major version (used by <c>downcraft java --list</c>).</summary>
    public async Task<IReadOnlyList<(string Name, int Major, string? Released)>> ListComponentsAsync(CancellationToken cancellationToken = default)
    {
        var components = await GetPlatformComponentsAsync(cancellationToken).ConfigureAwait(false);
        return components
            .Where(kv => kv.Value.Count > 0)
            .Select(kv => (Name: kv.Key, Major: ParseMajor(kv.Value[0].Version?.Name) ?? 0, Released: kv.Value[0].Version?.Released))
            .OrderBy(item => item.Major)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private sealed record ChosenComponent(string Name, string? VersionName, Artifact? Manifest);

    private static ChosenComponent? ChooseComponent(
        IReadOnlyDictionary<string, List<JavaRuntimeEntry>> components,
        string? preferred,
        int requiredMajor)
    {
        var candidates = new List<ChosenComponent>();
        foreach (var (name, entries) in components)
        {
            if (entries.Count == 0 || entries[0].Manifest?.Url is null)
            {
                continue;
            }

            candidates.Add(new ChosenComponent(name, entries[0].Version?.Name, entries[0].Manifest));
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var exact = candidates.FirstOrDefault(c =>
                string.Equals(c.Name, preferred, StringComparison.OrdinalIgnoreCase) &&
                (ParseMajor(c.VersionName) ?? 0) >= requiredMajor);
            if (exact is not null)
            {
                return exact;
            }
        }

        // The smallest runtime that still satisfies the requirement keeps the download small.
        var suitable = candidates
            .Select(c => (Component: c, Major: ParseMajor(c.VersionName) ?? 0))
            .Where(x => x.Major >= requiredMajor)
            .OrderBy(x => x.Major)
            .ToList();

        if (suitable.Count > 0)
        {
            return suitable[0].Component;
        }

        // Nothing new enough: newest available is the best effort.
        return candidates
            .Select(c => (Component: c, Major: ParseMajor(c.VersionName) ?? 0))
            .OrderByDescending(x => x.Major)
            .First()
            .Component;
    }

    private static int? ParseMajor(string? versionText) =>
        JavaScanner.TryParseVersionOutput(versionText ?? string.Empty, out _, out var major) ? major : null;

    private static bool SamePath(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}
