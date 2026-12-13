using System.Diagnostics;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PmnMinerApp.Infrastructure;
using PmnMinerApp.Models;
using PmnMinerApp.Services;
using PmnMinerApp.ViewModels;

namespace PmnMinerApp;

public partial class HistoryWindow : Window
{
    private readonly MainViewModel _model;
    private bool _refreshing;
    private bool _deleting;
    private string? _refreshStatus;
    private Guid? _statusId;
    private Guid? _valuationSessionId;

    internal HistoryWindow(MainViewModel model)
    {
        _model = model;
        InitializeComponent();
        DisplayValuationRates();
        _model.HistoryChanged += RefreshView;
        Closed += (_, _) => _model.HistoryChanged -= RefreshView;
        RefreshView();
    }

    private static string T(string key) => MainViewModel.HistoryText(key);
    private string When(DateTimeOffset at) => at.ToLocalTime().ToString("g", _model.RewardsCulture);
    private Guid? SelectedId => (Sessions.SelectedItem as SessionRow)?.Id;

    private void RefreshView()
    {
        if (_model.ActiveHistorySession?.Id != _valuationSessionId) DisplayValuationRates();
        var selected = SelectedId;
        var history = _model.History;
        var rows = history.Select(session => new SessionRow(session.Id, When(session.Started),
            $"{Source(session.Source)}  ·  {Status(session)}")).ToArray();

        if (Sessions.ItemsSource is not SessionRow[] previous || !previous.SequenceEqual(rows))
        {
            Sessions.ItemsSource = rows;
            Sessions.SelectedItem = rows.FirstOrDefault(row => row.Id == selected) ?? rows.FirstOrDefault();
        }
        Export.IsEnabled = _model.CanExportHistory;
        RefreshDetail(history.FirstOrDefault(session => session.Id == SelectedId));
    }

    private void Session_Changed(object? sender, SelectionChangedEventArgs e)
    {
        Detail.Offset = default;
        RefreshDetail(_model.History.FirstOrDefault(session => session.Id == SelectedId));
    }

    private void RefreshDetail(MiningSession? session)
    {
        Compare.IsEnabled = session is not null && _model.History.Length >= 2;
        DeleteSession.IsEnabled = !_deleting && session?.Ended is not null;
        Empty.IsVisible = session is null;
        Detail.IsVisible = session is not null;
        if (session is null) return;

        RefreshPayouts.IsEnabled = !_refreshing && session.Source != RewardSource.Unavailable;
        var payouts = session.SessionEntries;
        var payoutStatus = _statusId == session.Id ? _refreshStatus : null;
        payoutStatus ??= session.Rewards?.SyncState switch
        {
            RewardSyncState.Stale => T("RewardsCached"),
            RewardSyncState.Partial => T("RewardsPartial"),
            RewardSyncState.Reconciling => T("RewardsReconciling"),
            RewardSyncState.Syncing => T("RewardsReading"),
            null when payouts.Length > 0 => T("HistoryLegacyRewards"),
            _ => null
        };
        var net = session.EstimatedNet();
        Detail.DataContext = new
        {
            Heading = $"{Source(session.Source)}  ·  {When(session.Started)}",
            Wallet = session.Address,
            Duration = $"{(long)session.Duration.TotalHours:00}:{session.Duration.Minutes:00}:{session.Duration.Seconds:00}",
            Hashrate = session.AverageHashrateMh is double mh ? $"{mh.ToString("0.00", _model.RewardsCulture)} MH/s" : "—",
            Energy = _model.FormatEnergy(session.Kwh),
            Cost = _model.FormatCost(session.Cost),
            EstimatedNet = _model.FormatSessionNet(net),
            NetBrush = this.FindResource(net switch { > 0 => "Cyan", < 0 => "RedText", _ => "Ink" }),
            Tariff = session.Rate is decimal rate ? $"{rate.ToString(_model.RewardsCulture)} €/kWh" : "—",
            ReferencePrice = session.KrxPrice?.ToString("0.0000000", _model.RewardsCulture) ?? "—",
            Credited = _model.FormatKrx(session.Credited),
            Paid = _model.FormatKrx(session.Paid),
            GpuHeading = T(session.Source == RewardSource.Solo ? "HistoryGpuBlocks" : "HistoryGpuShares"),
            Gpus = session.Gpus.Select(gpu => new
            {
                gpu.Name,
                Counters = $"{gpu.Accepted?.ToString(_model.RewardsCulture) ?? "—"} / {gpu.Rejected?.ToString(_model.RewardsCulture) ?? "—"}",
                Energy = _model.FormatEnergy(gpu.Kwh)
            }).ToArray(),
            PayoutStatus = payoutStatus ?? (payouts.Length == 0 ? T("HistoryNoPayouts") : ""),
            Payouts = payouts.Select(payout => new
            {
                When = $"{When(payout.At)} · {_model.RewardDescription(payout)}",
                Amount = _model.FormatKrx(payout.Krx),
                Transaction = RewardService.TransactionLink(payout.TransactionId),
                CanOpenTransaction = RewardService.TransactionLink(payout.TransactionId) is not null
            }).ToArray()
        };
    }

