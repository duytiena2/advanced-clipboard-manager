using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ClipboardManager.App.Platform;
using ClipboardManager.App.UI;
using ClipboardManager.Core.Models;
using ClipboardManager.Core.Services;
using Microsoft.Win32;
using WpfClipboard = System.Windows.Clipboard;

namespace ClipboardManager.App;

public partial class App : Application
{
    private Mutex? _mutex;
    private string _dataFolder = "";
    private string _settingsPath = "";
    private ClipboardService? _svc;
    private WindowsClipboardMonitor? _monitor;
    private WindowsHotkeyService? _hotkeys;
    private WindowsClipboardWriter? _writer;
    private WindowsPasteSimulator? _paste;
    private TrayIcon? _tray;
    private QuickPasteWindow? _palette;
    private DispatcherTimer? _cleanupTimer;
    private DispatcherTimer? _secretWipeTimer;
    private PasteStackController? _pasteStack;

    // Most recent sensitive capture/paste: when it expires we also wipe it from the OS clipboard if it is still there.
    private readonly object _secretGate = new();
    private string? _pendingSecretHash;
    private DateTimeOffset? _pendingSecretExpiry;

    private EventWaitHandle? _showWindowEvent;
    private RegisteredWaitHandle? _showWindowWaitHandle;
    private readonly CancellationTokenSource _shutdownCts = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        // Software rendering avoids WPF Direct3D9 surface-loss white-screen stalls on boot/Modern Standby wake.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        base.OnStartup(e);

