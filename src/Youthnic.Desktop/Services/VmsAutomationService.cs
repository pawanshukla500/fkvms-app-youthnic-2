using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Youthnic.Desktop.Models;

namespace Youthnic.Desktop.Services;

public enum AutomationState
{
    Starting,
    LoggingIn,
    ConnectingFeed,
    Packing,
    Disconnected
}

public sealed record VmsProbe(
    string Url,
    bool Username,
    bool Password,
    bool Feed,
    bool Awb,
    bool FeedFilled,
    bool LoginVisible,
    bool ConnectVisible,
    bool RecordVisible,
    bool LoginLoading = false,
    bool HasToken = false,
    bool IsUnauthorized = false,
    int PendingCount = 0,
    int ErrorCount = 0)
{
    public bool OnLogin => Url.Contains("#/login", StringComparison.OrdinalIgnoreCase)
        || Url.EndsWith("/login", StringComparison.OrdinalIgnoreCase)
        || (LoginVisible && Username && Password);

    public bool OnOperatorVms => Url.Contains("#/operator/vms", StringComparison.OrdinalIgnoreCase)
        || Url.Contains("/operator/vms", StringComparison.OrdinalIgnoreCase)
        || Feed
        || Awb
        || RecordVisible
        || ConnectVisible;
}

/// <summary>
/// Drives the VMS SPA through login → feed connect → packing by probing the live DOM
/// (≥500 ms throttle) and filling/clicking only what the operator has not already done.
/// Session expiry (router back to #/login) re-runs login automatically, enabling shifts
/// to continue 4–5+ hours uninterrupted. It never touches the AWB value, never reloads
/// mid-recording, never intercepts input, and guards every action by a fresh DOM probe.
/// </summary>
public sealed class VmsAutomationService : IDisposable
{
    public const int PollIntervalMs = 700;
    public const int LoginFillToClickDelayMs = 800;
    public const int FeedFillToClickDelayMs = 600;

    /// <summary>Ticks without any packing DOM before a disconnect is reported (Packing state).</summary>
    private const int MissingDomThreshold = 15;

    private static readonly JsonSerializerOptions ProbeJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly Dispatcher _dispatcher;
    private WebView2? _webView;
    private MarketplaceConfig? _config;
    private Marketplace _marketplace;

    private CancellationTokenSource? _loopCts;
    private volatile bool _tickInProgress;
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private readonly object _stateGate = new();
    private long _sessionGeneration;
    private bool _sessionAttached;
    private UploadSafetySnapshot _latestSnapshot =
        new(SessionActive: false, ProbeSucceeded: false, LastSuccessfulProbeUtc: null, PendingCount: 0, ErrorCount: 0);

    private int _missingDomTicks;
    private bool _disconnectReported;
    private bool _connectClicked;
    private int _connectCooldownTicks;
    private bool _loginSubmitted;
    private int _loginSubmittedTicks;

    public AutomationState State { get; private set; } = AutomationState.Starting;

    /// <summary>True when the VMS DOM is in the active packing view ready for AWB scanning.</summary>
    public bool IsPackingActive => State == AutomationState.Packing;

    /// <summary>True while a VMS page is attached to this automation service.</summary>
    public bool HasActiveSession
    {
        get
        {
            lock (_stateGate) return _sessionAttached;
        }
    }

    /// <summary>Number of videos currently in the VMS upload queue waiting to finish uploading.</summary>
    public int PendingRequestsCount => Volatile.Read(ref _pendingRequestsCount);

    private int _pendingRequestsCount;

    /// <summary>Number of stuck / failed video uploads in the VMS that need retry.</summary>
    public int ErrorRequestsCount => Volatile.Read(ref _errorRequestsCount);

    private int _errorRequestsCount;

    /// <summary>True when any recorded video is uploading or stuck in error state.</summary>
    public bool HasPendingOrStuckUploads => PendingRequestsCount > 0 || ErrorRequestsCount > 0;

    /// <summary>Raised on the UI dispatcher whenever pending or error upload counts change.</summary>
    public event Action<int, int>? UploadStatusChanged;

    /// <summary>Raised on the UI dispatcher whenever the automation state changes.</summary>
    public event Action<AutomationState>? StateChanged;

    /// <summary>Raised on the UI dispatcher for human-readable status/recovery messages.</summary>
    public event Action<string>? StatusChanged;

