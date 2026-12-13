using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using DownCraft.Core.Util;

namespace DownCraft.Core.Install;

/// <summary>Launchers DownCraft knows how to look for next to a standard <c>.minecraft</c> directory.</summary>
public enum LauncherKind
{
    Official,
    Pcl2,
    Hmcl,
    PrismLauncher,
    MultiMC,
    AtLauncher,
    Modrinth,
    CurseForge,
    BakaXl,
    Generic,
}

/// <summary>
/// One launcher installation found on this machine. <see cref="ExecutablePath"/> and
/// <see cref="DataDirectory"/> are only set when they could actually be located.
/// </summary>
/// <param name="Kind">Which launcher this is.</param>
/// <param name="DisplayName">Short user-facing name, for example <c>PCL2</c> or <c>官方启动器</c>.</param>
/// <param name="ExecutablePath">Absolute path of the launcher executable when it could be located.</param>
/// <param name="DataDirectory">Absolute path of the launcher data/config directory when known.</param>
/// <param name="Evidence">One-line human readable reason the launcher was detected.</param>
public sealed record LauncherInfo(
    LauncherKind Kind,
    string DisplayName,
    string? ExecutablePath,
    string? DataDirectory,
    string Evidence);

/// <summary>A game directory DownCraft can offer to the user, together with the launchers that led to it.</summary>
/// <param name="Path">Absolute path of a <c>.minecraft</c> directory (or a launcher instance's <c>minecraft</c> directory).</param>
/// <param name="LauncherName">Name(s) of the launcher(s) suggesting this directory, joined with <c>、</c>.</param>
/// <param name="Kind">Launcher kind when it is unambiguous, otherwise <c>null</c>.</param>
/// <param name="Exists">Whether the directory exists right now.</param>
/// <param name="Recommended">True when DownCraft can install into it directly.</param>
/// <param name="Note">One user-facing sentence explaining what was found.</param>
public sealed record GameDirectorySuggestion(
    string Path,
    string LauncherName,
    LauncherKind? Kind,
    bool Exists,
    bool Recommended,
    string Note);

/// <summary>
/// Folders and hints the detector scans. Tests inject a fake environment so that no real
/// user profile is required; production code uses <see cref="CreateDefault"/>.
/// </summary>
public sealed class LauncherScanEnvironment
{
    /// <summary>Current user profile (<c>%USERPROFILE%</c>).</summary>
    public required string UserProfile { get; init; }

    /// <summary>Roaming application data (<c>%APPDATA%</c>).</summary>
    public required string AppData { get; init; }

    /// <summary>Local application data (<c>%LOCALAPPDATA%</c>).</summary>
    public required string LocalAppData { get; init; }

    /// <summary>The user's documents folder.</summary>
    public required string Documents { get; init; }

    /// <summary><c>%ProgramFiles%</c>.</summary>
    public required string ProgramFiles { get; init; }

    /// <summary><c>%ProgramFiles(x86)%</c>.</summary>
    public required string ProgramFilesX86 { get; init; }

    /// <summary>Directory that holds the running DownCraft executable.</summary>
    public required string ExeDirectory { get; init; }

    /// <summary>The user's desktop folder, when it can be resolved.</summary>
    public string? Desktop { get; init; }

    /// <summary>The current user's Start Menu programs folder, when it can be resolved.</summary>
    public string? StartMenuPrograms { get; init; }

    /// <summary>Extra roots that are shallow-scanned for launcher directories and <c>.minecraft</c> folders.</summary>
    public IReadOnlyList<string> ExtraSearchRoots { get; init; } = [];

    /// <summary>Builds the environment from the real machine folders (the same paths launchers use).</summary>
    public static LauncherScanEnvironment CreateDefault()
    {
        var exeDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (string.IsNullOrEmpty(exeDirectory))
        {
            exeDirectory = Path.TrimEndingDirectorySeparator(Directory.GetCurrentDirectory());
        }

        return new LauncherScanEnvironment
        {
            UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            ProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            ProgramFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            ExeDirectory = exeDirectory,
            Desktop = NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            StartMenuPrograms = NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.Programs)),
        };
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>Immutable outcome of one <see cref="LauncherDetector.DetectAsync"/> run.</summary>
public sealed class LauncherScanResult
{
    internal LauncherScanResult(
        IReadOnlyList<LauncherInfo> launchers,
        IReadOnlyList<string> javaPaths,
        IReadOnlyList<GameDirectorySuggestion> gameDirectories,
        IReadOnlyList<string> notes,
        int scannedLocations)
    {
        Launchers = launchers;
        JavaPaths = javaPaths;
        GameDirectories = gameDirectories;
        Notes = notes;
        ScannedLocations = scannedLocations;
    }

    /// <summary>Launchers that were detected, in <see cref="LauncherKind"/> order.</summary>
    public IReadOnlyList<LauncherInfo> Launchers { get; }

    /// <summary><c>java.exe</c> files referenced by launcher configs; only paths that exist are returned.</summary>
    public IReadOnlyList<string> JavaPaths { get; }

    /// <summary>
    /// Suggested game directories: recommended ones first, then existing ones, then by path.
    /// Duplicate paths are merged into a single suggestion.
    /// </summary>
    public IReadOnlyList<GameDirectorySuggestion> GameDirectories { get; }

    /// <summary>Diagnostics collected while scanning (unreadable files, corrupt JSON, ...). Never fatal.</summary>
    public IReadOnlyList<string> Notes { get; }

    /// <summary>Number of candidate locations that were probed.</summary>
    public int ScannedLocations { get; }
}

/// <summary>
/// Read-only launcher detection. It inspects well-known folders and launcher config files to
/// answer two questions: which launchers are installed, and which <c>.minecraft</c> directories
/// could DownCraft install into. It never writes files, starts processes or touches the network.
/// </summary>
public sealed class LauncherDetector
{
    /// <summary>Creates a detector for the given environment, or for the real machine when omitted.</summary>
    public LauncherDetector(LauncherScanEnvironment? environment = null)
    {
        Environment = environment ?? LauncherScanEnvironment.CreateDefault();
    }

    /// <summary>The folders and hints this detector scans.</summary>
    public LauncherScanEnvironment Environment { get; }

    /// <summary>
    /// Runs the scan on a background thread. File-system and JSON problems are reported through
    /// <see cref="LauncherScanResult.Notes"/> instead of exceptions; only cancellation is propagated.
    /// </summary>
    public Task<LauncherScanResult> DetectAsync(CancellationToken cancellationToken = default)
    {
        var environment = Environment;
        return Task.Run(() => new ScanSession(environment).Run(cancellationToken), cancellationToken);
    }

