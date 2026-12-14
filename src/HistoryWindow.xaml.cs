using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PmnMinerApp.Infrastructure;
using PmnMinerApp.Models;
using PmnMinerApp.ViewModels;

namespace PmnMinerApp;

public partial class HistoryWindow : Window
{
    private readonly MainViewModel _model;
    private readonly HistoryPresentation _presentation;
    private bool _refreshing;
    private bool _deleting;
    private string? _refreshStatus;
    private Guid? _statusId;
    private Guid? _valuationSessionId;

    internal HistoryWindow(MainViewModel model)
    {
        _model = model;
        _presentation = new(model);
        InitializeComponent();
        WindowsAppearance.UseDarkCaption(this);
        DisplayValuationRates();
        _model.HistoryChanged += RefreshView;
        Closed += (_, _) => _model.HistoryChanged -= RefreshView;
        RefreshView();
    }

    private static string T(string key) => MainViewModel.HistoryText(key);
    private Guid? SelectedId => (Sessions.SelectedItem as HistoryPresentation.SessionRow)?.Id;

    private void RefreshView()
    {
        if (_model.ActiveHistorySession?.Id != _valuationSessionId) DisplayValuationRates();
        var selected = SelectedId;
        var history = _model.History;
        var rows = _presentation.Rows(history);

        if (Sessions.ItemsSource is not HistoryPresentation.SessionRow[] previous || !previous.SequenceEqual(rows))
        {
            Sessions.ItemsSource = rows;
            Sessions.SelectedItem = rows.FirstOrDefault(row => row.Id == selected) ?? rows.FirstOrDefault();
        }
        Export.IsEnabled = _model.CanExportHistory;
        RefreshDetail(history.FirstOrDefault(session => session.Id == SelectedId));
    }

    private void Session_Changed(object sender, SelectionChangedEventArgs e)
    {
        Detail.ScrollToTop();
        RefreshDetail(_model.History.FirstOrDefault(session => session.Id == SelectedId));
    }

    private void RefreshDetail(MiningSession? session)
    {
        Compare.IsEnabled = session is not null && _model.History.Length >= 2;
        DeleteSession.IsEnabled = !_deleting && session?.Ended is not null;
        Empty.Visibility = session is null ? Visibility.Visible : Visibility.Collapsed;
        Detail.Visibility = session is null ? Visibility.Collapsed : Visibility.Visible;
        if (session is null) return;

        RefreshPayouts.IsEnabled = !_refreshing && session.Source != RewardSource.Unavailable;
        Detail.DataContext = _presentation.GetDetail(session, _statusId == session.Id ? _refreshStatus : null, FindResource);
    }

    private void DisplayValuationRates()
    {
        var fields = _presentation.ValuationFields();
        _valuationSessionId = fields.SessionId;
        Rate.Text = fields.Electricity;
        KrxPrice.Text = fields.KrxPrice;
        ValuationScope.Text = fields.Scope;
    }

    private async void SaveRates_Click(object sender, RoutedEventArgs e)
    {
        var error = HistoryPresentation.ValidateRates(Rate.Text ?? "", KrxPrice.Text ?? "", out var rates);
        if (error is not null)
        {
            Feedback.Text = T(error);
            (error == "HistoryInvalidRate" ? Rate : KrxPrice).Focus();
            return;
        }

        SaveRates.IsEnabled = false;
        try
        {
            var saved = await _model.SaveValuationRatesAsync(_valuationSessionId, rates);
            DisplayValuationRates();
            Feedback.Text = T(saved ? "HistoryValuationSaved" : "HistoryValuationSessionChanged");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Feedback.Text = ex.Message;
        }
        finally { SaveRates.IsEnabled = true; }
    }

    private void Compare_Click(object sender, RoutedEventArgs e)
    {
        var history = _model.History;
        if (history.Length < 2 || history.FirstOrDefault(session => session.Id == SelectedId) is not { } selected) return;
        new SessionComparisonWindow(_model, selected, history) { Owner = this }.ShowDialog();
    }

    private async void DeleteSession_Click(object sender, RoutedEventArgs e)
    {
        if (_deleting || _model.History.FirstOrDefault(session => session.Id == SelectedId) is not { Ended: not null } selected) return;

        var message = string.Format(_model.RewardsCulture, T("HistoryDeleteConfirm"), HistoryPresentation.Source(selected.Source), _presentation.When(selected.Started));
        if (MessageBox.Show(this, message, T("HistoryDelete"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;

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

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv", FileName = "PMN-Miner-App-sessions.csv", DefaultExt = ".csv"
        };
        if (dialog.ShowDialog(this) != true) return;
        Export.IsEnabled = false;
        try
        {
            await _model.ExportHistoryAsync(dialog.FileName);
            Feedback.Text = T("HistoryExported");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Feedback.Text = ex.Message;
        }
        finally { Export.IsEnabled = _model.CanExportHistory; }
    }

    private async void RefreshPayouts_Click(object sender, RoutedEventArgs e)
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

    private void OpenTransaction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Uri uri }) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception ex) { Feedback.Text = ex.Message; }
    }
}
