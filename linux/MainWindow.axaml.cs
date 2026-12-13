using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PmnMinerApp.Infrastructure;
using PmnMinerApp.Models;
using PmnMinerApp.Services;
using PmnMinerApp.ViewModels;

namespace PmnMinerApp;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly DesktopTray _tray;
    private bool _initialized, _allowClose, _shutdownInProgress, _confirmingClose;
    private bool _logScrollPending, _changingLogModeLabels;
    private PixelPoint _normalPosition;
    private Size _normalSize;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        _tray = new DesktopTray(this, _vm);
        _vm.ChooseNewSession = ChooseNewSession;
        Loaded += Window_Loaded;
        _vm.Logs.CollectionChanged += Logs_CollectionChanged;
        LogList.AddHandler(PointerWheelChangedEvent, LogList_WheelChanged, RoutingStrategies.Tunnel);
        LogList.AddHandler(ScrollViewer.ScrollChangedEvent, LogList_ScrollChanged);
        Closing += Window_Closing;
        Closed += (_, _) =>
        {
            _vm.Logs.CollectionChanged -= Logs_CollectionChanged;
            _tray.Dispose();
        };
        SizeChanged += (_, e) =>
        {
            if (WindowState == WindowState.Normal) _normalSize = e.NewSize;
        };
        PositionChanged += (_, e) =>
        {
            if (WindowState == WindowState.Normal) _normalPosition = e.Point;
        };
    }

    private Task<bool?> ChooseNewSession(MiningSession? session)
    {
        var detail = session is null ? MainViewModel.HistoryText("StartNoCompatibleSession")
            : string.Format(_vm.RewardsCulture, MainViewModel.HistoryText("StartResumeSessionChoice"),
                session.Started.ToLocalTime().ToString("g", _vm.RewardsCulture));
        return new StartSessionDialog(detail, session is not null).ShowDialog<bool?>(this);
    }

    private async void Window_Loaded(object? sender, RoutedEventArgs e)
    {
        Loaded -= Window_Loaded;
        try
        {
            await _vm.InitializeAsync();
            if (_shutdownInProgress) return;
            ApplySavedWindowPlacement();
            LanguageCombo.SelectedIndex = _vm.Language == "en" ? 1 : 0;
            UpdateLogModeLabels();
            _initialized = true;
        }
        catch (OperationCanceledException) when (_shutdownInProgress) { }
        catch (Exception ex) { if (!_shutdownInProgress) await DesktopDialogs.ShowAsync(this, ex.Message, Title!); }
    }

    private void ApplySavedWindowPlacement()
    {
        Width = Math.Max(MinWidth, _vm.SavedWindowWidth);
        Height = Math.Max(MinHeight, _vm.SavedWindowHeight);
        if (_vm.SavedWindowLeft is double left && _vm.SavedWindowTop is double top
            && left is >= int.MinValue and <= int.MaxValue && top is >= int.MinValue and <= int.MaxValue)
        {
            var saved = new PixelPoint((int)left, (int)top);
            if (Screens.All.Any(screen => screen.WorkingArea.Contains(saved))) Position = saved;
        }
        _normalPosition = Position;
        _normalSize = new Size(Width, Height);
        if (_vm.SavedWindowMaximized) WindowState = WindowState.Maximized;
    }

    private void Language_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string language } }) return;
        _vm.SetLanguage(language);
        UpdateLogModeLabels();
    }

    private void UpdateLogModeLabels()
    {
        var options = new LogModeOption[]
        {
            new(ActivityLogMode.Full, UiPlatform.Text("ActivityLogFull")),
            new(ActivityLogMode.Pruned, UiPlatform.Text("ActivityLogPruned")),
            new(ActivityLogMode.Minimal, UiPlatform.Text("ActivityLogMinimal"))
        };
        _changingLogModeLabels = true;
        LogModePicker.ItemsSource = options;
        LogModePicker.SelectedItem = options.First(option => option.Mode == _vm.LogMode);
        _changingLogModeLabels = false;
    }

    private void LogMode_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_changingLogModeLabels && LogModePicker.SelectedItem is LogModeOption option)
            _vm.LogMode = option.Mode;
    }

    private sealed record LogModeOption(ActivityLogMode Mode, string Label);


    private async void ShowHistory_Click(object? sender, RoutedEventArgs e) =>
        await new HistoryWindow(_vm).ShowDialog(this);

    private async void ShowRewards_Click(object? sender, RoutedEventArgs e) =>
        await new RewardsWindow(_vm).ShowDialog(this);

    private async void OpenEscrow_Click(object? sender, RoutedEventArgs e) =>
        await new EscrowWindow { DataContext = _vm }.ShowDialog(this);

    private async void BrowseSuprnova_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var configured = _vm.SuprnovaMinerPath;
            var fullPath = string.IsNullOrWhiteSpace(configured) ? ApplicationPaths.ToolsDirectory
                : Path.GetFullPath(configured, ApplicationPaths.ToolsDirectory);
            var folder = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
            var selected = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = UiPlatform.Text("SuprnovaMinerFolder"),
                SuggestedStartLocation = folder is not null && Directory.Exists(folder)
                    ? await StorageProvider.TryGetFolderFromPathAsync(folder) : null,
                AllowMultiple = false
            });
            if (selected.FirstOrDefault()?.TryGetLocalPath() is { } path) _vm.SuprnovaMinerPath = path;
        }
        catch (Exception ex) { await DesktopDialogs.ShowAsync(this, ex.Message, Title!); }
    }

    private void LogList_WheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y > 0) _vm.PauseLog();
    }

    private void LogList_ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.Source is ScrollViewer && e.OffsetDelta.Y < 0 && e.ExtentDelta.Y == 0 && e.ViewportDelta.Y == 0)
            _vm.PauseLog();
    }

    private void Logs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => FollowLog();

    private void FollowLog()
    {
        if (_vm.IsLogPaused || _vm.Logs.Count == 0 || _logScrollPending) return;
        _logScrollPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _logScrollPending = false;
            if (!_vm.IsLogPaused && _vm.Logs.Count > 0) LogList.ScrollIntoView(_vm.Logs[^1]);
        }, DispatcherPriority.Background);
    }

    private void ResumeLog_Click(object? sender, RoutedEventArgs e)
    {
        _vm.ResumeLog();
        FollowLog();
    }

    private async void CopyLog_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var text = _vm.GetLogText();
            if (!string.IsNullOrWhiteSpace(text)) await UiPlatform.CopyAsync(text);
        }
        catch (Exception ex) { await DesktopDialogs.ShowAsync(this, ex.Message, Title!); }
    }

    private async void ShowLogGroup_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ActivityLogRow row })
        {
            var text = row.IsPreviewTruncated
                ? $"{MainViewModel.HistoryText("LogGroupPreview")}\n\n{row.GroupText}" : row.GroupText;
            await new LogGroupWindow(text).ShowDialog(this);
        }
    }

    private async void ExportRawLog_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var path = await DesktopDialogs.SavePathAsync(this, UiPlatform.Text("ExportRawLog"),
                $"PMN-Miner-App-{DateTime.Now:yyyyMMdd-HHmmss}.log", "log");
            if (path is not null) await _vm.ExportRawLogAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await DesktopDialogs.ShowAsync(this, ex.Message, Title!);
        }
    }

    private async void Window_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_shutdownInProgress || _confirmingClose) return;
        if (_vm.HasActiveProcesses)
        {
            _confirmingClose = true;
            try
            {
                if (!await DesktopDialogs.ShowAsync(this, UiPlatform.Text("ExitConfirmation"), UiPlatform.Text("ExitTitle"),
                    confirm: true)) return;
            }
            finally { _confirmingClose = false; }
        }

        _shutdownInProgress = true;
        IsEnabled = false;
        _vm.SetWindowPlacement(_normalSize.Width, _normalSize.Height, _normalPosition.X, _normalPosition.Y,
            WindowState == WindowState.Maximized);
        try { await _vm.ShutdownAsync(); }
        finally
        {
            _allowClose = true;
            Dispatcher.UIThread.Post(Close);
        }
    }
}