    /// <summary>State and logic for one scan; a fresh instance is created for every call.</summary>
    private sealed class ScanSession
    {
        private const int MaxConfigFileBytes = 8 * 1024 * 1024;
        private const int MaxShortcutDepth = 2;
        private const string XboxGamesLauncherPath = @"C:\XboxGames\Minecraft Launcher";

        private const string OfficialDisplayName = "官方启动器";
        private const string PclDisplayName = "PCL2";
        private const string HmclDisplayName = "HMCL";
        private const string PrismDisplayName = "PrismLauncher";
        private const string MultiMcDisplayName = "MultiMC";
        private const string AtLauncherDisplayName = "ATLauncher";
        private const string ModrinthDisplayName = "Modrinth App";
        private const string CurseForgeDisplayName = "CurseForge";
        private const string BakaXlDisplayName = "BakaXL";
        private const string GenericDisplayName = "通用目录";

        private const string PrismInstanceNote =
            "PrismLauncher 实例的游戏目录；PrismLauncher 使用自己的实例格式，需要由启动器重新导入或接管";

        private const string MultiMcInstanceNote =
            "MultiMC 实例的游戏目录；MultiMC 使用自己的实例格式，需要由启动器重新导入或接管";

        private const string AtLauncherInstanceNote =
            "ATLauncher 实例的游戏目录；ATLauncher 使用自己的实例格式，需要由启动器重新导入或接管";

        private const string ModrinthInstanceNote =
            "Modrinth App 配置的游戏目录；Modrinth App 使用自己的实例格式，需要由启动器重新导入或接管";

        private const string CurseForgeInstanceNote =
            "CurseForge 实例的游戏目录；CurseForge 使用自己的实例格式，需要由启动器重新导入或接管";

        private static readonly string[] OfficialMarkerFiles =
        [
            "launcher_accounts.json",
            "launcher_accounts_microsoft_store.json",
            "launcher_profiles.json",
        ];

        private static readonly string[] PclShortcutTokens = ["pcl", "plain craft launcher"];
        private static readonly string[] BakaXlDirectoryNames = ["BakaXL", "BakaXL3"];

        private readonly LauncherScanEnvironment _environment;
        private readonly string? _userProfile;
        private readonly string? _appData;
        private readonly string? _localAppData;
        private readonly string? _documents;
        private readonly string? _programFiles;
        private readonly string? _programFilesX86;
        private readonly string? _exeDirectory;
        private readonly string? _desktop;
        private readonly string? _startMenu;
        private readonly (string Root, string Placeholder)[] _displayRoots;

        private readonly Dictionary<LauncherKind, LauncherInfo> _launchers = [];
        private readonly Dictionary<string, SuggestionBuilder> _suggestions = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _javaPaths = [];
        private readonly HashSet<string> _javaPathSet = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _notes = [];
        private readonly HashSet<string> _noteSet = new(StringComparer.Ordinal);
        private readonly HashSet<string> _parsedPclSetupFiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _hmclGameDirectorySet = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _pclLauncherDirectories = [];
        private int _scannedLocations;

        public ScanSession(LauncherScanEnvironment environment)
        {
            _environment = environment;
            _userProfile = NormalizePath(environment.UserProfile);
            _appData = NormalizePath(environment.AppData);
            _localAppData = NormalizePath(environment.LocalAppData);
            _documents = NormalizePath(environment.Documents);
            _programFiles = NormalizePath(environment.ProgramFiles);
            _programFilesX86 = NormalizePath(environment.ProgramFilesX86);
            _exeDirectory = NormalizePath(environment.ExeDirectory);
            _desktop = NormalizePath(environment.Desktop);
            _startMenu = NormalizePath(environment.StartMenuPrograms);
            _displayRoots = BuildDisplayRoots(environment);

            if (_appData is null)
            {
                Note("无法确定 %APPDATA% 目录，已跳过依赖它的启动器检测");
            }
        }

        public LauncherScanResult Run(CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                DetectOfficialLauncher();
                DetectPcl2();
                cancellationToken.ThrowIfCancellationRequested();
                DetectHmcl();
                DetectPrismLauncher();
                DetectMultiMc();
                DetectAtLauncher();
                DetectModrinth();
                DetectCurseForge();
                DetectBakaXl();
                DetectGenericDirectories();
                DetectExtraSearchRoots();
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Detection feeding a GUI must never surface raw file-system failures.
                Note($"启动器扫描过程中出现未预期的错误，已返回部分结果：{ex.Message}");
            }

            return BuildResult();
        }

        // ----- Official launcher -------------------------------------------------------------

        private void DetectOfficialLauncher()
        {
            string? minecraftDirectory = _appData is null ? null : Path.Combine(_appData, ".minecraft");
            var hasMinecraftDirectory = minecraftDirectory is not null && ProbeDirectory(minecraftDirectory);
            string? markerPath = null;
            var strongEvidence = false;

            if (hasMinecraftDirectory)
            {
                foreach (var fileName in OfficialMarkerFiles)
                {
                    var candidate = Path.Combine(minecraftDirectory!, fileName);
                    if (!ProbeFile(candidate))
                    {
                        continue;
                    }

                    if (fileName.StartsWith("launcher_accounts", StringComparison.OrdinalIgnoreCase))
                    {
                        markerPath = candidate;
                        strongEvidence = true;
                    }
                    else if (markerPath is null)
                    {
                        markerPath = candidate;
                    }
                }
            }

            var evidence = new List<string>();
            var hasInstallDirectory = false;
            string? executablePath = null;

            if (_programFilesX86 is not null)
            {
                var installDirectory = Path.Combine(_programFilesX86, "Minecraft Launcher");
                if (ProbeDirectory(installDirectory))
                {
                    hasInstallDirectory = true;
                    evidence.Add($"检测到 {DisplayPath(installDirectory)}");
                    var launcherExecutable = Path.Combine(installDirectory, "MinecraftLauncher.exe");
                    if (ProbeFile(launcherExecutable))
                    {
                        executablePath = launcherExecutable;
                    }
                }
            }

            if (_localAppData is not null)
            {
                foreach (var packageDirectory in TryEnumerateDirectories(Path.Combine(_localAppData, "Packages"), "Microsoft Store 应用目录"))
                {
                    if (Path.GetFileName(packageDirectory).Contains("MinecraftLauncher", StringComparison.OrdinalIgnoreCase))
                    {
                        hasInstallDirectory = true;
                        evidence.Add($"检测到 {DisplayPath(packageDirectory)}（Microsoft Store）");
                    }
                }
            }

            if (ProbeDirectory(XboxGamesLauncherPath))
            {
                hasInstallDirectory = true;
                evidence.Add($"检测到 {DisplayPath(XboxGamesLauncherPath)}（Xbox 应用）");
            }

            if (markerPath is null && !hasInstallDirectory)
            {
                return;
            }

            if (markerPath is not null)
            {
                evidence.Insert(
                    0,
                    strongEvidence
                        ? $"检测到 {DisplayPath(markerPath)}（官方启动器账户数据）"
                        : $"检测到 {DisplayPath(markerPath)}（可能由第三方启动器创建，非官方强证据）");
            }

            AddLauncher(
                LauncherKind.Official,
                OfficialDisplayName,
                executablePath,
                hasMinecraftDirectory ? minecraftDirectory : null,
                string.Join("；", evidence));

            if (minecraftDirectory is not null)
            {
                var note = markerPath is not null
                    ? "官方启动器使用的 .minecraft 目录"
                    : "官方启动器安装位置；首次启动后会在该目录创建 .minecraft";
                AddSuggestion(minecraftDirectory, LauncherKind.Official, OfficialDisplayName, recommended: true, note);
            }
        }