    /// <summary>Initializes a new instance of <see cref="VmsAutomationService"/>.</summary>
    public VmsAutomationService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    /// <summary>
    /// Attaches the live VMS WebView before navigation completes so an early close
    /// attempt is still checked against the page instead of being assumed safe.
    /// </summary>
    public void Attach(WebView2 webView)
    {
        lock (_stateGate)
        {
            _webView = webView;
            _sessionAttached = true;
            _sessionGeneration++;
            PublishSnapshotLocked(
                sessionActive: true,
                probeSucceeded: false,
                lastSuccessfulProbeUtc: null,
                pendingCount: PendingRequestsCount,
                errorCount: ErrorRequestsCount);
        }
    }

    /// <summary>Starts background automation against the specified WebView2 instance.</summary>
    public void Start(WebView2 webView, Marketplace marketplace, MarketplaceConfig config)
    {
        Stop();
        lock (_stateGate)
        {
            _webView = webView;
            _sessionAttached = true;
            _sessionGeneration++;
            PublishSnapshotLocked(
                sessionActive: true,
                probeSucceeded: false,
                lastSuccessfulProbeUtc: null,
                pendingCount: PendingRequestsCount,
                errorCount: ErrorRequestsCount);
        }
        _marketplace = marketplace;
        _config = config;
        _missingDomTicks = 0;
        _disconnectReported = false;
        _connectClicked = false;
        _connectCooldownTicks = 0;
        _loginSubmitted = false;
        _loginSubmittedTicks = 0;
        State = AutomationState.Starting;
        _dispatcher.BeginInvoke(() => StateChanged?.Invoke(AutomationState.Starting));
        _loopCts = new CancellationTokenSource();
        _ = Task.Run(() => LoopAsync(_loopCts.Token));
    }

    /// <summary>The currently active VMS marketplace configuration.</summary>
    public MarketplaceConfig? CurrentConfig => _config;

    /// <summary>Updates credentials and camera feed ID in-place without restarting background automation.</summary>
    public void UpdateConfig(MarketplaceConfig config)
    {
        var feedChanged = !string.Equals(_config?.FeedId, config.FeedId, StringComparison.OrdinalIgnoreCase);
        _config = config;
        if (feedChanged)
        {
            _connectClicked = false;
            _missingDomTicks = 0;
        }
        AppLog.Info($"VmsAutomation: updated credentials/feed for {_marketplace} (User: {config.Username}, Feed: {config.FeedId})");
    }

