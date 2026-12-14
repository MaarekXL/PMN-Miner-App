using PmnMinerApp.Models;

namespace PmnMinerApp.ViewModels;

public sealed partial class MainViewModel
{
    private string? _inferenceAddress;
    private InferenceWalletSnapshot _inferenceWallet = new();
    private DateTimeOffset _nextInferenceCheck;
    private CancellationTokenSource? _inferenceRequest;
    private Task? _inferenceRefreshTask;
    private bool _inferenceReadFailed;

    public bool HasInferenceAddress => _inferenceAddress is not null;
    public string InferencesAnswered => InferenceCount(_inferenceWallet.Totals?.Answered);
    public string InferencesPaid => InferenceCount(_inferenceWallet.Totals?.Paid);
    public string InferenceMisses => InferenceCount(_inferenceWallet.Standing?.ConsecutiveMisses);
    public string InferenceStrikes => InferenceCount(_inferenceWallet.Standing?.LifetimeStrikes);

    public string InferenceStandingText => _inferenceWallet.Standing?.State switch
    {
        InferenceStanding.Serving => T("InferenceServing"),
        InferenceStanding.Struck => T("InferenceStruck"),
        InferenceStanding.Suspended => T("InferenceSuspended"),
        InferenceStanding.NotRegistered => T("InferenceNotRegistered"),
        _ => "—"
    };

    public string InferenceStandingForeground => _inferenceWallet.Standing?.State switch
    {
        InferenceStanding.Serving => "#8CF8FB",
        InferenceStanding.Struck => "#F2C66D",
        InferenceStanding.Suspended => "#FF8493",
        _ => "#B6C5DE"
    };

    public string InferenceWalletNote => !HasInferenceAddress ? T("InferenceWalletRequired")
        : _inferenceReadFailed ? T(_inferenceWallet.HasData ? "InferencePartial" : "InferenceUnavailable")
        : !_inferenceWallet.HasData ? T("InferenceLoading")
        : "";

    private string InferenceCount(long? count) => count?.ToString("N0", RewardsCulture) ?? "—";

    private void OnInferenceWalletChanged()
    {
        var address = Wallet.Trim();
        var normalized = IsValidWallet(address) ? address.ToLowerInvariant() : null;
        if (_inferenceAddress == normalized) return;

        _inferenceRequest?.Cancel();
        _inferenceRequest = null;
        _inferenceAddress = normalized;
        _inferenceWallet = new();
        _inferenceReadFailed = false;
        _nextInferenceCheck = DateTimeOffset.UtcNow.AddMilliseconds(450);
        NotifyInferenceWallet();
    }

    private void QueueInferenceRefresh()
    {
        if (_shutdownStarted || _inferenceRefreshTask is { IsCompleted: false } || _inferenceAddress is not { } address || _inferenceRequest is not null
            || DateTimeOffset.UtcNow < _nextInferenceCheck) return;

        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _inferenceRequest = request;
        _inferenceRefreshTask = RefreshInferenceAsync(address, request);
    }

    private async Task RefreshInferenceAsync(string address, CancellationTokenSource request)
    {
        try
        {
            var latest = await _rewardService.ReadInferenceWalletAsync(address, request.Token);
            if (_shutdownStarted || !ReferenceEquals(_inferenceRequest, request)) return;

            _inferenceWallet = _inferenceWallet.Update(latest);
            _inferenceReadFailed = !latest.Complete;
            _nextInferenceCheck = DateTimeOffset.UtcNow.AddSeconds(latest.Complete ? 60 : 30);
            NotifyInferenceWallet();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_shutdownStarted && ReferenceEquals(_inferenceRequest, request))
            {
                _inferenceReadFailed = true;
                _nextInferenceCheck = DateTimeOffset.UtcNow.AddSeconds(30);
                NotifyInferenceWallet();
                AddApplicationLog(ex.Message, LogSeverity.Warning);
            }
        }
        finally
        {
            if (ReferenceEquals(_inferenceRequest, request)) _inferenceRequest = null;
            request.Dispose();
        }
    }

    private void NotifyInferenceWallet()
    {
        Raise(nameof(HasInferenceAddress));
        Raise(nameof(InferencesAnswered));
        Raise(nameof(InferencesPaid));
        Raise(nameof(InferenceStandingText));
        Raise(nameof(InferenceStandingForeground));
        Raise(nameof(InferenceMisses));
        Raise(nameof(InferenceStrikes));
        Raise(nameof(InferenceWalletNote));
    }
}
