using System.Collections.ObjectModel;

using System.ComponentModel;

using System.IO;

using System.Windows;

using System.Windows.Input;

using System.Windows.Threading;

using Microsoft.Web.WebView2.Core;

using Microsoft.Web.WebView2.Wpf;

using Youthnic.Desktop.Models;

using Youthnic.Desktop.Services;



namespace Youthnic.Desktop.Views;



public partial class PackingWindow : Window

{

    private const int ReleaseNotesPreviewChars = 600;



    private readonly Marketplace _marketplace;

    private MarketplaceConfig _config;

    private DeskOptions _options;



    private readonly LookupApiClient _apiClient = new();

    private readonly ImageCache _imageCache = new();

    private readonly LookupCoordinator _coordinator;

    private readonly VmsAutomationService _automation;

    private readonly UpdateChecker _updateChecker;



    private MultiItemModalWindow? _modalWindow;

    private DispatcherTimer? _maintenanceTimer;

    private long _currentSeq;



    private int _shiftPackCount;

    private int _shiftTotalUnits;



    private ReleaseInfo? _announcedUpdate;

    private string? _downloadedVersion;

    private CancellationTokenSource? _downloadCts;



    private bool _coreReady;

    private bool _automationStarted;

    private bool _processFailedDialogOpen;

    /// <summary>True when closing window to return to marketplace selection rather than exiting.</summary>
    public bool IsSwitchingDesk { get; private set; }

    private enum CloseIntent
    {
        ExitApplication,
        SwitchDesk
    }

    private readonly UploadExitGuard _exitGuard;
    private CloseIntent _closeIntent = CloseIntent.ExitApplication;
    private bool _exitApproved;
    private bool _exitCheckInProgress;
    private bool _cleanupDone;
    private bool _isClosing;



    /// <summary>Initializes a new instance of <see cref="PackingWindow"/> for active packing.</summary>
    public PackingWindow(Marketplace marketplace, DeskOptions options)

