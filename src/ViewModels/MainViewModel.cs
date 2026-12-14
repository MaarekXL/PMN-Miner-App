using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using PmnMinerApp.Infrastructure;
using PmnMinerApp.Models;
using PmnMinerApp.Services;

namespace PmnMinerApp.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly NvidiaService _nvidia = new();
    private readonly MinerService _miner = new();
    private readonly NodeService _node = new();
    private readonly MinerStatsService _statsApi = new();
    private readonly MinerLogParser _logParser = new();
    private readonly IpfsPreflightService _ipfs = new();
    private readonly SettingsService _settingsService = new();
    private const int HashrateHistoryCapacity = 60;
    private readonly Queue<double> _hashrateHistory = new(HashrateHistoryCapacity);
    private IReadOnlyList<double> _hashrateSamples = [];
    private readonly NodeSyncTracker _nodeSyncTracker = new();
    private readonly MiningHealthMonitor _miningHealth = new();
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _monitorTask;
    private readonly HashSet<string> _powerChanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _powerGate = new(1, 1);
    private bool _stoppingMiner;
    private Task? _miningStopTask;
    private readonly Dictionary<int, int> _minerGpuIndexMap = [];
    private readonly HashSet<string> _pausedBlockers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeBlockers = new(StringComparer.OrdinalIgnoreCase);
    private AppConfig _config = new();
    private MinerConfig _activeMinerConfig = new();
    private MinerConnection? _activeMinerConnection;
    private MinerBackend _activeMinerBackend = MinerBackend.Reference;
    private UserSettings _settings = new();
    private bool _logPaused, _logPausedForError, _shutdownStarted, _nodeStopRequested, _nodeReachable, _shutdownManagedKubo;
    private bool _zeroHashrateWarning, _temperatureWarning, _hasObservedHashrate;
    private int _newLogCount;
    private string _language = "fr", _wallet = "", _nodeAddress = "127.0.0.1", _poolAddress = "", _suprnovaMinerPath = "", _suprnovaWorker = "rig01", _suprnovaPoolAddress = "stratum+tcp://krx.suprnova.cc:4404", _status = "", _statusKey = "StatusInitializing", _statusForeground = "#8CF8FB", _statusDot = "#22E5EA";
    private DateTime _lastMonitoringError, _lastNvidiaError;
    private int _nodePort = 22110;
    private long _accepted, _rejected;
    private string _hashrate = "0.00 MH/s", _power = "— W", _temperature = "— °C", _efficiency = "— MH/W", _uptime = "—", _nodeSyncText = "", _modelStatusText = "", _serviceStatusText = "";
    private double _modelProgress;
    private bool _modelProgressVisible;
    private GpuDeviceViewModel? _selectedPowerGpu;
    private MiningModeOptionViewModel? _selectedMiningMode;
    private MinerOptionViewModel? _selectedMiner;
    private string _escrowPublicKey = "", _escrowCertificate = "", _escrowStatus = "";
    private int _escrowKeyLinesRemaining;
    private MinerStats _fallbackStats = new();
    private DateTime _minerStartedAtUtc = DateTime.MinValue;

    public string VersionFooter { get; } =
        $"v{typeof(MainViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}  ·  Keryx H18";

    public ObservableCollection<GpuDeviceViewModel> Gpus { get; } = [];
    public ObservableCollection<TierOptionViewModel> TierOptions { get; } = [];
    public ObservableCollection<MiningModeOptionViewModel> MiningModeOptions { get; } = [];
    public ObservableCollection<MinerOptionViewModel> MinerOptions { get; } = [];

    public event Action<MiningHealthAlert>? MiningHealthAlertRaised;

    public string Language { get => _language; private set => Set(ref _language, value); }
    public string Wallet
    {
        get => _wallet;
        set
        {
            if (!Set(ref _wallet, value)) return;
            OnInferenceWalletChanged();
            RefreshCommands();
        }
    }
    public string PoolAddress { get => _poolAddress; set { Set(ref _poolAddress, value); RefreshCommands(); } }
    public string SuprnovaMinerPath
    {
        get => _suprnovaMinerPath;
        set
        {
            if (!Set(ref _suprnovaMinerPath, value?.Trim() ?? "")) return;
            Raise(nameof(SuprnovaMinerStatusText));
            Raise(nameof(SuprnovaMinerStatusForeground));
            RefreshCommands();
        }
    }
    public string SuprnovaWorker { get => _suprnovaWorker; set { Set(ref _suprnovaWorker, value); RefreshCommands(); } }
    public string SuprnovaPoolAddress { get => _suprnovaPoolAddress; set { Set(ref _suprnovaPoolAddress, value); RefreshCommands(); } }
    public string SuprnovaMinerStatusText => SuprnovaExecutableExists()
        ? T("SuprnovaMinerReady")
        : T("SuprnovaMinerMissing");
    public string SuprnovaMinerStatusForeground => SuprnovaExecutableExists() ? "#8CF8FB" : "#F2C66D";
    public string NodeAddress { get => _nodeAddress; set { if (Set(ref _nodeAddress, value)) ResetNodeSync(); RefreshCommands(); } }
    public int NodePort { get => _nodePort; set { if (Set(ref _nodePort, value)) ResetNodeSync(); RefreshCommands(); } }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string StatusForeground { get => _statusForeground; private set => Set(ref _statusForeground, value); }
    public string StatusDot { get => _statusDot; private set => Set(ref _statusDot, value); }
    public IReadOnlyList<double> HashrateSamples { get => _hashrateSamples; private set => Set(ref _hashrateSamples, value); }
    public string Hashrate { get => _hashrate; private set => Set(ref _hashrate, value); }
    public string Power { get => _power; private set => Set(ref _power, value); }
    public string Temperature { get => _temperature; private set => Set(ref _temperature, value); }
    public string Efficiency { get => _efficiency; private set => Set(ref _efficiency, value); }
    public string Uptime { get => _uptime; private set => Set(ref _uptime, value); }
    public long Accepted { get => _accepted; private set => Set(ref _accepted, value); }
    public long Rejected { get => _rejected; private set => Set(ref _rejected, value); }
    public string NodeSyncText { get => _nodeSyncText; private set => Set(ref _nodeSyncText, value); }
    public string StartHint => !IsMinerRunning && MinerStartBlocker() is { } key ? T(key) : "";

    public string StartButtonText => T("StartMiner");
    public string ModelStatusText { get => _modelStatusText; private set => Set(ref _modelStatusText, value); }
    public string ServiceStatusText { get => _serviceStatusText; private set => Set(ref _serviceStatusText, value); }
    public double ModelProgress { get => _modelProgress; private set => Set(ref _modelProgress, value); }
    public bool ModelProgressVisible { get => _modelProgressVisible; private set => Set(ref _modelProgressVisible, value); }
    public bool IsLogPaused { get => _logPaused; private set { Set(ref _logPaused, value); Raise(nameof(LogPauseText)); } }
    public string LogPauseText => _logPausedForError ? T("LogPausedError") : string.Format(T("LogPausedCount"), NewLogCount);
    public int NewLogCount { get => _newLogCount; private set { Set(ref _newLogCount, value); Raise(nameof(LogPauseText)); } }
    public bool IsMinerRunning => _miner.IsRunning;
    public bool IsNodeRunning => _node.IsOwnedRunning;
    public bool HasActiveProcesses => IsMinerRunning || IsNodeRunning;
    public int SelectedGpuCount => Gpus.Count(x => x.IsSelected);
    public TrayIconState TrayState
    {
        get
        {
            if (_statusKey is "StatusAuthorizationRequired" or "StatusIpfsError" or "StatusStartFailed"
                or "StatusNodeUnavailable" or "StatusNvidiaUnavailable" or "StatusNoGpu")
                return TrayIconState.Error;
            if (_zeroHashrateWarning
                || _statusKey is "StatusDetecting" or "StatusMiningStarting" or "StatusStartingNode"
                    or "StatusStopping" or "StatusNodeSyncRequired" or "StatusNodeSynchronizing" or "StatusNodeFinalizing")
                return TrayIconState.Warning;
            return IsMinerRunning ? TrayIconState.Mining : TrayIconState.Stopped;
        }
    }
    public bool ConfigurationEnabled => !IsMinerRunning;
    public bool ConnectionConfigurationEnabled => !IsMinerRunning && !IsNodeRunning;
    public bool MiningModeConfigurationEnabled => ConnectionConfigurationEnabled && !IsSuprnovaMiner;
    public MinerOptionViewModel? SelectedMiner
    {
        get => _selectedMiner;
        set
        {
            if (!Set(ref _selectedMiner, value)) return;
            if (IsSuprnovaMiner)
                SelectedMiningMode = MiningModeOptions.FirstOrDefault(x => x.Id.Equals("pool", StringComparison.OrdinalIgnoreCase));
            Raise(nameof(IsSuprnovaMiner)); Raise(nameof(IsStandardMiner)); Raise(nameof(IsStandardPoolMode));
            Raise(nameof(MiningModeConfigurationEnabled)); Raise(nameof(SuprnovaMinerStatusText)); Raise(nameof(SuprnovaMinerStatusForeground));
            RefreshNodeSyncText(); RefreshCommands();
        }
    }
    public bool IsSuprnovaMiner => SelectedMiner?.Id.Equals("suprnova", StringComparison.OrdinalIgnoreCase) == true;
    public bool IsStandardMiner => !IsSuprnovaMiner;
    public MiningModeOptionViewModel? SelectedMiningMode
    {
        get => _selectedMiningMode;
        set
        {
            if (!Set(ref _selectedMiningMode, value)) return;
            Raise(nameof(IsSoloMode)); Raise(nameof(IsPoolMode)); Raise(nameof(IsStandardPoolMode)); Raise(nameof(NodeControlsEnabled)); Raise(nameof(StartButtonText));
            ResetNodeSync();
            if (!_miner.IsRunning) SetStatus("StatusReady");
        }
    }
    public bool IsPoolMode => IsSuprnovaMiner || SelectedMiningMode?.Id.Equals("pool", StringComparison.OrdinalIgnoreCase) == true;
    public bool IsSoloMode => !IsPoolMode;
    public bool IsStandardPoolMode => IsPoolMode && !IsSuprnovaMiner;
    public bool NodeControlsEnabled => IsSoloMode && !_miner.IsRunning;
    public string EscrowPublicKey { get => _escrowPublicKey; private set => Set(ref _escrowPublicKey, value); }
    public string EscrowCertificate { get => _escrowCertificate; set => Set(ref _escrowCertificate, value); }
    public string EscrowStatus { get => _escrowStatus; private set => Set(ref _escrowStatus, value); }
    public GpuDeviceViewModel? SelectedPowerGpu
    {
        get => _selectedPowerGpu;
        set { if (Set(ref _selectedPowerGpu, value)) { Raise(nameof(PowerLimit)); Raise(nameof(PowerMinimum)); Raise(nameof(PowerMaximum)); RefreshCommands(); } }
    }
    public int GpuTemperatureThreshold
    {
        get => _settings.GpuTemperatureThreshold;
        set
        {
            var threshold = Math.Clamp(value, MiningHealthMonitor.MinimumTemperatureC, MiningHealthMonitor.MaximumTemperatureC);
            if (threshold == _settings.GpuTemperatureThreshold) return;
            _settings.GpuTemperatureThreshold = threshold;
            Raise();
        }
    }

    public bool GpuTemperatureWarning => _temperatureWarning;

    public double PowerLimit
    {
        get => SelectedPowerGpu?.PowerLimit ?? 0;
        set { if (SelectedPowerGpu is null) return; SelectedPowerGpu.PowerLimit = value; Raise(); }
    }
    public double PowerMinimum => SelectedPowerGpu?.Info.PowerMinW ?? 0;
    public double PowerMaximum => SelectedPowerGpu?.Info.PowerMaxW ?? 400;
    public double SavedWindowWidth => _settings.WindowWidth;
    public double SavedWindowHeight => _settings.WindowHeight;
    public double? SavedWindowLeft => _settings.WindowLeft;
    public double? SavedWindowTop => _settings.WindowTop;
    public bool SavedWindowMaximized => _settings.WindowMaximized;

    public AsyncCommand StartCommand { get; }
    public AsyncCommand StopCommand { get; }
    public AsyncCommand StartNodeCommand { get; }
    public AsyncCommand StopNodeCommand { get; }
    public AsyncCommand ApplyPowerCommand { get; }
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand ResumeLogCommand { get; }
    public AsyncCommand CopyEscrowKeyCommand { get; }
    public AsyncCommand PasteEscrowCertCommand { get; }
    public AsyncCommand SaveEscrowCertCommand { get; }

    public MainViewModel()
    {
        MinerOptions.Add(new("reference", "Keryx Miner (PoM)", "Keryx Miner (PoM)", _language));
        MinerOptions.Add(new("suprnova", "Suprnova (NVIDIA)", "Suprnova (NVIDIA)", _language));
        _selectedMiner = MinerOptions[0];
        MiningModeOptions.Add(new("solo", "Solo — nœud keryxd", "Solo — keryxd node", _language));
        MiningModeOptions.Add(new("pool", "Pool — Stratum v3", "Pool — Stratum v3", _language));
        _selectedMiningMode = MiningModeOptions[0];
        StartCommand = new(StartAsync, CanStartMiner);
        StopCommand = new(StopAsync, () => _miner.IsRunning && !_stoppingMiner && !_shutdownStarted);
        StartNodeCommand = new(StartNodeAsync, () => IsSoloMode && !_node.IsOwnedRunning && !_nodeReachable && !_miner.IsRunning);
        StopNodeCommand = new(StopNodeAsync, () => IsSoloMode && _node.IsOwnedRunning && !_miner.IsRunning);
        ApplyPowerCommand = new(ApplyPowerAsync, CanApplyPower);
        RefreshCommand = new(DetectAsync, () => !_miner.IsRunning && !_stoppingMiner && !_shutdownStarted);
        ResumeLogCommand = new(() => { ResumeLog(); return Task.CompletedTask; });
        CopyEscrowKeyCommand = new(CopyEscrowKeyAsync, () => !string.IsNullOrWhiteSpace(EscrowPublicKey));
        PasteEscrowCertCommand = new(PasteEscrowCertificateAsync);
        SaveEscrowCertCommand = new(SaveEscrowCertificateAsync);
        foreach (var command in new[] { StartCommand, StopCommand, StartNodeCommand, StopNodeCommand, ApplyPowerCommand, RefreshCommand, ResumeLogCommand, CopyEscrowKeyCommand, PasteEscrowCertCommand, SaveEscrowCertCommand })
            command.Failed += ex => AddApplicationLog(ex.Message, LogSeverity.Warning);
        _journal.ArchiveWriteFailed += () => UiPlatform.Post(() => Raise(nameof(LogArchiveFailed)));
        _miner.LineReceived += (line, stream, generation) => QueueExternalLog(line, LogSource.Miner, stream, generation);
        _node.LineReceived += (line, stream, generation) => QueueExternalLog(line, LogSource.Node, stream, generation);
        _miner.Exited += (code, generation) => UiPlatform.Post(() => _ = OnMinerExitedAsync(code, generation));
        _node.Exited += (code, generation) => UiPlatform.Post(() => _ = OnNodeExitedAsync(code, generation));
    }

    public async Task InitializeAsync()
    {
        _settings = await _settingsService.LoadAsync(_lifetime.Token);
        GpuTemperatureThreshold = _settings.GpuTemperatureThreshold;
        Raise(nameof(GpuTemperatureThreshold));
        LogMode = Enum.TryParse<ActivityLogMode>(_settings.LogMode, ignoreCase: true, out var mode) && Enum.IsDefined(mode)
            ? mode : ActivityLogMode.Pruned;
        _settings.Gpus ??= new Dictionary<string, GpuPreference>(StringComparer.OrdinalIgnoreCase);
        _settings.Gpus = new Dictionary<string, GpuPreference>(_settings.Gpus, StringComparer.OrdinalIgnoreCase);
        Wallet = _settings.Wallet;
        PoolAddress = _settings.PoolAddress ?? "";
        SuprnovaWorker = IsValidWorker(_settings.SuprnovaWorker) ? _settings.SuprnovaWorker : DefaultWorkerName();
        SuprnovaPoolAddress = string.IsNullOrWhiteSpace(_settings.SuprnovaPoolAddress)
            ? "stratum+tcp://krx.suprnova.cc:4404"
            : _settings.SuprnovaPoolAddress;
        NodeAddress = string.IsNullOrWhiteSpace(_settings.NodeAddress) ? "127.0.0.1" : _settings.NodeAddress;
        NodePort = _settings.NodePort is > 0 and <= 65535 ? _settings.NodePort : 22110;
        SetLanguage(_settings.Language);
        if (!string.IsNullOrWhiteSpace(_settingsService.LastLoadWarning))
            AddApplicationLog($"{T("SettingsLoadFailed")}: {_settingsService.LastLoadWarning}", LogSeverity.Warning);
        await LoadHistoryAsync();
        await LoadConfigAsync();
        SuprnovaMinerPath = string.IsNullOrWhiteSpace(_settings.SuprnovaMinerPath)
            ? FindSuprnovaMinerPath()
            : _settings.SuprnovaMinerPath;
        SelectedMiningMode = MiningModeOptions.FirstOrDefault(x => x.Id.Equals(_settings.MiningMode, StringComparison.OrdinalIgnoreCase)) ?? MiningModeOptions[0];
        SelectedMiner = MinerOptions.FirstOrDefault(x => x.Id.Equals(_settings.MinerBackend, StringComparison.OrdinalIgnoreCase)) ?? MinerOptions[0];
        await DetectAsync();
        _monitorTask = MonitorAsync(_lifetime.Token);
    }

    private async Task LoadConfigAsync()
    {
        var path = ApplicationPaths.ConfigurationPath;
        try
        {
            if (File.Exists(path)) _config = JsonSerializer.Deserialize<AppConfig>(await File.ReadAllTextAsync(path, _lifetime.Token), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        }
        catch (Exception ex) { AddApplicationLog($"{T("ConfigurationInvalid")}: {ex.Message}", LogSeverity.Warning); }
        NormalizeTiers();
        _activeMinerConfig = _config.Miner;
    }

    private void NormalizeTiers()
    {
        _config.Miner ??= new MinerConfig();
        _config.SuprnovaMiner ??= AppConfig.CreateSuprnovaConfig();
        _config.Node ??= new NodeConfig();
        _config.Tiers ??= [];
        if (_config.Tiers.Count == 0) _config.Tiers = TierConfig.CreateDefaults();
        foreach (var tier in _config.Tiers)
        {
            if (string.IsNullOrWhiteSpace(tier.Id)) tier.Id = string.IsNullOrWhiteSpace(tier.Argument) ? "default" : tier.Argument.Trim().TrimStart('-');
            if (string.IsNullOrWhiteSpace(tier.ForceName)) tier.ForceName = tier.Id == "standard" ? "default" : tier.Id;
            if (string.IsNullOrWhiteSpace(tier.NameFr)) tier.NameFr = tier.Name;
            if (string.IsNullOrWhiteSpace(tier.NameEn)) tier.NameEn = tier.Name;
        }
        if (_config.Tiers.All(x => !x.IsAuto)) _config.Tiers.Insert(0, new TierConfig { Id = "auto", NameFr = "Auto", NameEn = "Auto" });
        TierOptions.Clear();
        foreach (var tier in _config.Tiers.OrderByDescending(x => x.IsAuto).ThenBy(x => x.MinVramGb)) TierOptions.Add(new(tier, Language));
    }

    private async Task DetectAsync()
    {
        try
        {
            SetStatus("StatusDetecting");
            var selectedPowerUuid = SelectedPowerGpu?.Uuid;
            var currentPreferences = Gpus.ToDictionary(x => x.Uuid, x => new GpuPreference { Selected = x.IsSelected, TierId = x.SelectedTier?.Id ?? "auto", PowerLimit = x.PowerLimit }, StringComparer.OrdinalIgnoreCase);
            var detected = await _nvidia.DetectAsync(_lifetime.Token);
            Gpus.Clear();
            foreach (var info in detected)
            {
                var gpu = new GpuDeviceViewModel(info);
                gpu.SetLanguage(Language);
                var preference = currentPreferences.GetValueOrDefault(info.Uuid) ?? _settings.Gpus.GetValueOrDefault(info.Uuid);
                gpu.IsSelected = preference?.Selected ?? true;
                gpu.PowerLimit = preference?.PowerLimit is double saved ? Math.Clamp(saved, info.PowerMinW, info.PowerMaxW) : info.PowerLimitW;
                gpu.SelectedTier = TierOptions.FirstOrDefault(x => x.Id.Equals(preference?.TierId ?? "auto", StringComparison.OrdinalIgnoreCase)) ?? TierOptions.FirstOrDefault();
                gpu.PropertyChanged += OnGpuPropertyChanged;
                Gpus.Add(gpu);
            }
            Raise(nameof(SelectedGpuCount));
            if (Gpus.Count > 0) AddApplicationLog(string.Format(T("LogDetectedGpuCount"), Gpus.Count));
            if (OperatingSystem.IsLinux() && detected.Any(gpu =>
                    Version.TryParse(gpu.DriverVersion, out var driver) && driver.Major < 595))
                AddApplicationLog(T("LinuxReferenceNvidiaDriver"), LogSeverity.Warning);
            SelectedPowerGpu = Gpus.FirstOrDefault(x => x.Uuid == selectedPowerUuid) ?? Gpus.FirstOrDefault(x => x.IsSelected) ?? Gpus.FirstOrDefault();
            SetStatus(Gpus.Count == 0 ? "StatusNoGpu" : "StatusReady");
            if (IsSoloMode) await CheckNodeSyncAsync(_lifetime.Token);
        }
        catch (Exception ex)
        {
            SetStatus("StatusNvidiaUnavailable");
            AddApplicationLog(ex.Message, LogSeverity.Warning);
        }
        finally { RefreshCommands(); }
    }

    private void OnGpuPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not GpuDeviceViewModel gpu) return;
        if (e.PropertyName == nameof(GpuDeviceViewModel.IsSelected))
        {
            if (!gpu.IsSelected) _ = RestorePowerLimitsAsync(true, gpu.Uuid);
            if (SelectedPowerGpu is null || !SelectedPowerGpu.IsSelected) SelectedPowerGpu = Gpus.FirstOrDefault(x => x.IsSelected) ?? Gpus.FirstOrDefault();
            Raise(nameof(SelectedGpuCount));
        }
        RefreshCommands();
    }

    private bool CanStartMiner() => !_stoppingMiner && !_shutdownStarted && !IsMinerRunning && MinerStartBlocker() is null;

    private string? MinerStartBlocker()
    {
        if (SelectedGpuCount == 0) return "SelectMiningGpu";
        if (!ActiveMinerExecutableExists()) return IsSuprnovaMiner ? "SuprnovaMinerMissing" : "ReferenceMinerMissing";
        if (!IsValidWallet(Wallet)) return "LogInvalidWallet";
        if (IsSuprnovaMiner && !IsValidWorker(SuprnovaWorker)) return "LogInvalidSuprnovaWorker";
        if (IsPoolMode) return TryParsePoolEndpoint(ActivePoolAddress, out _, out _) ? null : "LogInvalidPool";

        if (NodeReady) return null;
        return _nodeSyncDisplay.State == NodeSyncState.Unreachable ? "NodeRpcUnavailable" : "LogNodeSyncRequired";
    }

    private static bool IsValidWallet(string? value) => Regex.IsMatch(value?.Trim() ?? "",
        @"^keryx:[a-z0-9]{20,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsValidWorker(string? value) => MinerService.IsValidSuprnovaWorker(value);

    private string ActivePoolAddress => IsSuprnovaMiner ? SuprnovaPoolAddress : PoolAddress;

    private MinerConfig RequestedMinerConfig => IsSuprnovaMiner ? _config.SuprnovaMiner : _config.Miner;

    private bool ActiveMinerExecutableExists()
    {
        try
        {
            var executable = IsSuprnovaMiner
                ? MinerService.ResolveExecutablePath(SuprnovaMinerPath)
                : MinerService.ResolveExecutablePath(_config.Miner.Executable, MiningExecutables.Reference);
            return File.Exists(executable);
        }
        catch { return false; }
    }

    private bool SuprnovaExecutableExists()
    {
        try { return File.Exists(MinerService.ResolveExecutablePath(SuprnovaMinerPath)); }
        catch { return false; }
    }

    private string FindSuprnovaMinerPath()
    {
        var candidates = new List<string> { _config.SuprnovaMiner.Executable };
        if (OperatingSystem.IsWindows())
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads",
                "keryx-miner-supr-windows-nvidia-pom", MiningExecutables.Suprnova));
        foreach (var candidate in candidates)
        {
            try
            {
                var resolved = MinerService.ResolveExecutablePath(candidate);
                if (File.Exists(resolved)) return resolved;
            }
            catch { }
        }
        return _config.SuprnovaMiner.Executable;
    }

    private static string DefaultWorkerName()
    {
        var normalized = Regex.Replace(Environment.MachineName, @"[^a-zA-Z0-9_-]", "-").Trim('-', '_');
        if (normalized.Length > 32) normalized = normalized[..32];
        return IsValidWorker(normalized) ? normalized : "rig01";
    }

    internal Func<MiningSession?, Task<bool?>>? ChooseNewSession { get; set; }

    private async Task StartAsync()
    {
        try
        {
            var selected = Gpus.Where(x => x.IsSelected).OrderBy(x => x.Index).ToArray();
            if (selected.Length == 0) return;
            if (!IsValidWallet(Wallet))
            {
                SetStatus("StatusStartFailed");
                AddApplicationLog(T("LogInvalidWallet"), LogSeverity.Warning);
                return;
            }
            if (IsSuprnovaMiner && !IsValidWorker(SuprnovaWorker))
            {
                SetStatus("StatusStartFailed");
                AddApplicationLog(T("LogInvalidSuprnovaWorker"), LogSeverity.Warning);
                return;
            }
            var sessionAddress = Wallet.Trim();
            var requestedConnection = IsPoolMode ? MinerConnection.Pool(ActivePoolAddress.Trim())
                : MinerConnection.Solo(NodeAddress.Trim(), NodePort);
            var rewardSource = RewardService.SelectSource(requestedConnection);
            var connectionKey = rewardSource == RewardSource.Unavailable
                && TryParsePoolEndpoint(ActivePoolAddress, out var host, out var port)
                ? $"{host.ToLowerInvariant()}:{port}" : rewardSource.ToString();
            var candidate = LatestCompatibleSession(rewardSource, sessionAddress, connectionKey, selected);
            var create = ChooseNewSession is null ? true : await ChooseNewSession(candidate);
            if (create is null || create == false && candidate is null) return;
            var resume = create == false ? candidate : null;

            MinerConnection connection;
            if (IsPoolMode)
            {
                if (!TryParsePoolEndpoint(ActivePoolAddress, out var poolHost, out var poolPort))
                {
                    SetStatus("StatusStartFailed");
                    AddApplicationLog(T("LogInvalidPool"), LogSeverity.Warning);
                    return;
                }
                connection = MinerConnection.Pool(ActivePoolAddress.Trim());
                if (!await IsNodeReachableAsync(poolHost, poolPort, _lifetime.Token))
                    AddApplicationLog(T("LogPoolNotReachable"), LogSeverity.Warning);
            }
            else
            {
                if (!await CheckNodeSyncAsync(_lifetime.Token))
                {
                    SetStatus(_nodeReachable ? "StatusNodeSyncRequired" : "StatusNodeUnavailable");
                    AddApplicationLog(T(_nodeReachable ? "LogNodeSyncRequired" : "NodeRpcUnavailable"), LogSeverity.Warning);
                    return;
                }
                try
                {
                    var preparation = await _ipfs.PrepareAsync(_config.Miner, _lifetime.Token);
                    if (preparation.GatewayChanged) AddApplicationLog(string.Format(T("LogIpfsPortChanged"), preparation.OldGatewayPort, preparation.NewGatewayPort));
                    if (preparation.TemporaryDirectoryRemoved) AddApplicationLog(T("LogIpfsTempRemoved"));
                    _shutdownManagedKubo = !preparation.KuboWasRunning;
                }
                catch (Exception ex)
                {
                    SetStatus("StatusIpfsError");
                    AddApplicationLog($"IPFS: {ex.Message}", LogSeverity.Error, "ipfs");
                    return;
                }
                if (!await CheckNodeSyncAsync(_lifetime.Token))
                {
                    SetStatus(_nodeReachable ? "StatusNodeSyncRequired" : "StatusNodeUnavailable");
                    AddApplicationLog(T(_nodeReachable ? "LogNodeSyncRequired" : "NodeRpcUnavailable"), LogSeverity.Warning);
                    await ShutdownManagedKuboAsync();
                    return;
                }
                connection = MinerConnection.Solo(NodeAddress.Trim(), NodePort);
            }
            var requestedConfig = RequestedMinerConfig;
            var requestedBackend = IsSuprnovaMiner ? MinerBackend.Suprnova : MinerBackend.Reference;
            var originalStatsPort = requestedConfig.StatsPort;
            requestedConfig.StatsPort = FindAvailableStatsPort(originalStatsPort);
            if (requestedConfig.StatsPort != originalStatsPort)
                AddApplicationLog(string.Format(T("LogStatsPortChanged"), originalStatsPort, requestedConfig.StatsPort), LogSeverity.Warning);
            _hasObservedHashrate = false;
            _fallbackStats = new(); Accepted = Rejected = 0; Hashrate = "0.00 MH/s";
            _hashrateHistory.Clear();
            HashrateSamples = [];
            ResetMiningHealth();
            foreach (var gpu in Gpus) gpu.ResetMinerStats(true);
            ModelProgress = 0; ModelProgressVisible = false; ModelStatusText = "";
            _pausedBlockers.Clear(); _activeBlockers.Clear();
            var launch = Gpus.OrderBy(gpu => gpu.Index).Select(gpu =>
            {
                var forcedModel = gpu.SelectedTier is { IsAuto: false } tier ? tier.Config.ForceName : null;
                return new GpuLaunchSelection(gpu.Index, gpu.Uuid, gpu.IsSelected, forcedModel);
            }).ToArray();
            _minerGpuIndexMap.Clear();
            foreach (var entry in launch.Where(x => x.IsSelected).OrderBy(x => x.Index).Select((gpu, logicalIndex) => (gpu.Index, logicalIndex)))
                _minerGpuIndexMap[entry.logicalIndex] = entry.Index;
            _activeMinerConfig = requestedConfig;
            _activeMinerConnection = connection;
            _activeMinerBackend = requestedBackend;
            _minerStartedAtUtc = DateTime.UtcNow;
            await _miner.StartAsync(requestedConfig, requestedBackend, sessionAddress, connection, launch,
                IsSuprnovaMiner ? SuprnovaMinerPath : null,
                IsSuprnovaMiner ? SuprnovaWorker.Trim() : null,
                _lifetime.Token);
            StartRewardSession(connection, sessionAddress, resume, connectionKey);
            SetStatus("StatusMiningStarting");
            AddApplicationLog(T(IsSuprnovaMiner ? "LogSuprnovaMinerStarted" : IsPoolMode ? "LogPoolMinerStarted" : "LogMinerStarted"));
        }
        catch (Exception ex)
        {
            SetStatus("StatusStartFailed");
            AddApplicationLog(ex.Message, LogSeverity.Warning);
        }
        finally { RaiseProcessState(); }
    }

    private static async Task<bool> IsNodeReachableAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await client.ConnectAsync(host, port, timeout.Token);
            return true;
        }
        catch { return false; }
    }

    internal static bool TryParsePoolEndpoint(string? value, out string host, out int port)
        => MinerService.TryParsePoolEndpoint(value, out host, out port);

    private static int FindAvailableStatsPort(int preferredPort)
    {
        foreach (var port in Enumerable.Range(Math.Clamp(preferredPort, 1024, 65525), 11))
            if (IsLocalTcpPortAvailable(port)) return port;
        throw new InvalidOperationException("No free miner statistics port was found.");
    }

    private static bool IsLocalTcpPortAvailable(int port)
    {
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Server.ExclusiveAddressUse = true;
            listener.Start();
            return true;
        }
        catch (SocketException) { return false; }
        finally { try { listener?.Stop(); } catch { } }
    }

    private async Task StopAsync()
    {
        try
        {
            SetStatus("StatusStopping");
            await StopMinerAndRestorePowerAsync(_lifetime.Token);
            SetStatus("StatusStopped");
            AddApplicationLog(T("LogMinerStopped"));
        }
        catch (Exception ex) { AddApplicationLog(ex.Message, LogSeverity.Warning); }
        finally { RaiseProcessState(); }
    }

    private Task StopMinerAndRestorePowerAsync(CancellationToken ct) =>
        _miningStopTask = StopMiningAsync(ct);

    private async Task StopMiningAsync(CancellationToken ct)
    {
        _stoppingMiner = true;
        RefreshCommands();
        try
        {
            try { await _miner.StopAsync(_activeMinerConfig.StopTimeoutSeconds, ct); }
            finally
            {
                if (!_miner.IsRunning) await CompleteMiningStopAsync(interrupted: false);
            }
        }
        finally
        {
            _stoppingMiner = false;
            RaiseProcessState();
        }
    }

    private async Task CompleteMiningStopAsync(bool interrupted, bool logPower = true)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, _activeMinerConfig.StopTimeoutSeconds)));
            try { await _miner.DrainExitedOutputAsync(timeout.Token); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                AddApplicationLog(T("LogMinerOutputTimeout"), LogSeverity.Warning);
            }
            DrainCapturedLogPrefix();
            FinishRewardSession(interrupted);
            ResetMiningHealth();
            Hashrate = "0.00 MH/s";
            Uptime = "—";
            ServiceStatusText = "";
            foreach (var gpu in Gpus) gpu.ResetMinerStats(false);
        }
        finally
        {
            await RestorePowerLimitsAsync(logPower);
            await ShutdownManagedKuboAsync();
        }
    }

    private async Task StartNodeAsync()
    {
        try
        {
            if (!IsLoopbackHost(NodeAddress))
            {
                SetStatus("StatusStartFailed");
                AddApplicationLog(T("LogNodeLoopbackOnly"), LogSeverity.Warning);
                return;
            }
            _nodeReachable = await IsNodeReachableAsync(NodeAddress.Trim(), NodePort, _lifetime.Token);
            if (_nodeReachable)
            {
                SetStatus("StatusNodeOnline");
                AddApplicationLog(T("LogNodeAlreadyRunning"), LogSeverity.Warning);
                return;
            }
            SetStatus("StatusStartingNode");
            ResetNodeSync();
            _nodeStopRequested = false;
            await _node.StartAsync(_config.Node, NodeAddress.Trim(), NodePort, _lifetime.Token);
            AddApplicationLog(T("LogNodeStarted"));
            await Task.Delay(1200, _lifetime.Token);
            await CheckNodeSyncAsync(_lifetime.Token);
        }
        catch (FileNotFoundException) { SetStatus("StatusNodeUnavailable"); AddApplicationLog(T("LogNodeMissingExe"), LogSeverity.Warning); }
        catch (Exception ex) { SetStatus("StatusStartFailed"); AddApplicationLog(ex.Message, LogSeverity.Warning); }
        finally { RaiseProcessState(); }
    }

    private async Task StopNodeAsync()
    {
        try
        {
            _nodeStopRequested = true;
            await _node.StopAsync(_lifetime.Token);
            ResetNodeSync();
            SetStatus("StatusNodeUnavailable");
            AddApplicationLog(T("LogNodeStopped"));
        }
        catch (Exception ex) { AddApplicationLog(ex.Message, LogSeverity.Warning); }
        finally { RaiseProcessState(); }
    }

    private static bool IsLoopbackHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var host = value.Trim();
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
    }

    private async Task ShutdownManagedKuboAsync()
    {
        if (!_shutdownManagedKubo) return;
        try { await _ipfs.ShutdownAsync(_config.Miner, CancellationToken.None); }
        catch (Exception ex) { AddApplicationLog($"IPFS shutdown: {ex.Message}", LogSeverity.Warning); }
        finally { _shutdownManagedKubo = false; }
    }

    private bool CanApplyPower() => !_stoppingMiner && !_shutdownStarted && SelectedPowerGpu?.IsSelected == true;

    private async Task ApplyPowerAsync()
    {
        var gpu = SelectedPowerGpu;
        if (gpu is null) return;
        var desired = gpu.PowerLimit;
        await _powerGate.WaitAsync();
        try
        {
            if (_stoppingMiner || _shutdownStarted || !gpu.IsSelected) return;
            await _nvidia.SetPowerLimitAsync(gpu.Info, desired);
            _powerChanges.Add(gpu.Uuid);
            AddApplicationLog(string.Format(T("LogPowerApplied"), gpu.Index, desired));
        }
        catch (Exception ex) { AddApplicationLog($"Power limit: {ex.Message}", LogSeverity.Warning); }
        finally { _powerGate.Release(); }
    }

    private async Task RestorePowerLimitsAsync(bool log, string? deselectedUuid = null)
    {
        await _powerGate.WaitAsync();
        try
        {
            if (_powerChanges.Count == 0) return;
            if (deselectedUuid is not null &&
                (!_powerChanges.Contains(deselectedUuid) || Gpus.Any(gpu => gpu.IsSelected &&
                    gpu.Uuid.Equals(deselectedUuid, StringComparison.OrdinalIgnoreCase))))
                return;

            var targets = deselectedUuid is null ? _powerChanges.ToArray() : [deselectedUuid];
            var devices = await _nvidia.DetectAsync();
            foreach (var uuid in targets)
            {
                try
                {
                    var current = devices.FirstOrDefault(gpu => gpu.Uuid.Equals(uuid, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException($"GPU {uuid} is no longer available.");
                    var restored = await _nvidia.RestoreFactoryPowerLimitAsync(current);
                    _powerChanges.Remove(uuid);
                    var vm = Gpus.FirstOrDefault(gpu => gpu.Uuid.Equals(uuid, StringComparison.OrdinalIgnoreCase));
                    if (vm is not null) { vm.PowerLimit = restored; Raise(nameof(PowerLimit)); }
                    if (log) AddApplicationLog(string.Format(T("LogPowerRestored"), current.Index, restored));
                }
                catch (Exception ex) { if (log) AddApplicationLog($"Power restore: {ex.Message}", LogSeverity.Warning); }
            }
        }
        catch (Exception ex) { if (log) AddApplicationLog($"Power restore: {ex.Message}", LogSeverity.Warning); }
        finally { _powerGate.Release(); }
    }

    private async Task MonitorAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { await SampleMonitoringAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    if (DateTime.UtcNow - _lastMonitoringError < TimeSpan.FromMinutes(1)) continue;
                    _lastMonitoringError = DateTime.UtcNow;
                    AddApplicationLog($"Monitoring: {ex.Message}", LogSeverity.Warning);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task SampleMonitoringAsync(CancellationToken ct)
    {
        QueueInferenceRefresh();
        var nodeCheck = CheckNodeSyncAsync(ct);
        try
        {
            IReadOnlyDictionary<int, GpuMetrics>? metrics = null;
            var minerGeneration = _miner.Generation;
            try { metrics = await _nvidia.GetAllMetricsAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (DateTime.UtcNow - _lastNvidiaError >= TimeSpan.FromMinutes(1))
                {
                    _lastNvidiaError = DateTime.UtcNow;
                    AddApplicationLog($"NVIDIA: {ex.Message}", LogSeverity.Warning);
                }
            }
            var sampledAt = DateTimeOffset.UtcNow;
            var api = minerGeneration == _miner.Generation && _miner.IsRunning
                ? await _statsApi.TryGetAsync(_activeMinerConfig.StatsAddress, _activeMinerConfig.StatsPort, ct)
                : null;
            await UiPlatform.InvokeAsync(() => ApplyMonitoring(metrics, minerGeneration == _miner.Generation ? api : null,
                minerGeneration == _miner.Generation ? sampledAt : null));
        }
        finally { await nodeCheck; }
    }

    private void ApplyMonitoring(IReadOnlyDictionary<int, GpuMetrics>? metrics, MinerApiStats? api, DateTimeOffset? sampledAt)
    {
        ObserveRewardStats(api);
        QueueRewardRefresh();
        QueueReconciliation();
        if (metrics is not null)
            foreach (var gpu in Gpus)
                if (metrics.TryGetValue(gpu.Index, out var value)) gpu.ApplyNvidiaMetrics(value);

        var hashMh = api?.TotalHashrateHs / 1_000_000d ?? _fallbackStats.HashrateMh;
        if (api is not null)
        {
            Hashrate = $"{hashMh:0.00} MH/s";
            Accepted = IsPoolMode ? api.Shares?.Accepted ?? _fallbackStats.Accepted : api.AcceptedBlocks;
            Rejected = IsPoolMode ? api.Shares?.Rejected ?? _fallbackStats.Rejected : api.RejectedBlocks;
            var elapsedSeconds = _minerStartedAtUtc == DateTime.MinValue ? 0 : Math.Max(0, (long)(DateTime.UtcNow - _minerStartedAtUtc).TotalSeconds);
            Uptime = FormatUptime(api.UptimeSeconds > 0 ? api.UptimeSeconds : elapsedSeconds);
            ServiceStatusText = api.OpoiChallengeActive || api.InferencePausedAll ? T("OpoiInferenceActive") : "";
            foreach (var device in api.Devices)
                if (MinerLogParser.TryParseDeviceIndex(device.Name ?? device.Id, out var logicalIndex))
                    FindMinerGpu(logicalIndex)?.ApplyMinerStats(device, includeBlockCounters: IsSoloMode);
            if (IsPoolMode && api.Shares is { } shares && _minerGpuIndexMap.Count == 1)
                FindMinerGpu(0)?.ApplyShareCounters(shares.Accepted, shares.Rejected);

            var suprnovaPreparing = !_hasObservedHashrate && _activeMinerBackend == MinerBackend.Suprnova
                && hashMh <= 0.0001
                && DateTime.UtcNow - _minerStartedAtUtc < TimeSpan.FromMinutes(30);
            if (_miner.IsRunning && (IsPoolMode || api.Synced) && !suprnovaPreparing)
            {
                _activeBlockers.Clear();
                SetStatus("StatusMining");
            }
            else if (_miner.IsRunning && suprnovaPreparing && _activeBlockers.Count == 0)
            {
                SetStatus("StatusMiningStarting");
                if (string.IsNullOrWhiteSpace(ServiceStatusText)) ServiceStatusText = T("SuprnovaPreparingModels");
            }
            else if (_miner.IsRunning && IsSoloMode && !api.Synced && _activeBlockers.Count == 0)
            {
                SetStatus("StatusNodeSynchronizing");
            }
        }
        else if (_miner.IsRunning)
        {
            Hashrate = $"{_fallbackStats.HashrateMh:0.00} MH/s";
            Accepted = _fallbackStats.Accepted;
            Rejected = _fallbackStats.Rejected;
            if (_minerStartedAtUtc != DateTime.MinValue)
                Uptime = FormatUptime(Math.Max(0, (long)(DateTime.UtcNow - _minerStartedAtUtc).TotalSeconds));
        }

        if (sampledAt is DateTimeOffset at) ObserveHistorySample(at, metrics, api is not null || hashMh > 0 ? hashMh : null);

        var selected = Gpus.Where(x => x.IsSelected).ToArray();
        var selectedMetrics = metrics?.Values.Where(x => selected.Any(g => g.Index == x.Index)).ToArray() ?? [];
        var totalPower = selectedMetrics.Sum(x => x.PowerW);
        var maximumTemperature = selectedMetrics.Length > 0 ? selectedMetrics.Max(x => x.TemperatureC) : (double?)null;
        Power = selectedMetrics.Length > 0 ? $"{totalPower:0.0} W" : "— W";
        Temperature = maximumTemperature is double temperature ? $"{temperature:0} °C" : "— °C";
        Efficiency = totalPower > 0 ? $"{hashMh / totalPower:0.000} MH/W" : "— MH/W";
        _hasObservedHashrate |= hashMh > 0;
        var suprnovaStartupGrace = !_hasObservedHashrate && _activeMinerBackend == MinerBackend.Suprnova
            && _miner.IsRunning
            && hashMh <= 0.0001
            && DateTime.UtcNow - _minerStartedAtUtc < TimeSpan.FromMinutes(30);
        var miningExpected = _activeMinerBackend == MinerBackend.Suprnova
            ? _miner.IsRunning && !suprnovaStartupGrace
            : _statusKey == "StatusMining";
        var now = DateTime.UtcNow;
        var observedHashrate = api?.TotalHashrateHs is >= 0
            || _fallbackStats.HashrateSampleAt is DateTime sampled && now - sampled <= TimeSpan.FromMinutes(2);
        ApplyMiningHealth(_miningHealth.Evaluate(now, _miner.IsRunning, miningExpected && observedHashrate, hashMh,
            maximumTemperature, api is { OpoiChallengeActive: true } or { InferencePausedAll: true }, GpuTemperatureThreshold));
        if (_miner.IsRunning && double.IsFinite(hashMh) && hashMh >= 0)
        {
            if (_hashrateHistory.Count == HashrateHistoryCapacity) _hashrateHistory.Dequeue();
            _hashrateHistory.Enqueue(hashMh);
            HashrateSamples = _hashrateHistory.ToArray();
        }
    }

    private void ApplyMiningHealth(MiningHealthSnapshot health)
    {
        var stateChanged = _zeroHashrateWarning != health.ZeroHashrateWarning
            || _temperatureWarning != health.TemperatureWarning;
        _zeroHashrateWarning = health.ZeroHashrateWarning;
        _temperatureWarning = health.TemperatureWarning;
        if (stateChanged)
        {
            Raise(nameof(TrayState));
            Raise(nameof(GpuTemperatureWarning));
        }

        foreach (var alert in health.NewAlerts)
        {
            var message = alert.Kind == MiningHealthAlertKind.ZeroHashrate
                ? T("LogZeroHashrateWarning")
                : string.Format(T("LogTemperatureWarning"), alert.Value ?? 0);
            AddApplicationLog(message, LogSeverity.Warning);
            if (alert.Kind == MiningHealthAlertKind.ZeroHashrate) MiningHealthAlertRaised?.Invoke(alert);
        }
        if (health.HashrateRecovered) AddApplicationLog(T("LogHashrateRecovered"));
        if (health.TemperatureRecovered) AddApplicationLog(T("LogTemperatureRecovered"));
    }

    private void ResetMiningHealth()
    {
        _miningHealth.Reset();
        if (!_zeroHashrateWarning && !_temperatureWarning) return;
        _zeroHashrateWarning = false;
        _temperatureWarning = false;
        Raise(nameof(TrayState));
        Raise(nameof(GpuTemperatureWarning));
    }

    private static string FormatUptime(long seconds)
    {
        var value = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return value.TotalHours >= 1 ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}" : $"{value.Minutes:00}:{value.Seconds:00}";
    }

    private async Task CopyEscrowKeyAsync()
    {
        try { if (!string.IsNullOrWhiteSpace(EscrowPublicKey)) await UiPlatform.CopyAsync(EscrowPublicKey); }
        catch (Exception ex) { EscrowStatus = ex.Message; }
    }

    private async Task PasteEscrowCertificateAsync()
    {
        try { if (await UiPlatform.PasteAsync() is { } text) EscrowCertificate = text; }
        catch (Exception ex) { EscrowStatus = ex.Message; }
    }

    private async Task SaveEscrowCertificateAsync()
    {
        var match = Regex.Match(EscrowCertificate, @"(?i)(?<![0-9a-f])[0-9a-f]{128}(?![0-9a-f])");
        if (!match.Success) { EscrowStatus = T("EscrowInvalid"); return; }
        try
        {
            var executable = MinerService.ResolveExecutablePath(_config.Miner.Executable, MiningExecutables.Reference);
            var folder = Path.GetDirectoryName(executable) ?? ApplicationPaths.ToolsDirectory;
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "escrow.cert"), match.Value.ToLowerInvariant());
            EscrowCertificate = match.Value.ToLowerInvariant();
            EscrowStatus = T(_miner.IsRunning ? "EscrowSavedRestart" : "EscrowSaved");
            _activeBlockers.Remove("cert");
            UpdateBlockingStatus();
            AddApplicationLog(T(_miner.IsRunning ? "EscrowSavedRestartLog" : "EscrowSavedLog"));
        }
        catch (Exception ex) { EscrowStatus = ex.Message; }
    }

    private GpuDeviceViewModel? FindMinerGpu(int logicalIndex) =>
        _minerGpuIndexMap.TryGetValue(logicalIndex, out var physicalIndex)
            ? Gpus.FirstOrDefault(gpu => gpu.Index == physicalIndex)
            : null;

    private static string? DetectBlocker(string line)
    {
        if (line.Contains("Cert does not match this payout address and escrow key", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Cannot read escrow delegation cert", StringComparison.OrdinalIgnoreCase)
            || line.Contains("mining requires an escrow delegation", StringComparison.OrdinalIgnoreCase)
            || line.Contains("escrow delegation cert does not verify", StringComparison.OrdinalIgnoreCase)
            || line.Contains("escrow delegation cert", StringComparison.OrdinalIgnoreCase) && line.Contains("not found", StringComparison.OrdinalIgnoreCase)) return "cert";
        if (line.Contains("IPFS daemon exited before the API was ready", StringComparison.OrdinalIgnoreCase)
            || line.Contains("IPFS API did not become ready", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Failed to start IPFS", StringComparison.OrdinalIgnoreCase)
            || line.Contains("IPFS init failed", StringComparison.OrdinalIgnoreCase)
            || line.Contains("serveHTTPGateway", StringComparison.OrdinalIgnoreCase) && line.Contains("failed", StringComparison.OrdinalIgnoreCase)) return "ipfs";
        return null;
    }

    private void ParseModelProgress(string line)
    {
        var match = Regex.Match(line, @"(?i)([0-9]+(?:[.,][0-9]+)?)/([0-9]+(?:[.,][0-9]+)?)\s*(?:MB|GB)\s*\((\d{1,3})%\)");
        if (match.Success && int.TryParse(match.Groups[3].Value, out var percent))
        {
            percent = Math.Clamp(percent, 0, 100);
            ModelProgress = percent; ModelProgressVisible = percent < 100;
            ModelStatusText = string.Format(T("ModelDownloading"), percent);
        }
        else if (line.Contains("model loaded", StringComparison.OrdinalIgnoreCase) || line.Contains("solver armed", StringComparison.OrdinalIgnoreCase))
        {
            ModelProgress = 100; ModelProgressVisible = false; ModelStatusText = T("ModelReady");
        }
    }

    private void CaptureEscrowKey(string line)
    {
        var labelled = Regex.Match(line, @"(?i)(?:escrow pubkey\s*:|escrow key to authorise in your wallet\s*:|paste this escrow key\s*:?)\s*([0-9a-f]{64})");
        if (line.Contains("paste this escrow key", StringComparison.OrdinalIgnoreCase)) _escrowKeyLinesRemaining = 3;
        var standalone = _escrowKeyLinesRemaining > 0
            ? Regex.Match(line, @"(?i)^\s*(?:\[[^\]]+\]\s*)?([0-9a-f]{64})\s*$")
            : Match.Empty;
        var value = labelled.Success ? labelled.Groups[1].Value : standalone.Success ? standalone.Groups[1].Value : "";
        if (_escrowKeyLinesRemaining > 0) _escrowKeyLinesRemaining--;
        if (value.Length != 64) return;
        _escrowKeyLinesRemaining = 0;
        EscrowPublicKey = value.ToLowerInvariant(); EscrowStatus = T("EscrowKeyDetected"); CopyEscrowKeyCommand.Raise();
    }

    public void PauseLog(bool dueToError = false)
    {
        _logPausedForError |= dueToError;
        IsLogPaused = true;
        Raise(nameof(LogPauseText));
    }

    public void ResumeLog()
    {
        _logPausedForError = false;
        IsLogPaused = false;
        _journal.Resume();
        NewLogCount = 0;
        Raise(nameof(LogPauseText));
    }

    public void SetLanguage(string? language)
    {
        var normalized = language?.Equals("en", StringComparison.OrdinalIgnoreCase) == true ? "en" : "fr";
        Language = normalized;
        UiPlatform.SetLanguage(normalized);
        foreach (var tier in TierOptions) tier.SetLanguage(normalized);
        foreach (var mode in MiningModeOptions) mode.SetLanguage(normalized);
        foreach (var miner in MinerOptions) miner.SetLanguage(normalized);
        foreach (var gpu in Gpus) gpu.SetLanguage(normalized);
        Status = T(_statusKey); RefreshNodeSyncText(); Raise(nameof(LogPauseText)); Raise(nameof(StartButtonText)); Raise(nameof(SuprnovaMinerStatusText)); Raise(nameof(SuprnovaMinerStatusForeground)); Raise(nameof(StartHint));
        // The monitoring loop will rebuild this localized status on its next tick.
        if (!string.IsNullOrWhiteSpace(ServiceStatusText)) ServiceStatusText = "";
        if (string.IsNullOrWhiteSpace(EscrowStatus)) EscrowStatus = T("EscrowWaiting");
        NotifyRewards();
        NotifyInferenceWallet();
        Raise(nameof(SessionEnergyText));
    }

    private void RefreshNodeSyncText()
    {
        NodeSyncText = IsPoolMode ? T("PoolNoLocalServices") : _nodeSyncDisplay.State switch
        {
            NodeSyncState.Synchronized => T("NodeRpcSynchronized"),
            NodeSyncState.Finalizing => T("StatusNodeFinalizing"),
            NodeSyncState.Synchronizing when _nodeSyncDisplay.PhasePercent is int percent =>
                string.Format(T("NodeSynchronizingPercent"), percent),
            NodeSyncState.Synchronizing => T("StatusNodeSynchronizing"),
            _ => T("NodeRpcUnavailable")
        };
    }

    private static string T(string key) => UiPlatform.Text(key);
    private void SetStatus(string key)
    {
        _statusKey = key;
        Status = T(key);
        if (key is "StatusAuthorizationRequired" or "StatusIpfsError" or "StatusStartFailed")
        {
            StatusForeground = "#FF8493";
            StatusDot = "#FF5F73";
        }
        else if (key is "StatusNodeUnavailable" or "StatusNvidiaUnavailable" or "StatusNoGpu" or "StatusNodeSyncRequired" or "StatusNodeSynchronizing" or "StatusNodeFinalizing")
        {
            StatusForeground = "#F2C66D";
            StatusDot = "#F2B84B";
        }
        else if (key is "StatusMining" or "StatusMiningStarting" or "StatusNodeOnline" or "StatusNodeSynchronized")
        {
            StatusForeground = "#8CF8FB";
            StatusDot = "#22E5EA";
        }
        else
        {
            StatusForeground = "#EDEFF3";
            StatusDot = "#9AA3B8";
        }
        Raise(nameof(TrayState));
    }

    private void UpdateBlockingStatus()
    {
        if (_activeBlockers.Contains("cert")) SetStatus("StatusAuthorizationRequired");
        else if (_activeBlockers.Contains("ipfs")) SetStatus("StatusIpfsError");
        else if (_miner.IsRunning) SetStatus("StatusMining");
    }

    private Task OnMinerExitedAsync(int code, long generation)
    {
        if (_shutdownStarted || _stoppingMiner || generation != _miner.Generation) return Task.CompletedTask;
        return _miningStopTask = HandleMinerExitAsync(code);
    }

    private async Task HandleMinerExitAsync(int code)
    {
        _stoppingMiner = true;
        RefreshCommands();
        try
        {
            await CompleteMiningStopAsync(interrupted: code != 0);
            if (_shutdownStarted) return;
            if (_activeBlockers.Contains("ipfs")) await TryRepairIpfsAfterFailureAsync();
            if (_activeBlockers.Count == 0)
            {
                SetStatus(code == 0 ? "StatusStopped" : "StatusStartFailed");
                if (code != 0) Status = $"{Status} (code {code})";
            }
            else UpdateBlockingStatus();
        }
        catch (Exception ex) { AddApplicationLog(ex.Message, LogSeverity.Warning); }
        finally
        {
            _stoppingMiner = false;
            RaiseProcessState();
        }
    }

    private async Task TryRepairIpfsAfterFailureAsync()
    {
        try
        {
            await Task.Delay(700);
            if (await _ipfs.RepairTemporaryDirectoryAsync(_config.Miner, CancellationToken.None))
            {
                AddApplicationLog(T("LogIpfsTempRemoved"));
                _activeBlockers.Remove("ipfs");
            }
        }
        catch (Exception ex)
        {
            AddApplicationLog($"IPFS: {ex.Message}", LogSeverity.Error);
        }
    }
    private async Task OnNodeExitedAsync(int code, long generation)
    {
        if (_shutdownStarted || generation != _node.Generation) return;
        ResetNodeSync();
        if (!_nodeStopRequested)
        {
            var minerRunning = _miner.IsRunning;
            var dependsOnNode = _activeMinerConnection is { IsPool: false };
            if (!minerRunning || dependsOnNode) SetStatus("StatusNodeUnavailable");
            AddApplicationLog(string.Format(T("LogNodeExited"), code), LogSeverity.Warning);
            if (minerRunning && dependsOnNode && !_stoppingMiner)
            {
                try
                {
                    await StopMinerAndRestorePowerAsync(CancellationToken.None);
                    AddApplicationLog(T("LogMinerStoppedNodeExit"), LogSeverity.Warning);
                }
                catch (Exception ex) { AddApplicationLog(ex.Message, LogSeverity.Warning); }
            }
        }
        RaiseProcessState();
    }
    private void RaiseProcessState()
    {
        Raise(nameof(IsMinerRunning)); Raise(nameof(IsNodeRunning)); Raise(nameof(HasActiveProcesses)); Raise(nameof(ConfigurationEnabled)); Raise(nameof(ConnectionConfigurationEnabled)); Raise(nameof(MiningModeConfigurationEnabled)); Raise(nameof(NodeControlsEnabled)); Raise(nameof(TrayState)); RefreshCommands();
    }
    private void RefreshCommands()
    {
        Raise(nameof(StartHint));
        StartCommand.Raise(); StopCommand.Raise(); StartNodeCommand.Raise(); StopNodeCommand.Raise(); ApplyPowerCommand.Raise(); RefreshCommand.Raise();
    }

    public void SetWindowPlacement(double width, double height, double left, double top, bool maximized)
    {
        if (width >= 960) _settings.WindowWidth = width;
        if (height >= 670) _settings.WindowHeight = height;
        _settings.WindowLeft = left; _settings.WindowTop = top; _settings.WindowMaximized = maximized;
    }

    private async Task SaveSettingsAsync()
    {
        _settings.Language = Language; _settings.Wallet = Wallet; _settings.MinerBackend = IsSuprnovaMiner ? "suprnova" : "reference"; _settings.MiningMode = IsPoolMode ? "pool" : "solo";
        _settings.NodeAddress = NodeAddress; _settings.NodePort = NodePort; _settings.PoolAddress = PoolAddress;
        _settings.LogMode = LogMode.ToString();
        _settings.SuprnovaMinerPath = SuprnovaMinerPath; _settings.SuprnovaWorker = SuprnovaWorker; _settings.SuprnovaPoolAddress = SuprnovaPoolAddress;
        _settings.Gpus = Gpus.ToDictionary(x => x.Uuid, x => new GpuPreference { Selected = x.IsSelected, TierId = x.SelectedTier?.Id ?? "auto", PowerLimit = x.PowerLimit }, StringComparer.OrdinalIgnoreCase);
        await _settingsService.SaveAsync(_settings, CancellationToken.None);
    }

    public async Task ShutdownAsync()
    {
        if (_shutdownStarted) return;
        _shutdownStarted = true;
        _nodeStopRequested = true;
        _lifetime.Cancel();
        if (_monitorTask is not null)
        {
            try { await _monitorTask.WaitAsync(TimeSpan.FromSeconds(6)); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
        }
        if (_miningStopTask is { IsCompleted: false } stop)
        {
            try { await stop; }
            catch (Exception ex) { AddApplicationLog(ex.Message, LogSeverity.Warning); }
        }
        try { await _miner.StopAsync(_activeMinerConfig.StopTimeoutSeconds, CancellationToken.None); } catch { }
        try { await CompleteMiningStopAsync(interrupted: _miner.IsRunning, logPower: false); }
        catch (Exception ex) { AddApplicationLog(ex.Message, LogSeverity.Warning); }
        try { await _node.StopAsync(CancellationToken.None); } catch { }
        try { await SaveSettingsAsync(); } catch { }
        try
        {
            await Task.WhenAll(new[] { _rewardRefreshTask, _inferenceRefreshTask, _reconciliationTask, _manualReconciliationTask }.OfType<Task>());
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { AddApplicationLog(ex.Message, LogSeverity.Warning); }
        await _historyWrite;
        await CloseActivityLogAsync();
        await _miner.DisposeAsync(); await _node.DisposeAsync(); _nodeSyncService.Dispose(); _statsApi.Dispose(); _rewardService.Dispose(); _lifetime.Dispose();
    }

    public async ValueTask DisposeAsync() => await ShutdownAsync();
}
