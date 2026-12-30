using Xunit;
using Youthnic.Desktop.Services;

namespace Youthnic.Desktop.Tests;

public class UploadExitPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);

    private static UploadSafetySnapshot Fresh(int pending = 0, int errors = 0) =>
        new(
            SessionActive: true,
            ProbeSucceeded: true,
            LastSuccessfulProbeUtc: Now,
            PendingCount: pending,
            ErrorCount: errors);

    [Fact]
    public void NoActiveSession_AllowsExit()
    {
        var decision = UploadExitPolicy.Evaluate(
            UploadSafetySnapshot.NoActiveSession,
            packingSessionActive: false,
            packingCloseConfirmed: false,
            nowUtc: Now);

        Assert.True(decision.IsAllowed);
        Assert.Equal(UploadExitBlockReason.None, decision.Reason);
    }

    [Fact]
    public void FreshCleanSnapshot_AllowsExit()
    {
        var decision = UploadExitPolicy.Evaluate(Fresh(), false, false, Now);

        Assert.True(decision.IsAllowed);
    }

    [Theory]
    [InlineData(1, 0, UploadExitBlockReason.PendingUploads)]
    [InlineData(0, 1, UploadExitBlockReason.ErrorUploads)]
    [InlineData(3, 2, UploadExitBlockReason.PendingAndErrorUploads)]
    public void OutstandingUploads_BlockExit_EvenWhenPackingConfirmed(
        int pending,
        int errors,
        UploadExitBlockReason expectedReason)
    {
        var decision = UploadExitPolicy.Evaluate(
            Fresh(pending, errors),
            packingSessionActive: true,
            packingCloseConfirmed: true,
            nowUtc: Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(expectedReason, decision.Reason);
        Assert.Equal(pending, decision.PendingCount);
        Assert.Equal(errors, decision.ErrorCount);
    }

    [Fact]
    public void StaleCleanSnapshot_BlocksAsUnknown()
    {
        var stale = Fresh() with { LastSuccessfulProbeUtc = Now - UploadExitPolicy.MaxSnapshotAge - TimeSpan.FromMilliseconds(1) };

        var decision = UploadExitPolicy.Evaluate(stale, false, true, Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(UploadExitBlockReason.UploadStateUnknown, decision.Reason);
    }

    [Fact]
    public void FailedProbe_BlocksAsUnknown()
    {
        var failed = Fresh() with { ProbeSucceeded = false };

        var decision = UploadExitPolicy.Evaluate(failed, false, true, Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(UploadExitBlockReason.UploadStateUnknown, decision.Reason);
    }

    [Fact]
    public void SnapshotWithoutProbeTimestamp_BlocksAsUnknown()
    {
        var noTimestamp = Fresh() with { LastSuccessfulProbeUtc = null };

        var decision = UploadExitPolicy.Evaluate(noTimestamp, false, true, Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(UploadExitBlockReason.UploadStateUnknown, decision.Reason);
    }

    [Fact]
    public void FutureProbeTimestamp_BlocksAsUnknown()
    {
        var future = Fresh() with { LastSuccessfulProbeUtc = Now + TimeSpan.FromSeconds(1) };

        var decision = UploadExitPolicy.Evaluate(future, false, true, Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(UploadExitBlockReason.UploadStateUnknown, decision.Reason);
    }

    [Fact]
    public void ActivePacking_RequiresExplicitConfirmation()
    {
        var unconfirmed = UploadExitPolicy.Evaluate(Fresh(), true, false, Now);

        Assert.False(unconfirmed.IsAllowed);
        Assert.Equal(UploadExitBlockReason.PackingSessionActive, unconfirmed.Reason);
        Assert.True(unconfirmed.RequiresPackingConfirmation);

        var confirmed = UploadExitPolicy.Evaluate(Fresh(), true, true, Now);
        Assert.True(confirmed.IsAllowed);
    }

    [Fact]
    public void NegativeCounts_AreClampedBeforeDecision()
    {
        var decision = UploadExitPolicy.Evaluate(Fresh(-5, -2), false, true, Now);

        Assert.True(decision.IsAllowed);
        Assert.Equal(0, decision.PendingCount);
        Assert.Equal(0, decision.ErrorCount);
    }

    [Theory]
    [InlineData(2, 0, UploadExitBlockReason.PendingUploads)]
    [InlineData(0, 3, UploadExitBlockReason.ErrorUploads)]
    [InlineData(2, 3, UploadExitBlockReason.PendingAndErrorUploads)]
    public void InactiveSession_WithRetainedUploadEvidence_StillBlocks(
        int pending,
        int errors,
        UploadExitBlockReason expectedReason)
    {
        var snapshot = new UploadSafetySnapshot(
            SessionActive: false,
            ProbeSucceeded: false,
            LastSuccessfulProbeUtc: null,
            PendingCount: pending,
            ErrorCount: errors);

        var decision = UploadExitPolicy.Evaluate(
            snapshot,
            packingSessionActive: false,
            packingCloseConfirmed: false,
            nowUtc: Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(expectedReason, decision.Reason);
    }

    [Fact]
    public void NullSnapshot_BlocksAsUnknown()
    {
        var decision = UploadExitPolicy.Evaluate(
            snapshot: null,
            packingSessionActive: false,
            packingCloseConfirmed: false,
            nowUtc: Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(UploadExitBlockReason.UploadStateUnknown, decision.Reason);
    }
}

public class UploadExitGuardTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);

    private static UploadSafetySnapshot Fresh(int pending = 0, int errors = 0) =>
        new(
            SessionActive: true,
            ProbeSucceeded: true,
            LastSuccessfulProbeUtc: Now,
            PendingCount: pending,
            ErrorCount: errors);

    private static UploadExitGuard CreateGuard(
        Func<CancellationToken, Task<UploadSafetySnapshot>> freshProbe,
        Func<UploadSafetySnapshot>? currentSnapshot = null,
        Func<bool>? isPacking = null) =>
        new(
            freshProbe,
            currentSnapshot ?? (() => Fresh()),
            isPacking ?? (() => false),
            utcNow: () => Now);

    [Fact]
    public async Task CheckFreshAsync_UsesLiveProbe_AndAllowsCleanDesk()
    {
        var probeCalls = 0;
        var guard = CreateGuard(_ =>
        {
            probeCalls++;
            return Task.FromResult(Fresh());
        });

        var decision = await guard.CheckFreshAsync(packingCloseConfirmed: false);

        Assert.True(decision.IsAllowed);
        Assert.Equal(1, probeCalls);
    }

    [Fact]
    public async Task CheckFreshAsync_ProbeException_FailsClosed()
    {
        var guard = CreateGuard(_ => throw new InvalidOperationException("WebView unavailable"));

        var decision = await guard.CheckFreshAsync(packingCloseConfirmed: false);

        Assert.False(decision.IsAllowed);
        Assert.Equal(UploadExitBlockReason.UploadStateUnknown, decision.Reason);
    }

    [Fact]
    public async Task CheckFreshAsync_FailedProbe_FailsClosed()
    {
        var guard = CreateGuard(_ => Task.FromResult(Fresh() with { ProbeSucceeded = false }));

        var decision = await guard.CheckFreshAsync(packingCloseConfirmed: false);

        Assert.False(decision.IsAllowed);
        Assert.Equal(UploadExitBlockReason.UploadStateUnknown, decision.Reason);
    }

    [Fact]
    public async Task CheckFreshAsync_PendingUpload_BlocksEvenIfPackingConfirmed()
    {
        var guard = CreateGuard(
            _ => Task.FromResult(Fresh(pending: 2)),
            isPacking: () => true);

        var decision = await guard.CheckFreshAsync(packingCloseConfirmed: true);

        Assert.False(decision.IsAllowed);
        Assert.Equal(UploadExitBlockReason.PendingUploads, decision.Reason);
        Assert.Equal(2, decision.PendingCount);
    }

    [Fact]
    public async Task CheckFreshAsync_NoActiveSession_AllowsExit()
    {
        var guard = CreateGuard(_ => Task.FromResult(UploadSafetySnapshot.NoActiveSession));

        var decision = await guard.CheckFreshAsync(packingCloseConfirmed: false);

        Assert.True(decision.IsAllowed);
    }

    [Fact]
    public void CheckLastKnown_StaleSnapshot_FailsClosed()
    {
        var stale = Fresh() with { LastSuccessfulProbeUtc = Now - TimeSpan.FromMinutes(1) };
        var guard = CreateGuard(
            _ => Task.FromResult(Fresh()),
            currentSnapshot: () => stale);

        var decision = guard.CheckLastKnown(packingCloseConfirmed: false);

        Assert.False(decision.IsAllowed);
        Assert.Equal(UploadExitBlockReason.UploadStateUnknown, decision.Reason);
    }

    [Fact]
    public async Task CheckFreshAsync_ConcurrentProbe_FailsClosedInsteadOfDoubleProbing()
    {
        var releaseProbe = new TaskCompletionSource<UploadSafetySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeCalls = 0;
        var guard = CreateGuard(async _ =>
        {
            Interlocked.Increment(ref probeCalls);
            return await releaseProbe.Task;
        });

        var first = guard.CheckFreshAsync(packingCloseConfirmed: false);
        var second = await guard.CheckFreshAsync(packingCloseConfirmed: false);

        Assert.False(second.IsAllowed);
        Assert.Equal(UploadExitBlockReason.UploadStateUnknown, second.Reason);
        Assert.Equal(1, probeCalls);

        releaseProbe.SetResult(Fresh());
        Assert.True((await first).IsAllowed);
    }
}