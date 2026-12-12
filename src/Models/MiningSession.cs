namespace PmnMinerApp.Models;

internal sealed record SessionGpu(int Index, string Name, long? Accepted = null, long? Rejected = null, double? Kwh = null);

internal sealed record WalletActivity(Guid SessionId, RewardSource Source, string Address, DateTimeOffset Started,
    string[] EscrowClaims, RewardEntry[] Payouts);

internal sealed record MiningSession(Guid Id, RewardSource Source, string Address, DateTimeOffset Started,
    DateTimeOffset Updated, DateTimeOffset? Ended, bool Interrupted, double? AverageHashrateMh, decimal? Rate,
    decimal? Credited, decimal? Paid, SessionGpu[] Gpus, string[] EscrowClaims, RewardEntry[] Payouts, decimal? KrxPrice = null)
{
    internal double? Kwh => Gpus.Any(gpu => gpu.Kwh.HasValue) ? Gpus.Sum(gpu => gpu.Kwh) : null;
    internal decimal? Cost => Kwh is double kwh ? (decimal)kwh * Rate : null;
    internal TimeSpan Duration => (Ended ?? Updated) - Started;
    internal WalletActivity WalletActivity => new(Id, Source, Address, Started, EscrowClaims, Payouts);

    internal decimal? EstimatedNet()
    {
        if (KrxPrice is not decimal price || Credited is not decimal credited || Cost is not decimal electricity)
            return null;

        try { return credited * price - electricity; }
        catch (OverflowException) { return null; }
    }

    internal MiningSession WithRewards(RewardSnapshot snapshot) => this with
    {
        Credited = snapshot.Credited ?? Credited,
        Paid = snapshot.Paid ?? Paid,
        Payouts = MergePayouts(snapshot.Entries)
    };

    internal RewardEntry[] MergePayouts(IEnumerable<RewardEntry> entries) =>
        entries.Concat(Payouts).Where(entry => entry.TransactionId is not null && entry.Kind != RewardKind.PoolCredit)
            .DistinctBy(entry => entry.TransactionId, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(entry => entry.At).ToArray();
}

internal sealed class SessionMeasurement(IEnumerable<SessionGpu> gpus)
{
    private readonly Dictionary<int, SampleSeries> _power = gpus.ToDictionary(gpu => gpu.Index, _ => new SampleSeries());
    private readonly SampleSeries _hashrate = new();

    internal double? AverageHashrateMh => _hashrate.Seconds > 0 ? _hashrate.WeightedTotal / _hashrate.Seconds : null;

    internal void Observe(DateTimeOffset at, IReadOnlyDictionary<int, GpuMetrics>? metrics, double? hashrateMh)
    {
        _hashrate.Observe(at, hashrateMh);
        foreach (var (index, series) in _power)
        {
            var watts = metrics is not null && metrics.TryGetValue(index, out var gpu) && gpu.PowerW > 0
                ? gpu.PowerW : (double?)null;
            series.Observe(at, watts);
        }
    }

    internal double? Kwh(int index) =>
        _power.TryGetValue(index, out var series) && series.Seconds > 0 ? series.WeightedTotal / 3_600_000d : null;

    private sealed class SampleSeries
    {
        private DateTimeOffset? _previousAt;
        private double? _previous;
        internal double Seconds { get; private set; }
        internal double WeightedTotal { get; private set; }

        internal void Observe(DateTimeOffset at, double? value)
        {
            if (_previousAt is DateTimeOffset previousAt && at <= previousAt) return;
            if (value is double sample && double.IsFinite(sample) && sample >= 0)
            {
                if (_previous is double previous && _previousAt is DateTimeOffset last)
                {
                    var elapsed = (at - last).TotalSeconds;
                    if (elapsed <= 10)
                    {
                        Seconds += elapsed;
                        WeightedTotal += (previous + sample) / 2 * elapsed;
                    }
                }
                _previous = sample;
            }
            else
            {
                _previous = null;
            }
            _previousAt = at;
        }
    }
}
