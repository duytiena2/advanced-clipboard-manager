using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Threading;
using ClipboardManager.Core.Classification;
using ClipboardManager.Core.Models;
using ClipboardManager.Core.Platform;
using ClipboardManager.Core.Services;
using ClipboardManager.Mac.Platform;
using ClipboardManager.Mac.UI;

namespace ClipboardManager.Mac.Views;

public partial class MainWindow : Window
{
    private readonly ClipboardService? _svc;
    private readonly MacDataProtector? _protector;
    private readonly MacClipboardMonitor _monitor;
    private readonly MacClipboardWriter _writer;
    private readonly MacPasteSimulator _paste;
    private readonly MacHotkeyService _hotkeys;
    private readonly IOcrEngine _ocrEngine;
    private readonly IBarcodeScanner _barcodeScanner;
    private readonly MacPasteStackController _pasteStack;
    private readonly object _ocrGate = new();
    private readonly object _secretGate = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly HashSet<long> _revealedIds = new();
    private Task _ocrQueue = Task.CompletedTask;
    private readonly DispatcherTimer _cleanupTimer;
    private DispatcherTimer? _secretWipeTimer;
    private readonly string _settingsPath;
    private SettingsWindow? _settingsWindow;
    private PasswordGeneratorWindow? _passwordGeneratorWindow;

    private string? _pendingSecretHash;
    private DateTimeOffset? _pendingSecretExpiry;

    internal MacPasteStackController PasteStack => _pasteStack;

    public MainWindow()
    {
        InitializeComponent();

        var dataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "ClipboardManager");
        Directory.CreateDirectory(dataFolder);

        _settingsPath = Path.Combine(dataFolder, "settings.json");
        var settings = AppSettings.Load(_settingsPath);
        if (!File.Exists(_settingsPath)) settings.Save(_settingsPath);

        LocalizationService.SetLanguage(settings.Language);

        _protector = new MacDataProtector(dataFolder);
        _svc = new ClipboardService(dataFolder, settings, protector: _protector);

        _writer = new MacClipboardWriter();
        _paste = new MacPasteSimulator();
        _ocrEngine = new MacOcrEngine();
        _barcodeScanner = new MacBarcodeScanner();
        _pasteStack = new MacPasteStackController(_svc, _writer);

        _monitor = new MacClipboardMonitor();
        _monitor.ContentCaptured += (_, content) =>
        {
            if (_pasteStack.IsActive) _pasteStack.Stop();
            _ = Task.Run(() => OnCaptured(content));
        };
        _monitor.Start();

        _hotkeys = new MacHotkeyService();
        _hotkeys.Register(settings.QuickPasteHotkey, () => Dispatcher.UIThread.Post(ToggleWindow));

        _cleanupTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _cleanupTimer.Tick += (_, _) => RunCleanup();
        _cleanupTimer.Start();

        SearchBox.KeyUp += OnSearchKeyUp;
        ItemsList.SelectionChanged += (_, _) => UpdatePreview();
        ItemsList.DoubleTapped += (_, _) => PasteSelected(plainTextOnly: false);
        PasswordGenButton.Click += (_, _) => ShowPasswordGenerator(canPaste: true);
        KeyDown += OnWindowKeyDown;

        RefreshList();
        StartOcr(_svc.ImagesWithoutOcr(200));