    /// <summary>
    /// Stops the background DOM automation monitoring loop. Last observed upload
    /// counts are retained as evidence; only a successful fresh probe can clear
    /// them.
    /// </summary>
    public void Stop()
    {
        _loopCts?.Cancel();
        _loopCts?.Dispose();
        _loopCts = null;
        _loginSubmitted = false;
        _loginSubmittedTicks = 0;
        _connectClicked = false;

        // Do not clear the last observed upload counts here. A caller may be
        // tearing down after an approved exit, and erasing evidence of a pending
        // upload would make the next safety decision look cleaner than it is.
        lock (_stateGate)
        {
            _sessionGeneration++;
            _sessionAttached = false;
            _webView = null;
            PublishSnapshotLocked(
                sessionActive: false,
                probeSucceeded: false,
                lastSuccessfulProbeUtc: null,
                pendingCount: PendingRequestsCount,
                errorCount: ErrorRequestsCount);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Stop();
        _probeGate.Dispose();
    }

    /// <summary>
    /// Captures the current upload state without forcing a new probe. OS
    /// session-ending callbacks use this because they cannot await WebView2.
    /// </summary>
    public UploadSafetySnapshot GetUploadSafetySnapshot()
    {
        lock (_stateGate) return _latestSnapshot;
    }

    private void PublishSnapshotLocked(
        bool sessionActive,
        bool probeSucceeded,
        DateTimeOffset? lastSuccessfulProbeUtc,
        int pendingCount,
        int errorCount)
    {
        // Swap one immutable record so readers can never combine a timestamp
        // from one probe with counts from another.
        _latestSnapshot = new UploadSafetySnapshot(
            sessionActive,
            probeSucceeded,
            lastSuccessfulProbeUtc,
            Math.Max(0, pendingCount),
            Math.Max(0, errorCount));
    }

    /// <summary>
    /// Forces a live VMS DOM probe and returns the resulting safety snapshot.
    /// Used by the exit guard immediately before any exit decision.
    /// </summary>
    public async Task<UploadSafetySnapshot> RefreshUploadSafetySnapshotAsync(CancellationToken cancellationToken)
    {
        var current = GetUploadSafetySnapshot();
        if (!current.SessionActive)
        {
            return current;
        }

        try
        {
            await ProbeAndApplyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The caller's timeout/cancellation is represented by the failed
            // probe flag, which makes the exit policy fail closed.
        }
        catch (Exception ex)
        {
            AppLog.Debug($"VmsAutomation: on-demand upload probe failed — {ex.Message}");
        }

        return GetUploadSafetySnapshot();
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollIntervalMs, ct).ConfigureAwait(false);
                if (_tickInProgress) continue;
                _tickInProgress = true;
                try
                {
                    await TickAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _tickInProgress = false;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AppLog.Error("VmsAutomation: tick failed", ex);
            }
        }
    }

    private async Task<VmsProbe?> ProbeAndApplyAsync(CancellationToken ct)
    {
        long generation;
        lock (_stateGate)
        {
            if (!_sessionAttached || _webView is null) return null;
            generation = _sessionGeneration;
        }

        await _probeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_stateGate)
            {
                if (generation != _sessionGeneration || !_sessionAttached) return null;

                // Invalidate the previous snapshot before refreshing it. If
                // this probe is still in flight (or fails), callers see
                // "unknown" rather than a stale clean result.
                PublishSnapshotLocked(
                    sessionActive: true,
                    probeSucceeded: false,
                    lastSuccessfulProbeUtc: _latestSnapshot.LastSuccessfulProbeUtc,
                    pendingCount: _latestSnapshot.PendingCount,
                    errorCount: _latestSnapshot.ErrorCount);
            }

            string? raw;
            try
            {
                raw = await EvalOnUiAsync(VmsScripts.Probe).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                InvalidateProbe(generation);
                AppLog.Debug($"VmsAutomation: upload probe execution failed — {ex.Message}");
                return null;
            }

            var probe = ParseProbe(raw);
            if (probe is null || string.IsNullOrWhiteSpace(probe.Url))
            {
                InvalidateProbe(generation);
                return null;
            }

            lock (_stateGate)
            {
                if (generation != _sessionGeneration || !_sessionAttached) return null;

                ApplyUploadCounts(probe.PendingCount, probe.ErrorCount);
                PublishSnapshotLocked(
                    sessionActive: true,
                    probeSucceeded: true,
                    lastSuccessfulProbeUtc: DateTimeOffset.UtcNow,
                    pendingCount: PendingRequestsCount,
                    errorCount: ErrorRequestsCount);
                return probe;
            }
        }
        finally
        {
            _probeGate.Release();
        }
    }

    private void InvalidateProbe(long generation)
    {
        lock (_stateGate)
        {
            if (generation != _sessionGeneration) return;

            PublishSnapshotLocked(
                sessionActive: _sessionAttached,
                probeSucceeded: false,
                lastSuccessfulProbeUtc: _latestSnapshot.LastSuccessfulProbeUtc,
                pendingCount: _latestSnapshot.PendingCount,
                errorCount: _latestSnapshot.ErrorCount);
        }
    }

    private static VmsProbe? ParseProbe(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        try
        {
            var unquoted = JsonSerializer.Deserialize<string>(raw);
            return string.IsNullOrWhiteSpace(unquoted)
                ? null
                : JsonSerializer.Deserialize<VmsProbe>(unquoted, ProbeJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void ApplyUploadCounts(int pending, int errors)
    {
        var previousPending = PendingRequestsCount;
        var previousErrors = ErrorRequestsCount;
        Volatile.Write(ref _pendingRequestsCount, pending);
        Volatile.Write(ref _errorRequestsCount, errors);

        if (pending != previousPending || errors != previousErrors)
        {
            _ = _dispatcher.BeginInvoke(() => UploadStatusChanged?.Invoke(pending, errors));
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var probe = await ProbeAndApplyAsync(ct).ConfigureAwait(false);
        if (probe is null || string.IsNullOrWhiteSpace(probe.Url)) return;

        ct.ThrowIfCancellationRequested();

        if (probe.IsUnauthorized)
        {
            AppLog.Info($"VmsAutomation: 'Unauthorized Access' (403) detected on {_marketplace} VMS. Purging invalid session and routing to login.");
            RaiseStatus("Session expired / unauthorized — auto-relogging…");
            await EvalOnUiAsync("""
                try {
                    localStorage.removeItem('fkuser');
                    localStorage.removeItem('__youthnic_fkuser_backup');
                    sessionStorage.clear();
                } catch (e) {}
                window.location.hash = '#/login';
            """).ConfigureAwait(false);
            _connectClicked = false;
            _loginSubmitted = false;
            _loginSubmittedTicks = 0;
            SetState(AutomationState.LoggingIn);
            return;
        }

        switch (State)
        {
            case AutomationState.Starting:
                await HandleStartingAsync(probe).ConfigureAwait(false);
                break;

            case AutomationState.LoggingIn:
                await HandleLoggingInAsync(probe, ct).ConfigureAwait(false);
                break;

            case AutomationState.ConnectingFeed:
                await HandleConnectingFeedAsync(probe, ct).ConfigureAwait(false);
                break;

            case AutomationState.Packing:
                await HandlePackingAsync(probe).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleStartingAsync(VmsProbe probe)
    {
        if (probe.OnLogin)
        {
            AppLog.Info($"VmsAutomation: login page detected for {_marketplace}");
            SetState(AutomationState.LoggingIn);
            return;
        }

        if (probe.OnOperatorVms)
        {
            if (probe.Awb || probe.RecordVisible)
            {
                await EnterPackingAsync().ConfigureAwait(false);
            }
            else
            {
                SetState(AutomationState.ConnectingFeed);
            }
            return;
        }

        // If already authenticated with valid token, navigate directly to operator/vms
        if (probe.HasToken)
        {
            AppLog.Info($"VmsAutomation: active session detected for {_marketplace}, opening packing desk");
            await EvalOnUiAsync("window.location.hash = '#/operator/vms';").ConfigureAwait(false);
            SetState(AutomationState.ConnectingFeed);
            return;
        }

        // If not authenticated and not on login, route to login page
        AppLog.Info($"VmsAutomation: no active session for {_marketplace}, opening login");
        await EvalOnUiAsync("window.location.hash = '#/login';").ConfigureAwait(false);
        SetState(AutomationState.LoggingIn);
    }

    private async Task HandleLoggingInAsync(VmsProbe probe, CancellationToken ct)
    {
        var config = _config;
        if (config is null) return;

        if (!probe.OnLogin)
        {
            _loginSubmitted = false;
            _loginSubmittedTicks = 0;
            if (probe.OnOperatorVms)
            {
                SetState((probe.Awb || probe.RecordVisible) ? AutomationState.Packing : AutomationState.ConnectingFeed);
                if (State == AutomationState.Packing) await EnterPackingAsync().ConfigureAwait(false);
            }
            else if (probe.HasToken)
            {
                await EvalOnUiAsync("window.location.hash = '#/operator/vms';").ConfigureAwait(false);
                SetState(AutomationState.ConnectingFeed);
            }
            else
            {
                SetState(AutomationState.Starting);
            }
            return;
        }

        if (_loginSubmitted)
        {
            _loginSubmittedTicks++;
            if (probe.LoginLoading || _loginSubmittedTicks < 8)
            {
                return;
            }
            _loginSubmitted = false;
        }

        if (probe.Username && probe.Password)
        {
            await EvalOnUiAsync(VmsScripts.FillByName("Username", config.Username)).ConfigureAwait(false);
            await EvalOnUiAsync(VmsScripts.FillByName("Password", config.Password)).ConfigureAwait(false);

            RaiseStatus("Logging in to VMS…");
            await Task.Delay(250, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var click = await EvalOnUiAsync(VmsScripts.ClickByName("Login")).ConfigureAwait(false);
            if (click?.Contains("clicked", StringComparison.Ordinal) == true)
            {
                AppLog.Info("VmsAutomation: login submitted, waiting for operator VMS");
                _loginSubmitted = true;
                _loginSubmittedTicks = 0;
            }
        }
    }

    private async Task HandleConnectingFeedAsync(VmsProbe probe, CancellationToken ct)
    {
        var config = _config;
        if (config is null) return;

        if (probe.OnLogin)
        {
            AppLog.Info("VmsAutomation: session expired, re-running login");
            _connectClicked = false;
            SetState(AutomationState.LoggingIn);
            return;
        }

        if (probe.Awb || probe.RecordVisible)
        {
            await EnterPackingAsync().ConfigureAwait(false);
            return;
        }

        if (probe.Feed)
        {
            await EvalOnUiAsync(VmsScripts.FillByPlaceholder("Feed", config.FeedId)).ConfigureAwait(false);

            if (!_connectClicked)
            {
                RaiseStatus("Connecting camera feed…");
                await Task.Delay(250, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                var click = await EvalOnUiAsync(VmsScripts.ClickByName("Connect")).ConfigureAwait(false);
                if (click?.Contains("clicked", StringComparison.Ordinal) == true)
                {
                    _connectClicked = true;
                    _connectCooldownTicks = 0;
                    AppLog.Debug($"VmsAutomation: connect clicked for {_marketplace}, awaiting camera stream");
                }
            }
            else
            {
                _connectCooldownTicks++;
                if (_connectCooldownTicks > 10 && !probe.FeedFilled)
                {
                    _connectClicked = false;
                }
            }
            return;
        }

        if (probe.HasToken && !probe.OnOperatorVms)
        {
            await EvalOnUiAsync("window.location.hash = '#/operator/vms';").ConfigureAwait(false);
            return;
        }

        TrackMissingDom("Feed connect screen not detected yet");
    }

    private async Task HandlePackingAsync(VmsProbe probe)
    {
        if (probe.OnLogin || (!probe.HasToken && probe.Username && probe.Password))
        {
            AppLog.Info("VmsAutomation: session expired during packing, auto-relogging for extended shift");
            _missingDomTicks = 0;
            _disconnectReported = false;
            _connectClicked = false;
            _loginSubmitted = false;
            SetState(AutomationState.LoggingIn);
            return;
        }

        if (probe.Feed && !probe.Awb && !probe.RecordVisible)
        {
            AppLog.Info("VmsAutomation: camera feed dropped during extended shift, auto-reconnecting feed");
            _missingDomTicks = 0;
            _disconnectReported = false;
            _connectClicked = false;
            SetState(AutomationState.ConnectingFeed);
            return;
        }

        if (probe.Awb || probe.RecordVisible)
        {
            if (_disconnectReported)
            {
                _disconnectReported = false;
                RaiseStatus("VMS packing screen recovered.");
            }
            _missingDomTicks = 0;
            return;
        }

        if (probe.HasToken && !probe.OnOperatorVms)
        {
            AppLog.Info("VmsAutomation: stray navigation detected during packing, returning to operator VMS");
            await EvalOnUiAsync("window.location.hash = '#/operator/vms';").ConfigureAwait(false);
            return;
        }

        TrackMissingDom("VMS packing screen lost (camera/feed disconnected or page changed)");
        await Task.CompletedTask;
    }

    private void TrackMissingDom(string message)
    {
        _missingDomTicks++;
        if (_missingDomTicks >= 10 && _missingDomTicks % 10 == 0)
        {
            // Auto-recovery attempt: re-assert hash anchor
            _ = EvalOnUiAsync("""
                try {
                    var el = document.querySelector('.ant-result-403') || document.querySelector('.ant-result');
                    if (el && el.innerText.indexOf('Unauthorized') !== -1) {
                        localStorage.removeItem('fkuser');
                        localStorage.removeItem('__youthnic_fkuser_backup');
                        window.location.hash = '#/login';
                    } else if (window.location.hash !== '#/operator/vms' && localStorage.getItem('fkuser')) {
                        window.location.hash = '#/operator/vms';
                    }
                } catch (e) {}
            """);
        }

        if (_missingDomTicks < MissingDomThreshold || _disconnectReported) return;
        _disconnectReported = true;
        AppLog.Error("VmsAutomation: " + message);
        RaiseStatus(message + " — auto-reconnecting… (use Restart Session if stuck)");
    }

    private async Task EnterPackingAsync()
    {
        SetState(AutomationState.Packing);
        _missingDomTicks = 0;
        _disconnectReported = false;
        var op = _dispatcher.InvokeAsync(async () =>
        {
            if (_webView is not null)
            {
                await ScanObserver.EnsureInjectedAsync(_webView).ConfigureAwait(false);
            }
        });
        await op.Task.Unwrap().ConfigureAwait(false);
    }

    private void SetState(AutomationState state)
    {
        if (State == state) return;
        State = state;
        _connectClicked = false;
        _dispatcher.BeginInvoke(() => StateChanged?.Invoke(state));
    }

    private void RaiseStatus(string message) =>
        _dispatcher.BeginInvoke(() => StatusChanged?.Invoke(message));

    private Task<string?> EvalOnUiAsync(string script)
    {
        var op = _dispatcher.InvokeAsync(async () =>
        {
            var core = _webView?.CoreWebView2;
            if (core is null) return null;
            return await core.ExecuteScriptAsync(script);
        });
        return op.Task.Unwrap();
    }
}
