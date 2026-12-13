using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using DownCraft.Core.Diagnostics;
using DownCraft.Core.Install;

namespace DownCraft.Gui;

/// <summary>Single window: settings on the left, live progress and log on the right.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "A WPF Window cannot implement IDisposable; the view model is disposed in OnClosed.")]
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        DataContext = _viewModel;
        _viewModel.LogLines.CollectionChanged += OnLogLinesChanged;
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        FitToWorkArea();
        await _viewModel.InitializeAsync();
    }

    /// <summary>
    /// Keeps the window inside the usable screen area. High-DPI displays report a work area in
    /// device-independent units that can be smaller than the design size of this window.
    /// </summary>
    private void FitToWorkArea()
    {
        var work = SystemParameters.WorkArea;
        if (work.Width <= 0 || work.Height <= 0)
        {
            return;
        }

        Width = Math.Max(MinWidth, Math.Min(Width, work.Width - 24));
        Height = Math.Max(MinHeight, Math.Min(Height, work.Height - 24));
        Left = work.Left + ((work.Width - Width) / 2);
        Top = work.Top + ((work.Height - Height) / 2);
        WindowStartupLocation = WindowStartupLocation.Manual;
    }

    private void OnLogLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add)
        {
            return;
        }

        // Scrolling must not run inside CollectionChanged: it re-enters the item container
        // generator while it is still updating, which throws "ItemsControl is inconsistent
        // with its items source" when a loader install logs hundreds of lines quickly.
        Dispatcher.BeginInvoke(new Action(ScrollLogToEnd), DispatcherPriority.Background);
    }

    private void ScrollLogToEnd()
    {
        if (LogList.Items.Count == 0)
        {
            return;
        }

        LogList.ScrollIntoView(LogList.Items[^1]);
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = "选择 .minecraft 目录",
                Multiselect = false,
            };

            if (Directory.Exists(_viewModel.GameDirectory))
            {
                dialog.InitialDirectory = _viewModel.GameDirectory;
            }

            if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                _viewModel.GameDirectory = dialog.FolderName;
            }
        }
        catch (Exception ex)
        {
            _viewModel.AppendLog(LogLevel.Error, "打开目录选择框失败：" + ex.Message);
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_viewModel.GameDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_viewModel.GameDirectory}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _viewModel.AppendLog(LogLevel.Error, "无法打开目录：" + ex.Message);
        }
    }

    private async void RefreshVersionsButton_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.RefreshVersionsAsync(force: true);
    }

    private async void RefreshJavaButton_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.RefreshJavaAsync();
    }

    private void BrowseJavaButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择 java.exe",
                Filter = "java.exe|java.exe|可执行文件|*.exe|所有文件|*.*",
                CheckFileExists = true,
                Multiselect = false,
            };

            var current = _viewModel.ResolveJavaPath();
            if (!string.IsNullOrWhiteSpace(current) && File.Exists(current))
            {
                dialog.InitialDirectory = Path.GetDirectoryName(current);
            }

            if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
            {
                _viewModel.SetCustomJavaPath(dialog.FileName);
            }
        }
        catch (Exception ex)
        {
            _viewModel.AppendLog(LogLevel.Error, "选择 java.exe 失败：" + ex.Message);
        }
    }

    private async void ScanLaunchersButton_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(
            this,
            "将只读扫描本机常见启动器（官方启动器、PCL2、HMCL、PrismLauncher、MultiMC 等）的配置目录，" +
            "用于推荐可直接使用的 .minecraft 安装目录。\n\n" +
            "扫描不会修改任何文件，也不会联网；配置内容只在本次运行内使用。\n\n是否继续？",
            "检测启动器",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.Yes);

        if (answer == MessageBoxResult.Yes)
        {
            await _viewModel.ScanLaunchersAsync();
        }
    }

    private void UseLauncherDirButton_Click(object sender, RoutedEventArgs e) =>
        _viewModel.ApplyLauncherDirectory();

    private async void LoaderComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (DataContext is MainViewModel)
        {
            await _viewModel.RefreshLoaderVersionsAsync();
        }
    }

    private async void VersionComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel &&
            viewModel.SelectedLoader.Kind != LoaderKind.Vanilla &&
            !string.IsNullOrWhiteSpace(viewModel.SelectedVersion))
        {
            await viewModel.RefreshLoaderVersionsAsync();
        }
    }

    private async void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.RunAsync(verifyOnly: false);
    }

    private async void VerifyButton_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.RunAsync(verifyOnly: true);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => _viewModel.Cancel();

    private void ClearLogButton_Click(object sender, RoutedEventArgs e) => _viewModel.LogLines.Clear();

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.Dispose();
        base.OnClosed(e);
    }
}
