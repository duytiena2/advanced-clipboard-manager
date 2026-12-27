using System;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using ClipboardManager.Core.Services;
using ClipboardManager.Mac.Platform;
using ClipboardManager.Mac.Views;

namespace ClipboardManager.Mac;

public partial class App : Application
{
    private MainWindow? _mainWindow;
    private FileStream? _instanceLock;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var dataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Application Support", "ClipboardManager");
            Directory.CreateDirectory(dataFolder);

            // Prevent multiple competing instances from locking SQLite and conflicting over global hotkeys.
            if (!TryAcquireSingleInstanceLock(dataFolder))
            {
                desktop.Shutdown();
                return;
            }

            _mainWindow = new MainWindow();
            desktop.MainWindow = _mainWindow;
            desktop.Exit += (_, _) =>
            {
                _mainWindow?.ShutdownCleanup();
                ReleaseSingleInstanceLock();
            };

            var menu = new NativeMenu();

            var openItem = new NativeMenuItem("Quick Paste");
            openItem.Click += (_, _) => _mainWindow.ToggleWindow();

            var passGenItem = new NativeMenuItem(LocalizationService.Get("Tray_PasswordGenerator"));
            passGenItem.Click += (_, _) => _mainWindow.ShowPasswordGenerator(canPaste: false);

            var stackItem = new NativeMenuItem("Paste Stack: (Inactive)");
            stackItem.IsVisible = false;
            stackItem.Click += (_, _) => _mainWindow.PasteStack.Advance();

            var startupItem = new NativeMenuItem("Launch at Login")
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = MacStartupRegistration.IsEnabled()
            };
            startupItem.Click += (_, _) =>
            {
                bool newState = !startupItem.IsChecked;
                if (MacStartupRegistration.SetEnabled(newState))
                {
                    startupItem.IsChecked = newState;
                }
            };

            var settingsItem = new NativeMenuItem("Settings…");
            settingsItem.Click += (_, _) => _mainWindow.ShowSettings();

            var updateItem = new NativeMenuItem("Check for Updates…");
            updateItem.Click += async (_, _) =>
            {
                var update = await MacUpdateChecker.CheckForUpdateAsync();
                if (update is not null)
                {
                    MacUpdateChecker.OpenReleaseUrl(update.ReleaseUrl);
                }
                else
                {
                    MacUpdateChecker.OpenReleaseUrl("https://github.com/duytiena2/advanced-clipboard-manager/releases");
                }
            };

            var clearItem = new NativeMenuItem("Clear History (Keep Pinned)");
            clearItem.Click += (_, _) => _mainWindow.ClearHistory();

            var folderItem = new NativeMenuItem("Open Data Folder…");
            folderItem.Click += (_, _) =>
            {
                try
                {
                    if (OperatingSystem.IsMacOS())
                    {
                        var psi = new ProcessStartInfo("open") { UseShellExecute = false };
                        psi.ArgumentList.Add("--");
                        psi.ArgumentList.Add(dataFolder);
                        Process.Start(psi);
                    }
                    else
                    {
                        Process.Start(new ProcessStartInfo(dataFolder) { UseShellExecute = true });
                    }
                }
                catch { }
            };

            var quitItem = new NativeMenuItem("Quit");
            quitItem.Click += (_, _) => desktop.Shutdown();

            menu.Items.Add(openItem);
            menu.Items.Add(passGenItem);
            menu.Items.Add(stackItem);
            menu.Items.Add(startupItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(settingsItem);
            menu.Items.Add(updateItem);
            menu.Items.Add(clearItem);
            menu.Items.Add(folderItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(quitItem);

            var trayIcon = new TrayIcon
            {
                ToolTipText = "Advanced Clipboard Manager",
                IsVisible = true,
                Menu = menu
            };
            trayIcon.Clicked += (_, _) => _mainWindow.ToggleWindow();

            _mainWindow.PasteStack.StatusChanged += status =>
            {
                if (status is not null)
                {
                    stackItem.Header = status;
                    stackItem.IsVisible = true;
                    trayIcon.ToolTipText = status;
                }
                else
                {
                    stackItem.IsVisible = false;
                    trayIcon.ToolTipText = "Advanced Clipboard Manager";
                }
            };

            var trayIcons = new TrayIcons { trayIcon };
            TrayIcon.SetIcons(this, trayIcons);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private bool TryAcquireSingleInstanceLock(string dataFolder)
    {
        try
        {
            var lockPath = Path.Combine(dataFolder, ".instance.lock");
            _instanceLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private void ReleaseSingleInstanceLock()
    {
        try { _instanceLock?.Dispose(); } catch { }
        _instanceLock = null;
    }
}