        // Update check is strictly opt-in (off by default to keep the app offline).
        if (settings.CheckForUpdatesAutomatically)
        {
            _ = Task.Run(async () =>
            {
                var update = await MacUpdateChecker.CheckForUpdateAsync(_shutdownCts.Token).ConfigureAwait(false);
                if (update is not null)
                    Console.WriteLine($"[Update] Version {update.TagName} available: {update.ReleaseUrl}");
            });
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
            if (item is { IsSensitive: true } && outcome is CaptureOutcome.Stored or CaptureOutcome.Duplicate)
            {
                TrackPendingSecret(item.ContentHash, item.ExpiresAt);
            }
            Dispatcher.UIThread.Post(RefreshList);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Capture] {ex.Message}");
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
        Dispatcher.UIThread.Post(() =>
        {
            _secretWipeTimer?.Stop();
            _secretWipeTimer = new DispatcherTimer { Interval = delay };
            _secretWipeTimer.Tick += (_, _) =>
            {
                _secretWipeTimer?.Stop();
                WipeExpiredSecretFromPasteboard(force: false);
            };
            _secretWipeTimer.Start();
        });
    }

    public void ShowPasswordGenerator(bool canPaste = false)
    {
        if (_svc is null) return;
        if (_passwordGeneratorWindow is not null)
        {
            _passwordGeneratorWindow.Activate();
            return;
        }

        if (IsVisible) HideAndLockSecrets();
        _passwordGeneratorWindow = new PasswordGeneratorWindow(
            _svc, _writer, _paste, _settingsPath, canPaste, TrackPendingSecret);
        _passwordGeneratorWindow.Closed += (_, _) => _passwordGeneratorWindow = null;
        _passwordGeneratorWindow.Show();
        _passwordGeneratorWindow.Activate();
    }

    public void ShowSettings()
    {
        if (_svc is null) return;
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_svc, _settingsPath, () =>
        {
            _hotkeys.Register(_svc.Settings.QuickPasteHotkey, () => Dispatcher.UIThread.Post(ToggleWindow));
            RefreshList();
            UpdatePreview();
        });
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    public void ToggleWindow()
    {
        if (IsVisible)
        {
            HideAndLockSecrets();
        }
        else
        {
            _paste.CaptureTarget();
            Show();
            Activate();
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
    }

    private void HideAndLockSecrets()
    {
        _revealedIds.Clear();
        Hide();
    }

    public void ClearHistory()
    {
        _svc?.ClearHistory();
        _revealedIds.Clear();
        RefreshList();
    }

    private void RunCleanup()
    {
        if (_svc is null) return;
        try
        {
            if (_svc.CleanupExpired() > 0 && IsVisible)
            {
                RefreshList();
            }
            WipeExpiredSecretFromPasteboard(force: false);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Cleanup] {ex.Message}");
        }
    }

    private void WipeExpiredSecretFromPasteboard(bool force)
    {
        if (_svc is null) return;
        string? hash;
        lock (_secretGate)
        {
            if (_pendingSecretHash is null || _pendingSecretExpiry is null) return;
            if (!force && DateTimeOffset.UtcNow < _pendingSecretExpiry.Value) return;
            hash = _pendingSecretHash;
            _pendingSecretHash = null;
            _pendingSecretExpiry = null;
        }

        MacClipboardMonitor.ClearPasteboardIfMatches(_svc.HashText, hash);
    }

    private void StartOcr(IReadOnlyList<ClipboardItem> images)
    {
        if (_svc is null || !_svc.Settings.OcrEnabled || images.Count == 0 || (!_ocrEngine.IsAvailable && !_barcodeScanner.IsAvailable)) return;
        var svc = _svc;
        var engine = _ocrEngine;
        var scanner = _barcodeScanner;
        var ct = _shutdownCts.Token;
        lock (_ocrGate)
        {
            _ocrQueue = _ocrQueue.ContinueWith(async _ =>
            {
                try
                {
                    int found = await svc.RunOcrAsync(engine, images, scanner, ct);
                    if (found > 0)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            RefreshList();
                            UpdatePreview();
                        });
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    Console.WriteLine($"[MacOcr] Error recognizing text / QR: {ex.Message}");
                }
            }, TaskScheduler.Default).Unwrap();
        }
    }

    private void RefreshList()
    {
        if (_svc is null) return;
        var query = SearchBox.Text?.Trim();
        List<ClipboardItem> results;
        try
        {
            results = _svc.Search(string.IsNullOrEmpty(query) ? null : query);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Search] {ex.Message}");
            results = new List<ClipboardItem>();
        }
        ItemsList.ItemsSource = results;
        ItemCountText.Text = $"{results.Count} items";
        if (results.Count > 0 && ItemsList.SelectedIndex < 0)
        {
            ItemsList.SelectedIndex = 0;
        }
    }

    private void UpdatePreview()
    {
        PreviewContent.Inlines?.Clear();

        if (ItemsList.SelectedItem is ClipboardItem item)
        {
            PreviewTitle.Text = item.Title;

            // Hide sensitive items until explicitly revealed with Cmd+R (respects BlurSensitive).
            if (item.IsSensitive && (_svc?.Settings.BlurSensitive ?? true) && !_revealedIds.Contains(item.Id))
            {
                var masked = item.Kind == ContentKind.Image ? "•••••••• (Sensitive image hidden)" : ContentClassifier.Mask(item.TextContent ?? "");
                var msg = $"🔒 Sensitive ({item.ClassificationLabel})\n\n{masked}\n\nHidden to protect credentials. Press ⌘R to reveal.";
                PreviewContent.Inlines = new InlineCollection { new Run(msg) };
                return;
            }
            if (item.Kind == ContentKind.Image)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"🖼 {item.Title} · {Math.Max(1, item.SizeBytes / 1024)} KB");
                sb.AppendLine();
                if (!string.IsNullOrWhiteSpace(item.OcrText))
                {
                    bool hasQr = item.OcrText.Contains("http://", StringComparison.OrdinalIgnoreCase) || item.OcrText.Contains("https://", StringComparison.OrdinalIgnoreCase);
                    sb.AppendLine(hasQr ? "--- Recognized Text / QR Code ---" : "--- Recognized Text (OCR) ---");
                    sb.AppendLine(item.OcrText);
                }
                else if (item.OcrText == "")
                {
                    sb.AppendLine("(No text or QR code detected in this image)");
                }
                else
                {
                    sb.AppendLine((_ocrEngine.IsAvailable || _barcodeScanner.IsAvailable)
                        ? "(Extracting text / QR in background...)"
                        : "(OCR / QR scanner unavailable)");
                }
                PreviewContent.Inlines = new InlineCollection { new Run(sb.ToString()) };
            }
            else if (item.Kind == ContentKind.Url && !string.IsNullOrWhiteSpace(item.TextContent))
            {
                var rawUrl = item.TextContent.Trim();
                var analysis = UrlHelper.AnalyzeUrl(rawUrl);
                var sb = new StringBuilder();
                sb.AppendLine(rawUrl);
                sb.AppendLine();
                sb.AppendLine($"Scheme: {analysis.Scheme}");
                sb.AppendLine($"Host:   {analysis.Host}");
                sb.AppendLine($"Path:   {analysis.Path}");
                if (analysis.Parameters.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine(string.Format(LocalizationService.Get("Url_Parameters"), analysis.Parameters.Count) + ":");
                    foreach (var p in analysis.Parameters)
                    {
                        var tag = p.IsTracking ? " [TRACKING]" : "";
                        sb.AppendLine($"  • {p.Key} = {p.Value}{tag}");
                    }
                }
                if (analysis.HasTrackingParameters && analysis.CleanUrl != rawUrl)
                {
                    sb.AppendLine();
                    sb.AppendLine($"✨ {LocalizationService.Get("Url_CopyClean")}:");
                    sb.AppendLine(analysis.CleanUrl);
                }
                PreviewContent.Inlines = new InlineCollection { new Run(sb.ToString()) };
            }
            else if (item.Kind == ContentKind.Snippet && _svc is not null)
            {
                var payload = _svc.LoadPayload(item, plainText: true);
                var expanded = payload?.Text ?? item.TextContent ?? "";
                var sb = new StringBuilder(expanded);
                if (TemplateEngine.HasVariables(item.TextContent ?? ""))
                {
                    sb.AppendLine();
                    sb.AppendLine();
                    sb.AppendLine($"--- Template ---\n{item.TextContent}");
                }
                PreviewContent.Inlines = new InlineCollection { new Run(sb.ToString()) };
            }
            else
            {
                MacSyntaxHighlighter.Highlight(PreviewContent, item);
            }
        }
        else
        {
            PreviewTitle.Text = "";
            PreviewContent.Inlines?.Clear();
        }
    }

    private void PasteSelected(bool plainTextOnly = false)
    {
        // 1. Check if multiple items are selected: merge and paste!
        var selectedList = ItemsList.SelectedItems?.OfType<ClipboardItem>().ToList();
        if (selectedList is { Count: > 1 })
        {
            var merged = MergeService.Merge(selectedList, MergeSeparator.NewLine);
            bool anySensitive = selectedList.Any(i => i.IsSensitive);
            _writer.Write(new ClipboardPayload { Text = merged, IsSensitive = anySensitive });
            if (anySensitive && _svc is not null && !string.IsNullOrEmpty(merged))
            {
                var earliest = selectedList.Where(i => i.IsSensitive && i.ExpiresAt.HasValue).Select(i => i.ExpiresAt).Min();
                TrackPendingSecret(_svc.HashText(merged), earliest);
            }
            if (_svc is not null)
            {
                foreach (var m in selectedList) _svc.MarkUsed(m);
            }
            HideAndLockSecrets();
            _paste.PasteIntoPreviousWindow();
            return;
        }

        // 2. Single item paste
        if (ItemsList.SelectedItem is ClipboardItem item)
        {
            var text = item.Kind == ContentKind.Image ? item.OcrText : item.TextContent;
            if (!plainTextOnly && _paste.IsRemoteDesktopTarget && RemoteCredentials.TryParse(text, out var creds) && creds is not null)
            {
                _svc?.MarkUsed(item);
                if (_svc is not null && !string.IsNullOrEmpty(creds.Password))
                    TrackPendingSecret(_svc.HashText(creds.Password), DateTimeOffset.UtcNow.AddMinutes(1));
                HideAndLockSecrets();
                _paste.PasteRemotePair(_writer, creds.Id, creds.Password);
                return;
            }

            var payload = _svc?.LoadPayload(item, plainText: plainTextOnly);
            if (payload is not null && !payload.IsEmpty)
            {
                _writer.Write(payload);
                if (payload.IsSensitive && _svc is not null && !string.IsNullOrEmpty(payload.Text))
                {
                    var expiry = item.ExpiresAt;
                    if (expiry is null && item.Kind == ContentKind.Snippet && _svc.Settings.PasswordGenerator.AutoClearSeconds > 0)
                    {
                        expiry = DateTimeOffset.UtcNow.AddSeconds(_svc.Settings.PasswordGenerator.AutoClearSeconds);
                    }
                    TrackPendingSecret(_svc.HashText(payload.Text), expiry);
                }
                _svc?.MarkUsed(item);
                HideAndLockSecrets();
                _paste.PasteIntoPreviousWindow();
            }
            else if (!string.IsNullOrEmpty(item.TextContent))
            {
                _writer.Write(new ClipboardPayload { Text = item.TextContent, IsSensitive = item.IsSensitive });
                if (item.IsSensitive && _svc is not null)
                    TrackPendingSecret(_svc.HashText(item.TextContent), item.ExpiresAt);
                _svc?.MarkUsed(item);
                HideAndLockSecrets();
                _paste.PasteIntoPreviousWindow();
            }
        }
    }

    private void ToggleRevealSelected()
    {
        if (ItemsList.SelectedItem is not ClipboardItem item || !item.IsSensitive) return;
        if (!_revealedIds.Add(item.Id)) _revealedIds.Remove(item.Id);
        UpdatePreview();
    }

    private void TogglePinSelected()
    {
        if (_svc is null) return;
        var selected = ItemsList.SelectedItems?.OfType<ClipboardItem>().ToList();
        if (selected is { Count: > 0 })
        {
            foreach (var it in selected) _svc.TogglePin(it);
        }
        else if (ItemsList.SelectedItem is ClipboardItem single)
        {
            _svc.TogglePin(single);
        }
        RefreshList();
    }

    private void DeleteSelected()
    {
        if (_svc is null) return;
        var selected = ItemsList.SelectedItems?.OfType<ClipboardItem>().ToList();
        if (selected is { Count: > 0 })
        {
            foreach (var it in selected) _svc.Delete(it);
        }
        else if (ItemsList.SelectedItem is ClipboardItem single)
        {
            _svc.Delete(single);
        }
        RefreshList();
    }

    private void PasteIndex(int index, bool plainTextOnly)
    {
        if (ItemsList.ItemsSource is IReadOnlyList<ClipboardItem> list && index >= 0 && index < list.Count)
        {
            ItemsList.SelectedItem = list[index];
            PasteSelected(plainTextOnly);
        }
    }

    private void ShowTransformsMenu()
    {
        if (ItemsList.SelectedItem is not ClipboardItem item) return;
        var text = item.Kind == ContentKind.Image ? item.OcrText : item.TextContent;
        if (string.IsNullOrEmpty(text)) return;

        var menu = new ContextMenu();

        if (item.Kind == ContentKind.Url)
        {
            var analysis = UrlHelper.AnalyzeUrl(text.Trim());
            if (analysis.HasTrackingParameters || (analysis.Parameters.Count > 0 && analysis.CleanUrl != text.Trim()))
            {
                var cleanItem = new MenuItem { Header = "🧹 " + LocalizationService.Get("Url_CopyClean") };
                var cleaned = analysis.CleanUrl;
                cleanItem.Click += (_, _) =>
                {
                    _writer.WriteText(cleaned);
                    HideAndLockSecrets();
                };
                menu.Items.Add(cleanItem);
                menu.Items.Add(new Separator());
            }
        }

        if (RemoteCredentials.TryParse(text, out var creds) && creds is not null)
        {
            var headerMi = new MenuItem
            {
                Header = $"🖥️ {creds.Provider} ({creds.Id} / {creds.Password})",
                IsEnabled = false,
            };
            menu.Items.Add(headerMi);

            var autoTabItem = new MenuItem { Header = $"⚡ Auto-Fill {creds.Provider} (ID → Tab → Pass)" };
            autoTabItem.Click += (_, _) =>
            {
                if (_svc is not null && !string.IsNullOrEmpty(creds.Password))
                    TrackPendingSecret(_svc.HashText(creds.Password), DateTimeOffset.UtcNow.AddMinutes(1));
                HideAndLockSecrets();
                _paste.PasteRemotePair(_writer, creds.Id, creds.Password);
            };
            menu.Items.Add(autoTabItem);

            var stackItem = new MenuItem { Header = "📋 Start Paste Stack (ID then Pass)" };
            stackItem.Click += (_, _) => StartRemotePasteStack(creds);
            menu.Items.Add(stackItem);

            var copyIdItem = new MenuItem { Header = $"Copy ID ({creds.Id})" };
            copyIdItem.Click += (_, _) =>
            {
                _writer.WriteText(creds.Id);
                HideAndLockSecrets();
            };
            menu.Items.Add(copyIdItem);

            var copyPassItem = new MenuItem { Header = $"Copy Password ({creds.Password})" };
            copyPassItem.Click += (_, _) =>
            {
                _writer.Write(new ClipboardPayload { Text = creds.Password, IsSensitive = true });
                if (_svc is not null && !string.IsNullOrEmpty(creds.Password))
                    TrackPendingSecret(_svc.HashText(creds.Password), DateTimeOffset.UtcNow.AddMinutes(1));
                HideAndLockSecrets();
            };
            menu.Items.Add(copyPassItem);

            menu.Items.Add(new Separator());
        }

        foreach (var t in TextTransforms.All)
        {
            var itemMenu = new MenuItem { Header = t.Name };
            itemMenu.Click += (_, _) =>
            {
                try
                {
                    var converted = t.Apply(text);
                    _writer.Write(new ClipboardPayload { Text = converted, IsSensitive = item.IsSensitive });
                    if (item.IsSensitive && _svc is not null && !string.IsNullOrEmpty(converted))
                        TrackPendingSecret(_svc.HashText(converted), item.ExpiresAt);
                    _svc?.MarkUsed(item);
                    HideAndLockSecrets();
                    _paste.PasteIntoPreviousWindow();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Transform] {ex.Message}");
                }
            };
            menu.Items.Add(itemMenu);
        }
        menu.Open(ItemsList);
    }

    private void StartRemotePasteStack(RemoteCredentials creds)
    {
        var idItem = new ClipboardItem
        {
            Kind = ContentKind.Text,
            Subtype = "plain",
            Title = $"{creds.Provider} ID: {creds.Id}",
            TextContent = creds.Id,
        };
        var passItem = new ClipboardItem
        {
            Kind = ContentKind.Text,
            Subtype = "password",
            Title = $"{creds.Provider} Pass: {creds.Password}",
            TextContent = creds.Password,
            IsSensitive = true,
        };
        _pasteStack.Start(new[] { idItem, passItem });
        HideAndLockSecrets();
    }

    private void OnSearchKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down or Key.Enter) return;
        RefreshList();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        bool hasCmd = e.KeyModifiers.HasFlag(KeyModifiers.Meta) || e.KeyModifiers.HasFlag(KeyModifiers.Control);

        if (e.Key == Key.Escape)
        {
            HideAndLockSecrets();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            bool plainTextOnly = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            PasteSelected(plainTextOnly);
            e.Handled = true;
        }
        else if (hasCmd && e.Key == Key.R)
        {
            ToggleRevealSelected();
            e.Handled = true;
        }
        else if (hasCmd && e.Key == Key.S)
        {
            var items = ItemsList.SelectedItems?.OfType<ClipboardItem>().ToList();
            if (items is { Count: > 1 })
            {
                _pasteStack.Start(items);
                HideAndLockSecrets();
            }
            else if (ItemsList.SelectedItem is ClipboardItem single)
            {
                var text = single.Kind == ContentKind.Image ? single.OcrText : single.TextContent;
                if (RemoteCredentials.TryParse(text, out var creds) && creds is not null)
                {
                    StartRemotePasteStack(creds);
                }
                else
                {
                    _pasteStack.Start(new[] { single });
                    HideAndLockSecrets();
                }
            }
            e.Handled = true;
        }
        else if (hasCmd && (e.Key == Key.OemComma || e.Key == Key.OemPeriod))
        {
            ShowSettings();
            e.Handled = true;
        }
        else if (hasCmd && e.Key == Key.G)
        {
            ShowPasswordGenerator(canPaste: true);
            e.Handled = true;
        }
        else if (hasCmd && e.Key == Key.P)
        {
            TogglePinSelected();
            e.Handled = true;
        }
        else if (hasCmd && e.Key == Key.K)
        {
            ShowTransformsMenu();
            e.Handled = true;
        }
        else if ((hasCmd && (e.Key == Key.Back || e.Key == Key.Delete)) || e.Key == Key.Delete)
        {
            DeleteSelected();
            e.Handled = true;
        }
        else if (hasCmd && e.Key >= Key.D1 && e.Key <= Key.D9)
        {
            int index = (int)e.Key - (int)Key.D1;
            PasteIndex(index, plainTextOnly: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            e.Handled = true;
        }
        else if (e.Key == Key.Down && SearchBox.IsFocused)
        {
            if (ItemsList.ItemCount > 0)
            {
                ItemsList.SelectedIndex = Math.Min(ItemsList.SelectedIndex + 1, ItemsList.ItemCount - 1);
                ItemsList.Focus();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Up && ItemsList.IsFocused && ItemsList.SelectedIndex == 0)
        {
            SearchBox.Focus();
            e.Handled = true;
        }
    }

    public void ShutdownCleanup()
    {
        _cleanupTimer.Stop();
        _secretWipeTimer?.Stop();
        WipeExpiredSecretFromPasteboard(force: true);
        _shutdownCts.Cancel();
        try { _ocrQueue.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _pasteStack.Dispose();
        _hotkeys.Dispose();
        _monitor.Dispose();
        _svc?.Dispose();
        _protector?.Dispose();
        _shutdownCts.Dispose();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        e.Cancel = true;
        HideAndLockSecrets();
        base.OnClosing(e);
    }
}