        // ----- PCL2 ---------------------------------------------------------------------------

        private void DetectPcl2()
        {
            // Shortcuts come first: the target executable tells us the launcher directory, which
            // is the anchor for "$" in Setup.ini.
            foreach (var shortcutPath in EnumerateShortcuts(IsPclShortcutName, "PCL2"))
            {
                var targetPath = TryResolveShortcutTarget(shortcutPath);
                if (string.IsNullOrWhiteSpace(targetPath))
                {
                    Note($"无法解析启动器快捷方式，已忽略：{DisplayPath(shortcutPath)}");
                    continue;
                }

                var executablePath = NormalizePath(targetPath);
                var launcherDirectory = executablePath is null ? null : Path.GetDirectoryName(executablePath);
                var portableDataDirectory = launcherDirectory is null ? null : Path.Combine(launcherDirectory, "PCL");
                string? dataDirectory = null;
                if (portableDataDirectory is not null && Directory.Exists(portableDataDirectory))
                {
                    dataDirectory = portableDataDirectory;
                }
                else if (_appData is not null)
                {
                    var roamingDataDirectory = Path.Combine(_appData, "PCL");
                    if (Directory.Exists(roamingDataDirectory))
                    {
                        dataDirectory = roamingDataDirectory;
                    }
                }

                AddLauncher(
                    LauncherKind.Pcl2,
                    PclDisplayName,
                    executablePath,
                    dataDirectory,
                    $"检测到 PCL2 快捷方式 {Path.GetFileName(shortcutPath)} → {DisplayPath(targetPath)}");

                if (launcherDirectory is not null && Directory.Exists(launcherDirectory))
                {
                    ScanPclLauncherDirectory(launcherDirectory);
                }
            }

            if (_appData is null)
            {
                return;
            }

            var roamingPclDirectory = Path.Combine(_appData, "PCL");
            if (ProbeDirectory(roamingPclDirectory))
            {
                AddLauncher(LauncherKind.Pcl2, PclDisplayName, null, roamingPclDirectory, $"检测到 {DisplayPath(roamingPclDirectory)}");
                CollectPclJavaPathsIfPresent(roamingPclDirectory);
                var anchor = _pclLauncherDirectories.Count > 0 ? _pclLauncherDirectories[0] : roamingPclDirectory;
                TryParsePclSetupIni(Path.Combine(roamingPclDirectory, "Setup.ini"), anchor);
                ProbePclGameDirectory(Path.Combine(roamingPclDirectory, ".minecraft"), "PCL2 数据目录中的 .minecraft");
            }

            var minecraftDirectory = Path.Combine(_appData, ".minecraft");
            var pclIniPath = Path.Combine(minecraftDirectory, "PCL.ini");
            if (ProbeFile(pclIniPath))
            {
                AddLauncher(
                    LauncherKind.Pcl2,
                    PclDisplayName,
                    null,
                    Directory.Exists(roamingPclDirectory) ? roamingPclDirectory : null,
                    $"检测到 {DisplayPath(pclIniPath)}");
                AddSuggestion(minecraftDirectory, LauncherKind.Pcl2, PclDisplayName, recommended: true, "PCL2 使用的 .minecraft 目录（检测到 PCL.ini）");
            }
        }

        private void ScanPclLauncherDirectory(string launcherDirectory)
        {
            if (!_pclLauncherDirectories.Contains(launcherDirectory, StringComparer.OrdinalIgnoreCase))
            {
                _pclLauncherDirectories.Add(launcherDirectory);
            }

            var portableDataDirectory = Path.Combine(launcherDirectory, "PCL");
            string? dataDirectory = null;
            if (Directory.Exists(portableDataDirectory))
            {
                dataDirectory = portableDataDirectory;
            }
            else if (_appData is not null)
            {
                var roamingDataDirectory = Path.Combine(_appData, "PCL");
                if (Directory.Exists(roamingDataDirectory))
                {
                    dataDirectory = roamingDataDirectory;
                }
            }

            AddLauncher(LauncherKind.Pcl2, PclDisplayName, null, dataDirectory, $"检测到 PCL2 启动器目录 {DisplayPath(launcherDirectory)}");

            CollectPclJavaPathsIfPresent(portableDataDirectory);
            if (dataDirectory is not null && !string.Equals(dataDirectory, portableDataDirectory, StringComparison.OrdinalIgnoreCase))
            {
                CollectPclJavaPathsIfPresent(dataDirectory);
            }

            if (File.Exists(Path.Combine(launcherDirectory, "config.json")))
            {
                CollectPclJavaPaths(Path.Combine(launcherDirectory, "config.json"));
            }

            // "$" in Setup.ini is the launcher directory (where the executable lives).
            TryParsePclSetupIni(Path.Combine(launcherDirectory, "Setup.ini"), launcherDirectory);
            TryParsePclSetupIni(Path.Combine(portableDataDirectory, "Setup.ini"), launcherDirectory);
            if (dataDirectory is not null && !string.Equals(dataDirectory, portableDataDirectory, StringComparison.OrdinalIgnoreCase))
            {
                TryParsePclSetupIni(Path.Combine(dataDirectory, "Setup.ini"), launcherDirectory);
            }

            ProbePclGameDirectory(Path.Combine(launcherDirectory, ".minecraft"), "PCL2 启动器目录中的 .minecraft 目录（$.minecraft）");
        }

