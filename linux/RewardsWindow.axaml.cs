using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PmnMinerApp.Infrastructure;
using PmnMinerApp.Services;
using PmnMinerApp.ViewModels;

namespace PmnMinerApp;

public partial class RewardsWindow : Window
{
    internal RewardsWindow(MainViewModel model)
    {
        InitializeComponent();
        Entries.ItemsSource = model.RewardEntries.Select(entry => new
        {
            LocalTime = entry.At.ToLocalTime().ToString("g", model.RewardsCulture),
            Description = model.RewardDescription(entry),
            Amount = model.FormatKrx(entry.Krx),
            Transaction = RewardService.TransactionLink(entry.TransactionId)
        }).ToArray();
    }

    private async void OpenTransaction_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Uri uri }) return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            await DesktopDialogs.ShowAsync(this, ex.Message, Title!);
        }
    }
    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
