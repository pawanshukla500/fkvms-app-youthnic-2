using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Youthnic.Desktop.Services;
using Youthnic.Desktop.Views;

namespace Youthnic.Desktop;

public partial class App : Application
{
    private static Mutex? _instanceMutex;
    private static IntPtr _jobHandle = IntPtr.Zero;
    private static PackingWindow? _activePackingWindow;
    private static bool _dispatcherErrorDialogOpen;

    protected override void OnStartup(StartupEventArgs e)
    {
        const string mutexName = "Global\\YouthnicPackingDesk_SingleInstance_Mutex";
        _instanceMutex = new Mutex(true, mutexName, out var isOnlyInstance);
        if (!isOnlyInstance)
        {
            // Another instance of Youthnic Packing Desk is already running
            NativeMethods.BringExistingInstanceToFront();
            Shutdown(0);
            Environment.Exit(0);
            return;
        }

        // Enable Windows Job Object limit to ensure all child processes (WebView2, etc.)
        // terminate immediately when the main process exits.
        EnableKillOnJobClose();

        // A desk may only be closed after a live VMS probe proves zero pending
        // and zero errored uploads. UpdateChecker calls this same gate so the
        // update/install path can never bypass it.
        UpdateChecker.ExitAuthorizer = AuthorizeExternalExitAsync;

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        SystemEvents.SessionEnding += OnSessionEnding;

        TryRegisterApplicationRestart();

        base.OnStartup(e);
    }

    /// <summary>
    /// Registers the currently active packing desk so app-level exits (updates,
    /// Windows logoff/shutdown) go through the same upload-safety policy as the
    /// window's Close button and title-bar X.
    /// </summary>
    public static void RegisterPackingWindow(PackingWindow window)
    {
        _activePackingWindow = window;
    }

    public static void UnregisterPackingWindow(PackingWindow window)
    {
        if (ReferenceEquals(_activePackingWindow, window))
        {
            _activePackingWindow = null;
        }
    }

    public static bool HasActivePackingWindow => _activePackingWindow is not null;

    public static void ActivatePackingWindow()
    {
        var window = _activePackingWindow;
        if (window is null) return;

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Maximized;
        }

        window.Show();
        window.Activate();
    }

    public static Task<bool> AuthorizeExternalExitAsync(string reason)
    {
        var window = _activePackingWindow;
        return window is null
            ? Task.FromResult(true)
            : window.TryAuthorizeExternalExitAsync(reason);
    }

    public static void RevokeExternalExitApproval()
    {
        _activePackingWindow?.RevokeExitApproval();
    }

    private static void OnSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        var window = _activePackingWindow;
        if (window is null) return;

        var decision = window.EvaluateLastKnownForShutdown();
        if (decision.IsAllowed) return;

        // Ask Windows to keep the session alive. This is also the only safe
        // option when the last DOM probe is stale: unknown is not "clean".
        e.Cancel = true;
        AppLog.Warn(
            $"Windows session ending blocked: reason={decision.Reason}, " +
            $"pending={decision.PendingCount}, errors={decision.ErrorCount}, " +
            $"logoff={e.Reason} — keeping desk open to protect video uploads.");
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("App: unhandled UI exception", e.Exception);

        if (e.Exception is OutOfMemoryException)
        {
            // Let Windows Error Reporting/application recovery restart the app
            // rather than continuing in a corrupt memory state.
            return;
        }

        e.Handled = true;

        if (_dispatcherErrorDialogOpen) return;
        _dispatcherErrorDialogOpen = true;
        try
        {
            MessageBox.Show(
                "An unexpected error was recovered. The packing desk is still running and " +
                "VMS uploads are protected. If the screen looks wrong, use Restart Session.",
                "Youthnic Packing Desk — recovered",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            _dispatcherErrorDialogOpen = false;
        }
    }

    private static void OnAppDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        AppLog.Error(
            "App: fatal unhandled exception — " +
            (e.ExceptionObject as Exception)?.ToString());
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Error("App: unobserved background task exception", e.Exception);
        e.SetObserved();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            SystemEvents.SessionEnding -= OnSessionEnding;
            DispatcherUnhandledException -= OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException -= OnAppDomainUnhandledException;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
            UpdateChecker.ExitAuthorizer = null;
        }
        catch { }

        try
        {
            _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
        }
        catch { }

        base.OnExit(e);
        Environment.Exit(0);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string? commandLine, int flags);

    private static void TryRegisterApplicationRestart()
    {
        try
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;

            // Ask Windows Error Reporting/Restart Manager to relaunch the desk
            // after a native crash or hang. Normal operator exits never trigger it.
            var hr = RegisterApplicationRestart(null, 0);
            if (hr != 0)
            {
                AppLog.Debug($"App: RegisterApplicationRestart returned 0x{hr:X8}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"App: application recovery registration skipped: {ex.Message}");
        }
    }

    private static void EnableKillOnJobClose()
    {
        try
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;

            _jobHandle = CreateJobObject(IntPtr.Zero, null);
            if (_jobHandle == IntPtr.Zero) return;

            var info = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            };
            var extendedInfo = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = info
            };

            int length = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            IntPtr extendedInfoPtr = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(extendedInfo, extendedInfoPtr, false);
                if (SetInformationJobObject(_jobHandle, JobObjectInfoType.ExtendedLimitInformation, extendedInfoPtr, (uint)length))
                {
                    AssignProcessToJobObject(_jobHandle, Process.GetCurrentProcess().Handle);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(extendedInfoPtr);
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"App: JobObject init skipped: {ex.Message}");
        }
    }

    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    private enum JobObjectInfoType
    {
        ExtendedLimitInformation = 9
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryLimit;
        public UIntPtr PeakJobMemoryLimit;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, JobObjectInfoType infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private const int SW_RESTORE = 9;

        public static void BringExistingInstanceToFront()
        {
            try
            {
                var current = Process.GetCurrentProcess();
                var other = Process.GetProcessesByName(current.ProcessName)
                    .FirstOrDefault(p => p.Id != current.Id && p.MainWindowHandle != IntPtr.Zero);
                if (other != null)
                {
                    ShowWindow(other.MainWindowHandle, SW_RESTORE);
                    SetForegroundWindow(other.MainWindowHandle);
                }
            }
            catch { }
        }
    }
}
