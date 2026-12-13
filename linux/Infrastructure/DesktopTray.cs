using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using PmnMinerApp.Models;
using PmnMinerApp.Services;
using PmnMinerApp.ViewModels;

namespace PmnMinerApp.Infrastructure;

internal sealed class DesktopTray : IDisposable
{
    private readonly MainWindow _window;
    private readonly MainViewModel _model;
    private readonly TrayIcon _icon;
    private readonly NativeMenuItem _open = new();
    private readonly NativeMenuItem _start = new();
    private readonly NativeMenuItem _stop = new();
    private readonly NativeMenuItem _exit = new();

    internal DesktopTray(MainWindow window, MainViewModel model)
    {
        _window = window;
        _model = model;
        _open.Click += (_, _) => RestoreWindow();
        _start.Click += (_, _) =>
        {
            RestoreWindow();
            _model.StartCommand.Execute(null);
        };
        _stop.Click += (_, _) => _model.StopCommand.Execute(null);
        _exit.Click += (_, _) =>
        {
            RestoreWindow();
            _window.Close();
        };
        var menu = new NativeMenu();
        foreach (var item in new NativeMenuItemBase[] { _open, new NativeMenuItemSeparator(), _start, _stop, _exit })
            menu.Items.Add(item);

        _icon = new TrayIcon { Icon = window.Icon, Menu = menu, IsVisible = true };
        _icon.Clicked += (_, _) => RestoreWindow();
        _model.PropertyChanged += ModelChanged;
        _model.StartCommand.CanExecuteChanged += CommandsChanged;
        _model.StopCommand.CanExecuteChanged += CommandsChanged;
        _model.MiningHealthAlertRaised += Notify;
        Update();
    }

    private void RestoreWindow()
    {
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.Language) or nameof(MainViewModel.SelectedGpuCount)
            or nameof(MainViewModel.Hashrate) or nameof(MainViewModel.Temperature) or nameof(MainViewModel.Status))
            Update();
    }

    private void CommandsChanged(object? sender, EventArgs e) => Update();

    private void Update()
    {
        var english = _model.Language == "en";
        _open.Header = english ? "Open" : "Ouvrir";
        _start.Header = english ? "Start" : "Démarrer";
        _stop.Header = english ? "Stop" : "Arrêter";
        _exit.Header = english ? "Exit" : "Quitter";
        _start.IsEnabled = _model.StartCommand.CanExecute(null);
        _stop.IsEnabled = _model.StopCommand.CanExecute(null);
        _icon.ToolTipText = $"{TrayTextFormatter.Format(_model.SelectedGpuCount, _model.Hashrate, _model.Temperature)}\n{_model.Status}";
    }

    private static void Notify(MiningHealthAlert alert)
    {
        var startInfo = new ProcessStartInfo("notify-send") { UseShellExecute = false };
        startInfo.ArgumentList.Add(UiPlatform.Text("TrayAlertTitle"));
        startInfo.ArgumentList.Add(UiPlatform.Text("TrayZeroHashrate"));
        try { Process.Start(startInfo)?.Dispose(); }
        catch (Win32Exception) { }
    }

    public void Dispose()
    {
        _model.PropertyChanged -= ModelChanged;
        _model.StartCommand.CanExecuteChanged -= CommandsChanged;
        _model.StopCommand.CanExecuteChanged -= CommandsChanged;
        _model.MiningHealthAlertRaised -= Notify;
        _icon.Dispose();
    }
}
