using System.Threading;

namespace Youthnic.Desktop.Services;

/// <summary>
/// A point-in-time view of the VMS upload queue. A snapshot is only usable for an
/// exit decision when <see cref="SessionActive"/> is true, the probe that produced
/// it succeeded, and it is recent enough for <see cref="UploadExitPolicy"/>.
/// </summary>
public sealed record UploadSafetySnapshot(
    bool SessionActive,
    bool ProbeSucceeded,
    DateTimeOffset? LastSuccessfulProbeUtc,
    int PendingCount,
    int ErrorCount)
{
    public static UploadSafetySnapshot NoActiveSession { get; } =
        new(SessionActive: false, ProbeSucceeded: true, LastSuccessfulProbeUtc: null, PendingCount: 0, ErrorCount: 0);

    public bool HasOutstandingUploads => PendingCount > 0 || ErrorCount > 0;
}

public enum UploadExitBlockReason
{
    None,
    UploadStateUnknown,
    PendingUploads,
    ErrorUploads,
    PendingAndErrorUploads,
    PackingSessionActive
}

/// <summary>
/// Result of asking whether the application may close. A blocked result is
/// fail-safe: the caller must keep the application open.
/// </summary>
public sealed record UploadExitDecision(
    bool IsAllowed,
    UploadExitBlockReason Reason,
    int PendingCount,
    int ErrorCount)
{
    public bool RequiresPackingConfirmation => Reason == UploadExitBlockReason.PackingSessionActive;

    public static UploadExitDecision Allow { get; } =
        new(IsAllowed: true, UploadExitBlockReason.None, PendingCount: 0, ErrorCount: 0);

    public static UploadExitDecision Block(UploadExitBlockReason reason, int pending = 0, int errors = 0) =>
        new(IsAllowed: false, reason, Math.Max(0, pending), Math.Max(0, errors));
}

/// <summary>
/// Central exit policy for packing desks. The application may only exit after a
/// fresh VMS probe has succeeded and reported zero pending and zero errored
/// uploads. Missing, stale or failed probes are deliberately treated as unsafe:
/// "unknown" never means "zero".
/// </summary>
public static class UploadExitPolicy
{
    public static readonly TimeSpan MaxSnapshotAge = TimeSpan.FromSeconds(5);

    public static UploadExitDecision Evaluate(
        UploadSafetySnapshot? snapshot,
        bool packingSessionActive,
        bool packingCloseConfirmed,
        DateTimeOffset nowUtc)
    {
        if (snapshot is null)
        {
            return UploadExitDecision.Block(UploadExitBlockReason.UploadStateUnknown);
        }

        var pending = Math.Max(0, snapshot.PendingCount);
        var errors = Math.Max(0, snapshot.ErrorCount);

        // Retained counts are evidence even after the automation service has
        // stopped. Never let "session inactive" erase a known outstanding
        // upload and turn the decision into a fail-open.
        if (pending > 0 && errors > 0)
        {
            return UploadExitDecision.Block(UploadExitBlockReason.PendingAndErrorUploads, pending, errors);
        }

        if (pending > 0)
        {
            return UploadExitDecision.Block(UploadExitBlockReason.PendingUploads, pending, errors);
        }

        if (errors > 0)
        {
            return UploadExitDecision.Block(UploadExitBlockReason.ErrorUploads, pending, errors);
        }

        if (!snapshot.SessionActive)
        {
            // No VMS page is attached and there is no retained upload evidence,
            // so there is nothing this process can interrupt.
            return UploadExitDecision.Allow;
        }

        if (!IsFresh(snapshot, nowUtc))
        {
            return UploadExitDecision.Block(UploadExitBlockReason.UploadStateUnknown);
        }

        if (packingSessionActive && !packingCloseConfirmed)
        {
            return UploadExitDecision.Block(UploadExitBlockReason.PackingSessionActive);
        }

        return UploadExitDecision.Allow;
    }

    private static bool IsFresh(UploadSafetySnapshot snapshot, DateTimeOffset nowUtc)
    {
        if (!snapshot.ProbeSucceeded || snapshot.LastSuccessfulProbeUtc is not { } observedUtc)
        {
            return false;
        }

        var age = nowUtc - observedUtc;
        return age >= TimeSpan.Zero && age <= MaxSnapshotAge;
    }
}

/// <summary>
/// Runs an on-demand probe before an exit decision and applies
/// <see cref="UploadExitPolicy"/>. The probe callback must talk to the live VMS
/// page; callers must not substitute the last polled value for a fresh probe.
/// </summary>
public sealed class UploadExitGuard
{
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<CancellationToken, Task<UploadSafetySnapshot>> _freshProbeAsync;
    private readonly Func<UploadSafetySnapshot> _currentSnapshot;
    private readonly Func<bool> _isPackingActive;
    private readonly Func<DateTimeOffset> _utcNow;
    private int _probeInFlight;

    public UploadExitGuard(
        Func<CancellationToken, Task<UploadSafetySnapshot>> freshProbeAsync,
        Func<UploadSafetySnapshot> currentSnapshot,
        Func<bool> isPackingActive,
        Func<DateTimeOffset>? utcNow = null)
    {
        _freshProbeAsync = freshProbeAsync;
        _currentSnapshot = currentSnapshot;
        _isPackingActive = isPackingActive;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public bool IsChecking => Volatile.Read(ref _probeInFlight) == 1;

    public async Task<UploadExitDecision> CheckFreshAsync(
        bool packingCloseConfirmed,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _probeInFlight, 1, 0) != 0)
        {
            return UploadExitDecision.Block(UploadExitBlockReason.UploadStateUnknown);
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ProbeTimeout);

            var snapshot = await _freshProbeAsync(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            return UploadExitPolicy.Evaluate(snapshot, _isPackingActive(), packingCloseConfirmed, _utcNow());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return UploadExitDecision.Block(UploadExitBlockReason.UploadStateUnknown);
        }
        catch (Exception)
        {
            return UploadExitDecision.Block(UploadExitBlockReason.UploadStateUnknown);
        }
        finally
        {
            Volatile.Write(ref _probeInFlight, 0);
        }
    }

    /// <summary>
    /// Evaluates the most recent state without another probe. Intended for OS
    /// session-ending callbacks, where an asynchronous WebView probe cannot be
    /// awaited safely. Stale state is rejected by the policy.
    /// </summary>
    public UploadExitDecision CheckLastKnown(bool packingCloseConfirmed) =>
        UploadExitPolicy.Evaluate(_currentSnapshot(), _isPackingActive(), packingCloseConfirmed, _utcNow());
}