        private void AddPclDataDirectory(string dataDirectory, string anchorDirectory, string evidence)
        {
            AddLauncher(LauncherKind.Pcl2, PclDisplayName, null, dataDirectory, evidence);
            CollectPclJavaPathsIfPresent(dataDirectory);
            TryParsePclSetupIni(Path.Combine(dataDirectory, "Setup.ini"), anchorDirectory);
            ProbePclGameDirectory(Path.Combine(dataDirectory, ".minecraft"), "PCL2 数据目录中的 .minecraft");
        }

        private void TryParsePclSetupIni(string setupIniPath, string launcherDirectory)
        {
            var normalizedPath = NormalizePath(setupIniPath);
            if (normalizedPath is null || !_parsedPclSetupFiles.Add(normalizedPath))
            {
                return;
            }

            _scannedLocations++;
            if (!File.Exists(normalizedPath))
            {
                return;
            }

            var text = ReadConfigText(normalizedPath, "PCL2 设置");
            if (text is null)
            {
                return;
            }

            var configured = FindIniValue(text, "LaunchFolderSelect");
            if (string.IsNullOrWhiteSpace(configured))
            {
                return;
            }

            var gameDirectory = ExpandConfiguredPath(configured, launcherDirectory);
            if (gameDirectory is null)
            {
                Note($"PCL2 设置的启动文件夹无效，已忽略：{DisplayPath(normalizedPath)}");
                return;
            }

            AddSuggestion(gameDirectory, LauncherKind.Pcl2, PclDisplayName, recommended: true, "PCL2 设置中指定的启动文件夹");
        }

        private void ProbePclGameDirectory(string gameDirectory, string note)
        {
            _scannedLocations++;
            if (Directory.Exists(gameDirectory))
            {
                AddSuggestion(gameDirectory, LauncherKind.Pcl2, PclDisplayName, recommended: true, note);
            }
        }

        private void CollectPclJavaPathsIfPresent(string dataDirectory)
        {
            var configPath = Path.Combine(dataDirectory, "config.json");
            if (File.Exists(configPath))
            {
                CollectPclJavaPaths(configPath);
            }
        }

        private void CollectPclJavaPaths(string configPath)
        {
            var root = TryReadJson(configPath, "PCL2 配置");
            if (root?["JavaList"] is not JsonArray javaList)
            {
                return;
            }

            foreach (var entry in javaList)
            {
                AddJavaPathFromConfig(JsonString(entry?["Folder"]) ?? JsonString(entry?["Path"]));
            }
        }

        // ----- HMCL ---------------------------------------------------------------------------

        private void DetectHmcl()
        {
            var discoveredGameDirectories = new List<string>();
            string? hmclDataDirectory = null;

            if (_appData is not null)
            {
                var dataDirectory = Path.Combine(_appData, ".hmcl");
                if (ProbeDirectory(dataDirectory))
                {
                    hmclDataDirectory = dataDirectory;
                    DetectHmclDataDirectory(dataDirectory, $"检测到 {DisplayPath(dataDirectory)}", discoveredGameDirectories);
                }

                TryHmclLegacyGameConfig(Path.Combine(_appData, ".minecraft"), discoveredGameDirectories, hmclDataDirectory);
            }

            // Old HMCL also wrote hmcl.json inside the game directory.
            for (var index = 0; index < discoveredGameDirectories.Count; index++)
            {
                TryHmclLegacyGameConfig(discoveredGameDirectories[index], discoveredGameDirectories, hmclDataDirectory);
            }
        }

        private void DetectHmclDataDirectory(string dataDirectory, string evidence, List<string> discoveredGameDirectories)
        {
            AddLauncher(LauncherKind.Hmcl, HmclDisplayName, null, dataDirectory, evidence);

            var userGameDirectories = TryReadJson(
                Path.Combine(dataDirectory, "config", "user-game-directories.json"),
                "HMCL 游戏目录配置");
            if (userGameDirectories?["directories"] is JsonArray directories)
            {
                foreach (var entry in directories)
                {
                    AddHmclGameDirectory(JsonString(entry?["path"]), discoveredGameDirectories, "HMCL 配置的游戏目录");
                }
            }

            var legacyConfig = TryReadJson(Path.Combine(dataDirectory, "hmcl.json"), "HMCL 旧版配置");
            if (legacyConfig is not null)
            {
                AddHmclGameDirectory(JsonString(legacyConfig["gameDir"]), discoveredGameDirectories, "HMCL 旧版配置中的游戏目录");
            }

            var javaCache = TryReadJson(Path.Combine(dataDirectory, "javaCache.json"), "HMCL Java 缓存");
            if (javaCache?["caches"] is JsonArray caches)
            {
                foreach (var entry in caches)
                {
                    AddJavaPathFromConfig(JsonString(entry?["path"]));
                }
            }
        }

        private void TryHmclLegacyGameConfig(string gameDirectory, List<string> discoveredGameDirectories, string? hmclDataDirectory)
        {
            var legacyConfigPath = Path.Combine(gameDirectory, "hmcl.json");
            _scannedLocations++;
            if (!File.Exists(legacyConfigPath))
            {
                return;
            }

            var legacyConfig = TryReadJson(legacyConfigPath, "HMCL 旧版配置");
            var configured = JsonString(legacyConfig?["gameDir"]);
            if (string.IsNullOrWhiteSpace(configured))
            {
                return;
            }

            AddLauncher(LauncherKind.Hmcl, HmclDisplayName, null, hmclDataDirectory, $"检测到 {DisplayPath(legacyConfigPath)}");
            AddHmclGameDirectory(configured, discoveredGameDirectories, "HMCL 旧版配置中的游戏目录");
        }

        private void AddHmclGameDirectory(string? configuredPath, List<string> discoveredGameDirectories, string note)
        {
            var gameDirectory = ExpandConfiguredPath(configuredPath, _userProfile);
            if (gameDirectory is null || !_hmclGameDirectorySet.Add(gameDirectory))
            {
                return;
            }

            discoveredGameDirectories.Add(gameDirectory);
            AddSuggestion(gameDirectory, LauncherKind.Hmcl, HmclDisplayName, recommended: true, note);
        }

        // ----- PrismLauncher / MultiMC -------------------------------------------------------

        private void DetectPrismLauncher()
        {
            if (_appData is null)
            {
                return;
            }

            var dataDirectory = Path.Combine(_appData, "PrismLauncher");
            if (ProbeDirectory(dataDirectory))
            {
                DetectInstanceLauncher(dataDirectory, LauncherKind.PrismLauncher, PrismDisplayName, "prismlauncher.cfg", PrismInstanceNote);
            }
        }