    internal static string Source(RewardSource source) =>
        source switch { RewardSource.Solo => "Solo", RewardSource.Suprnova => "Suprnova", _ => T("HistoryOtherPool") };

    private static string Status(MiningSession session) =>
        T(session.Interrupted ? "HistoryInterrupted" : session.Ended is null ? "HistoryRunning" : "HistoryEnded");

    private void DisplayValuationRates()
    {
        var active = _model.ActiveHistorySession;
        _valuationSessionId = active?.Id;
        var rates = active is null ? _model.DefaultValuationRates : new(active.Rate, active.KrxPrice);
        Rate.Text = rates.Electricity?.ToString(_model.RewardsCulture) ?? "";
        KrxPrice.Text = rates.KrxPrice?.ToString("0.0000000", _model.RewardsCulture) ?? "";
        ValuationScope.Text = T(active is null ? "HistoryNextSessionRates" : "HistoryActiveSessionRates");
    }

    private async void SaveRates_Click(object? sender, RoutedEventArgs e)
    {
        if (!SessionHistoryStore.TryParseRate(Rate.Text ?? "", out var rate))
        {
            Feedback.Text = T("HistoryInvalidRate");
            Rate.Focus();
            return;
        }

        if (!SessionHistoryStore.TryParseKrxPrice(KrxPrice.Text ?? "", out var price))
        {
            Feedback.Text = T("HistoryInvalidKrxPrice");
            KrxPrice.Focus();
            return;
        }

        SaveRates.IsEnabled = false;
        try
        {
            var saved = await _model.SaveValuationRatesAsync(_valuationSessionId, new(rate, price));
            DisplayValuationRates();
            Feedback.Text = T(saved ? "HistoryValuationSaved" : "HistoryValuationSessionChanged");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Feedback.Text = ex.Message;
        }
        finally { SaveRates.IsEnabled = true; }
    }

    private async void Compare_Click(object? sender, RoutedEventArgs e)
    {
        var history = _model.History;
        if (history.Length < 2 || history.FirstOrDefault(session => session.Id == SelectedId) is not { } selected) return;
        await new SessionComparisonWindow(_model, selected, history).ShowDialog(this);
    }

    private async void DeleteSession_Click(object? sender, RoutedEventArgs e)
    {
        if (_deleting || _model.History.FirstOrDefault(session => session.Id == SelectedId) is not { Ended: not null } selected) return;

        var message = string.Format(_model.RewardsCulture, T("HistoryDeleteConfirm"), Source(selected.Source), When(selected.Started));
        if (!await DesktopDialogs.ShowAsync(this, message, T("HistoryDelete"), confirm: true)) return;

        _deleting = true;
        DeleteSession.IsEnabled = false;
        try
        {
            var deleted = await _model.DeleteHistorySessionAsync(selected.Id);
            Feedback.Text = T(deleted ? "HistoryDeleted" : "HistoryDeleteUnavailable");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Feedback.Text = ex.Message;
        }
        finally
        {
            _deleting = false;
            RefreshView();
        }
    }

    private async void Export_Click(object? sender, RoutedEventArgs e)
    {
        var path = await DesktopDialogs.SavePathAsync(this, T("HistoryExport"), "PMN-Miner-App-sessions.csv", "csv");
        if (path is null) return;
        Export.IsEnabled = false;
        try
        {
            await _model.ExportHistoryAsync(path);
            Feedback.Text = T("HistoryExported");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Feedback.Text = ex.Message;
        }
        finally { Export.IsEnabled = _model.CanExportHistory; }
    }

    private async void RefreshPayouts_Click(object? sender, RoutedEventArgs e)
    {
        if (_refreshing || _model.History.FirstOrDefault(session => session.Id == SelectedId) is not { } selected) return;
        _refreshing = true;
        _statusId = selected.Id;
        _refreshStatus = T("RewardsReading");
        RefreshView();
        try
        {
            var refreshed = await _model.RefreshHistoryPayoutsAsync(selected);
            _refreshStatus = refreshed ? T("HistoryPayoutsUpdated") : null;
        }
        catch (OperationCanceledException) { _refreshStatus = null; }
        finally { _refreshing = false; RefreshView(); }
    }

    private void OpenTransaction_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Uri uri }) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception ex) { Feedback.Text = ex.Message; }
    }

    private sealed record SessionRow(Guid Id, string When, string Description);
    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
