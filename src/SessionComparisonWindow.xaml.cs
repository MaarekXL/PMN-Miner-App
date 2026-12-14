using System.Windows;
using System.Windows.Controls;
using PmnMinerApp.Infrastructure;
using PmnMinerApp.Models;
using PmnMinerApp.ViewModels;

namespace PmnMinerApp;

public partial class SessionComparisonWindow : Window
{
    private readonly MainViewModel _model;
    private readonly MiningSession _baseline;

    internal SessionComparisonWindow(MainViewModel model, MiningSession baseline, IEnumerable<MiningSession> history)
    {
        _model = model;
        _baseline = baseline;
        InitializeComponent();
        WindowsAppearance.UseDarkCaption(this);
        BaselineLabel.Text = Label(baseline);
        CompareWith.ItemsSource = history.Where(session => session.Id != baseline.Id)
            .Select(session => new Choice(session, Label(session))).ToArray();
        CompareWith.SelectedIndex = 0;
    }

    private string Label(MiningSession session) =>
        $"{HistoryPresentation.Source(session.Source)} · {session.Started.ToLocalTime().ToString("g", _model.RewardsCulture)}";

    private void CompareWith_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CompareWith.SelectedItem is not Choice choice) return;
        ComparisonLabel.Text = choice.Label;
        var other = choice.Session;
        Metrics.ItemsSource = new[]
        {
            Metric("HistoryHashrate", Hashrate(_baseline), Hashrate(other)),
            Metric("HistoryPerHour", Rate(_baseline.KrxPerHour), Rate(other.KrxPerHour)),
            Metric("HistoryPerKwh", Rate(_baseline.KrxPerKwh), Rate(other.KrxPerKwh)),
            Metric("HistoryEstimatedNet", _model.FormatSessionNet(_baseline.EstimatedNet()), _model.FormatSessionNet(other.EstimatedNet()))
        };
    }

    private string Hashrate(MiningSession session) => session.AverageHashrateMh is double hashrate
        ? $"{hashrate.ToString("0.00", _model.RewardsCulture)} MH/s" : "—";

    private string Rate(decimal? amount) => amount?.ToString("0.########", _model.RewardsCulture) ?? "—";

    private static ComparisonMetric Metric(string key, string baseline, string other) =>
        new(MainViewModel.HistoryText(key), baseline, other);

    private sealed record Choice(MiningSession Session, string Label);
    private sealed record ComparisonMetric(string Label, string Baseline, string Comparison);
}