        private void DetectMultiMc()
        {
            if (_appData is null)
            {
                return;
            }

            var dataDirectory = Path.Combine(_appData, "MultiMC");
            if (ProbeDirectory(dataDirectory))
            {
                DetectInstanceLauncher(dataDirectory, LauncherKind.MultiMC, MultiMcDisplayName, "multimc.cfg", MultiMcInstanceNote);
            }
        }

        private void DetectInstanceLauncher(
            string dataDirectory,
            LauncherKind kind,
            string displayName,
            string configFileName,
            string instanceNote)
        {
            AddLauncher(kind, displayName, null, dataDirectory, $"检测到 {DisplayPath(dataDirectory)}");

            var instancesDirectory = Path.Combine(dataDirectory, "instances");
            var configPath = Path.Combine(dataDirectory, configFileName);
            if (File.Exists(configPath))
            {
                var text = ReadConfigText(configPath, displayName + " 配置");
                var configured = text is null ? null : FindIniValue(text, "InstanceDir");
                var expanded = ExpandConfiguredPath(configured, dataDirectory);
                if (expanded is not null)
                {
                    instancesDirectory = expanded;
                }
            }

            foreach (var instanceDirectory in TryEnumerateDirectories(instancesDirectory, displayName + " 实例目录"))
            {
                var gameDirectory = FirstExistingDirectory(
                    Path.Combine(instanceDirectory, "minecraft"),
                    Path.Combine(instanceDirectory, ".minecraft"));
                if (gameDirectory is not null)
                {
                    AddSuggestion(gameDirectory, kind, displayName, recommended: false, instanceNote);
                }
            }
        }

        // ----- ATLauncher / Modrinth / CurseForge / BakaXL ------------------------------------

        private void DetectAtLauncher()
        {
            if (_appData is null)
            {
                return;
            }

            var dataDirectory = Path.Combine(_appData, "ATLauncher");
            if (ProbeDirectory(dataDirectory))
            {
                DetectAtLauncherAt(dataDirectory, $"检测到 {DisplayPath(dataDirectory)}");
            }
        }

        private void DetectAtLauncherAt(string dataDirectory, string evidence)
        {
            AddLauncher(LauncherKind.AtLauncher, AtLauncherDisplayName, null, dataDirectory, evidence);
            foreach (var instanceDirectory in TryEnumerateDirectories(Path.Combine(dataDirectory, "instances"), "ATLauncher 实例目录"))
            {
                var gameDirectory = FirstExistingDirectory(
                    Path.Combine(instanceDirectory, "minecraft"),
                    Path.Combine(instanceDirectory, ".minecraft"));
                if (gameDirectory is not null)
                {
                    AddSuggestion(gameDirectory, LauncherKind.AtLauncher, AtLauncherDisplayName, recommended: false, AtLauncherInstanceNote);
                }
            }
        }

        private void DetectModrinth()
        {
            if (_appData is null)
            {
                return;
            }

            var dataDirectory = Path.Combine(_appData, "ModrinthApp");
            if (ProbeDirectory(dataDirectory))
            {
                DetectModrinthAt(dataDirectory, $"检测到 {DisplayPath(dataDirectory)}");
            }
        }

        private void DetectModrinthAt(string dataDirectory, string evidence)
        {
            AddLauncher(LauncherKind.Modrinth, ModrinthDisplayName, null, dataDirectory, evidence);

            foreach (var profileDirectory in TryEnumerateDirectories(Path.Combine(dataDirectory, "profiles"), "Modrinth App 配置目录"))
            {
                var gameDirectory = ReadModrinthGameDirectory(profileDirectory);
                if (gameDirectory is not null)
                {
                    AddSuggestion(gameDirectory, LauncherKind.Modrinth, ModrinthDisplayName, recommended: false, ModrinthInstanceNote);
                    continue;
                }

                var minecraftDirectory = Path.Combine(profileDirectory, "minecraft");
                _scannedLocations++;
                if (Directory.Exists(minecraftDirectory))
                {
                    AddSuggestion(minecraftDirectory, LauncherKind.Modrinth, ModrinthDisplayName, recommended: false, ModrinthInstanceNote);
                }
            }
        }

        private string? ReadModrinthGameDirectory(string profileDirectory)
        {
            var profile = TryReadJson(Path.Combine(profileDirectory, "profile.json"), "Modrinth App 配置");
            var configured = JsonString(profile?["game_dir"]) ?? JsonString(profile?["gameDir"]);
            return ExpandConfiguredPath(configured, null);
        }

        private void DetectCurseForge()
        {
            if (_userProfile is null)
            {
                return;
            }

            var launcherRoot = Path.Combine(_userProfile, "curseforge");
            var instancesDirectory = Path.Combine(launcherRoot, "minecraft", "Instances");
            if (ProbeDirectory(instancesDirectory))
            {
                DetectCurseForgeAt(launcherRoot, instancesDirectory, $"检测到 {DisplayPath(instancesDirectory)}");
            }
        }

        private void DetectCurseForgeAt(string launcherRoot, string instancesDirectory, string evidence)
        {
            AddLauncher(LauncherKind.CurseForge, CurseForgeDisplayName, null, launcherRoot, evidence);
            foreach (var instanceDirectory in TryEnumerateDirectories(instancesDirectory, "CurseForge 实例目录"))
            {
                var gameDirectory = FirstExistingDirectory(
                    Path.Combine(instanceDirectory, "minecraft"),
                    Path.Combine(instanceDirectory, ".minecraft"));
                if (gameDirectory is not null)
                {
                    AddSuggestion(gameDirectory, LauncherKind.CurseForge, CurseForgeDisplayName, recommended: false, CurseForgeInstanceNote);
                }
            }
        }

        private void DetectBakaXl()
        {
            if (_appData is null)
            {
                return;
            }

            foreach (var directoryName in BakaXlDirectoryNames)
            {
                var dataDirectory = Path.Combine(_appData, directoryName);
                if (ProbeDirectory(dataDirectory))
                {
                    AddLauncher(LauncherKind.BakaXl, BakaXlDisplayName, null, dataDirectory, $"检测到 {DisplayPath(dataDirectory)}");
                }
            }
        }

        // ----- Generic directories ------------------------------------------------------------