        const string ShowEventName = @"Local\AdvancedClipboardManager.ShowWindowEvent";
        _mutex = new Mutex(initiallyOwned: true, @"Local\AdvancedClipboardManager.SingleInstance", out bool isFirst);
        if (!isFirst)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ShowEventName);
                evt.Set();
            }
            catch { }
            Shutdown();
            return;
        }

        try
        {
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _showWindowWaitHandle = ThreadPool.RegisterWaitForSingleObject(_showWindowEvent, (_, _) =>
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                {
                    if (_svc is not null) GetOrCreatePalette().ShowPalette();
                }));
            }, null, -1, false);
        }
        catch (Exception ex)
        {
            Log(ex);
        }

        _dataFolder = PackageInfo.DataFolder;
        _settingsPath = Path.Combine(_dataFolder, "settings.json");
        Directory.CreateDirectory(_dataFolder);

        DispatcherUnhandledException += (_, a) => { Log(a.Exception); a.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log(a.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, a) => { Log(a.Exception); a.SetObserved(); };

        var settings = AppSettings.Load(_settingsPath);
        if (!File.Exists(_settingsPath)) settings.Save(_settingsPath);
        LocalizationService.SetLanguage(settings.Language);

        try
        {
            _svc = new ClipboardService(_dataFolder, settings, protector: new DpapiProtector());
        }
        catch (Exception ex)
        {
            Log(ex);
            MessageBox.Show("Could not open the clipboard database:\n\n" + ex.Message, "Clipboard Manager",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        _writer = new WindowsClipboardWriter();
        _paste = new WindowsPasteSimulator();

        _monitor = new WindowsClipboardMonitor();
        _monitor.ContentCaptured += (_, content) => Task.Run(() => OnCaptured(content));
        _monitor.Start();

        _tray = new TrayIcon(settings.QuickPasteHotkey, paused: !settings.CaptureEnabled, startWithWindows: SafeIsStartupEnabled());
        _tray.OpenRequested += () => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => GetOrCreatePalette().ShowPalette()));
        _tray.PasswordGeneratorRequested += () => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => ShowPasswordGenerator(canPaste: false)));
        _tray.PauseToggled += paused =>
        {
            _svc.Settings.CaptureEnabled = !paused;
            _svc.Settings.Save(_settingsPath);
        };
        _tray.ClearRequested += () =>
        {
            var answer = MessageBox.Show(
                LocalizationService.Get("Dialog_ClearHistoryConfirm"),
                LocalizationService.Get("Dialog_ClearHistoryTitle"),
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            if (answer == MessageBoxResult.OK) _svc.ClearHistory();
        };
        _tray.StartupToggled += async enabled =>
        {
            try
            {
                bool actual = await StartupRegistration.SetEnabledAsync(enabled);
                if (actual != enabled)
                {
                    _tray.SetStartupChecked(actual);
                    _tray.ShowBalloon("Start with Windows",
                        "Windows blocked this. Turn the app on in Settings > Apps > Startup.", warning: true);
                }
            }
            catch (Exception ex)
            {
                Log(ex);
                _tray.SetStartupChecked(SafeIsStartupEnabled());
                _tray.ShowBalloon("Start with Windows", "Could not change the setting: " + ex.Message, warning: true);
            }
        };
        _pasteStack = new PasteStackController(_svc, _writer);
        _pasteStack.StatusChanged += status => _tray.SetPasteStackStatus(status);
        _pasteStack.Notify += (message, warning) => _tray.ShowBalloon("Paste stack", message, warning);
        _pasteStack.StateChanged += state => _palette?.UpdatePasteStackState(state);
        _tray.StopPasteStackRequested += () => _pasteStack.Stop("Paste stack stopped.");
        // Raised on the UI thread for copies made in other apps (our own writes are skipped by the monitor).
        _monitor.ContentCaptured += (_, _) => _pasteStack.OnExternalClipboardChange();

        _tray.OpenDataFolderRequested += () => OpenShell(_dataFolder);
        _tray.OpenSettingsRequested += () => OpenShell(_settingsPath);
        _tray.OpenSettingsWindowRequested += ShowSettings;
        _tray.CheckForUpdatesRequested += () => RunUpdateCheck(silent: false);
        _tray.ExitRequested += () => Shutdown();

        _hotkeys = new WindowsHotkeyService();
        bool regOk = _hotkeys.Register(settings.QuickPasteHotkey,
            () => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => GetOrCreatePalette().TogglePalette())));
        if (!regOk)
        {
            _tray.ShowBalloon("Shortcut unavailable",
                $"{settings.QuickPasteHotkey} is already used by another app. Pick another one in Settings (tray menu), " +
                "or click the tray icon to open Quick Paste.", warning: true);
        }
        else if (!StartupRegistration.LaunchedAtStartup(e.Args))
        {
            // Show after the WPF dispatcher loop starts rather than mid-OnStartup.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => GetOrCreatePalette().ShowPalette()));
        }

        // First-launch welcome notification informing the user about the hotkey and tray icon
        if (!settings.WelcomeShown)
        {
            settings.WelcomeShown = true;
            try { settings.Save(_settingsPath); } catch { }
            Task.Delay(1200).ContinueWith(_ => Dispatcher.BeginInvoke(new Action(() =>
            {
                _tray?.ShowBalloon(
                    LocalizationService.Get("Welcome_Title"),
                    LocalizationService.Get("Welcome_Message", settings.QuickPasteHotkey),
                    warning: false,
                    onClick: () => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => GetOrCreatePalette().ShowPalette()))
                );
            })));
        }

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        if (!_svc.FullTextSearchEnabled) Log(new InvalidOperationException("FTS5 not available in the loaded SQLite library; using LIKE search."));

        _cleanupTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _cleanupTimer.Tick += (_, _) => RunCleanup();
        _cleanupTimer.Start();
        RunCleanup();

        // Images copied before OCR was available (or while it was off) get their text in the background.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_svc is not null) StartOcr(_svc.ImagesWithoutOcr(200));
        }));

        // Background update check is strictly opt-in for non-packaged builds (MSIX is updated by Microsoft Store).
        if (!PackageInfo.IsPackaged && settings.CheckForUpdatesAutomatically)
        {
            Task.Delay(TimeSpan.FromSeconds(5), _shutdownCts.Token).ContinueWith(t =>
            {
                if (!t.IsCanceled) Dispatcher.BeginInvoke(new Action(() => RunUpdateCheck(silent: true)));
            }, TaskScheduler.Default);
        }
    }

    private void OnCaptured(CapturedContent content)
    {
        if (_svc is null) return;
        try
        {
            var (outcome, item) = _svc.Capture(content);
            if ((outcome == CaptureOutcome.Stored || (outcome == CaptureOutcome.Duplicate && string.IsNullOrEmpty(item?.OcrText)))
                && item is { Kind: ContentKind.Image })
            {
                StartOcr(new[] { item });
            }
            if (item is { IsSensitive: true } && (outcome is CaptureOutcome.Stored or CaptureOutcome.Duplicate))
            {
                TrackPendingSecret(item.ContentHash, item.ExpiresAt);
            }
        }
        catch (Exception ex)
        {
            Log(ex);
        }
    }

    private void TrackPendingSecret(string hash, DateTimeOffset? expiresAt)
    {
        var effectiveExpiry = expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(5);
        lock (_secretGate)
        {
            _pendingSecretHash = hash;
            _pendingSecretExpiry = effectiveExpiry;
        }
        var delay = effectiveExpiry - DateTimeOffset.UtcNow;
        if (delay < TimeSpan.FromMilliseconds(250)) delay = TimeSpan.FromMilliseconds(250);
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _secretWipeTimer?.Stop();
            _secretWipeTimer = new DispatcherTimer { Interval = delay };
            _secretWipeTimer.Tick += (_, _) =>
            {
                _secretWipeTimer?.Stop();
                WipeExpiredSecretFromClipboard();
            };
            _secretWipeTimer.Start();
        }));
    }

    private QuickPasteWindow GetOrCreatePalette()
    {
        if (_palette is not null)
        {
            if (!_palette.IsVisible && _palette.HasBeenShown && !_palette.HasRendered)
            {
                RecyclePalette();
            }
            else
            {
                return _palette;
            }
        }

        var palette = new QuickPasteWindow(_svc!, _writer!, _paste!);
        palette.SensitivePasted += TrackPendingSecret;
        palette.PasteStackRequested += items => _pasteStack?.Start(items);
        palette.StopPasteStackRequested += () => _pasteStack?.Stop("Paste stack stopped.");
        palette.OpenSettingsRequested += ShowSettings;
        palette.OpenPasswordGeneratorRequested += ShowPasswordGenerator;
        palette.FirstHideRequested += () =>
        {
            if (_svc is not null && !_svc.Settings.CloseTipShown)
            {
                _svc.Settings.CloseTipShown = true;
                try { _svc.Settings.Save(_settingsPath); } catch { }
                _tray?.ShowBalloon(
                    LocalizationService.Get("CloseTip_Title"),
                    LocalizationService.Get("CloseTip_Message", _svc.Settings.QuickPasteHotkey),
                    warning: false,
                    onClick: () => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => GetOrCreatePalette().ShowPalette()))
                );
            }
        };
        palette.Closed += (_, _) =>
        {
            if (ReferenceEquals(_palette, palette)) _palette = null;
        };

        if (_pasteStack is { IsActive: true })
        {
            palette.UpdatePasteStackState(_pasteStack.CurrentState);
        }

        _palette = palette;
        return palette;
    }

    private void RecyclePalette()
    {
        if (_palette is null || _palette.IsVisible) return;
        var old = _palette;
        _palette = null;
        old.CloseForRecycle();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(HandleEnvironmentReset));
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(HandleEnvironmentReset));
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(HandleEnvironmentReset));
        }
    }

    private void HandleEnvironmentReset()
    {
        if (_palette is null) return;
        if (!_palette.IsVisible)
        {
            RecyclePalette();
        }
        else
        {
            _palette.RefreshBackdropAndVisual();
        }
    }

    private SettingsWindow? _settingsWindow;
    private PasswordGeneratorWindow? _passwordGeneratorWindow;

    private void ShowPasswordGenerator(bool canPaste)
    {
        if (_svc is null || _writer is null || _paste is null) return;
        if (_passwordGeneratorWindow is not null)
        {
            _passwordGeneratorWindow.Activate();
            return;
        }

        _passwordGeneratorWindow = new PasswordGeneratorWindow(
            _svc, _writer, _paste, _settingsPath, canPaste, TrackPendingSecret);
        _passwordGeneratorWindow.Closed += (_, _) => _passwordGeneratorWindow = null;
        _passwordGeneratorWindow.Show();
        _passwordGeneratorWindow.Activate();
    }

    private void ShowSettings()
    {
        if (_svc is null) return;
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }
        var ocr = GetOrCreateOcrEngine();
        _settingsWindow = new SettingsWindow(_svc, _settingsPath, ocr.Language);
        _settingsWindow.Saved += OnSettingsSaved;
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    /// <summary>Applies what can't just be read from the shared settings object: the global shortcut and tray state.</summary>
    private void OnSettingsSaved(string oldHotkey)
    {
        if (_svc is null || _tray is null) return;
        var s = _svc.Settings;
        _palette?.ApplyTransparency(s.EnableTransparency, s.TransparencyOpacity);
        _palette?.ApplyLocalization();
        _tray.ApplyLocalization();
        _tray.SetPaused(!s.CaptureEnabled);
        if (!string.Equals(oldHotkey, s.QuickPasteHotkey, StringComparison.OrdinalIgnoreCase))
        {
            _hotkeys?.Dispose();
            _hotkeys = new WindowsHotkeyService();
            if (_hotkeys.Register(s.QuickPasteHotkey,
                () => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => GetOrCreatePalette().TogglePalette()))))
            {
                _tray.SetHotkey(s.QuickPasteHotkey);
                _tray.ShowBalloon("Shortcut changed", $"Press {s.QuickPasteHotkey} to open Quick Paste.");
            }
            else
            {
                // Keep the old one working rather than leaving the user with no shortcut.
                _hotkeys.Register(oldHotkey,
                    () => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => GetOrCreatePalette().TogglePalette())));
                s.QuickPasteHotkey = oldHotkey;
                try { s.Save(_settingsPath); } catch (IOException) { }
                _tray.ShowBalloon("Shortcut unavailable", $"Another app already uses that shortcut; {oldHotkey} still works.", warning: true);
            }
        }
        StartOcr(_svc.ImagesWithoutOcr(200)); // in case OCR was just turned on
    }

    private WindowsOcrEngine GetOrCreateOcrEngine()
    {
        lock (_ocrGate)
        {
            return _ocr ??= new WindowsOcrEngine();
        }
    }

    private WindowsBarcodeScanner GetOrCreateBarcodeScanner()
    {
        lock (_ocrGate)
        {
            return _barcodeScanner ??= new WindowsBarcodeScanner();
        }
    }

    /// <summary>Recognizes text and scans barcodes/QR codes in images in the background (one batch at a time) so they become searchable.</summary>
    internal void StartOcr(System.Collections.Generic.IReadOnlyList<ClipboardItem> images)
    {
        if (_svc is null || !_svc.Settings.OcrEnabled || images.Count == 0) return;
        var svc = _svc;
        var ct = _shutdownCts.Token;
        lock (_ocrGate) // called from capture threads and the UI thread
        {
            _ocrQueue = _ocrQueue.ContinueWith(async _ =>
            {
                try
                {
                    var engine = GetOrCreateOcrEngine();
                    var scanner = GetOrCreateBarcodeScanner();
                    if (!engine.IsAvailable && !scanner.IsAvailable) return;
                    await svc.RunOcrAsync(engine, images, scanner, ct);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (Exception ex) { Log(ex); }
            }, TaskScheduler.Default).Unwrap();
        }
    }

    private readonly object _ocrGate = new();
    private WindowsOcrEngine? _ocr;
    private WindowsBarcodeScanner? _barcodeScanner;
    private Task _ocrQueue = Task.CompletedTask;

    private void RunCleanup()
    {
        if (_svc is null) return;
        try
        {
            _svc.CleanupExpired();
            WipeExpiredSecretFromClipboard();
        }
        catch (Exception ex)
        {
            Log(ex);
        }
    }

    private void WipeExpiredSecretFromClipboard(bool force = false)
    {
        string? hash;
        lock (_secretGate)
        {
            if (_pendingSecretHash is null || _pendingSecretExpiry is null) return;
            if (!force && DateTimeOffset.UtcNow < _pendingSecretExpiry.Value) return;
            hash = _pendingSecretHash;
            _pendingSecretHash = null;
            _pendingSecretExpiry = null;
        }
        try
        {
            if (!WpfClipboard.ContainsText()) return;
            var current = WpfClipboard.GetText();
            if (_svc?.HashText(current) == hash) WpfClipboard.Clear();
        }
        catch (COMException) { /* clipboard busy; skip this round */ }
    }

    private static bool SafeIsStartupEnabled()
    {
        try { return StartupRegistration.IsEnabled(); }
        catch (Exception) { return false; }
    }

    private static void OpenShell(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log(ex); }
    }

    private async void RunUpdateCheck(bool silent)
    {
        if (_tray is null) return;
        try
        {
            if (!silent) _tray.ShowBalloon("Clipboard Manager", "Checking for updates…");
            var update = await UpdateChecker.CheckForUpdateAsync().ConfigureAwait(true);
            if (update is not null)
            {
                _tray.SetUpdateAvailable(update.TagName, () => ApplyUpdate(update));
                _tray.ShowBalloon("Update available",
                    $"Version {update.TagName} is available! Click to update now.",
                    onClick: () => ApplyUpdate(update));
            }
            else if (!silent)
            {
                _tray.ShowBalloon("Clipboard Manager",
                    $"You are up to date! Version {UpdateChecker.CurrentVersionString} is the latest version.");
            }
        }
        catch (Exception ex)
        {
            Log(ex);
            if (!silent)
            {
                _tray.ShowBalloon("Check for updates", "Could not check for updates. Please try again later.", warning: true);
            }
        }
    }

    private async void ApplyUpdate(UpdateInfo update)
    {
        if (_tray is null) return;

        if (string.IsNullOrWhiteSpace(update.DownloadUrl) || string.IsNullOrWhiteSpace(update.Sha256SumsUrl))
        {
            if (UpdateChecker.IsAllowedReleaseUrl(update.ReleaseUrl)) OpenShell(update.ReleaseUrl);
            return;
        }

        var result = MessageBox.Show(
            $"A new version of Advanced Clipboard Manager ({update.TagName}) is available.\n\n" +
            "Would you like to download, verify (SHA-256), and install it now?\nThe app will restart automatically after updating.",
            "Update Available",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);

        if (result != MessageBoxResult.Yes) return;

        _tray.ShowBalloon("Updating Clipboard Manager", $"Downloading & verifying version {update.TagName}…");

        var download = await Task.Run(() => UpdateChecker.DownloadAndVerifyInstallerAsync(update));
        if (!download.HashVerified || string.IsNullOrEmpty(download.FilePath) || !File.Exists(download.FilePath))
        {
            _tray.ShowBalloon("Update verification failed",
                $"{download.Error ?? "Could not verify the installer."} Opening the GitHub release page instead.", warning: true);
            if (UpdateChecker.IsAllowedReleaseUrl(update.ReleaseUrl)) OpenShell(update.ReleaseUrl);
            return;
        }

        try
        {
            var installerProcess = Process.Start(new ProcessStartInfo
            {
                FileName = download.FilePath,
                Arguments = "/SILENT /CLOSEAPPLICATIONS",
                UseShellExecute = true
            });

            // Even if the installer script has 'skipifsilent', launch a detached watchdog
            // that monitors the installer PID and ensures ClipboardManager restarts once finished.
            var appExePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(appExePath) || !File.Exists(appExePath))
            {
                appExePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "Advanced Clipboard Manager", "ClipboardManager.exe");
            }

            if (installerProcess is not null && !string.IsNullOrEmpty(appExePath) &&
                appExePath.IndexOfAny(new[] { '"', '&', '|', '^', '%', '<', '>', '\r', '\n' }) < 0)
            {
                var watcherCmd = $"/c \"timeout /t 2 /nobreak >nul & :loop & tasklist /fi \"PID eq {installerProcess.Id}\" 2>nul | find \"{installerProcess.Id}\" >nul && (timeout /t 1 /nobreak >nul & goto loop) & timeout /t 1 /nobreak >nul & start \"\" \"{appExePath}\"\"";
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = watcherCmd,
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                }
                catch (Exception wEx)
                {
                    Log(wEx);
                }
            }

            Dispatcher.Invoke(Shutdown);
        }
        catch (Exception ex)
        {
            Log(ex);
            _tray.ShowBalloon("Update failed", "Could not start the installer. Opening release page in browser…", warning: true);
            if (UpdateChecker.IsAllowedReleaseUrl(update.ReleaseUrl)) OpenShell(update.ReleaseUrl);
        }
    }

    private static readonly object LogGate = new();
    private const long MaxLogBytes = 1024 * 1024; // 1 MB rotation cap

    internal static void Log(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            var folder = PackageInfo.DataFolder;
            Directory.CreateDirectory(folder);
            var logPath = Path.Combine(folder, "error.log");
            lock (LogGate)
            {
                if (File.Exists(logPath) && new FileInfo(logPath).Length >= MaxLogBytes)
                {
                    var archive = Path.Combine(folder, "error.log.1");
                    File.Move(logPath, archive, overwrite: true);
                }
                File.AppendAllText(logPath, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _cleanupTimer?.Stop();
        _secretWipeTimer?.Stop();
        WipeExpiredSecretFromClipboard(force: true);
        _shutdownCts.Cancel();
        try { _ocrQueue.Wait(TimeSpan.FromSeconds(2)); } catch { /* cancelled or timed out */ }
        _pasteStack?.Dispose();
        _hotkeys?.Dispose();
        _monitor?.Dispose();
        _tray?.Dispose();
        _palette?.CloseForRecycle();
        _svc?.Dispose();
        _showWindowWaitHandle?.Unregister(null);
        _showWindowEvent?.Dispose();
        _shutdownCts.Dispose();
        try { _mutex?.ReleaseMutex(); } catch (ApplicationException) { }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
