using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using DownCraft.Core;
using DownCraft.Core.Diagnostics;
using DownCraft.Core.Install;
using DownCraft.Core.Java;
using DownCraft.Core.Meta;
using DownCraft.Core.Native;
using DownCraft.Core.Net;
using DownCraft.Core.Sources;
using DownCraft.Core.Util;

namespace DownCraft.Gui;

/// <summary>One line in the log panel, coloured by severity.</summary>
public sealed class LogLine
{
    private static readonly Brush InfoBrush = Frozen("#344054");
    private static readonly Brush WarningBrush = Frozen("#B54708");
    private static readonly Brush ErrorBrush = Frozen("#B42318");
    private static readonly Brush DebugBrush = Frozen("#98A2B3");

    public LogLine(LogLevel level, string message, string? scope)
    {
        var tag = level switch
        {
            LogLevel.Error => "错误",
            LogLevel.Warning => "警告",
            LogLevel.Debug or LogLevel.Trace => "调试",
            _ => "信息",
        };
        var prefix = string.IsNullOrWhiteSpace(scope) ? string.Empty : $"[{scope}] ";
        Text = $"[{DateTime.Now:HH:mm:ss}] {tag} {prefix}{message}";
        Color = level switch
        {
            LogLevel.Error => ErrorBrush,
            LogLevel.Warning => WarningBrush,
            LogLevel.Debug or LogLevel.Trace => DebugBrush,
            _ => InfoBrush,
        };
    }

    public string Text { get; }

    public Brush Color { get; }

    private static Brush Frozen(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}

/// <summary>Combo-box item for a loader choice.</summary>
public sealed record LoaderOption(string Name, LoaderKind Kind);

/// <summary>Combo-box item for a mirror strategy.</summary>
public sealed record SourceModeOption(string Name, IReadOnlyList<string> Order, bool PreferPriority, bool Probe);

/// <summary>Combo-box item for the Minecraft version type picker.</summary>
public sealed record VersionChannelOption(string Name, VersionChannel Channel)
{
    public override string ToString() => Name;
}

/// <summary>Combo-box item for the Java runtime picker.</summary>
public sealed record JavaOption(string Display, JavaInstallation? Installation, bool IsAuto, bool IsCustom)
{
    public override string ToString() => Display;
}

/// <summary>Combo-box item for a directory suggested by the launcher scan.</summary>
public sealed record LauncherDirectoryOption(string Display, string Path, string Note, bool Recommended)
{
    public override string ToString() => Display;
}

/// <summary>View model behind the single window; owns the installer run and all UI state.</summary>
public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    public const string LatestLoaderVersionLabel = "最新（自动）";

    private static readonly JavaOption AutoJavaOption = new("自动选择（推荐）", null, IsAuto: true, IsCustom: false);
    private static readonly JavaOption CustomJavaOption = new("自定义 java.exe…", null, IsAuto: false, IsCustom: true);

    private readonly MinecraftCatalog _catalog;
    private readonly MinecraftInstaller _installer;

    private VersionManifest? _manifest;
    private string _gameDirectory = string.Empty;
    private string? _selectedVersion;
    private VersionChannelOption _selectedVersionChannel;
    private string _versionsCountText = string.Empty;
    private LoaderOption _selectedLoader;
    private string? _selectedLoaderVersion = LatestLoaderVersionLabel;
    private int _selectedParallelism = 16;
    private SourceModeOption _selectedSourceMode;
    private bool _downloadAssets = true;
    private bool _writeLauncherProfile = true;
    private bool _autoJava = true;
    private bool _isBusy;
    private double _progressValue;
    private bool _isProgressIndeterminate;
    private string _statusText = "就绪";
    private string _progressDetail = "选择版本后点击“开始下载 / 安装”。";
    private string _speedText = string.Empty;
    private string _summaryText = string.Empty;
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _versionMetaCancellation;
    private bool _initialized;

    private IReadOnlyList<JavaInstallation> _detectedJava = [];
    private List<string> _launcherJavaPaths = [];
    private string? _customJavaPath;
    private JavaOption? _selectedJavaOption = AutoJavaOption;
    private int? _requiredJavaMajor;
    private string _javaSummaryText = "尚未检测 Java";
    private string _javaHintText = "选择版本后会自动判断它需要的 Java 版本。";
    private bool _isJavaScanBusy;
    private int _javaScanGeneration;

    private bool _isLauncherScanBusy;
    private string _launcherHintText = "只读扫描本机启动器，帮你找到可直接使用的 .minecraft 目录。";
    private LauncherDirectoryOption? _selectedLauncherDirectory;