        private void DetectGenericDirectories()
        {
            if (_appData is not null)
            {
                var minecraftDirectory = Path.Combine(_appData, ".minecraft");
                var exists = ProbeDirectory(minecraftDirectory);
                AddSuggestion(
                    minecraftDirectory,
                    LauncherKind.Generic,
                    GenericDisplayName,
                    recommended: true,
                    exists
                        ? "标准 .minecraft 目录，可用于官方启动器、PCL2、HMCL"
                        : "标准 .minecraft 目录（尚未创建，安装时会自动创建），可用于官方启动器、PCL2、HMCL");
            }

            if (_documents is not null)
            {
                var minecraftDirectory = Path.Combine(_documents, ".minecraft");
                if (ProbeDirectory(minecraftDirectory))
                {
                    AddSuggestion(minecraftDirectory, LauncherKind.Generic, GenericDisplayName, recommended: true, "文档目录中的通用 .minecraft 目录");
                }
            }

            if (_exeDirectory is not null)
            {
                var minecraftDirectory = Path.Combine(_exeDirectory, ".minecraft");
                if (ProbeDirectory(minecraftDirectory))
                {
                    AddSuggestion(minecraftDirectory, LauncherKind.Generic, GenericDisplayName, recommended: true, "DownCraft 程序目录旁的 .minecraft 目录");
                }
            }
        }

        // ----- Extra (user supplied) roots ----------------------------------------------------