    {

        _marketplace = marketplace;

        _options = options;

        _config = options.For(marketplace);



        InitializeComponent();



        Title = $"Youthnic Packing Desk — {_marketplace} ({_options.DeskName})  ·  v{UpdateChecker.CurrentVersion()}";

        Panel.SetMarketplace(_marketplace);



        _coordinator = new LookupCoordinator(

            Dispatcher,

            _apiClient,

            _imageCache,

            () => _options.LookupApiUrl,

            () => _options.LookupApiKey,

            () => (_marketplace.ToString().ToLowerInvariant(),

                ResolveDesktopSellerParameter(_marketplace, _config.SellerAccount)));



        _coordinator.LookupStarted += (seq, awb) =>

        {

            _currentSeq = seq;

            CloseModal();

            Panel.ShowLoading(seq, awb);

        };

        _coordinator.LookupCompleted += result =>

        {

            Panel.ShowResult(result);

            HandleLookupCompleted(result);

        };

        _coordinator.ImageReady += (seq, image) => Panel.ShowImage(seq, image);

        _coordinator.ItemImageReady += (seq, index, image) =>

        {

            Panel.SetItemImage(seq, index, image);

            if (seq == _currentSeq)

            {

                _modalWindow?.SetItemImage(index, image);

            }

        };

        Panel.RetryRequested += () => _coordinator.RetryLast();



        _automation = new VmsAutomationService(Dispatcher);

        _automation.StateChanged += OnAutomationStateChanged;

        _automation.UploadStatusChanged += OnUploadStatusChanged;



        _exitGuard = new UploadExitGuard(

            token => _automation.RefreshUploadSafetySnapshotAsync(token),

            () => _automation.GetUploadSafetySnapshot(),

            () => _automation.IsPackingActive);

        App.RegisterPackingWindow(this);

        Closed += (_, _) => App.UnregisterPackingWindow(this);



        _automation.StatusChanged += message =>

        {

            Dispatcher.BeginInvoke(() =>

            {

                StatusText.Text = message;

                if (message.Contains("error", StringComparison.OrdinalIgnoreCase) ||

                    message.Contains("failed", StringComparison.OrdinalIgnoreCase) ||

                    message.Contains("interrupted", StringComparison.OrdinalIgnoreCase) ||

                    message.Contains("lost", StringComparison.OrdinalIgnoreCase))

                {

                    RestartButton.Visibility = Visibility.Visible;

                }

            });

        };



        _updateChecker = new UpdateChecker(Dispatcher);

        _updateChecker.UpdateAvailable += OnUpdateAvailable;

        _updateChecker.UpdateReadyToInstall += OnUpdateReadyToInstall;



        Activated += async (_, _) => await FocusScanBarAsync();



        Loaded += async (_, _) =>

        {

            if (_isClosing) return;

            await InitializeWebViewAsync();

            if (_isClosing) return;

            _updateChecker.Start();

            _maintenanceTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };

            _maintenanceTimer.Tick += (_, _) => PerformMaintenance();

            _maintenanceTimer.Start();

        };

    }



    private void HandleLookupCompleted(ScanLookupResult result)

    {

        if (result.Seq != _currentSeq) return; // stale result from older scan



        if (result.Outcome != LookupOutcome.Ok || result.Items.Count == 0)

        {

            CloseModal();

            return;

        }



        var totalUnits = result.Items.Sum(i => i.Quantity);

        _shiftPackCount++;

        _shiftTotalUnits += totalUnits;

        ShiftPacksText.Text = $"Shift: {_shiftPackCount} packs ({_shiftTotalUnits} units)";



        var isMulti = result.Items.Count > 1 || totalUnits > 1;



        if (isMulti)

        {

            ShowMultiItemModal(result);

        }

        else

        {

            CloseModal();

        }

    }



    private void ShowMultiItemModal(ScanLookupResult result)

    {

        CloseModal();

        try

        {

            _modalWindow = new MultiItemModalWindow(this, result, onDismissed: () =>

            {

                _modalWindow = null;

                _ = FocusScanBarAsync();

            });

            _modalWindow.Show();

        }

        catch (Exception ex)

        {

            AppLog.Error("PackingWindow: Failed to show MultiItemModalWindow", ex);

        }

    }



    private void CloseModal()

    {

        if (_modalWindow != null)

        {

            try

            {

                _modalWindow.Close();

            }

            catch

            {

                // ignore

            }

            _modalWindow = null;

        }

    }



    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)

    {

        if ((e.Key is Key.Escape or Key.Enter or Key.Space) && _modalWindow != null)

        {

            CloseModal();

            e.Handled = true;

        }

    }



    public async Task FocusScanBarAsync()

    {

        try

        {

            if (_coreReady && WebView.CoreWebView2 != null)

            {

                await WebView.ExecuteScriptAsync(VmsScripts.FocusAwbInput());

            }

        }

        catch (Exception ex)

        {

            AppLog.Info($"PackingWindow: FocusScanBarAsync: {ex.Message}");

        }

    }



    // ---- In-App Update Flow ------------------------------------------------



    private bool _hasPromptedUpdate;



    private void OnUpdateAvailable(ReleaseInfo release)

    {

        _announcedUpdate = release;

        PackingUpdateButton.Content = $"⚡ Update Available — v{release.Version}";

        PackingUpdateButton.Visibility = Visibility.Visible;

    }



    private async void OnUpdateReadyToInstall(ReleaseInfo release, string setupPath)

    {

        _announcedUpdate = release;

        _downloadedVersion = release.Version;

        PackingUpdateButton.Content = $"⚡ Install Update v{release.Version} (Ready)";

        PackingUpdateButton.Visibility = Visibility.Visible;

        PackingUpdateButton.IsEnabled = true;



        // When the app opens or is idle (not actively recording/packing),

        // automatically prompt the operator once so they can update immediately with 1 click.

        if (!_hasPromptedUpdate && !_automation.IsPackingActive)

        {

            _hasPromptedUpdate = true;

            var message = $"A new update (v{release.Version}) is downloaded and ready to install." +

                          Environment.NewLine + Environment.NewLine +

                          "Install now? The desk will restart to complete the update.";

            var res = MessageBox.Show(

                this,

                message,

                $"Update Ready — v{release.Version}",

                MessageBoxButton.YesNo,

                MessageBoxImage.Information);



            if (res == MessageBoxResult.Yes)

            {

                await TryLaunchInstallerAsync(setupPath, release.Version);

            }

        }

    }



    private void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)

    {

        CheckUpdatesButton.IsEnabled = false;

        CheckUpdatesButton.Content = "Checking…";

        _ = _updateChecker.CheckNowAsync(CancellationToken.None).ContinueWith(_ =>

            Dispatcher.BeginInvoke(() =>

            {

                CheckUpdatesButton.IsEnabled = true;

                CheckUpdatesButton.Content = "Check for Updates";

                if (_announcedUpdate != null)

                {

                    PackingUpdateButton.Visibility = Visibility.Visible;

                    StatusText.Text = $"Update v{_announcedUpdate.Version} is available!";

                }

                else

                {

                    StatusText.Text = $"App is up to date (v{UpdateChecker.CurrentVersion()})";

                }

            }),

            TaskScheduler.Default);

    }



    private async void PackingUpdateButton_Click(object sender, RoutedEventArgs e)

    {

        if (_announcedUpdate is null) return;



        var notes = _announcedUpdate.Notes.Trim();

        if (notes.Length > ReleaseNotesPreviewChars)

            notes = notes[..ReleaseNotesPreviewChars] + "…";



        var message = $"Version {_announcedUpdate.Version} is available." +

                      Environment.NewLine + Environment.NewLine +

                      (notes.Length > 0 ? notes + Environment.NewLine + Environment.NewLine : string.Empty) +

                      "Download and install now? The application will close and install the new version over the current installation.";



        var confirm = MessageBox.Show(

            this, message, $"Update Desk App — v{_announcedUpdate.Version}",

            MessageBoxButton.YesNo, MessageBoxImage.Information);

        if (confirm != MessageBoxResult.Yes) return;



        await DownloadUpdateAsync(_announcedUpdate);

    }



    private async Task DownloadUpdateAsync(ReleaseInfo release)

    {

        var destination = Path.Combine(UpdateChecker.UpdatesDir, UpdateChecker.SetupAssetName);

        _downloadCts?.Cancel();

        _downloadCts = new CancellationTokenSource();

        var token = _downloadCts.Token;



        PackingUpdateButton.IsEnabled = false;

        PackingUpdateButton.Content = $"Downloading v{release.Version}…";

        UpdateProgressText.Visibility = Visibility.Visible;

        UpdateProgressText.Text = "Preparing download…";



        var progress = new Progress<double>(fraction =>

            Dispatcher.BeginInvoke(() =>

                UpdateProgressText.Text = $"Downloading update… {fraction * 100:0}%"));



        try

        {

            if (!UpdateChecker.IsInstallerReady(destination, release.Version))

            {

                await _updateChecker.DownloadAsync(release, destination, progress, token);
                if (!UpdateChecker.IsInstallerReady(destination, release.Version))
                {
                    throw new InvalidOperationException(
                        $"The downloaded installer does not match v{release.Version}. Please try again.");
                }

                _downloadedVersion = release.Version;

            }



            UpdateProgressText.Visibility = Visibility.Collapsed;



            var install = MessageBox.Show(

                this,

                $"The installer for v{release.Version} is downloaded and ready." + Environment.NewLine + Environment.NewLine +

                "Install now? The app will close and install over the current version (no uninstall needed)." +

                Environment.NewLine + "(Click No to install later).",

                "Update Ready",

                MessageBoxButton.YesNo, MessageBoxImage.Question);



            if (install == MessageBoxResult.Yes)

            {

                var launched = await TryLaunchInstallerAsync(destination, release.Version);

                if (!launched)

                {

                    PackingUpdateButton.IsEnabled = true;

                    PackingUpdateButton.Content = $"Install v{release.Version} — ready";

                }

            }

            else

            {

                PackingUpdateButton.IsEnabled = true;

                PackingUpdateButton.Content = $"Install v{release.Version} — ready";

            }

        }

        catch (OperationCanceledException)

        {

            UpdateProgressText.Visibility = Visibility.Collapsed;

            PackingUpdateButton.IsEnabled = true;

            PackingUpdateButton.Content = $"⚡ Update Available — v{release.Version}";

        }

        catch (Exception ex)

        {

            AppLog.Error("PackingWindow: Update download failed", ex);

            UpdateProgressText.Visibility = Visibility.Collapsed;

            PackingUpdateButton.IsEnabled = true;

            PackingUpdateButton.Content = $"⚡ Update Available — v{release.Version}";

            MessageBox.Show(

                this, $"The update could not be downloaded:{Environment.NewLine}{ex.Message}",

                "Update failed", MessageBoxButton.OK, MessageBoxImage.Warning);

        }

    }



    private async Task<bool> TryLaunchInstallerAsync(string setupPath, string version)

    {

        var launched = await UpdateChecker.LaunchInstallerAndExitAsync(

            setupPath, "install the update", version);



        if (!launched)

        {

            App.RevokeExternalExitApproval();

        }



        return launched;

    }



    // ---- WebView2 Lifecycle & VMS Automation -------------------------------



    private async Task InitializeWebViewAsync()

    {

        var profileDir = Path.Combine(

            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),

            "Youthnic", "PackingDesk", "profiles", _marketplace.ToString().ToLowerInvariant());

        Directory.CreateDirectory(profileDir);



        var envOptions = new CoreWebView2EnvironmentOptions

        {

            AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required --use-fake-ui-for-media-stream --disable-background-timer-throttling --disable-backgrounding-occluded-windows --disable-renderer-backgrounding --js-flags=--max-old-space-size=512 --disable-features=CalculateNativeWinOcclusion"

        };

        var environment = await CoreWebView2Environment.CreateAsync(

            browserExecutableFolder: null,

            userDataFolder: profileDir,

            options: envOptions);



        WebView.CoreWebView2InitializationCompleted += (_, args) =>

        {

            if (!args.IsSuccess)

            {

                ShowFatal($"WebView2 failed to initialize: {args.InitializationException.Message}");

                return;

            }

            ConfigureCoreSettings();

            WireCoreEvents();

            _coreReady = true;

        };



        try

        {

            // Attach before navigation so even an early close request is checked

            // against the live page rather than assumed safe.

            _automation.Attach(WebView);



            await WebView.EnsureCoreWebView2Async(environment);

            await WebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(ScanObserver.Script);

            AppLog.Info($"PackingWindow: navigating to {_marketplace} VMS");

            WebView.Source = new Uri(_config.VmsUrl);

        }

        catch (Exception ex)

        {

            if (_isClosing) return;

            _automation.Stop();

            AppLog.Error("PackingWindow: WebView2 initialization failed", ex);

            ShowFatal($"WebView2 failed to initialize: {ex.Message}");

        }

    }



    private void ConfigureCoreSettings()

    {

        var core = WebView.CoreWebView2;

        core.Settings.AreDefaultScriptDialogsEnabled = true;

        core.Settings.AreDefaultContextMenusEnabled = true;

        core.Settings.IsStatusBarEnabled = false;

        core.Settings.IsWebMessageEnabled = true;

    }



    private void WireCoreEvents()

    {

        var core = WebView.CoreWebView2;



        core.PermissionRequested += (_, args) =>

        {

            if (args.PermissionKind is CoreWebView2PermissionKind.Camera

                or CoreWebView2PermissionKind.Microphone)

            {

                args.State = CoreWebView2PermissionState.Allow;

                return;

            }



            if (IsVmsOrigin(args.Uri))

            {

                args.State = CoreWebView2PermissionState.Allow;

            }

            else

            {

                args.State = CoreWebView2PermissionState.Deny;

            }

        };



        core.WebMessageReceived += (_, args) =>

        {

            if (ScanObserver.TryParseScanMessage(args.WebMessageAsJson, out var awb))

            {

                _coordinator.HandleScan(awb);

            }

        };



        core.NavigationCompleted += (_, args) =>

        {

            if (!_automationStarted && args.IsSuccess)

            {

                _automationStarted = true;

                _automation.Start(WebView, _marketplace, _config);

            }

            if (!args.IsSuccess)

            {

                // CoreWebView2WebErrorStatus.ConnectionAborted occurs routinely during

                // client-side SPA routing and hash navigation (e.g. window.location.hash = '#/login').

                // It is benign and should never falsely alarm the operator.

                if (args.WebErrorStatus != CoreWebView2WebErrorStatus.ConnectionAborted)

                {

                    StatusText.Text = $"Navigation failed ({args.WebErrorStatus}). Check the VMS URL or network.";

                    RestartButton.Visibility = Visibility.Visible;

                }

            }

        };



        core.ProcessFailed += (_, args) =>

        {

            AppLog.Error($"PackingWindow: WebView2 process failed: {args.ProcessFailedKind}/{args.Reason}");

            OnRendererCrashed();

        };

    }



    private bool IsVmsOrigin(string requestUri)

    {

        if (!Uri.TryCreate(requestUri, UriKind.Absolute, out var uri) ||

            !Uri.TryCreate(_config.VmsUrl, UriKind.Absolute, out var vms))

        {

            return false;

        }

        return string.Equals(uri.Host, vms.Host, StringComparison.OrdinalIgnoreCase);

    }



    private void OnAutomationStateChanged(AutomationState state)

    {

        StateText.Text = state switch

        {

            AutomationState.Starting => "Starting VMS…",

            AutomationState.LoggingIn => "Logging in to VMS…",

            AutomationState.ConnectingFeed => "Connecting feed…",

            AutomationState.Packing => "Packing — scan AWB in the VMS",

            AutomationState.Disconnected => "VMS session interrupted",

            _ => state.ToString()

        };



        if (state == AutomationState.Packing)

        {

            StatusText.Text = string.Empty;

            RestartButton.Visibility = Visibility.Collapsed;

            _ = FocusScanBarAsync();

        }

    }



    private void OnRendererCrashed()

    {

        if (_processFailedDialogOpen) return;

        _processFailedDialogOpen = true;

        try

        {

            var result = MessageBox.Show(

                this,

                "The VMS browser process crashed. The packing session is interrupted.\n\n" +

                "Restart the session? (The page will reload — do not do this while recording.)",

                "Browser process failed",

                MessageBoxButton.YesNo,

                MessageBoxImage.Warning);

            if (result == MessageBoxResult.Yes)

            {

                RestartSession();

            }

            else

            {

                StatusText.Text = "Browser process crashed. Use Restart Session when ready.";

                RestartButton.Visibility = Visibility.Visible;

            }

        }

        finally

        {

            _processFailedDialogOpen = false;

        }

    }



    private async void RestartSession()

    {

        if (_exitCheckInProgress) return;

        AppLog.Info("PackingWindow: manual session restart");

        StatusText.Text = string.Empty;

        RestartButton.Visibility = Visibility.Collapsed;

        _coordinator.CancelPending();

        _automation.Stop();

        _automationStarted = false;

        _currentSeq = 0;

        CloseModal();

        Panel.ShowIdle();



        // Purge any zombie / expired token so manual restart forces a clean login

        try

        {

            if (_coreReady && WebView.CoreWebView2 is not null)

            {

                await WebView.CoreWebView2.ExecuteScriptAsync("""

                    try {

                        localStorage.removeItem('fkuser');

                        localStorage.removeItem('__youthnic_fkuser_backup');

                        sessionStorage.clear();

                    } catch (e) {}

                """);

            }

        }

        catch { /* best effort */ }



        if (_coreReady && Uri.TryCreate(_config.VmsUrl, UriKind.Absolute, out var uri))

        {

            WebView.Source = uri;

        }

    }



    private void RestartButton_Click(object sender, RoutedEventArgs e) => RestartSession();



        private void SwitchDeskButton_Click(object sender, RoutedEventArgs e)

    {

        if (_exitCheckInProgress) return;

        _closeIntent = CloseIntent.SwitchDesk;

        Close();

    }



    private void ExitAppButton_Click(object sender, RoutedEventArgs e)

    {

        if (_exitCheckInProgress) return;

        _closeIntent = CloseIntent.ExitApplication;

        Close();

    }



    private void CloseButton_Click(object sender, RoutedEventArgs e) => ExitAppButton_Click(sender, e);



    private void OnUploadStatusChanged(int pendingCount, int errorCount)

    {

        Dispatcher.BeginInvoke(() =>

        {

            if (pendingCount == 0 && errorCount == 0)

            {

                UploadStatusText.Text = "● Uploads Clean (0)";

                UploadStatusText.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x34, 0xD3, 0x99));

                UploadStatusText.ToolTip = "All recorded packing videos have successfully uploaded to cloud.";

            }

            else if (pendingCount > 0 && errorCount == 0)

            {

                UploadStatusText.Text = $"⏳ {pendingCount} Uploading… DO NOT CLOSE";

                UploadStatusText.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B));

                UploadStatusText.ToolTip = $"{pendingCount} packing video(s) are uploading. Keep application open!";

            }

            else if (errorCount > 0)

            {

                UploadStatusText.Text = $"🚨 {errorCount} Stuck Error(s) — Click Mass Retry!";

                UploadStatusText.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44));

                UploadStatusText.ToolTip = $"{errorCount} video upload(s) failed/stuck. Open Error Requests tab in VMS and click 'Mass Retry'!";

            }

        });

    }



    private async Task RequestSafeCloseAsync()

    {

        _exitCheckInProgress = true;

        SetExitUiBusy(true);

        try

        {

            StatusText.Text = "Checking VMS uploads before closing…";

            var decision = await _exitGuard.CheckFreshAsync(packingCloseConfirmed: false);



            if (decision.RequiresPackingConfirmation)

            {

                var confirm = MessageBox.Show(

                    this,

                    "An active packing session is running. Close anyway?",

                    "Confirm close",

                    MessageBoxButton.YesNo,

                    MessageBoxImage.Warning);



                if (confirm != MessageBoxResult.Yes)

                {

                    StatusText.Text = string.Empty;

                    _closeIntent = CloseIntent.ExitApplication;

                    return;

                }



                decision = _exitGuard.CheckLastKnown(packingCloseConfirmed: true);

            }



            if (!decision.IsAllowed)

            {

                _closeIntent = CloseIntent.ExitApplication;

                ShowExitBlocked(decision);

                return;

            }



            ApproveExit(_closeIntent);

        }

        catch (Exception ex)

        {

            AppLog.Error("PackingWindow: exit safety check failed", ex);

            ShowExitBlocked(UploadExitDecision.Block(UploadExitBlockReason.UploadStateUnknown));

        }

        finally

        {

            _exitCheckInProgress = false;

            SetExitUiBusy(false);

        }

    }



    /// <summary>

    /// App-level gate used by update/install and other external exits. The

    /// caller may proceed only when this returns true.

    /// </summary>

    public async Task<bool> TryAuthorizeExternalExitAsync(string reason)

    {

        if (_exitApproved) return true;

        if (_exitCheckInProgress) return false;



        _exitCheckInProgress = true;

        SetExitUiBusy(true);

        try

        {

            StatusText.Text = $"Verifying VMS uploads before {reason}…";

            var decision = await _exitGuard.CheckFreshAsync(packingCloseConfirmed: true);

            if (!decision.IsAllowed)

            {

                _closeIntent = CloseIntent.ExitApplication;

                ShowExitBlocked(decision);

                return false;

            }



            _exitApproved = true;

            _isClosing = true;

            IsSwitchingDesk = false;

            return true;

        }

        catch (Exception ex)

        {

            AppLog.Error("PackingWindow: external exit safety check failed", ex);

            ShowExitBlocked(UploadExitDecision.Block(UploadExitBlockReason.UploadStateUnknown));

            return false;

        }

        finally

        {

            _exitCheckInProgress = false;

            SetExitUiBusy(false);

        }

    }



    /// <summary>

    /// Synchronous last-known check for Windows logoff/shutdown. The policy

    /// rejects stale state, so an old "zero" cannot approve a shutdown.

    /// </summary>

    public UploadExitDecision EvaluateLastKnownForShutdown() =>

        _exitGuard.CheckLastKnown(packingCloseConfirmed: false);



    /// <summary>

    /// Undoes an approval if the installer could not be launched and the desk

    /// must keep running.

    /// </summary>

    public void RevokeExitApproval()

    {

        if (_cleanupDone) return;

        _exitApproved = false;

        _isClosing = false;

    }



    private void ApproveExit(CloseIntent intent)

    {

        _exitApproved = true;

        _isClosing = true;

        IsSwitchingDesk = intent == CloseIntent.SwitchDesk;

        Close();

    }



    private void SetExitUiBusy(bool busy)

    {

        Cursor = busy ? System.Windows.Input.Cursors.Wait : null;

        PackingUpdateButton.IsEnabled = !busy;

        CheckUpdatesButton.IsEnabled = !busy;

        SettingsButton.IsEnabled = !busy;

        RestartButton.IsEnabled = !busy;

        SwitchDeskButton.IsEnabled = !busy;

        ExitAppButton.IsEnabled = !busy;

    }



    private void ShowExitBlocked(UploadExitDecision decision)

    {

        string title;

        string message;

        string status;



        switch (decision.Reason)

        {

            case UploadExitBlockReason.PendingUploads:

            case UploadExitBlockReason.ErrorUploads:

            case UploadExitBlockReason.PendingAndErrorUploads:

                title = "DO NOT CLOSE — VMS uploads are not finished";

                status = $"Exit blocked — {decision.PendingCount} pending, {decision.ErrorCount} error upload(s).";

                message = $"""
CRITICAL: RECORDED PACKING VIDEOS ARE STILL IN VMS!



• Pending Uploads: {decision.PendingCount}

• Stuck / Error Videos: {decision.ErrorCount}



Closing now would interrupt or abort video uploads. Without recorded
video proof, marketplace return and weight-dispute claims can be rejected.



Wait until the counter reaches 0. If there are errors, open the Error
Requests tab in VMS and click 'Mass Retry'.



This application cannot close while any upload is pending or stuck.
""";

                break;



            case UploadExitBlockReason.PackingSessionActive:

                title = "Packing session still active";

                status = "Exit blocked — packing session is still active.";

                message = "The VMS is still in an active packing session. " +

                          "Finish or disconnect the session, then try closing again.";

                break;



            default:

                title = "Exit blocked — upload status cannot be verified";

                status = "Exit blocked — could not verify VMS uploads.";

                message = "The application could not get a fresh upload count from the live VMS page." +

                          Environment.NewLine + Environment.NewLine +

                          "Keep the desk open. If the VMS page is unresponsive, use Restart Session, " +

                          "wait for it to reconnect and for uploads to finish, then try again.";

                break;

        }



        AppLog.Warn(

            $"PackingWindow: exit blocked — reason={decision.Reason}, " +

            $"pending={decision.PendingCount}, errors={decision.ErrorCount}, intent={_closeIntent}");

        StatusText.Text = status;

        UploadStatusText.Text = decision.Reason switch

        {

            UploadExitBlockReason.PackingSessionActive => "● Uploads clean — packing session still active",

            _ when decision.PendingCount > 0 || decision.ErrorCount > 0 =>

                $"⚠ {decision.PendingCount} pending / {decision.ErrorCount} error upload(s) — DO NOT CLOSE",

            _ => "⚠ Upload status unknown — DO NOT CLOSE"

        };

        UploadStatusText.Foreground = new System.Windows.Media.SolidColorBrush(

            decision.Reason == UploadExitBlockReason.PackingSessionActive

                ? System.Windows.Media.Color.FromRgb(0x34, 0xD3, 0x99)

                : System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B));



        MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);

    }



    private void Window_Closing(object? sender, CancelEventArgs e)

    {

        if (!_exitApproved)

        {

            // Closing is a two-phase operation: cancel this synchronous event,

            // probe the live VMS page, then call Close() again only if the

            // upload policy allows it. This prevents stale 700 ms poll data

            // from ever being used to approve an exit.

            e.Cancel = true;



            if (!_exitCheckInProgress)

            {

                _ = RequestSafeCloseAsync();

            }

            return;

        }



        if (_cleanupDone) return;

        _cleanupDone = true;

        _isClosing = true;



        _downloadCts?.Cancel();

        CloseModal();

        _maintenanceTimer?.Stop();

        _updateChecker.Stop();

        _updateChecker.Dispose();

        _coordinator.CancelPending();

        _automation.Stop();

        _automation.Dispose();

        _apiClient.Dispose();



        try

        {

            WebView.Dispose();

        }

        catch { }

    }



    private void PerformMaintenance()

    {

        try

        {

            GC.Collect(2, GCCollectionMode.Optimized);

        }

        catch (Exception ex)

        {

            AppLog.Info($"PackingWindow: shift maintenance warning: {ex.Message}");

        }

    }



    private void SettingsButton_Click(object sender, RoutedEventArgs e)

    {

        var wizard = new SetupWizard(_options) { Owner = this };

        if (wizard.ShowDialog() == true)

        {

            var oldVmsUrl = _config.VmsUrl;

            _options = SecureConfigStore.Load();

            _config = _options.For(_marketplace);

            _automation.UpdateConfig(_config);

            Title = $"Youthnic Packing Desk — {_marketplace} ({_options.DeskName})  ·  v{UpdateChecker.CurrentVersion()}";

            StatusText.Text = $"Settings updated: {_options.DeskName} (User: {_config.Username}, Feed: {_config.FeedId})";



            if (!string.Equals(oldVmsUrl?.Trim(), _config.VmsUrl?.Trim(), StringComparison.Ordinal) &&

                _coreReady && Uri.TryCreate(_config.VmsUrl, UriKind.Absolute, out var newUri))

            {

                WebView.CoreWebView2.Navigate(newUri.AbsoluteUri);

            }

        }

    }



    public static string? ResolveDesktopSellerParameter(Marketplace marketplace, string? sellerAccount)

    {

        if (string.IsNullOrWhiteSpace(sellerAccount))

            return null;



        var trimmed = sellerAccount.Trim();



        // For Myntra desks configured with default seller "ETHNIC JUNCTION - Myntra Youthnic" (or "VB EXPORT - Myntra PPMP"),

        // passing null allows both local and hosted Lookup APIs to automatically query across BOTH Myntra accounts.

        if (marketplace == Marketplace.Myntra &&

            (string.Equals(trimmed, DeskOptions.DefaultMyntraSeller, StringComparison.OrdinalIgnoreCase) ||

             string.Equals(trimmed, DeskOptions.SecondaryMyntraSeller, StringComparison.OrdinalIgnoreCase)))

        {

            return null;

        }



        return trimmed;

    }



    private void ShowFatal(string message)

    {

        StateText.Text = message;

        MessageBox.Show(this, message, "Packing Desk", MessageBoxButton.OK, MessageBoxImage.Error);

    }

}

