using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Threading;

namespace Youthnic.Desktop.Services;

/// <summary>
/// Background check for new releases of the desk app on GitHub
/// (repos/pawanshukla500/fkvms-app-youthnic-2). Checks on start, every 1 hour while
/// running, and on demand. Automatically pulls (downloads) new updates in background.
/// All network work is fire-and-forget off the UI thread and every event is marshalled
/// onto the supplied Dispatcher; a failed, slow or absent network never surfaces to the
/// operator (log only) and never blocks startup.
/// </summary>
public sealed class UpdateChecker : IDisposable
{
    public const string SetupAssetName = "YouthnicPackingDeskSetup.exe";

    private static readonly Uri LatestReleaseUri =
        new("https://api.github.com/repos/pawanshukla500/fkvms-app-youthnic-2/releases/latest");
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);
    private const int RequestTimeoutSeconds = 8;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly Dispatcher _dispatcher;
    private readonly HttpClient _http;
    private readonly DispatcherTimer _timer;
    private ReleaseInfo? _pending;
    private static readonly SemaphoreSlim DownloadLock = new(1, 1);
    private const long MinInstallerBytes = 1024 * 1024;

    /// <summary>Initializes a new instance of <see cref="UpdateChecker"/> to periodically poll GitHub releases.</summary>
    public UpdateChecker(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds) };
        // GitHub API rejects requests without a User-Agent.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("YouthnicPackingDesk-Updater");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        _timer = new DispatcherTimer { Interval = CheckInterval };
        _timer.Tick += async (_, _) => await CheckNowAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The currently known pending update, or null when none was announced.</summary>
    public ReleaseInfo? Pending => _pending;

    /// <summary>Raised on the UI dispatcher when a newer release exists. Fired at most
    /// once per discovered version; re-announced only after an explicit CheckNowAsync.</summary>
    public event Action<ReleaseInfo>? UpdateAvailable;

    /// <summary>Raised on the UI dispatcher when the installer for a newer release has finished
    /// downloading to disk and is verified ready for immediate installation.</summary>
    public event Action<ReleaseInfo, string>? UpdateReadyToInstall;

    /// <summary>Starts the periodic check. The first check runs in the background shortly
    /// after startup; it is deliberately not awaited so app startup is never blocked.</summary>
    public void Start()
    {
        _timer.Start();
        _ = Task.Run(() => CheckNowAsync(CancellationToken.None));
    }

    public void Stop() => _timer.Stop();

    /// <summary>On-demand check (manual "check for updates"). Never throws; failures stay in the log.</summary>
    public async Task CheckNowAsync(CancellationToken ct)
    {
        try
        {
            var release = await FetchLatestAsync(ct).ConfigureAwait(false);
            if (release is null) return;

            var current = CurrentVersion();
            if (!IsNewerVersion(current, release.Version)) return;

            _pending = release;
            AppLog.Info($"UpdateChecker: update available — v{release.Version} (running v{current})");
            _ = _dispatcher.BeginInvoke(() => UpdateAvailable?.Invoke(release));

            // Auto-pull (download) the new installer in background so it is ready for instant install.
            // Never trust a pre-existing file at the fixed path: it may be an older release.
            _ = Task.Run(async () =>
            {
                try
                {
                    var destination = Path.Combine(UpdatesDir, SetupAssetName);
                    AppLog.Info($"UpdateChecker: ensuring installer v{release.Version} is current at {destination}...");
                    var ready = await EnsureInstallerForReleaseAsync(
                        release, destination, CancellationToken.None).ConfigureAwait(false);
                    if (!ready)
                    {
                        AppLog.Warn($"UpdateChecker: installer v{release.Version} is not ready after download");
                        return;
                    }

                    AppLog.Info($"UpdateChecker: auto-pull complete for v{release.Version}");
                    _ = _dispatcher.BeginInvoke(() => UpdateReadyToInstall?.Invoke(release, destination));
                }
                catch (Exception ex)
                {
                    AppLog.Debug($"UpdateChecker: auto-pull background download failed — {ex.Message}");
                }
            }, CancellationToken.None);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Explicit cancellation — quiet.
        }
        catch (Exception ex)
        {
            // Offline / GitHub down / proxy blocked / malformed payload: silent by design.
            AppLog.Debug("UpdateChecker: check failed — " + ex.Message);
        }
    }

    /// <summary>
    /// Downloads the setup asset for the announced release to <paramref name="destinationPath"/>,
    /// streaming with progress (0..1 when the content length is known, else 0 until done).
    /// </summary>
    public async Task DownloadAsync(
        ReleaseInfo release, string destinationPath, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

        // Fast-path: if valid setup matching this release already exists on disk, reuse immediately.
        if (IsInstallerReady(destinationPath, release.Version))
        {
            progress?.Report(1.0);
            return;
        }

        // Serialize transfers so an older release can never finish after a newer one
        // and overwrite it at the shared destination path.
        await DownloadLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsInstallerReady(destinationPath, release.Version))
            {
                progress?.Report(1.0);
                return;
            }

            // Never replace a valid newer installer with an older release.
            var existingVersion = ReadDownloadedVersion(destinationPath);
            if (existingVersion is not null && IsNewerVersion(release.Version, existingVersion))
            {
                AppLog.Info(
                    $"UpdateChecker: keeping newer installer v{existingVersion}; " +
                    $"not replacing it with v{release.Version}");
                return;
            }

            AppLog.Info($"UpdateChecker: downloading installer v{release.Version} to {destinationPath}...");
            await PerformDownloadCoreAsync(release, destinationPath, ct).ConfigureAwait(false);
        }
        finally
        {
            DownloadLock.Release();
        }

        progress?.Report(1.0);
    }

    /// <summary>
    /// Ensures <paramref name="destinationPath"/> contains the installer for
    /// <paramref name="release"/>. Returns false when the download failed or the
    /// resulting file does not match the requested release.
    /// </summary>
    internal async Task<bool> EnsureInstallerForReleaseAsync(
        ReleaseInfo release, string destinationPath, CancellationToken ct)
    {
        try
        {
            if (IsInstallerReady(destinationPath, release.Version)) return true;

            await DownloadAsync(release, destinationPath, null, ct).ConfigureAwait(false);
            return IsInstallerReady(destinationPath, release.Version);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Debug($"UpdateChecker: download failed for v{release.Version} — {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// True only when the file at <paramref name="destinationPath"/> is a usable
    /// installer whose sidecar version matches <paramref name="version"/>.
    /// </summary>
    public static bool IsInstallerReady(string destinationPath, string version)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(version)) return false;
            if (!IsUsableInstaller(destinationPath)) return false;

            var versionMetaPath = destinationPath + ".version";
            if (!File.Exists(versionMetaPath)) return false;

            var storedVersion = File.ReadAllText(versionMetaPath).Trim();
            return string.Equals(storedVersion, version, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadDownloadedVersion(string destinationPath)
    {
        try
        {
            if (!IsUsableInstaller(destinationPath)) return null;

            var versionMetaPath = destinationPath + ".version";
            if (!File.Exists(versionMetaPath)) return null;

            var storedVersion = File.ReadAllText(versionMetaPath).Trim();
            return string.IsNullOrWhiteSpace(storedVersion) ? null : storedVersion;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsUsableInstaller(string destinationPath)
    {
        try
        {
            return File.Exists(destinationPath) &&
                   new FileInfo(destinationPath).Length > MinInstallerBytes;
        }
        catch
        {
            return false;
        }
    }

    private async Task PerformDownloadCoreAsync(
        ReleaseInfo release, string destinationPath, CancellationToken ct)
    {
        // Use unique part filenames per download to eliminate file collisions.
        var tempPath = destinationPath + $".{release.Version}.{Guid.NewGuid():N}.part";
        var versionMetaPath = destinationPath + ".version";
        var versionMetaTempPath = versionMetaPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, release.SetupAssetUrl);
            request.Headers.UserAgent.ParseAdd("YouthnicPackingDesk-Updater");
            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var expectedBytes = response.Content.Headers.ContentLength ?? -1L;
            long totalBytes = 0;
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

            await using (var output = new FileStream(
                tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    totalBytes += read;
                }
            }

            if (expectedBytes > 0 && totalBytes != expectedBytes)
            {
                throw new IOException(
                    $"Incomplete installer download: expected {expectedBytes} bytes, got {totalBytes}.");
            }
            if (totalBytes <= MinInstallerBytes)
            {
                throw new IOException(
                    $"Downloaded installer is unexpectedly small ({totalBytes} bytes).");
            }

            // Replace the installer first, then its version marker. If the app stops
            // between the two moves, the old marker forces a safe re-download.
            File.Move(tempPath, destinationPath, overwrite: true);
            await File.WriteAllTextAsync(versionMetaTempPath, release.Version, ct).ConfigureAwait(false);
            File.Move(versionMetaTempPath, versionMetaPath, overwrite: true);
        }
        catch
        {
            TryDeleteQuiet(tempPath);
            TryDeleteQuiet(versionMetaTempPath);
            throw;
        }
    }

    /// <summary>
    /// App-level exit gate used before starting the installer. Wired by
    /// <see cref="App"/> so updates cannot bypass the pending-upload guard.
    /// </summary>
    public static Func<string, Task<bool>>? ExitAuthorizer { get; set; }

    /// <summary>
    /// Launches the downloaded Inno installer only after verifying the file matches
    /// <paramref name="expectedVersion"/> and the app-level exit gate confirms no
    /// VMS uploads are pending or stuck. Returns false when the exit was blocked or
    /// the installer could not be started; the app keeps running.
    /// </summary>
    public static async Task<bool> LaunchInstallerAndExitAsync(
        string setupPath, string reason, string? expectedVersion = null)
    {
        if (expectedVersion is not null && !IsInstallerReady(setupPath, expectedVersion))
        {
            AppLog.Warn(
                $"UpdateChecker: installer launch blocked — '{setupPath}' " +
                $"is not a verified v{expectedVersion} installer");
            return false;
        }

        if (ExitAuthorizer is not null)
        {
            bool authorized;
            try
            {
                authorized = await ExitAuthorizer(reason).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                AppLog.Error("UpdateChecker: exit authorization failed", ex);
                authorized = false;
            }

            if (!authorized)
            {
                AppLog.Warn($"UpdateChecker: installer launch blocked by upload safety gate ({reason})");
                return false;
            }
        }

        AppLog.Info("UpdateChecker: launching downloaded installer — " + setupPath);
        try
        {
            Process.Start(new ProcessStartInfo(setupPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error("UpdateChecker: failed to launch setup", ex);
            System.Windows.MessageBox.Show(
                $"Could not launch installer '{setupPath}':\n{ex.Message}\n\nPlease try launching it manually.",
                "Update Failed to Launch",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
            return false; // Keep running so packing operations are not interrupted if launch fails
        }

        System.Windows.Application.Current.Shutdown();
        Environment.Exit(0);
        return true;
    }

    /// <summary>Directory path where downloaded installer updates are stored.</summary>
    public static string UpdatesDir =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Youthnic", "PackingDesk", "updates");

    /// <summary>Returns the current assembly version as a major.minor.build string.</summary>
    public static string CurrentVersion()
    {
        var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    /// <summary>True when <paramref name="candidate"/> is strictly newer than
    /// <paramref name="current"/> on major.minor.patch (pre-release/build suffixes ignored).</summary>
    public static bool IsNewerVersion(string current, string candidate)
    {
        if (!TryParseVersion(current, out var c) || !TryParseVersion(candidate, out var n)) return false;
        return n > c;
    }

    private async Task<ReleaseInfo?> FetchLatestAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync(LatestReleaseUri, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            AppLog.Debug($"UpdateChecker: GitHub API returned {(int)response.StatusCode}");
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var dto = await JsonSerializer.DeserializeAsync<GithubReleaseDto>(stream, JsonOptions, ct).ConfigureAwait(false);
        if (dto is null || string.IsNullOrWhiteSpace(dto.TagName)) return null;

        var version = dto.TagName.Trim().TrimStart('v', 'V');
        var asset = dto.Assets?.FirstOrDefault(a =>
            string.Equals(a.Name, SetupAssetName, StringComparison.OrdinalIgnoreCase));
        if (asset is null || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
        {
            AppLog.Debug($"UpdateChecker: latest release {dto.TagName} has no {SetupAssetName} asset");
            return null;
        }

        return new ReleaseInfo(
            Version: version,
            Name: dto.Name ?? dto.TagName,
            Notes: dto.Body ?? string.Empty,
            SetupAssetUrl: asset.BrowserDownloadUrl);
    }

    private static bool TryParseVersion(string raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var s = raw.Trim().TrimStart('v', 'V');
        var dash = s.IndexOf('-');
        if (dash >= 0) s = s[..dash]; // drop pre-release suffix
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus]; // drop build metadata

        if (!Version.TryParse(s, out var parsed)) return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0));
        return true;
    }

    private static void TryDeleteQuiet(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    /// <inheritdoc/>
    public void Dispose() => _http.Dispose();

    private sealed class GithubReleaseDto
    {
        [System.Text.Json.Serialization.JsonPropertyName("tag_name")]
        public string? TagName { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string? Name { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("body")]
        public string? Body { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("assets")]
        public GithubAssetDto[]? Assets { get; set; }
    }

    private sealed class GithubAssetDto
    {
        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string? Name { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; set; }
    }
}

/// <summary>A newer release discovered on GitHub.</summary>
public sealed record ReleaseInfo(
    string Version,
    string Name,
    string Notes,
    string SetupAssetUrl);
