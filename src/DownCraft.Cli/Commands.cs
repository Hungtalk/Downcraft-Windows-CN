using System.Globalization;
using System.Text.Json;
using DownCraft.Core;
using DownCraft.Core.Diagnostics;
using DownCraft.Core.Install;
using DownCraft.Core.Java;
using DownCraft.Core.Meta;
using DownCraft.Core.Net;
using DownCraft.Core.Sources;
using DownCraft.Core.Util;

namespace DownCraft.Cli;

/// <summary>All CLI commands. Each returns a process exit code.</summary>
internal static class Commands
{
    /// <summary>Options that never take a value, so <c>--flag</c> followed by a positional works.</summary>
    private static readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase)
    {
        "no-assets", "priority", "no-probe", "no-profile", "java", "no-java", "refresh",
        "no-installer", "verbose", "v", "installed", "all", "json", "help", "test",
        "list", "detect", "release", "snapshot", "yes", "y", "extract-only",
    };

    // ------------------------------------------------------------------ install / verify

    public static async Task<int> InstallAsync(ArgParser parser, CancellationToken cancellationToken)
        => await RunInstallAsync(parser, verifyOnly: false, cancellationToken);

    public static async Task<int> VerifyAsync(ArgParser parser, CancellationToken cancellationToken)
        => await RunInstallAsync(parser, verifyOnly: true, cancellationToken);

    private static async Task<int> RunInstallAsync(ArgParser parser, bool verifyOnly, CancellationToken cancellationToken)
    {
        var reporter = CreateReporter(parser);
        var gameDir = ResolveGameDir(parser.Value("dir", "d", "minecraft-dir"));
        var catalog = SourceCatalog.LoadEffective(parser.Value("sources-file"), out var catalogWarning);
        if (catalogWarning is not null)
        {
            reporter.Warn(catalogWarning);
        }

        var loader = ParseLoader(parser.Value("loader", "l", "modloader"));
        var loaderVersion = parser.Value("loader-version", "lv", "loaderVersion");
        var version = parser.Positionals.Count > 0 ? parser.Positionals[0] : null;
        var channel = ResolveChannel(parser);

        if (string.IsNullOrWhiteSpace(version) || version.Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            var catalogService = new MinecraftCatalog(catalog);
            var manifest = await catalogService.GetManifestAsync(null, false, reporter, cancellationToken);
            version = VersionChannels.Latest(manifest, channel)
                ?? throw new InstallFailedException(
                    $"版本清单中没有{VersionChannels.DisplayName(channel)}的版本，请显式指定版本号（downcraft list --channel {VersionChannels.CliName(channel)}）");
            reporter.Info($"未指定版本，使用{VersionChannels.DisplayName(channel)}最新版 {version}");
        }
        else if (channel != VersionChannel.All)
        {
            await WarnChannelMismatchAsync(version!, channel, catalog, reporter, cancellationToken);
        }

        var loaderName = loader == LoaderKind.Vanilla ? "原版" : loader.ToString();
        reporter.Info(verifyOnly
            ? $"校验 {version}（{loaderName}）于 {gameDir}"
            : $"安装 {version}（{loaderName}）到 {gameDir}");

        var options = new InstallOptions
        {
            GameDir = gameDir,
            MinecraftVersion = version!,
            Loader = loader,
            LoaderVersion = loaderVersion,
            DownloadAssets = !parser.Has("no-assets") && !verifyOnly,
            MaxParallel = Math.Clamp(parser.IntValue(16, "parallel", "j", "threads"), 1, 128),
            SourceOrder = parser.ListValue("source", "s", "mirror"),
            PreferSourcePriority = parser.Has("priority"),
            ProbeSources = !parser.Has("no-probe") && !verifyOnly,
            CreateLauncherProfile = !parser.Has("no-profile") && !verifyOnly,
            EnsureJava = loader != LoaderKind.Vanilla ? !parser.Has("no-java") : parser.Has("java"),
            Refresh = parser.Has("refresh"),
            VerifyOnly = verifyOnly,
            JavaPath = parser.Value("java-path"),
            RunLoaderInstaller = !parser.Has("no-installer") && !parser.Has("extract-only"),
            ProfileName = parser.Value("profile-name"),
        };

        var installer = new MinecraftInstaller(catalog);
        var result = await installer.InstallAsync(options, reporter, cancellationToken);

        PrintResult(result, verifyOnly);
        return result.Success ? Program.ExitOk : Program.ExitFailed;
    }

    private static void PrintResult(InstallResult result, bool verifyOnly)
    {
        Console.WriteLine();
        Console.WriteLine(verifyOnly ? "———— 校验结果 ————" : "———— 安装结果 ————");
        WriteRow("版本 ID", result.VersionId);
        if (!string.IsNullOrWhiteSpace(result.LoaderVersion))
        {
            WriteRow("Loader", result.LoaderVersion!);
        }

        WriteRow("游戏目录", result.GameDir);
        WriteRow("启动配置", result.VersionJsonPath ?? "-");
        if (result.ClientJarPath is not null)
        {
            WriteRow("客户端 jar", result.ClientJarPath);
        }

        WriteRow("库 / 资源", $"{result.LibraryCount} 个库 / {result.AssetCount} 个资源（natives {result.NativesCount} 个文件）");
        WriteRow(
            verifyOnly ? "文件状态" : "本次下载",
            verifyOnly
                ? $"正常 {result.Skipped} 个，缺失或损坏 {result.Failed} 个"
                : $"下载 {result.Downloaded} 个，跳过 {result.Skipped} 个，失败 {result.Failed} 个，共 {PathEx.FormatBytes(result.Bytes)}");
        WriteRow("用时", result.Elapsed.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture));

        if (result.Warnings.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("提示：");
            foreach (var warning in result.Warnings.Distinct())
            {
                Console.WriteLine($"  - {warning}");
            }
        }

        if (result.Errors.Count > 0)
        {
            Console.WriteLine();
            foreach (var error in result.Errors.Distinct())
            {
                Console.WriteLine($"  ! {error}");
            }
        }

        Console.WriteLine();
        Console.WriteLine(result.Success
            ? verifyOnly ? "[完成] 所有文件校验通过。" : "[完成] 现在可以在启动器里选择这个版本启动了。"
            : "[未完成] 存在失败项，请查看上面的提示。");
    }

    private static void WriteRow(string label, string value)
    {
        Console.WriteLine($"  {label,-10} {value}");
    }

    // ------------------------------------------------------------------ list

    public static async Task<int> ListAsync(ArgParser parser, CancellationToken cancellationToken)
    {
        var reporter = CreateReporter(parser);
        var gameDir = ResolveGameDir(parser.Value("dir", "d"));

        if (parser.Has("installed"))
        {
            return ListInstalled(gameDir);
        }

        var catalog = SourceCatalog.LoadEffective(parser.Value("sources-file"), out _);
        var service = new MinecraftCatalog(catalog);
        var manifest = await service.GetManifestAsync(null, parser.Has("refresh"), reporter, cancellationToken);

        var channel = ResolveChannel(parser);
        var search = parser.Value("search", "q");
        var limit = parser.IntValue(20, "limit", "n");

        var matching = VersionChannels.Filter(manifest.Versions, channel);
        var versions = matching
            .Where(v => search is null || v.Id.Contains(search, StringComparison.OrdinalIgnoreCase))
            .Take(limit <= 0 ? int.MaxValue : limit)
            .ToList();

        Console.WriteLine($"版本清单共 {manifest.Versions.Count} 个版本（{VersionChannels.DescribeCounts(manifest)}）");
        Console.WriteLine($"当前类型：{VersionChannels.DisplayName(channel)}，共 {matching.Count} 个{(versions.Count < matching.Count ? $"，显示前 {versions.Count} 个" : string.Empty)}");
        var latest = VersionChannels.Latest(manifest, channel);
        Console.WriteLine($"{"版本",-28}{"类型",-14}{"发布时间",-22}");
        foreach (var version in versions)
        {
            var marker = string.Equals(version.Id, latest, StringComparison.OrdinalIgnoreCase) ? " ★最新" : string.Empty;
            var released = version.ReleaseTime?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "-";
            var label = VersionChannels.DisplayName(VersionChannels.Classify(version));
            Console.WriteLine($"{version.Id,-28}{(label + marker),-14}{released,-22}");
        }

        return Program.ExitOk;
    }

    private static int ListInstalled(string gameDir)
    {
        var paths = new GamePaths(gameDir);
        if (!Directory.Exists(paths.VersionsDir))
        {
            Console.WriteLine($"目录不存在或还没有安装任何版本：{paths.VersionsDir}");
            return Program.ExitOk;
        }

        var rows = new List<(string Id, string Type, string? Parent, long Size, DateTime When)>();
        foreach (var directory in Directory.EnumerateDirectories(paths.VersionsDir))
        {
            var id = Path.GetFileName(directory);
            var jsonPath = Path.Combine(directory, id + ".json");
            if (!File.Exists(jsonPath))
            {
                continue;
            }

            string? parent = null;
            var type = "?";
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(jsonPath));
                if (document.RootElement.TryGetProperty("inheritsFrom", out var inherits) && inherits.ValueKind == JsonValueKind.String)
                {
                    parent = inherits.GetString();
                }

                if (document.RootElement.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String)
                {
                    type = typeElement.GetString() ?? type;
                }
            }
            catch (JsonException)
            {
            }

            var jarPath = Path.Combine(directory, id + ".jar");
            var size = File.Exists(jarPath) ? new FileInfo(jarPath).Length : 0;
            rows.Add((id, type, parent, size, Directory.GetLastWriteTime(directory)));
        }

        if (rows.Count == 0)
        {
            Console.WriteLine($"还没有安装任何版本：{paths.VersionsDir}");
            return Program.ExitOk;
        }

        Console.WriteLine($"已安装 {rows.Count} 个版本（{paths.VersionsDir}）");
        Console.WriteLine($"{"版本",-40}{"类型",-10}{"继承",-24}{"jar 大小",-12}");
        foreach (var row in rows.OrderByDescending(r => r.When))
        {
            var jarSize = row.Size > 0 ? PathEx.FormatBytes(row.Size) : "-";
            Console.WriteLine($"{row.Id,-40}{row.Type,-10}{row.Parent ?? "-",-24}{jarSize,-12}");
        }

        return Program.ExitOk;
    }

    // ------------------------------------------------------------------ loaders

    public static async Task<int> LoadersAsync(ArgParser parser, CancellationToken cancellationToken)
    {
        var reporter = CreateReporter(parser);
        var catalog = SourceCatalog.LoadEffective(parser.Value("sources-file"), out _);
        var loader = ParseLoader(parser.Value("kind", "loader") ?? "fabric");
        if (loader == LoaderKind.Vanilla)
        {
            Console.Error.WriteLine("请用 --kind fabric|forge|neoforge|quilt 指定 loader。");
            return Program.ExitUsage;
        }

        var version = parser.Positionals.Count > 0 ? parser.Positionals[0] : null;
        if (string.IsNullOrWhiteSpace(version) || version.Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            var manifest = await new MinecraftCatalog(catalog).GetManifestAsync(null, false, reporter, cancellationToken);
            version = manifest.Latest.Release ?? throw new InstallFailedException("无法确定最新版本");
            reporter.Info($"未指定游戏版本，使用最新正式版 {version}");
        }

        IReadOnlyList<string> versions;
        try
        {
            versions = await new MinecraftCatalog(catalog)
                .GetLoaderVersionsAsync(loader, version!, reporter, cancellationToken);
        }
        catch (DownloadFailedException ex)
        {
            Console.Error.WriteLine($"[失败] 无法获取 {loader} 版本列表：{ex.Message}");
            return Program.ExitFailed;
        }

        if (versions.Count == 0)
        {
            Console.WriteLine($"{loader} 没有为 Minecraft {version} 提供版本。");
            return Program.ExitOk;
        }

        Console.WriteLine($"{loader} 可用于 Minecraft {version} 的版本共 {versions.Count} 个（最新的在前）：");
        foreach (var item in versions.Take(30))
        {
            Console.WriteLine($"  {item}");
        }

        if (versions.Count > 30)
        {
            Console.WriteLine($"  … 其余 {versions.Count - 30} 个省略");
        }

        Console.WriteLine();
        Console.WriteLine($"安装示例： downcraft install {version} --loader {loader.ToString().ToLowerInvariant()} --loader-version {versions[0]}");
        return Program.ExitOk;
    }

    // ------------------------------------------------------------------ sources

    public static async Task<int> SourcesAsync(ArgParser parser, CancellationToken cancellationToken)
    {
        var reporter = CreateReporter(parser);
        var sub = (parser.Positionals.Count > 0 ? parser.Positionals[0] : null)?.ToLowerInvariant() ?? "list";
        var path = SourceCatalog.UserConfigPath;

        switch (sub)
        {
            case "list":
            {
                var catalog = SourceCatalog.LoadEffective();
                var health = SourceHealthStore.Load(
                    new GamePaths(ResolveGameDir(parser.Value("dir", "d"))).SourceHealthFile);
                Console.WriteLine($"{"ID",-22}{"名称",-34}{"区域",-8}{"优先级",-8}{"状态",-8}{"延迟",-10}");
                foreach (var source in catalog.All)
                {
                    var latency = health.LatencyMs(source.Id);
                    var latencyText = latency is null ? "-" : $"{latency} ms";
                    var state = source.Enabled ? "启用" : "禁用";
                    Console.WriteLine($"{source.Id,-22}{Trim(source.DisplayName, 32),-34}{source.Region,-8}{source.Priority,-8}{state,-8}{latencyText,-10}");
                }

                Console.WriteLine();
                Console.WriteLine($"用户配置：{path}（{(File.Exists(path) ? "存在" : "未创建，当前使用内置配置")}）");
                return Program.ExitOk;
            }

            case "test":
            {
                var catalog = SourceCatalog.LoadEffective();
                Console.WriteLine("正在测速所有启用的下载源…");
                var results = await new MinecraftCatalog(catalog).ProbeAsync(reporter, cancellationToken);
                foreach (var result in results)
                {
                    var status = result.Ok ? $"{result.LatencyMs,6} ms" : $"不可用：{result.Error}";
                    Console.WriteLine($"  {result.DisplayName,-34}{status}");
                }

                return Program.ExitOk;
            }

            case "enable":
            case "disable":
            {
                var id = parser.Positionals.Skip(1).FirstOrDefault() ?? parser.Value("id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    Console.Error.WriteLine("用法： downcraft sources enable|disable <source-id>");
                    return Program.ExitUsage;
                }

                var catalog = SourceCatalog.LoadEffective();
                var target = catalog.All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
                if (target is null)
                {
                    Console.Error.WriteLine($"没有名为 {id} 的下载源。可用：{string.Join(", ", catalog.All.Select(s => s.Id))}");
                    return Program.ExitUsage;
                }

                var updated = catalog.All.Select(s => s.Clone()).ToList();
                foreach (var source in updated.Where(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)))
                {
                    source.Enabled = sub == "enable";
                }

                new SourceCatalog(updated).Save(path);
                Console.WriteLine($"{target.DisplayName} 已{(sub == "enable" ? "启用" : "禁用")}，写入 {path}");
                return Program.ExitOk;
            }

            case "export":
            {
                var destination = parser.Value("out", "o") ?? path;
                PathEx.EnsureParent(destination);
                SourceCatalog.LoadDefault().Save(destination);
                Console.WriteLine($"已导出内置下载源到 {destination}，可编辑后用 --sources-file 指定。");
                return Program.ExitOk;
            }

            case "path":
                Console.WriteLine(path);
                return Program.ExitOk;

            default:
                Console.Error.WriteLine($"未知子命令：{sub}（可用：list、test、enable、disable、export、path）");
                return Program.ExitUsage;
        }
    }

    // ------------------------------------------------------------------ launchers

    /// <summary>
    /// Read-only scan of the launchers installed for this user and the <c>.minecraft</c> folders
    /// they use, so the installer can suggest a directory instead of making the user hunt for it.
    /// </summary>
    public static async Task<int> LaunchersAsync(ArgParser parser, CancellationToken cancellationToken)
    {
        var scan = await new LauncherDetector().DetectAsync(cancellationToken);

        if (parser.Has("json"))
        {
            var payload = new
            {
                launchers = scan.Launchers.Select(l => new
                {
                    kind = l.Kind.ToString(),
                    name = l.DisplayName,
                    executable = l.ExecutablePath,
                    dataDirectory = l.DataDirectory,
                    evidence = l.Evidence,
                }),
                gameDirectories = scan.GameDirectories.Select(d => new
                {
                    path = d.Path,
                    launcher = d.LauncherName,
                    exists = d.Exists,
                    recommended = d.Recommended,
                    note = d.Note,
                }),
                javaPaths = scan.JavaPaths,
                notes = scan.Notes,
            };

            Console.WriteLine(JsonSerializer.Serialize(payload, JsonOutput));
            return Program.ExitOk;
        }

        Console.WriteLine($"扫描了 {scan.ScannedLocations} 个位置，检测到 {scan.Launchers.Count} 个启动器（只读，未修改任何文件）");
        if (scan.Launchers.Count == 0)
        {
            Console.WriteLine("没有检测到已知启动器。可以手动指定目录：downcraft install 1.20.1 -d \"D:\\Games\\.minecraft\"");
        }
        else
        {
            Console.WriteLine();
            Console.WriteLine("检测到的启动器：");
            foreach (var launcher in scan.Launchers)
            {
                var location = launcher.ExecutablePath ?? launcher.DataDirectory ?? launcher.Evidence;
                Console.WriteLine($"  {launcher.DisplayName}：{location}");
            }
        }

        var suggestions = scan.GameDirectories.Where(d => d.Recommended).ToList();
        if (suggestions.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("建议的安装目录（可直接用于 -d/--dir）：");
            foreach (var directory in suggestions)
            {
                var state = directory.Exists ? "[存在]" : "[将新建]";
                Console.WriteLine($"  {state} {directory.Path}");
                Console.WriteLine($"         来源：{directory.LauncherName}：{directory.Note}");
            }
        }

        var optional = scan.GameDirectories.Where(d => !d.Recommended).ToList();
        if (optional.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("检测到但需要启动器配合的目录：");
            foreach (var directory in optional.Take(10))
            {
                Console.WriteLine($"  {directory.Path}");
                Console.WriteLine($"         {directory.LauncherName}：{directory.Note}");
            }
        }

        if (scan.JavaPaths.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("启动器配置里记录的 Java：");
            foreach (var javaPath in scan.JavaPaths)
            {
                Console.WriteLine($"  {javaPath}");
            }
        }

        foreach (var note in scan.Notes)
        {
            Console.WriteLine($"  提示：{note}");
        }

        return Program.ExitOk;
    }

    // ------------------------------------------------------------------ java

    public static async Task<int> JavaAsync(ArgParser parser, CancellationToken cancellationToken)
    {
        var reporter = CreateReporter(parser);
        var gameDir = ResolveGameDir(parser.Value("dir", "d"));
        var paths = new GamePaths(gameDir);
        paths.EnsureLayout();

        var catalog = SourceCatalog.LoadEffective(parser.Value("sources-file"), out _);
        var pump = new ProgressPump(reporter);
        using var http = McdHttp.Create(8, "DownCraft/1.0");
        var router = new SourceRouter(catalog.Enabled, health: null, preferPriorityOrder: true);
        using var downloader = new Downloader(router, new DownloaderOptions(), reporter, pump, null, http);
        var manager = new JavaRuntimeManager(paths, downloader, reporter);

        if (parser.Has("list"))
        {
            var components = await manager.ListComponentsAsync(cancellationToken);
            Console.WriteLine($"Mojang 提供的 Java 运行时（{PlatformContext.Current.RuntimePlatformKey}）：");
            foreach (var (name, major, released) in components)
            {
                Console.WriteLine($"  {name,-26} Java {major,-3} {released}");
            }

            return Program.ExitOk;
        }

        var matchVersion = parser.Value("for", "match");
        if (!string.IsNullOrWhiteSpace(matchVersion))
        {
            var meta = await new MinecraftCatalog(catalog)
                .GetVersionMetaAsync(matchVersion!, reporter: reporter, cancellationToken: cancellationToken);
            if (meta is null)
            {
                Console.Error.WriteLine($"版本清单中没有 “{matchVersion}”。");
                return Program.ExitUsage;
            }

            var required = JavaScanner.RequiredMajor(meta);
            var installed = await manager.DetectAllAsync(8, cancellationToken);
            Console.WriteLine($"Minecraft {matchVersion} 需要 Java {required}+（来自版本 JSON 的 javaVersion）");
            if (installed.Count == 0)
            {
                Console.WriteLine($"没有检测到 Java。可以运行 “downcraft java --install {required}” 下载 Mojang 运行时。");
                return Program.ExitOk;
            }

            Console.WriteLine("已检测到：");
            foreach (var java in installed)
            {
                Console.WriteLine($"  Java {java.MajorVersion,-3} {java.Path}");
            }

            var best = JavaScanner.SelectBest(installed, required);
            Console.WriteLine(best is null
                ? $"推荐：没有满足 Java {required}+ 的运行时，安装 Forge/NeoForge 时会按需下载 Mojang 运行时（或先运行 downcraft java --install {required}）。"
                : $"推荐：{best}");
            return Program.ExitOk;
        }

        if (parser.Has("detect") || !parser.Has("install"))
        {
            var found = await manager.DetectAllAsync(8, cancellationToken);
            if (found.Count == 0)
            {
                Console.WriteLine("没有检测到可用的 Java（>=8）。可以运行 “downcraft java --install 21” 自动下载。");
                return Program.ExitOk;
            }

            Console.WriteLine("检测到的 Java：");
            foreach (var java in found)
            {
                Console.WriteLine($"  Java {java.MajorVersion,-3} {java.Path}");
            }

            return Program.ExitOk;
        }

        var requested = parser.IntValue(21, "install");
        var installation = await manager.ProvisionAsync(null, requested, cancellationToken);
        Console.WriteLine($"Java {installation.MajorVersion} 已就绪：{installation.Path}");
        return Program.ExitOk;
    }

    // ------------------------------------------------------------------ doctor

    public static async Task<int> DoctorAsync(ArgParser parser, CancellationToken cancellationToken)
    {
        var reporter = CreateReporter(parser);
        var gameDir = ResolveGameDir(parser.Value("dir", "d"));
        var paths = new GamePaths(gameDir);

        Console.WriteLine("———— 环境检查 ————");
        Console.WriteLine($"  操作系统   : {Environment.OSVersion.VersionString} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})");
        Console.WriteLine($"  .NET       : {Environment.Version}");
        Console.WriteLine($"  进程架构   : {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine($"  原生模块   : {DownCraft.Core.Native.NativeStatus.Describe()}");
        Console.WriteLine($"  游戏目录   : {paths.Root}（{(Directory.Exists(paths.Root) ? "存在" : "不存在")}）");

        var free = paths.GetFreeSpace();
        Console.WriteLine($"  可用空间   : {(free >= 0 ? PathEx.FormatBytes(free) : "未知")}");
        if (free >= 0 && free < 3L * 1024 * 1024 * 1024)
        {
            Console.WriteLine("     提示    : 空间不足 3 GB，现代版本（含资源文件）建议预留 3 GB 以上");
        }

        Console.WriteLine();
        Console.WriteLine("———— 下载源 ————");
        var catalog = SourceCatalog.LoadEffective(parser.Value("sources-file"), out var warning);
        if (warning is not null)
        {
            Console.WriteLine($"  ! {warning}");
        }

        var results = await new MinecraftCatalog(catalog).ProbeAsync(reporter, cancellationToken);
        foreach (var result in results)
        {
            Console.WriteLine($"  {(result.Ok ? "[可用]" : "[不可用]"),-9}{result.DisplayName,-32}{(result.Ok ? result.LatencyMs + " ms" : result.Error)}");
        }

        Console.WriteLine();
        Console.WriteLine("———— Java ————");
        var pump = new ProgressPump(reporter);
        using var http = McdHttp.Create(8, "DownCraft/1.0");
        var router = new SourceRouter(catalog.Enabled, health: null, preferPriorityOrder: true);
        using var downloader = new Downloader(router, new DownloaderOptions(), reporter, pump, null, http);
        var java = await new JavaRuntimeManager(paths, downloader, reporter).DetectAllAsync(8, cancellationToken);
        if (java.Count == 0)
        {
            Console.WriteLine("  未检测到 Java（运行 downcraft install ... --loader forge 会自动下载 Mojang Java 运行时）");
        }
        else
        {
            foreach (var item in java)
            {
                Console.WriteLine($"  Java {item.MajorVersion,-3} {item.Path}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("———— 启动器（只读扫描） ————");
        try
        {
            var scan = await new LauncherDetector().DetectAsync(cancellationToken);
            if (scan.Launchers.Count == 0)
            {
                Console.WriteLine("  未检测到已知启动器；可手动用 -d 指定 .minecraft 目录。");
            }
            else
            {
                foreach (var launcher in scan.Launchers)
                {
                    var location = launcher.ExecutablePath ?? launcher.DataDirectory ?? launcher.Evidence;
                    Console.WriteLine($"  {launcher.DisplayName,-14}{location}");
                }
            }

            var recommended = scan.GameDirectories.Where(d => d.Recommended).Take(4).ToList();
            if (recommended.Count > 0)
            {
                Console.WriteLine("  建议安装目录：");
                foreach (var directory in recommended)
                {
                    Console.WriteLine($"    {(directory.Exists ? "[存在]" : "[将新建]")} {directory.Path}（{directory.LauncherName}）");
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"  扫描失败：{ex.Message}");
        }

        Console.WriteLine();
        Console.WriteLine("———— 本地缓存 ————");
        var cacheFiles = Directory.Exists(paths.CacheDir) ? Directory.GetFiles(paths.CacheDir).Length : 0;
        Console.WriteLine($"  {paths.CacheDir}（{cacheFiles} 个文件）");
        Console.WriteLine();
        Console.WriteLine("检查完成。");
        return Program.ExitOk;
    }

    // ------------------------------------------------------------------ helpers

    private static readonly JsonSerializerOptions JsonOutput = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static ConsoleReporter CreateReporter(ArgParser parser) =>
        new(parser.Has("verbose", "v") ? LogLevel.Debug : LogLevel.Info);

    /// <summary>
    /// Resolves <c>--channel/--type</c>; the older <c>--snapshot</c> / <c>--all</c> switches keep
    /// working so existing scripts do not break.
    /// </summary>
    private static VersionChannel ResolveChannel(ArgParser parser)
    {
        var raw = parser.Value("channel", "type", "version-type");
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (parser.Has("all"))
            {
                return VersionChannel.All;
            }

            return parser.Has("snapshot") ? VersionChannel.Snapshot : VersionChannel.Release;
        }

        if (!VersionChannels.TryParse(raw, out var channel))
        {
            throw new ArgumentException(
                $"未知版本类型：{raw}（可用：release、snapshot、april-fools、legacy、all，或 正式版/快照版/愚人节版/早期测试版/全部）");
        }

        return channel;
    }

    /// <summary>Warns (but does not block) when an explicit version belongs to another channel.</summary>
    private static async Task WarnChannelMismatchAsync(
        string version,
        VersionChannel channel,
        SourceCatalog catalog,
        IReporter reporter,
        CancellationToken cancellationToken)
    {
        try
        {
            var manifest = await new MinecraftCatalog(catalog)
                .GetManifestAsync(null, false, reporter, cancellationToken);
            var summary = manifest.Versions.FirstOrDefault(v => string.Equals(v.Id, version, StringComparison.OrdinalIgnoreCase));
            if (summary is null)
            {
                return;
            }

            var actual = VersionChannels.Classify(summary);
            if (actual != channel)
            {
                reporter.Warn(
                    $"指定版本 {version} 属于{VersionChannels.DisplayName(actual)}，与所选版本类型（{VersionChannels.DisplayName(channel)}）不一致，仍按指定版本安装");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            reporter.Debug($"无法核对版本类型：{ex.Message}");
        }
    }

    private static string ConfigDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DownCraft");

    private static string ResolveGameDir(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(explicitPath));
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(string.IsNullOrWhiteSpace(appData) ? Environment.CurrentDirectory : appData, ".minecraft");
    }

    private static LoaderKind ParseLoader(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return LoaderKind.Vanilla;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "vanilla" or "none" or "原版" => LoaderKind.Vanilla,
            "fabric" => LoaderKind.Fabric,
            "quilt" => LoaderKind.Quilt,
            "forge" => LoaderKind.Forge,
            "neoforge" or "neo" or "neoforged" => LoaderKind.NeoForge,
            _ => throw new ArgumentException($"未知加载器：{value}（可用：vanilla、fabric、quilt、forge、neoforge）"),
        };
    }

    private static string Trim(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";

    public static void PrintHelp()
    {
        Console.WriteLine("""
            downcraft —— Minecraft 下载器（为不支持下载的第三方启动器准备文件）

            用法：
              downcraft install [版本] [选项]        下载原版 / 带 Mod 加载器的版本到 .minecraft
              downcraft verify  [版本] [选项]        校验已安装文件的完整性（不下载）
              downcraft list [--channel <类型>]       列出可下载版本（正式版/快照版/愚人节版/早期测试版）
              downcraft list --installed             列出已安装版本
              downcraft loaders [版本] --kind fabric  列出某加载器可用的版本
              downcraft sources [list|test|enable|disable|export|path]
              downcraft java [--detect|--list|--install <主版本>|--for <游戏版本>]
              downcraft launchers [--json]           只读扫描本机启动器，推荐可用的 .minecraft 目录
              downcraft doctor                       检查网络、下载源、Java、启动器与磁盘空间

            安装选项：
              -d, --dir <目录>          目标 .minecraft 目录（默认 %APPDATA%\.minecraft）
              -l, --loader <类型>       vanilla | fabric | quilt | forge | neoforge
                  --loader-version <v>  指定加载器版本（默认取最新稳定/推荐版）
                  --channel <类型>      版本类型：release | snapshot | april-fools | legacy | all
                                        （不指定版本号时按此类型取最新；默认 release）
              -j, --parallel <N>        并发下载数（默认 16）
              -s, --source <id,id>      指定下载源顺序，如 bmclapi,mojang
                  --sources-file <路径> 使用自定义 sources.json
                  --priority            按配置优先级排序而不是实测延迟
                  --no-probe            跳过下载源测速
                  --no-assets           不下载资源文件（离线包体时可用，游戏内会缺贴图）
                  --no-profile          不写入 launcher_profiles.json
                  --no-java             不自动下载 Java 运行时（Forge/NeoForge 需要）
                  --java-path <java.exe> 指定用哪个 Java 运行安装器
                  --no-installer        只放置加载器启动配置，不运行 Forge/NeoForge 安装器
                  --profile-name <名称> 启动器中的显示名称
                  --refresh             忽略本地缓存，重新拉取元数据
              -v, --verbose             输出调试日志

            示例：
              downcraft install 1.20.1
              downcraft install 1.20.1 --loader fabric
              downcraft install 1.21.1 --loader neoforge -d "D:\Games\.minecraft"
              downcraft install 1.20.1 --loader forge --loader-version 47.4.28 --source bmclapi,mojang
              downcraft install --channel snapshot      # 最新快照
              downcraft install --channel april-fools   # 最新愚人节版
              downcraft install 26w14a --channel april-fools
              downcraft verify 1.20.1 --loader fabric
              downcraft list --channel legacy -n 10
              downcraft launchers
              downcraft java --for 1.20.1
              downcraft java --install 21
            """);
    }
}
