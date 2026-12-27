using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Controls;
using ClipboardManager.Core.Models;
using ClipboardManager.Core.Services;
using ClipboardManager.Mac.Platform;

namespace ClipboardManager.Mac.Views;

public partial class SettingsWindow : Window
{
    private readonly ClipboardService? _svc;
    private readonly string _settingsPath;
    private readonly Action? _onSaved;

    private readonly ObservableCollection<string> _excludedApps;

    public SettingsWindow() : this(null, "")
    {
    }

    public SettingsWindow(ClipboardService? svc, string settingsPath, Action? onSaved = null)
    {
        InitializeComponent();

        _svc = svc;
        _settingsPath = settingsPath;
        _onSaved = onSaved;

        var s = _svc?.Settings ?? new AppSettings();

        // Language
        var languages = LocalizationService.SupportedLanguages;
        LanguageCombo.ItemsSource = languages.Select(l => $"{l.NativeName} ({l.EnglishName})").ToList();
        int langIdx = languages.ToList().FindIndex(l => l.Code.Equals(s.Language, StringComparison.OrdinalIgnoreCase));
        LanguageCombo.SelectedIndex = langIdx >= 0 ? langIdx : 0;

        // Hotkey & options
        HotkeyBox.Text = s.QuickPasteHotkey;
        CaptureBox.IsChecked = s.CaptureEnabled;
        StartupBox.IsChecked = MacStartupRegistration.IsEnabled();
        AutoUpdateBox.IsChecked = s.CheckForUpdatesAutomatically;

        // Privacy
        EncryptBox.IsChecked = _svc?.IsEncrypted ?? s.EncryptDatabase;
        DetectSensitiveBox.IsChecked = s.DetectSensitive;
        OcrBox.IsChecked = s.OcrEnabled;

        // Excluded apps
        _excludedApps = new ObservableCollection<string>(s.ExcludedApplications ?? new List<string>());
        ExcludedList.ItemsSource = _excludedApps;
        AddExcludedButton.Click += (_, _) =>
        {
            var app = NewExcludedBox.Text?.Trim();
            if (!string.IsNullOrEmpty(app) && !_excludedApps.Contains(app))
            {
                _excludedApps.Add(app);
                NewExcludedBox.Text = "";
            }
        };
        RemoveExcludedButton.Click += (_, _) =>
        {
            if (ExcludedList.SelectedItem is string item)
            {
                _excludedApps.Remove(item);
            }
        };

        // Retention
        var ret = s.RetentionMinutes ?? AppSettings.DefaultRetention();
        RetText.Text = (ret.TryGetValue(nameof(ContentKind.Text), out int t) ? t : 1440).ToString();
        RetCode.Text = (ret.TryGetValue(nameof(ContentKind.Code), out int c) ? c : 10080).ToString();
        RetImage.Text = (ret.TryGetValue(nameof(ContentKind.Image), out int img) ? img : 60).ToString();
        RetUrl.Text = (ret.TryGetValue(nameof(ContentKind.Url), out int u) ? u : 4320).ToString();
        RetSensitive.Text = (ret.TryGetValue(nameof(ContentKind.Sensitive), out int sec) ? sec : 5).ToString();

        // Advanced
        MaxItemsBox.Text = s.MaxItems.ToString();
        NeverStorePasswordsBox.IsChecked = s.NeverStorePasswords;
        NeverStorePrivateKeysBox.IsChecked = s.NeverStorePrivateKeys;
        BlurSensitiveBox.IsChecked = s.BlurSensitive;

        // Buttons
        CancelButton.Click += (_, _) => Close();
        SaveButton.Click += (_, _) => SaveSettings();
    }

    private void SaveSettings()
    {
        if (_svc == null) return;
        var s = _svc.Settings;

        // Language
        int selectedLangIdx = LanguageCombo.SelectedIndex;
        if (selectedLangIdx >= 0 && selectedLangIdx < LocalizationService.SupportedLanguages.Count)
        {
            s.Language = LocalizationService.SupportedLanguages[selectedLangIdx].Code;
            LocalizationService.SetLanguage(s.Language);
        }

        // Encryption toggle must rewrite the live DB & images in place, not just flip settings.json.
        bool wantEncrypt = EncryptBox.IsChecked == true;
        if (wantEncrypt != _svc.IsEncrypted)
        {
            try
            {
                _svc.SetEncryption(wantEncrypt);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Settings] Encryption change failed: {ex.Message}");
                EncryptBox.IsChecked = _svc.IsEncrypted;
                return;
            }
        }

        // Hotkey & flags
        s.QuickPasteHotkey = string.IsNullOrWhiteSpace(HotkeyBox.Text) ? "Cmd+Shift+V" : HotkeyBox.Text.Trim();
        s.CaptureEnabled = CaptureBox.IsChecked == true;
        s.CheckForUpdatesAutomatically = AutoUpdateBox.IsChecked == true;
        s.EncryptDatabase = _svc.IsEncrypted;
        s.DetectSensitive = DetectSensitiveBox.IsChecked == true;
        s.OcrEnabled = OcrBox.IsChecked == true;

        MacStartupRegistration.SetEnabled(StartupBox.IsChecked == true);

        // Excluded apps
        s.ExcludedApplications = _excludedApps.ToList();

        // Retention: preserve all existing keys (password, Email, Phone, Number, Files) while updating edited ones.
        var ret = new Dictionary<string, int>(s.RetentionMinutes ?? AppSettings.DefaultRetention(), StringComparer.OrdinalIgnoreCase);
        if (int.TryParse(RetText.Text, out int rt) && rt >= 0) ret[nameof(ContentKind.Text)] = rt;
        if (int.TryParse(RetCode.Text, out int rc) && rc >= 0) ret[nameof(ContentKind.Code)] = rc;
        if (int.TryParse(RetImage.Text, out int ri) && ri >= 0) ret[nameof(ContentKind.Image)] = ri;
        if (int.TryParse(RetUrl.Text, out int ru) && ru >= 0) ret[nameof(ContentKind.Url)] = ru;
        if (int.TryParse(RetSensitive.Text, out int rs) && rs >= 0) ret[nameof(ContentKind.Sensitive)] = rs;
        s.RetentionMinutes = ret;

        // Advanced
        if (int.TryParse(MaxItemsBox.Text, out int max) && max > 0) s.MaxItems = max;
        s.NeverStorePasswords = NeverStorePasswordsBox.IsChecked == true;
        s.NeverStorePrivateKeys = NeverStorePrivateKeysBox.IsChecked == true;
        s.BlurSensitive = BlurSensitiveBox.IsChecked == true;

        // Persist
        s.Save(_settingsPath);
        _onSaved?.Invoke();
        Close();
    }
}