        private void DetectExtraSearchRoots()
        {
            foreach (var rawRoot in _environment.ExtraSearchRoots)
            {
                var root = NormalizePath(rawRoot);
                if (root is null)
                {
                    Note($"额外搜索目录无效，已跳过：{rawRoot}");
                    continue;
                }

                if (!ProbeDirectory(root))
                {
                    Note($"额外搜索目录不存在，已跳过：{DisplayPath(root)}");
                    continue;
                }

                var minecraftDirectory = Path.Combine(root, ".minecraft");
                if (Directory.Exists(minecraftDirectory))
                {
                    AddSuggestion(minecraftDirectory, LauncherKind.Generic, GenericDisplayName, recommended: true, "额外搜索目录中的通用 .minecraft 目录");
                }

                // The root itself may be a portable PCL directory or a PCL data directory.
                if (Directory.Exists(Path.Combine(root, "PCL")) || File.Exists(Path.Combine(root, "Setup.ini")))
                {
                    ScanPclLauncherDirectory(root);
                }

                foreach (var childDirectory in TryEnumerateDirectories(root, "额外搜索目录"))
                {
                    var directoryName = Path.GetFileName(childDirectory);
                    if (directoryName.Equals(".minecraft", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (directoryName.Equals("PCL", StringComparison.OrdinalIgnoreCase))
                    {
                        // A "PCL" child may be either the portable launcher directory (it then
                        // contains its own PCL data folder) or a PCL data directory itself.
                        if (Directory.Exists(Path.Combine(childDirectory, "PCL")) ||
                            File.Exists(Path.Combine(childDirectory, "Setup.ini")))
                        {
                            ScanPclLauncherDirectory(childDirectory);
                        }
                        else
                        {
                            AddPclDataDirectory(childDirectory, root, $"额外搜索目录中的 {DisplayPath(childDirectory)}");
                        }
                    }
                    else if (directoryName.Equals(".hmcl", StringComparison.OrdinalIgnoreCase))
                    {
                        var discoveredGameDirectories = new List<string>();
                        DetectHmclDataDirectory(childDirectory, $"额外搜索目录中的 {DisplayPath(childDirectory)}", discoveredGameDirectories);
                        foreach (var gameDirectory in discoveredGameDirectories)
                        {
                            TryHmclLegacyGameConfig(gameDirectory, discoveredGameDirectories, childDirectory);
                        }
                    }
                    else if (directoryName.Equals("PrismLauncher", StringComparison.OrdinalIgnoreCase))
                    {
                        DetectInstanceLauncher(childDirectory, LauncherKind.PrismLauncher, PrismDisplayName, "prismlauncher.cfg", PrismInstanceNote);
                    }
                    else if (directoryName.Equals("MultiMC", StringComparison.OrdinalIgnoreCase))
                    {
                        DetectInstanceLauncher(childDirectory, LauncherKind.MultiMC, MultiMcDisplayName, "multimc.cfg", MultiMcInstanceNote);
                    }
                    else if (directoryName.Equals("ATLauncher", StringComparison.OrdinalIgnoreCase))
                    {
                        DetectAtLauncherAt(childDirectory, $"额外搜索目录中的 {DisplayPath(childDirectory)}");
                    }
                    else if (directoryName.Equals("ModrinthApp", StringComparison.OrdinalIgnoreCase))
                    {
                        DetectModrinthAt(childDirectory, $"额外搜索目录中的 {DisplayPath(childDirectory)}");
                    }
                    else if (directoryName.Equals("curseforge", StringComparison.OrdinalIgnoreCase))
                    {
                        var instancesDirectory = Path.Combine(childDirectory, "minecraft", "Instances");
                        if (ProbeDirectory(instancesDirectory))
                        {
                            DetectCurseForgeAt(childDirectory, instancesDirectory, $"额外搜索目录中的 {DisplayPath(instancesDirectory)}");
                        }
                    }
                    else if (directoryName.Equals("BakaXL", StringComparison.OrdinalIgnoreCase) ||
                             directoryName.Equals("BakaXL3", StringComparison.OrdinalIgnoreCase))
                    {
                        AddLauncher(LauncherKind.BakaXl, BakaXlDisplayName, null, childDirectory, $"检测到 {DisplayPath(childDirectory)}");
                    }
                }
            }
        }

        // ----- Shortcut helpers ---------------------------------------------------------------

        private IEnumerable<string> EnumerateShortcuts(Func<string, bool> nameFilter, string description)
        {
            if (!OperatingSystem.IsWindows())
            {
                yield break;
            }

            var directories = new List<string>(2);
            if (_desktop is not null)
            {
                directories.Add(_desktop);
            }

            if (_startMenu is not null)
            {
                directories.Add(_startMenu);
            }

            foreach (var directory in directories)
            {
                foreach (var shortcut in FindShortcutFiles(directory, description))
                {
                    if (nameFilter(Path.GetFileNameWithoutExtension(shortcut)))
                    {
                        yield return shortcut;
                    }
                }
            }
        }

        private List<string> FindShortcutFiles(string rootDirectory, string description)
        {
            var found = new List<string>();
            if (!Directory.Exists(rootDirectory))
            {
                return found;
            }

            var pending = new Queue<(string Directory, int Depth)>();
            pending.Enqueue((rootDirectory, 0));
            while (pending.Count > 0)
            {
                var (directory, depth) = pending.Dequeue();
                _scannedLocations++;
                try
                {
                    found.AddRange(Directory.GetFiles(directory, "*.lnk"));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    Note($"无法枚举{description}快捷方式：{DisplayPath(directory)}（{ex.Message}）");
                }

                if (depth >= MaxShortcutDepth)
                {
                    continue;
                }

                try
                {
                    foreach (var childDirectory in Directory.GetDirectories(directory))
                    {
                        if ((File.GetAttributes(childDirectory) & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        pending.Enqueue((childDirectory, depth + 1));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    Note($"无法枚举{description}子目录：{DisplayPath(directory)}（{ex.Message}）");
                }
            }

            return found;
        }

        private static bool IsPclShortcutName(string fileNameWithoutExtension)
        {
            foreach (var token in PclShortcutTokens)
            {
                if (fileNameWithoutExtension.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static string? TryResolveShortcutTarget(string shortcutPath)
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            try
            {
                return ResolveShortcutTargetWindows(shortcutPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        }

        [SupportedOSPlatform("windows")]
        private static string? ResolveShortcutTargetWindows(string shortcutPath)
        {
            object? shell = null;
            object? shortcut = null;
            try
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType is null)
                {
                    return null;
                }

                shell = Activator.CreateInstance(shellType);
                if (shell is null)
                {
                    return null;
                }

                shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    BindingFlags.InvokeMethod,
                    binder: null,
                    target: shell,
                    args: new object[] { shortcutPath },
                    culture: CultureInfo.InvariantCulture);
                if (shortcut is null)
                {
                    return null;
                }

                var targetPath = shortcut.GetType().InvokeMember(
                    "TargetPath",
                    BindingFlags.GetProperty,
                    binder: null,
                    target: shortcut,
                    args: null,
                    culture: CultureInfo.InvariantCulture) as string;
                return string.IsNullOrWhiteSpace(targetPath) ? null : targetPath;
            }
            finally
            {
                ReleaseComObject(shortcut);
                ReleaseComObject(shell);
            }
        }

        [SupportedOSPlatform("windows")]
        private static void ReleaseComObject(object? comObject)
        {
            if (comObject is null)
            {
                return;
            }

            try
            {
                Marshal.ReleaseComObject(comObject);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        // ----- Generic file helpers -----------------------------------------------------------

        private JsonNode? TryReadJson(string path, string description)
        {
            var text = ReadConfigText(path, description);
            if (text is null)
            {
                return null;
            }

            try
            {
                return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
            }
            catch (JsonException ex)
            {
                Note($"解析{description}失败：{DisplayPath(path)}（{ex.Message}）");
                return null;
            }
        }

        private string? ReadConfigText(string path, string description)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    return null;
                }

                if (info.Length > MaxConfigFileBytes)
                {
                    Note($"{description}文件过大，已跳过：{DisplayPath(path)}");
                    return null;
                }

                return Text.FromUtf8(File.ReadAllBytes(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Note($"读取{description}失败：{DisplayPath(path)}（{ex.Message}）");
                return null;
            }
        }

        private static string? FindIniValue(string text, string key)
        {
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] is '#' or ';' or '[')
                {
                    continue;
                }

                var separator = line.IndexOf(':');
                var equals = line.IndexOf('=');
                if (equals >= 0 && (separator < 0 || equals < separator))
                {
                    separator = equals;
                }

                if (separator <= 0 || !line[..separator].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return line[(separator + 1)..].Trim();
            }

            return null;
        }

        private static string? JsonString(JsonNode? node)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var text))
            {
                return text;
            }

            return null;
        }

        private void AddJavaPathFromConfig(string? configuredPath)
        {
            if (string.IsNullOrWhiteSpace(configuredPath))
            {
                return;
            }

            var expanded = ExpandKnownEnvironmentVariables(configuredPath.Trim().Trim('"'));
            if (expanded.Length == 0)
            {
                return;
            }

            if (expanded.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                AddExistingJava(expanded);
                return;
            }

            AddExistingJava(Path.Combine(expanded, "java.exe"));
            AddExistingJava(Path.Combine(expanded, "bin", "java.exe"));
        }

        private void AddExistingJava(string candidatePath)
        {
            var fullPath = NormalizePath(candidatePath);
            if (fullPath is null)
            {
                return;
            }

            var fileName = Path.GetFileName(fullPath);
            if (!fileName.Equals("java.exe", StringComparison.OrdinalIgnoreCase) &&
                !fileName.Equals("javaw.exe", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (File.Exists(fullPath) && _javaPathSet.Add(fullPath))
            {
                _javaPaths.Add(fullPath);
            }
        }

        private void AddLauncher(
            LauncherKind kind,
            string displayName,
            string? executablePath,
            string? dataDirectory,
            string evidence)
        {
            var normalizedExecutable = NormalizePath(executablePath);
            var normalizedDataDirectory = NormalizePath(dataDirectory);

            if (_launchers.TryGetValue(kind, out var existing))
            {
                _launchers[kind] = existing with
                {
                    ExecutablePath = existing.ExecutablePath ?? normalizedExecutable,
                    DataDirectory = existing.DataDirectory ?? normalizedDataDirectory,
                    Evidence = MergeEvidence(existing.Evidence, evidence),
                };
                return;
            }

            _launchers[kind] = new LauncherInfo(kind, displayName, normalizedExecutable, normalizedDataDirectory, evidence);
        }

        private void AddSuggestion(string? path, LauncherKind kind, string launcherName, bool recommended, string note)
        {
            var fullPath = NormalizePath(path);
            if (fullPath is null)
            {
                return;
            }

            var exists = Directory.Exists(fullPath);
            if (_suggestions.TryGetValue(fullPath, out var builder))
            {
                builder.Merge(kind, launcherName, recommended, exists, note);
                return;
            }

            _suggestions[fullPath] = new SuggestionBuilder(fullPath, kind, launcherName, recommended, exists, note);
        }

        private void Note(string message)
        {
            if (_noteSet.Add(message))
            {
                _notes.Add(message);
            }
        }

        private bool ProbeDirectory(string path)
        {
            _scannedLocations++;
            return Directory.Exists(path);
        }

        private bool ProbeFile(string path)
        {
            _scannedLocations++;
            return File.Exists(path);
        }

        private string[] TryEnumerateDirectories(string path, string description)
        {
            _scannedLocations++;
            if (!Directory.Exists(path))
            {
                return [];
            }

            try
            {
                return Directory.GetDirectories(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Note($"无法枚举{description}：{DisplayPath(path)}（{ex.Message}）");
                return [];
            }
        }

        private string ExpandKnownEnvironmentVariables(string text)
        {
            var result = text;
            if (_appData is not null)
            {
                result = result.Replace("%APPDATA%", _appData, StringComparison.OrdinalIgnoreCase);
            }

            if (_localAppData is not null)
            {
                result = result.Replace("%LOCALAPPDATA%", _localAppData, StringComparison.OrdinalIgnoreCase);
            }

            if (_userProfile is not null)
            {
                result = result.Replace("%USERPROFILE%", _userProfile, StringComparison.OrdinalIgnoreCase);
            }

            return result;
        }

        private string? ExpandConfiguredPath(string? configuredPath, string? baseDirectory)
        {
            if (string.IsNullOrWhiteSpace(configuredPath))
            {
                return null;
            }

            var text = ExpandKnownEnvironmentVariables(configuredPath.Trim());
            if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
            {
                text = text[1..^1].Trim();
            }

            if (text.Length == 0)
            {
                return null;
            }

            if (text[0] == '$')
            {
                if (baseDirectory is null)
                {
                    return null;
                }

                var basePath = Path.TrimEndingDirectorySeparator(baseDirectory);
                var remainder = text[1..];
                if (remainder.Length == 0)
                {
                    text = basePath;
                }
                else if (IsDirectorySeparator(remainder[0]))
                {
                    text = basePath + remainder;
                }
                else
                {
                    text = basePath + Path.DirectorySeparatorChar + remainder;
                }
            }
            else if (!Path.IsPathRooted(text))
            {
                if (baseDirectory is null)
                {
                    return null;
                }

                text = Path.Combine(baseDirectory, text);
            }

            return NormalizePath(text);
        }

        private static string? FirstExistingDirectory(string first, string second)
        {
            if (Directory.Exists(first))
            {
                return NormalizePath(first);
            }

            return Directory.Exists(second) ? NormalizePath(second) : null;
        }

        private static string MergeEvidence(string existing, string addition)
        {
            if (string.IsNullOrWhiteSpace(addition) || existing.Contains(addition, StringComparison.Ordinal))
            {
                return existing;
            }

            return existing.Length == 0 ? addition : existing + "；" + addition;
        }

        private static string? NormalizePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var trimmed = path.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            {
                trimmed = trimmed[1..^1].Trim();
            }

            if (trimmed.Length == 0)
            {
                return null;
            }

            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        }

        private static (string Root, string Placeholder)[] BuildDisplayRoots(LauncherScanEnvironment environment)
        {
            var roots = new List<(string Root, string Placeholder)>();
            AddRoot(environment.AppData, "%APPDATA%");
            AddRoot(environment.LocalAppData, "%LOCALAPPDATA%");
            AddRoot(environment.ProgramFilesX86, "%ProgramFiles(x86)%");
            AddRoot(environment.ProgramFiles, "%ProgramFiles%");
            AddRoot(environment.UserProfile, "%USERPROFILE%");
            AddRoot(environment.Documents, "%USERPROFILE%\\Documents");
            roots.Sort(static (left, right) => right.Root.Length.CompareTo(left.Root.Length));
            return roots.ToArray();

            void AddRoot(string? value, string placeholder)
            {
                var normalized = NormalizePath(value);
                if (normalized is null)
                {
                    return;
                }

                foreach (var existing in roots)
                {
                    if (string.Equals(existing.Root, normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }

                roots.Add((normalized, placeholder));
            }
        }

        private string DisplayPath(string path)
        {
            var normalized = NormalizePath(path) ?? path;
            foreach (var (root, placeholder) in _displayRoots)
            {
                if (string.Equals(normalized, root, StringComparison.OrdinalIgnoreCase))
                {
                    return placeholder;
                }

                if (normalized.Length > root.Length &&
                    normalized.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                    IsDirectorySeparator(normalized[root.Length]))
                {
                    return placeholder + normalized[root.Length..];
                }
            }

            return normalized;
        }

        private static bool IsDirectorySeparator(char value) =>
            value == Path.DirectorySeparatorChar || value == Path.AltDirectorySeparatorChar;

        private LauncherScanResult BuildResult()
        {
            var launchers = new List<LauncherInfo>(_launchers.Count);
            foreach (var pair in _launchers.OrderBy(static pair => (int)pair.Key))
            {
                launchers.Add(pair.Value);
            }

            var suggestions = new List<GameDirectorySuggestion>(_suggestions.Count);
            foreach (var builder in _suggestions.Values)
            {
                suggestions.Add(new GameDirectorySuggestion(
                    builder.Path,
                    string.Join("、", builder.Names),
                    ResolveKind(builder.Kinds),
                    builder.Exists,
                    builder.Recommended,
                    string.Join("；", builder.Notes)));
            }

            suggestions.Sort(static (left, right) =>
            {
                var byRecommended = right.Recommended.CompareTo(left.Recommended);
                if (byRecommended != 0)
                {
                    return byRecommended;
                }

                var byExists = right.Exists.CompareTo(left.Exists);
                return byExists != 0 ? byExists : string.Compare(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);
            });

            return new LauncherScanResult(
                launchers.ToArray(),
                _javaPaths.ToArray(),
                suggestions.ToArray(),
                _notes.ToArray(),
                _scannedLocations);
        }

        private static LauncherKind? ResolveKind(HashSet<LauncherKind> kinds)
        {
            if (kinds.Count == 1)
            {
                foreach (var onlyKind in kinds)
                {
                    return onlyKind;
                }
            }

            var specificKinds = new List<LauncherKind>(kinds.Count);
            foreach (var kind in kinds)
            {
                if (kind != LauncherKind.Generic && !specificKinds.Contains(kind))
                {
                    specificKinds.Add(kind);
                }
            }

            return specificKinds.Count == 1 ? specificKinds[0] : null;
        }

        /// <summary>Mutable accumulator that merges every launcher suggesting the same path.</summary>
        private sealed class SuggestionBuilder
        {
            public SuggestionBuilder(string path, LauncherKind kind, string launcherName, bool recommended, bool exists, string note)
            {
                Path = path;
                Kinds.Add(kind);
                Names.Add(launcherName);
                Recommended = recommended;
                Exists = exists;
                Notes.Add(note);
            }

            public string Path { get; }

            public HashSet<LauncherKind> Kinds { get; } = [];

            public List<string> Names { get; } = [];

            public List<string> Notes { get; } = [];

            public bool Recommended { get; set; }

            public bool Exists { get; set; }

            public void Merge(LauncherKind kind, string launcherName, bool recommended, bool exists, string note)
            {
                Kinds.Add(kind);
                Recommended |= recommended;
                Exists |= exists;
                if (!ContainsName(Names, launcherName))
                {
                    Names.Add(launcherName);
                }

                if (!Notes.Contains(note, StringComparer.Ordinal))
                {
                    Notes.Add(note);
                }
            }

            private static bool ContainsName(List<string> names, string launcherName)
            {
                foreach (var name in names)
                {
                    if (string.Equals(name, launcherName, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }
}
