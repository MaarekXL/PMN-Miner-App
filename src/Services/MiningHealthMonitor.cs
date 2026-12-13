using PmnMinerApp.Models;

namespace PmnMinerApp.Services;

public sealed class MiningHealthMonitor
{
    public static readonly TimeSpan ZeroHashrateDelay = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan TemperatureDelay = TimeSpan.FromSeconds(30);
    public const int TemperatureWarningC = 85;
    public const int MinimumTemperatureC = 50;
    public const int MaximumTemperatureC = 95;
    private const int TemperatureHysteresisC = 5;

    private DateTime? _zeroHashrateSince;
    private DateTime? _highTemperatureSince;
    private bool _zeroHashrateWarning;
    private bool _temperatureWarning;
    private int _temperatureThreshold = TemperatureWarningC;

    public MiningHealthSnapshot Evaluate(DateTime utcNow, bool minerRunning, bool miningExpected,
        double hashrateMh, double? maximumTemperatureC, bool inferenceActive,
        int temperatureThreshold = TemperatureWarningC)
    {
        var alerts = new List<MiningHealthAlert>(2);
        var hashrateRecovered = false;
        var temperatureRecovered = false;

        var shouldHash = minerRunning && miningExpected && !inferenceActive;
        if (shouldHash && hashrateMh == 0)
        {
            _zeroHashrateSince ??= utcNow;
            if (!_zeroHashrateWarning && utcNow - _zeroHashrateSince >= ZeroHashrateDelay)
            {
                _zeroHashrateWarning = true;
                alerts.Add(new(MiningHealthAlertKind.ZeroHashrate));
            }
        }
        else
        {
            hashrateRecovered = _zeroHashrateWarning;
            _zeroHashrateWarning = false;
            _zeroHashrateSince = null;
        }

        if (_temperatureThreshold != temperatureThreshold)
        {
            _temperatureThreshold = temperatureThreshold;
            _highTemperatureSince = null;
            _temperatureWarning = false;
        }
        if (minerRunning && maximumTemperatureC >= _temperatureThreshold)
        {
            _highTemperatureSince ??= utcNow;
            if (!_temperatureWarning && utcNow - _highTemperatureSince >= TemperatureDelay)
            {
                _temperatureWarning = true;
                alerts.Add(new(MiningHealthAlertKind.HighTemperature, maximumTemperatureC));
            }
        }
        else if (!_temperatureWarning)
        {
            _highTemperatureSince = null;
        }
        else if (!minerRunning || (maximumTemperatureC is null || maximumTemperatureC <= _temperatureThreshold - TemperatureHysteresisC))
        {
            temperatureRecovered = _temperatureWarning;
            _temperatureWarning = false;
            _highTemperatureSince = null;
        }

        return new(_zeroHashrateWarning, _temperatureWarning, alerts, hashrateRecovered, temperatureRecovered);
    }

    public void Reset()
    {
        _zeroHashrateSince = null;
        _highTemperatureSince = null;
        _zeroHashrateWarning = false;
        _temperatureWarning = false;
    }
}

public static class TrayTextFormatter
{
    public const string ProductName = "PMN Miner App";

    public static string Format(int selectedGpuCount, string? hashrate, string? temperature)
    {
        var gpu = selectedGpuCount == 1 ? "1 GPU" : $"{Math.Max(0, selectedGpuCount)} GPU";
        var rate = string.IsNullOrWhiteSpace(hashrate) ? "0,00 MH/s" : hashrate.Trim();
        var temp = string.IsNullOrWhiteSpace(temperature) ? "— °C" : temperature.Trim();
        var value = $"{ProductName}\n{gpu} • {rate} • {temp}";
        return value.Length <= 63 ? value : value[..63];
    }
}