    public MainViewModel()
    {
        _catalog = new MinecraftCatalog();
        _installer = new MinecraftInstaller(_catalog.Sources);

        Loaders =
        [
            new LoaderOption("原版（Vanilla）", LoaderKind.Vanilla),
            new LoaderOption("Fabric", LoaderKind.Fabric),
            new LoaderOption("Quilt", LoaderKind.Quilt),
            new LoaderOption("Forge", LoaderKind.Forge),
            new LoaderOption("NeoForge", LoaderKind.NeoForge),
        ];
        _selectedLoader = Loaders[0];

        VersionChannels = DownCraft.Core.Meta.VersionChannels.Selectable
            .Select(channel => new VersionChannelOption(DownCraft.Core.Meta.VersionChannels.DisplayName(channel), channel))
            .ToList();
        _selectedVersionChannel = VersionChannels[0];

        LoaderVersions = [LatestLoaderVersionLabel];
        ParallelismOptions = [8, 16, 32];
        SourceModes =
        [
            new SourceModeOption("自动测速（推荐）", [], PreferPriority: false, Probe: true),
            new SourceModeOption("按优先级（官方优先）", [], PreferPriority: true, Probe: false),
            new SourceModeOption("优先 BMCLAPI 镜像", ["bmclapi", "mojang"], PreferPriority: true, Probe: false),
            new SourceModeOption("仅官方源", ["mojang", "fabric", "quilt", "forge", "neoforge"], PreferPriority: true, Probe: false),
        ];
        _selectedSourceMode = SourceModes[0];

        JavaOptions = [AutoJavaOption, CustomJavaOption];
        LauncherDirectories = [];

        GameDirectory = ResolveDefaultGameDirectory();
        NativeStatusText = "原生模块：" + NativeStatus.Describe();
        FooterText = "输出为标准的 .minecraft 目录结构，可被任意启动器直接识别；启动器扫描只读、不会修改文件。";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<string> Versions { get; } = [];

    public ObservableCollection<string> LoaderVersions { get; }

    public ObservableCollection<LogLine> LogLines { get; } = [];

    public ObservableCollection<JavaOption> JavaOptions { get; }

    public ObservableCollection<LauncherDirectoryOption> LauncherDirectories { get; }

    public IReadOnlyList<LoaderOption> Loaders { get; }

    public IReadOnlyList<VersionChannelOption> VersionChannels { get; }

    public IReadOnlyList<int> ParallelismOptions { get; }

    public IReadOnlyList<SourceModeOption> SourceModes { get; }

    public string NativeStatusText { get; }

    public string FooterText { get; }

    public string VersionText { get; } =
        "v" + (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(2) ?? "1.1");

    public string GameDirectory
    {
        get => _gameDirectory;
        set
        {
            if (SetField(ref _gameDirectory, value))
            {
                ScheduleJavaRescan();
            }
        }
    }

    public string? SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (SetField(ref _selectedVersion, value))
            {
                ScheduleVersionMetaRefresh();
            }
        }
    }

    public VersionChannelOption SelectedVersionChannel
    {
        get => _selectedVersionChannel;
        set
        {
            if (value is null)
            {
                return;
            }

            if (SetField(ref _selectedVersionChannel, value))
            {
                ApplyVersionFilter(selectLatest: true);
            }
        }
    }

    public string VersionsCountText
    {
        get => _versionsCountText;
        private set => SetField(ref _versionsCountText, value);
    }

    public LoaderOption SelectedLoader
    {
        get => _selectedLoader;
        set
        {
            if (SetField(ref _selectedLoader, value))
            {
                OnPropertyChanged(nameof(LoaderVersionEnabled));
                UpdateJavaHint();
            }
        }
    }

    public string? SelectedLoaderVersion
    {
        get => _selectedLoaderVersion;
        set => SetField(ref _selectedLoaderVersion, value);
    }

    public int SelectedParallelism
    {
        get => _selectedParallelism;
        set => SetField(ref _selectedParallelism, value <= 0 ? 16 : value);
    }

    public SourceModeOption SelectedSourceMode
    {
        get => _selectedSourceMode;
        set => SetField(ref _selectedSourceMode, value);
    }

    public bool DownloadAssets
    {
        get => _downloadAssets;
        set => SetField(ref _downloadAssets, value);
    }

    public bool WriteLauncherProfile
    {
        get => _writeLauncherProfile;
        set => SetField(ref _writeLauncherProfile, value);
    }

    public bool AutoJava
    {
        get => _autoJava;
        set
        {
            if (SetField(ref _autoJava, value))
            {
                UpdateJavaHint();
            }
        }
    }

    public JavaOption? SelectedJavaOption
    {
        get => _selectedJavaOption;
        set
        {
            if (value is null)
            {
                return;
            }

            if (SetField(ref _selectedJavaOption, value))
            {
                UpdateJavaHint();
            }
        }
    }

    public string JavaSummaryText
    {
        get => _javaSummaryText;
        private set => SetField(ref _javaSummaryText, value);
    }

    public string JavaHintText
    {
        get => _javaHintText;
        private set => SetField(ref _javaHintText, value);
    }

    public bool IsJavaScanBusy
    {
        get => _isJavaScanBusy;
        private set
        {
            if (SetField(ref _isJavaScanBusy, value))
            {
                OnPropertyChanged(nameof(CanRefreshJava));
            }
        }
    }

    public bool CanRefreshJava => !IsJavaScanBusy;

    public string LauncherHintText
    {
        get => _launcherHintText;
        private set => SetField(ref _launcherHintText, value);
    }

    public bool IsLauncherScanBusy
    {
        get => _isLauncherScanBusy;
        private set
        {
            if (SetField(ref _isLauncherScanBusy, value))
            {
                OnPropertyChanged(nameof(CanScanLaunchers));
            }
        }
    }

    public bool CanScanLaunchers => !IsLauncherScanBusy;

    public LauncherDirectoryOption? SelectedLauncherDirectory
    {
        get => _selectedLauncherDirectory;
        set
        {
            if (SetField(ref _selectedLauncherDirectory, value))
            {
                OnPropertyChanged(nameof(HasLauncherSuggestions));
                OnPropertyChanged(nameof(SelectedLauncherNote));
            }
        }
    }

    public bool HasLauncherSuggestions => LauncherDirectories.Count > 0;

    public string SelectedLauncherNote => SelectedLauncherDirectory?.Note ?? string.Empty;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetField(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanStart));
            }
        }
    }

    public bool CanStart => !IsBusy;

    public bool LoaderVersionEnabled => SelectedLoader.Kind != LoaderKind.Vanilla;

    public double ProgressValue
    {
        get => _progressValue;
        private set => SetField(ref _progressValue, value);
    }

    public bool IsProgressIndeterminate
    {
        get => _isProgressIndeterminate;
        private set => SetField(ref _isProgressIndeterminate, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetField(ref _statusText, value);
    }

    public string ProgressDetail
    {
        get => _progressDetail;
        private set => SetField(ref _progressDetail, value);
    }

    public string SpeedText
    {
        get => _speedText;
        private set => SetField(ref _speedText, value);
    }

    public string SummaryText
    {
        get => _summaryText;
        private set => SetField(ref _summaryText, value);
    }

    /// <summary>Loads the manifest, picks the newest release and probes the machine for Java.</summary>
    public async Task InitializeAsync()
    {
        AppendLog(LogLevel.Info, "正在获取版本清单…", "启动");
        await RefreshVersionsAsync(force: false).ConfigureAwait(true);
        _initialized = true;
        await RefreshJavaAsync().ConfigureAwait(true);
    }

    /// <summary>Reloads the version list from the manifest.</summary>
    public async Task RefreshVersionsAsync(bool force)
    {
        var reporter = new UiReporter(this);
        try
        {
            _manifest = await _catalog.GetManifestAsync(null, force, reporter).ConfigureAwait(true);
            ApplyVersionFilter(selectLatest: false, forceSelection: true);
            AppendLog(
                LogLevel.Info,
                $"版本清单就绪：{SelectedVersionChannel.Name} {Versions.Count} 个（{DownCraft.Core.Meta.VersionChannels.DescribeCounts(_manifest)}）",
                "启动");
        }
        catch (Exception ex)
        {
            AppendLog(LogLevel.Error, "无法获取版本清单：" + ex.Message, "启动");
        }
    }

    /// <summary>Fills the version combo from the cached manifest for the selected channel.</summary>
    public void ApplyVersionFilter(bool selectLatest, bool forceSelection = false)
    {
        if (_manifest is null)
        {
            return;
        }

        var channel = SelectedVersionChannel.Channel;
        var matching = DownCraft.Core.Meta.VersionChannels.Filter(_manifest.Versions, channel)
            .Select(version => version.Id)
            .ToList();

        Versions.Clear();
        foreach (var id in matching)
        {
            Versions.Add(id);
        }

        VersionsCountText = matching.Count == 0
            ? $"没有{SelectedVersionChannel.Name}版本"
            : $"共 {matching.Count} 个{SelectedVersionChannel.Name}";

        var keep = !forceSelection && !selectLatest &&
                   !string.IsNullOrWhiteSpace(SelectedVersion) &&
                   matching.Contains(SelectedVersion!, StringComparer.OrdinalIgnoreCase);
        if (!keep)
        {
            SelectedVersion = DownCraft.Core.Meta.VersionChannels.Latest(_manifest, channel) ?? Versions.FirstOrDefault();
        }
    }

    /// <summary>Loads available loader builds for the selected Minecraft version.</summary>
    public async Task RefreshLoaderVersionsAsync()
    {
        if (SelectedLoader.Kind == LoaderKind.Vanilla)
        {
            LoaderVersions.Clear();
            LoaderVersions.Add(LatestLoaderVersionLabel);
            SelectedLoaderVersion = LatestLoaderVersionLabel;
            return;
        }

        var version = SelectedVersion?.Trim();
        if (string.IsNullOrWhiteSpace(version))
        {
            return;
        }

        try
        {
            var reporter = new UiReporter(this);
            var versions = await _catalog
                .GetLoaderVersionsAsync(SelectedLoader.Kind, version, reporter)
                .ConfigureAwait(true);

            LoaderVersions.Clear();
            LoaderVersions.Add(LatestLoaderVersionLabel);
            foreach (var item in versions)
            {
                LoaderVersions.Add(item);
            }

            SelectedLoaderVersion = LatestLoaderVersionLabel;
            AppendLog(LogLevel.Info, $"{SelectedLoader.Name} 可用版本 {versions.Count} 个（最新 {(versions.Count > 0 ? versions[0] : "无")}）", "Loader");
        }
        catch (Exception ex)
        {
            LoaderVersions.Clear();
            LoaderVersions.Add(LatestLoaderVersionLabel);
            SelectedLoaderVersion = LatestLoaderVersionLabel;
            AppendLog(LogLevel.Warning, $"无法查询 {SelectedLoader.Name} 版本列表（{ex.Message}），将使用最新稳定版", "Loader");
        }
    }

    /// <summary>Detects every JVM on this machine and refreshes the Java picker.</summary>
    public async Task RefreshJavaAsync()
    {
        var generation = ++_javaScanGeneration;
        IsJavaScanBusy = true;
        try
        {
            var reporter = new UiReporter(this);
            var scanner = new JavaScanner(Path.Combine(GameDirectory, "runtime"));
            var found = await scanner
                .ScanAsync(8, extraJavaPaths: _launcherJavaPaths, reporter: reporter)
                .ConfigureAwait(true);

            if (generation != _javaScanGeneration)
            {
                return;
            }

            _detectedJava = found
                .OrderByDescending(java => java.MajorVersion)
                .ThenBy(java => java.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            RebuildJavaOptions();
            UpdateJavaHint();

            JavaSummaryText = _detectedJava.Count == 0
                ? "未检测到本机 Java（安装 Forge/NeoForge 时可自动下载 Mojang 运行时）"
                : $"检测到 {_detectedJava.Count} 个 Java：" +
                  string.Join("、", _detectedJava.Select(java => $"Java {java.MajorVersion}（{(java.IsBundled ? "内置" : "系统")}）"));
            AppendLog(LogLevel.Info, JavaSummaryText, "Java");
        }
        catch (Exception ex)
        {
            AppendLog(LogLevel.Warning, "检测 Java 失败：" + ex.Message, "Java");
        }
        finally
        {
            if (generation == _javaScanGeneration)
            {
                IsJavaScanBusy = false;
            }
        }
    }

    /// <summary>Reads launcher configs (read-only) and fills the suggested directory list.</summary>
    public async Task ScanLaunchersAsync()
    {
        if (IsLauncherScanBusy)
        {
            return;
        }

        IsLauncherScanBusy = true;
        LauncherHintText = "正在只读扫描本机启动器…";
        try
        {
            var scan = await new LauncherDetector().DetectAsync().ConfigureAwait(true);
            _launcherJavaPaths = scan.JavaPaths.ToList();

            LauncherDirectories.Clear();
            foreach (var directory in scan.GameDirectories)
            {
                var prefix = directory.Exists ? string.Empty : "[将新建] ";
                LauncherDirectories.Add(new LauncherDirectoryOption(
                    $"{prefix}{directory.Path} · {directory.LauncherName}",
                    directory.Path,
                    directory.Note,
                    directory.Recommended));
            }

            OnPropertyChanged(nameof(HasLauncherSuggestions));
            SelectedLauncherDirectory = LauncherDirectories.FirstOrDefault(option => option.Recommended)
                ?? LauncherDirectories.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedLauncherNote));

            LauncherHintText = scan.Launchers.Count == 0
                ? "没有检测到已知启动器，可手动「浏览…」选择目录。"
                : $"检测到 {string.Join("、", scan.Launchers.Select(launcher => launcher.DisplayName).Distinct())}；" +
                  $"从下方选择一个目录，或继续使用当前目录。";

            foreach (var launcher in scan.Launchers)
            {
                AppendLog(LogLevel.Info, $"启动器 {launcher.DisplayName}：{launcher.ExecutablePath ?? launcher.DataDirectory ?? launcher.Evidence}", "启动器");
            }

            foreach (var note in scan.Notes.Take(5))
            {
                AppendLog(LogLevel.Debug, note, "启动器");
            }

            await RefreshJavaAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            LauncherHintText = "扫描启动器失败：" + ex.Message;
            AppendLog(LogLevel.Warning, LauncherHintText, "启动器");
        }
        finally
        {
            IsLauncherScanBusy = false;
        }
    }

    /// <summary>Switches the install directory to the picked launcher suggestion.</summary>
    public void ApplyLauncherDirectory()
    {
        var option = SelectedLauncherDirectory;
        if (option is null || string.IsNullOrWhiteSpace(option.Path))
        {
            AppendLog(LogLevel.Warning, "请先在列表中选择一个建议目录。", "启动器");
            return;
        }

        GameDirectory = option.Path;
        AppendLog(LogLevel.Info, $"安装目录已切换为 {option.Path}", "启动器");
    }

    /// <summary>Stores a user-picked <c>java.exe</c> and selects the custom java option.</summary>
    public void SetCustomJavaPath(string javaPath)
    {
        if (string.IsNullOrWhiteSpace(javaPath))
        {
            return;
        }

        _customJavaPath = javaPath;
        var custom = new JavaOption($"自定义：{javaPath}", null, IsAuto: false, IsCustom: true);
        var existing = JavaOptions.FirstOrDefault(option => option.IsCustom);
        var index = existing is null ? JavaOptions.Count : JavaOptions.IndexOf(existing);
        if (existing is not null)
        {
            JavaOptions[index] = custom;
        }
        else
        {
            JavaOptions.Add(custom);
        }

        SelectedJavaOption = custom;
        UpdateJavaHint();
    }

    /// <summary>Resolves the java.exe the installer should use, applying the auto-selection rules.</summary>
    public string? ResolveJavaPath()
    {
        var option = SelectedJavaOption;
        if (option is null)
        {
            return null;
        }

        if (option.IsCustom)
        {
            return string.IsNullOrWhiteSpace(_customJavaPath) ? null : _customJavaPath;
        }

        if (option.Installation is { } installation)
        {
            return installation.Path;
        }

        var required = _requiredJavaMajor ?? 8;
        return JavaScanner.SelectBest(_detectedJava, required)?.Path;
    }

    /// <summary>Runs install (or verify) in the background and mirrors progress into the UI.</summary>
    public async Task RunAsync(bool verifyOnly)
    {
        if (IsBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(SelectedVersion))
        {
            AppendLog(LogLevel.Warning, "请先选择或输入 Minecraft 版本。", "安装");
            return;
        }

        IsBusy = true;
        SummaryText = string.Empty;
        ProgressValue = 0;
        IsProgressIndeterminate = true;
        LogLines.Clear();
        _cancellation = new CancellationTokenSource();
        var reporter = new UiReporter(this);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var options = BuildOptions(verifyOnly);
            AppendLog(LogLevel.Info,
                verifyOnly
                    ? $"开始校验 {options.MinecraftVersion}（{SelectedLoader.Name}）"
                    : $"开始安装 {options.MinecraftVersion}（{SelectedLoader.Name}）到 {options.GameDir}",
                "安装");

            var result = await _installer.InstallAsync(options, reporter, _cancellation.Token).ConfigureAwait(true);

            ProgressValue = 100;
            IsProgressIndeterminate = false;
            StatusText = result.Success ? "完成" : "部分失败";
            ProgressDetail = verifyOnly
                ? "文件校验结束"
                : $"启动版本 ID：{result.VersionId}";
            SummaryText =
                $"版本 {result.VersionId} · 下载 {result.Downloaded} 个 / 跳过 {result.Skipped} 个 / 失败 {result.Failed} 个 · " +
                $"{PathEx.FormatBytes(result.Bytes)} · 用时 {result.Elapsed:hh\\:mm\\:ss}";

            foreach (var warning in result.Warnings.Distinct().Take(8))
            {
                AppendLog(LogLevel.Warning, warning, "提示");
            }

            foreach (var error in result.Errors.Distinct().Take(8))
            {
                AppendLog(LogLevel.Error, error, "错误");
            }

            if (result.Success && !verifyOnly)
            {
                AppendLog(LogLevel.Info, "安装完成，现在可以在启动器里选择该版本启动。", "完成");
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消";
            ProgressDetail = "已取消；已经下载的文件会保留，下次继续。";
            AppendLog(LogLevel.Warning, "用户取消了本次操作。", "安装");
        }
        catch (Exception ex)
        {
            StatusText = "失败";
            ProgressDetail = ex.Message;
            SummaryText = ex.Message;
            AppendLog(LogLevel.Error, ex.Message, "安装");
            if (ex is InstallFailedException failed)
            {
                foreach (var detail in failed.Details.Take(8))
                {
                    AppendLog(LogLevel.Error, detail, "细节");
                }
            }
        }
        finally
        {
            IsBusy = false;
            _cancellation?.Dispose();
            _cancellation = null;
            _ = stopwatch;
        }
    }

    public void Cancel()
    {
        try
        {
            _cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Releases the cancellation sources when the window closes.</summary>
    public void Dispose()
    {
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _cancellation = null;
        _versionMetaCancellation?.Cancel();
        _versionMetaCancellation?.Dispose();
        _versionMetaCancellation = null;
    }

    /// <summary>Called by <see cref="UiReporter"/>; safe from any thread.</summary>
    public void AppendLog(LogLevel level, string message, string? scope = null)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => AppendLog(level, message, scope));
            return;
        }

        LogLines.Add(new LogLine(level, message, scope));
        // Drop a chunk at once instead of one line per event to keep the UI collection quiet.
        if (LogLines.Count > 3000)
        {
            while (LogLines.Count > 2500)
            {
                LogLines.RemoveAt(0);
            }
        }
    }

    /// <summary>Called by <see cref="UiReporter"/>; safe from any thread.</summary>
    public void ApplyProgress(ProgressUpdate update)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => ApplyProgress(update));
            return;
        }

        StatusText = PhaseText(update.Phase);

        if (update.BytesTotal > 0)
        {
            IsProgressIndeterminate = false;
            ProgressValue = Math.Clamp(update.BytesDone * 100.0 / update.BytesTotal, 0, 100);
        }
        else
        {
            IsProgressIndeterminate = true;
        }

        var items = update.ItemsTotal > 0 ? $" · {update.ItemsDone}/{update.ItemsTotal} 个文件" : string.Empty;
        var total = update.BytesTotal > 0 ? $" / {PathEx.FormatBytes(update.BytesTotal)}" : string.Empty;
        var current = string.IsNullOrWhiteSpace(update.CurrentItem) ? string.Empty : $" · {update.CurrentItem}";
        ProgressDetail = $"{PathEx.FormatBytes(update.BytesDone)}{total}{items}{current}";
        SpeedText = update.BytesPerSecond > 0 ? PathEx.FormatBytes((long)update.BytesPerSecond) + "/s" : string.Empty;
    }

    private InstallOptions BuildOptions(bool verifyOnly)
    {
        var loaderVersion = SelectedLoaderVersion;
        if (string.IsNullOrWhiteSpace(loaderVersion) ||
            string.Equals(loaderVersion, LatestLoaderVersionLabel, StringComparison.Ordinal))
        {
            loaderVersion = null;
        }

        var mode = SelectedSourceMode;
        var needsJava = SelectedLoader.Kind != LoaderKind.Vanilla;
        return new InstallOptions
        {
            GameDir = GameDirectory,
            MinecraftVersion = SelectedVersion!.Trim(),
            Loader = SelectedLoader.Kind,
            LoaderVersion = loaderVersion,
            DownloadAssets = DownloadAssets && !verifyOnly,
            MaxParallel = SelectedParallelism,
            SourceOrder = mode.Order,
            PreferSourcePriority = mode.PreferPriority,
            ProbeSources = mode.Probe && !verifyOnly,
            CreateLauncherProfile = WriteLauncherProfile && !verifyOnly,
            EnsureJava = AutoJava && !verifyOnly && needsJava,
            VerifyOnly = verifyOnly,
            JavaPath = ResolveJavaPath(),
        };
    }

    /// <summary>
    /// Picks the default game directory. Some locked-down Windows profiles refuse writes under
    /// %APPDATA%; in that case a portable folder next to the executable is used instead.
    /// </summary>
    private static string ResolveDefaultGameDirectory()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(roaming))
        {
            candidates.Add(Path.Combine(roaming, ".minecraft"));
        }

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(documents))
        {
            candidates.Add(Path.Combine(documents, ".minecraft"));
        }

        candidates.Add(Path.Combine(AppContext.BaseDirectory, ".minecraft"));

        foreach (var candidate in candidates)
        {
            if (IsWritable(candidate))
            {
                return candidate;
            }
        }

        return candidates[0];
    }

    private static bool IsWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, ".downcraft-write-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private void RebuildJavaOptions()
    {
        // The ComboBox must keep its selection while detection results change, so the collection is
        // updated in place instead of being cleared: auto stays at index 0, the custom entry stays
        // last, and detected JVMs are inserted/removed in between.
        var selected = _selectedJavaOption;
        var selectedPath = selected?.Installation?.Path;

        for (var i = JavaOptions.Count - 2; i >= 1; i--)
        {
            var option = JavaOptions[i];
            if (option.Installation is not { } installation)
            {
                continue;
            }

            var stillDetected = _detectedJava.Any(java =>
                string.Equals(java.Path, installation.Path, StringComparison.OrdinalIgnoreCase));
            if (stillDetected)
            {
                continue;
            }

            if (ReferenceEquals(_selectedJavaOption, option))
            {
                SetJavaSelection(JavaOptions[0]);
            }

            JavaOptions.RemoveAt(i);
        }

        foreach (var java in _detectedJava)
        {
            var exists = JavaOptions.Any(option =>
                option.Installation is { } installation &&
                string.Equals(installation.Path, java.Path, StringComparison.OrdinalIgnoreCase));
            if (exists)
            {
                continue;
            }

            var insertAt = JavaOptions.Count(option => !option.IsCustom);
            JavaOptions.Insert(insertAt, new JavaOption(FormatJava(java), java, IsAuto: false, IsCustom: false));
        }

        var custom = JavaOptions.FirstOrDefault(option => option.IsCustom);
        if (custom is not null && JavaOptions.IndexOf(custom) != JavaOptions.Count - 1)
        {
            JavaOptions.Move(JavaOptions.IndexOf(custom), JavaOptions.Count - 1);
        }

        if (selectedPath is not null && custom is not null && !ReferenceEquals(_selectedJavaOption, custom))
        {
            var match = JavaOptions.FirstOrDefault(option =>
                option.Installation is { } installation &&
                string.Equals(installation.Path, selectedPath, StringComparison.OrdinalIgnoreCase));
            SetJavaSelection(match ?? JavaOptions[0]);
        }
        else if (_selectedJavaOption is null)
        {
            SetJavaSelection(JavaOptions[0]);
        }
    }

    /// <summary>
    /// Selects a Java option, re-raising the change notification even when the value is unchanged
    /// (the ComboBox needs it after its item containers have been regenerated).
    /// </summary>
    private void SetJavaSelection(JavaOption option)
    {
        if (ReferenceEquals(_selectedJavaOption, option))
        {
            OnPropertyChanged(nameof(SelectedJavaOption));
            return;
        }

        SelectedJavaOption = option;
    }

    private static string FormatJava(JavaInstallation java)
    {
        string label;
        try
        {
            var binDirectory = Path.GetDirectoryName(java.Path);
            var root = binDirectory is null ? null : Path.GetDirectoryName(binDirectory);
            label = string.IsNullOrEmpty(root) ? java.Path : Path.GetFileName(root);
        }
        catch (ArgumentException)
        {
            label = java.Path;
        }

        return $"Java {java.MajorVersion}（{(java.IsBundled ? "内置" : "系统")}）· {label}";
    }

    private void UpdateJavaHint()
    {
        var required = _requiredJavaMajor;
        var needsJava = SelectedLoader.Kind != LoaderKind.Vanilla;
        var parts = new List<string>();

        if (required is not null)
        {
            parts.Add($"Minecraft {SelectedVersion} 需要 Java {required}+。");
        }
        else if (!string.IsNullOrWhiteSpace(SelectedVersion))
        {
            parts.Add("正在读取该版本需要的 Java 版本…");
        }

        var option = SelectedJavaOption;
        if (option is null || option.IsAuto)
        {
            var best = JavaScanner.SelectBest(_detectedJava, required ?? 8);
            if (best is null)
            {
                parts.Add(required is null
                    ? "未找到可用的 Java。"
                    : $"未找到 Java {required}+，" + (needsJava
                        ? (AutoJava ? "安装时会自动下载 Mojang 运行时。" : "请勾选自动下载或手动指定 java.exe。")
                        : "原版安装不需要 Java，安装 Forge/NeoForge 时才需要。"));
            }
            else
            {
                parts.Add(required is not null && best.MajorVersion < required
                    ? $"自动选择 {FormatJava(best)}（低于要求，可能影响安装）。"
                    : $"自动选择 {FormatJava(best)}。");
            }
        }
        else if (option.IsCustom)
        {
            parts.Add(string.IsNullOrWhiteSpace(_customJavaPath)
                ? "尚未选择自定义 java.exe。"
                : $"将使用 {_customJavaPath}");
        }
        else if (option.Installation is { } installation)
        {
            if (required is not null && installation.MajorVersion < required)
            {
                parts.Add($"当前选择 Java {installation.MajorVersion} 低于要求，Forge/NeoForge 安装器可能失败。");
            }
            else if (required is not null)
            {
                parts.Add($"当前选择 Java {installation.MajorVersion}，满足要求。");
            }
            else
            {
                parts.Add($"当前选择 Java {installation.MajorVersion}。");
            }
        }

        if (!needsJava)
        {
            parts.Add("（原版安装不运行 Java；安装 Forge/NeoForge 时才使用）");
        }

        JavaHintText = string.Join(string.Empty, parts);
    }

    private void ScheduleVersionMetaRefresh()
    {
        _versionMetaCancellation?.Cancel();
        _versionMetaCancellation?.Dispose();
        _versionMetaCancellation = null;

        var version = SelectedVersion?.Trim();
        if (string.IsNullOrWhiteSpace(version))
        {
            _requiredJavaMajor = null;
            UpdateJavaHint();
            return;
        }

        var cts = new CancellationTokenSource();
        _versionMetaCancellation = cts;
        _ = FetchVersionMetaAsync(version, cts);
    }

    private async Task FetchVersionMetaAsync(string version, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(350, cts.Token).ConfigureAwait(true);
            var meta = await _catalog
                .GetVersionMetaAsync(version, reporter: new UiReporter(this), cancellationToken: cts.Token)
                .ConfigureAwait(true);
            if (cts.Token.IsCancellationRequested)
            {
                return;
            }

            if (meta is null)
            {
                _requiredJavaMajor = null;
                AppendLog(LogLevel.Debug, $"{version} 不在官方版本清单中（可能已手动安装），无法判断 Java 需求", "版本");
            }
            else
            {
                _requiredJavaMajor = JavaScanner.RequiredMajor(meta);
                AppendLog(LogLevel.Debug, $"{version} 要求 Java {_requiredJavaMajor}+", "版本");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!cts.Token.IsCancellationRequested)
            {
                _requiredJavaMajor = null;
                AppendLog(LogLevel.Debug, $"无法获取 {version} 的 Java 需求：{ex.Message}", "版本");
            }
        }
        finally
        {
            if (!cts.Token.IsCancellationRequested)
            {
                UpdateJavaHint();
            }
        }
    }

    private void ScheduleJavaRescan()
    {
        if (!_initialized)
        {
            return;
        }

        var generation = ++_javaScanGeneration;
        _ = RescanJavaAfterDelayAsync(generation);
    }

    private async Task RescanJavaAfterDelayAsync(int generation)
    {
        try
        {
            await Task.Delay(800).ConfigureAwait(true);
            if (generation != _javaScanGeneration || !_initialized)
            {
                return;
            }

            await RefreshJavaAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppendLog(LogLevel.Debug, "刷新 Java 列表失败：" + ex.Message, "Java");
        }
    }

    private static string PhaseText(InstallPhase phase) => phase switch
    {
        InstallPhase.ResolvingSources => "正在测速下载源…",
        InstallPhase.ReadingManifest => "正在读取版本信息…",
        InstallPhase.DownloadingClient => "正在下载客户端…",
        InstallPhase.DownloadingLibraries => "正在下载依赖库…",
        InstallPhase.ExtractingNatives => "正在解压 natives…",
        InstallPhase.DownloadingAssets => "正在下载资源文件…",
        InstallPhase.ResolvingLoader => "正在查询加载器版本…",
        InstallPhase.InstallingLoader => "正在安装加载器…",
        InstallPhase.ProvisioningJava => "正在准备 Java 运行时…",
        InstallPhase.WritingProfiles => "正在写入启动器配置…",
        InstallPhase.Verifying => "正在校验文件…",
        InstallPhase.Done => "完成",
        _ => "处理中…",
    };

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>Bridges the core reporter callbacks onto the WPF view model.</summary>
internal sealed class UiReporter : Reporter
{
    private readonly MainViewModel _viewModel;

    public UiReporter(MainViewModel viewModel)
    {
        _viewModel = viewModel;
    }

    protected override void OnLog(LogEntry entry) => _viewModel.AppendLog(entry.Level, entry.Message, entry.Scope);

    protected override void OnProgress(ProgressUpdate update) => _viewModel.ApplyProgress(update);
}
