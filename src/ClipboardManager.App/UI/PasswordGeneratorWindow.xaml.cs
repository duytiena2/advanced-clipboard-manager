using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using ClipboardManager.App.Platform;
using ClipboardManager.Core.Models;
using ClipboardManager.Core.Platform;
using ClipboardManager.Core.Services;

namespace ClipboardManager.App.UI;

/// <summary>Cryptographically secure password &amp; passphrase generator dialog. Never stores generated secrets in history.</summary>
public partial class PasswordGeneratorWindow : Window
{
    private readonly ClipboardService _svc;
    private readonly IClipboardWriter _writer;
    private readonly WindowsPasteSimulator _paste;
    private readonly string _settingsPath;
    private readonly bool _canPaste;
    private readonly Action<string, DateTimeOffset?>? _onSecretCopied;

    private readonly PasswordGeneratorOptions _options;
    private string _currentPassword = "";
    private bool _masked;
    private bool _initializing = true;

    private static readonly int[] AutoClearValues = { 0, 15, 30, 60, 120 };
    private static readonly string[] SeparatorValues = { "-", ".", "_", " ", "" };

    internal PasswordGeneratorWindow(
        ClipboardService svc,
        IClipboardWriter writer,
        WindowsPasteSimulator paste,
        string settingsPath,
        bool canPaste,
        Action<string, DateTimeOffset?>? onSecretCopied)
    {
        _svc = svc;
        _writer = writer;
        _paste = paste;
        _settingsPath = settingsPath;
        _canPaste = canPaste;
        _onSecretCopied = onSecretCopied;
        _options = (svc.Settings.PasswordGenerator ?? new PasswordGeneratorOptions()).Normalized();

        InitializeComponent();
        ApplyLocalization();
        LoadOptionsToUi();
        WireEvents();

        _initializing = false;
        Regenerate();
    }

    private void ApplyLocalization()
    {
        Title = LocalizationService.Get("PassGen_Title");
        HeaderTitle.Text = LocalizationService.Get("PassGen_Title");
        HeaderSubtitle.Text = LocalizationService.Get("PassGen_Subtitle");
        ModeRandomButton.Content = LocalizationService.Get("PassGen_ModeRandom");
        ModePassphraseButton.Content = LocalizationService.Get("PassGen_ModePassphrase");
        LengthLabel.Text = LocalizationService.Get("PassGen_Length");
        UpperCheck.Content = LocalizationService.Get("PassGen_Uppercase");
        LowerCheck.Content = LocalizationService.Get("PassGen_Lowercase");
        DigitsCheck.Content = LocalizationService.Get("PassGen_Digits");
        SymbolsCheck.Content = LocalizationService.Get("PassGen_Symbols");
        ExcludeAmbiguousCheck.Content = LocalizationService.Get("PassGen_ExcludeAmbiguous");
        WordCountLabel.Text = LocalizationService.Get("PassGen_WordCount");
        SeparatorLabel.Text = LocalizationService.Get("PassGen_Separator");
        CapitalizeCheck.Content = LocalizationService.Get("PassGen_Capitalize");
        IncludeNumberCheck.Content = LocalizationService.Get("PassGen_IncludeNumber");
        AutoClearLabel.Text = LocalizationService.Get("PassGen_AutoClear");
        SecurityNoticeText.Text = LocalizationService.Get("PassGen_SecurityNotice");
        RegenerateButtonText.Text = LocalizationService.Get("PassGen_Regenerate");
        CopyButtonText.Text = LocalizationService.Get("PassGen_Copy");
        PasteButtonText.Text = LocalizationService.Get("PassGen_Paste");
        ToggleMaskButton.ToolTip = LocalizationService.Get("PassGen_ToggleMask");
        RefreshIconButton.ToolTip = $"{LocalizationService.Get("PassGen_Regenerate")} (Space / F5)";

        SeparatorCombo.Items.Clear();
        SeparatorCombo.Items.Add(LocalizationService.Get("PassGen_SepHyphen"));
        SeparatorCombo.Items.Add(LocalizationService.Get("PassGen_SepPeriod"));
        SeparatorCombo.Items.Add(LocalizationService.Get("PassGen_SepUnderscore"));
        SeparatorCombo.Items.Add(LocalizationService.Get("PassGen_SepSpace"));
        SeparatorCombo.Items.Add(LocalizationService.Get("PassGen_SepNone"));

        AutoClearCombo.Items.Clear();
        foreach (int sec in AutoClearValues)
        {
            AutoClearCombo.Items.Add(sec == 0
                ? LocalizationService.Get("PassGen_AutoClearOff")
                : LocalizationService.Get("PassGen_AutoClearSec", sec));
        }

        if (!_canPaste)
        {
            PasteButton.Visibility = Visibility.Collapsed;
            CopyButton.Style = (Style)FindResource("PrimaryButton");
        }
    }

    private void LoadOptionsToUi()
    {
        LengthSlider.Value = Math.Clamp(_options.Length, (int)LengthSlider.Minimum, (int)LengthSlider.Maximum);
        LengthValueText.Text = _options.Length.ToString();
        UpperCheck.IsChecked = _options.IncludeUppercase;
        LowerCheck.IsChecked = _options.IncludeLowercase;
        DigitsCheck.IsChecked = _options.IncludeDigits;
        SymbolsCheck.IsChecked = _options.IncludeSymbols;
        ExcludeAmbiguousCheck.IsChecked = _options.ExcludeAmbiguous;

        WordCountSlider.Value = Math.Clamp(_options.WordCount, (int)WordCountSlider.Minimum, (int)WordCountSlider.Maximum);
        WordCountValueText.Text = _options.WordCount.ToString();
        int sepIdx = Array.IndexOf(SeparatorValues, _options.Separator ?? "-");
        SeparatorCombo.SelectedIndex = sepIdx >= 0 ? sepIdx : 0;
        CapitalizeCheck.IsChecked = _options.CapitalizeWords;
        IncludeNumberCheck.IsChecked = _options.IncludeNumber;

        int clearIdx = Array.IndexOf(AutoClearValues, _options.AutoClearSeconds);
        AutoClearCombo.SelectedIndex = clearIdx >= 0 ? clearIdx : 2; // default 30s

        ApplyModeUi();
        UpdatePresetHighlights();
    }

    private void WireEvents()
    {
        ModeRandomButton.Click += (_, _) => SetMode(PasswordMode.Random);
        ModePassphraseButton.Click += (_, _) => SetMode(PasswordMode.Passphrase);

        LengthSlider.ValueChanged += (_, _) =>
        {
            if (_initializing) return;
            _options.Length = (int)Math.Round(LengthSlider.Value);
            LengthValueText.Text = _options.Length.ToString();
            UpdatePresetHighlights();
            SaveAndRegenerate();
        };

        void WirePreset(Button btn, int len) => btn.Click += (_, _) =>
        {
            LengthSlider.Value = len;
        };
        WirePreset(Preset12, 12);
        WirePreset(Preset16, 16);
        WirePreset(Preset24, 24);
        WirePreset(Preset32, 32);

        RoutedEventHandler charSetChanged = (sender, _) =>
        {
            if (_initializing) return;
            bool upper = UpperCheck.IsChecked == true;
            bool lower = LowerCheck.IsChecked == true;
            bool digits = DigitsCheck.IsChecked == true;
            bool symbols = SymbolsCheck.IsChecked == true;

            // Keep at least one character set checked.
            if (!upper && !lower && !digits && !symbols && sender is CheckBox cb)
            {
                _initializing = true;
                cb.IsChecked = true;
                _initializing = false;
                return;
            }

            _options.IncludeUppercase = upper;
            _options.IncludeLowercase = lower;
            _options.IncludeDigits = digits;
            _options.IncludeSymbols = symbols;
            SaveAndRegenerate();
        };

        UpperCheck.Checked += charSetChanged;
        UpperCheck.Unchecked += charSetChanged;
        LowerCheck.Checked += charSetChanged;
        LowerCheck.Unchecked += charSetChanged;
        DigitsCheck.Checked += charSetChanged;
        DigitsCheck.Unchecked += charSetChanged;
        SymbolsCheck.Checked += charSetChanged;
        SymbolsCheck.Unchecked += charSetChanged;

        RoutedEventHandler ambigChanged = (_, _) =>
        {
            if (_initializing) return;
            _options.ExcludeAmbiguous = ExcludeAmbiguousCheck.IsChecked == true;
            SaveAndRegenerate();
        };
        ExcludeAmbiguousCheck.Checked += ambigChanged;
        ExcludeAmbiguousCheck.Unchecked += ambigChanged;

        WordCountSlider.ValueChanged += (_, _) =>
        {
            if (_initializing) return;
            _options.WordCount = (int)Math.Round(WordCountSlider.Value);
            WordCountValueText.Text = _options.WordCount.ToString();
            SaveAndRegenerate();
        };

        SeparatorCombo.SelectionChanged += (_, _) =>
        {
            if (_initializing || SeparatorCombo.SelectedIndex < 0) return;
            _options.Separator = SeparatorValues[SeparatorCombo.SelectedIndex];
            SaveAndRegenerate();
        };

        RoutedEventHandler phraseFlagChanged = (_, _) =>
        {
            if (_initializing) return;
            _options.CapitalizeWords = CapitalizeCheck.IsChecked == true;
            _options.IncludeNumber = IncludeNumberCheck.IsChecked == true;
            SaveAndRegenerate();
        };
        CapitalizeCheck.Checked += phraseFlagChanged;
        CapitalizeCheck.Unchecked += phraseFlagChanged;
        IncludeNumberCheck.Checked += phraseFlagChanged;
        IncludeNumberCheck.Unchecked += phraseFlagChanged;

        AutoClearCombo.SelectionChanged += (_, _) =>
        {
            if (_initializing || AutoClearCombo.SelectedIndex < 0) return;
            _options.AutoClearSeconds = AutoClearValues[AutoClearCombo.SelectedIndex];
            SaveOptions();
        };

        ToggleMaskButton.Click += (_, _) =>
        {
            _masked = !_masked;
            ToggleMaskGlyph.Text = _masked ? "\uED1A" : "\uE7B3";
            RenderPasswordDisplay();
        };

        RefreshIconButton.Click += (_, _) => Regenerate();
        RegenerateButton.Click += (_, _) => Regenerate();
        CopyButton.Click += (_, _) => CopyCurrent();
        PasteButton.Click += (_, _) => PasteCurrent();

        PreviewKeyDown += OnDialogKeyDown;
    }

    private void OnDialogKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && mods == ModifierKeys.None)
        {
            if (_canPaste) PasteCurrent();
            else CopyCurrent();
            e.Handled = true;
        }
        else if (e.Key == Key.C && mods == ModifierKeys.Control)
        {
            CopyCurrent();
            e.Handled = true;
        }
        else if (e.Key == Key.F5 || (e.Key == Key.R && mods == ModifierKeys.Control)
                 || (e.Key == Key.Space && mods == ModifierKeys.None && Keyboard.FocusedElement is not CheckBox && Keyboard.FocusedElement is not ComboBox))
        {
            Regenerate();
            e.Handled = true;
        }
    }

    private void SetMode(PasswordMode mode)
    {
        if (_options.Mode == mode) return;
        _options.Mode = mode;
        ApplyModeUi();
        SaveAndRegenerate();
    }

    private void ApplyModeUi()
    {
        bool isRandom = _options.Mode == PasswordMode.Random;
        ModeRandomButton.Tag = isRandom ? "active" : null;
        ModePassphraseButton.Tag = isRandom ? null : "active";
        RandomOptionsPanel.Visibility = isRandom ? Visibility.Visible : Visibility.Collapsed;
        PassphraseOptionsPanel.Visibility = isRandom ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdatePresetHighlights()
    {
        Preset12.Tag = _options.Length == 12 ? "active" : null;
        Preset16.Tag = _options.Length == 16 ? "active" : null;
        Preset24.Tag = _options.Length == 24 ? "active" : null;
        Preset32.Tag = _options.Length == 32 ? "active" : null;
    }

    private void SaveAndRegenerate()
    {
        SaveOptions();
        Regenerate();
    }

    private void SaveOptions()
    {
        _svc.Settings.PasswordGenerator = _options.Normalized();
        try { _svc.Settings.Save(_settingsPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Regenerate()
    {
        _currentPassword = PasswordGenerator.Generate(_options);
        RenderPasswordDisplay();
        RenderStrength();
        StatusText.Visibility = Visibility.Collapsed;
    }

    private void RenderPasswordDisplay()
    {
        PasswordDisplay.Inlines.Clear();
        PasswordDisplay.FontSize = _currentPassword.Length switch
        {
            > 44 => 14.5,
            > 28 => 15.5,
            _ => 17.0,
        };
        PasswordDisplay.LineHeight = PasswordDisplay.FontSize * 1.45;

        if (_masked)
        {
            PasswordDisplay.Inlines.Add(new Run(new string('•', Math.Min(_currentPassword.Length, 32)))
            {
                Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B))
            });
            return;
        }

        var letterBrush = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A));
        var digitBrush = new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7));
        var symbolBrush = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06));

        foreach (char c in _currentPassword)
        {
            Brush brush = char.IsDigit(c) ? digitBrush
                : (char.IsLetter(c) ? letterBrush : symbolBrush);
            PasswordDisplay.Inlines.Add(new Run(c.ToString()) { Foreground = brush });
        }
    }

    private void RenderStrength()
    {
        var strength = PasswordGenerator.EvaluateStrength(_currentPassword, _options);
        var (color, key) = strength.Level switch
        {
            PasswordStrengthLevel.Weak => (Color.FromRgb(0xDC, 0x26, 0x26), "PassGen_Strength_Weak"),
            PasswordStrengthLevel.Fair => (Color.FromRgb(0xD9, 0x77, 0x06), "PassGen_Strength_Fair"),
            PasswordStrengthLevel.Good => (Color.FromRgb(0x02, 0x84, 0xC7), "PassGen_Strength_Good"),
            PasswordStrengthLevel.Strong => (Color.FromRgb(0x0E, 0x6B, 0x68), "PassGen_Strength_Strong"),
            _ => (Color.FromRgb(0x05, 0x96, 0x69), "PassGen_Strength_VeryStrong"),
        };

        var activeBrush = new SolidColorBrush(color);
        var inactiveBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
        var bars = new[] { StrengthBar1, StrengthBar2, StrengthBar3, StrengthBar4, StrengthBar5 };
        for (int i = 0; i < bars.Length; i++)
        {
            bars[i].Background = i < strength.Score ? activeBrush : inactiveBrush;
        }

        StrengthLabel.Text = LocalizationService.Get(key);
        StrengthLabel.Foreground = activeBrush;
        EntropyLabel.Text = LocalizationService.Get("PassGen_Entropy", Math.Round(strength.EntropyBits));
    }

    private bool WritePasswordToClipboard()
    {
        try
        {
            // IsSensitive = true ensures Windows Clipboard History, Cloud Clipboard, and ACM monitor all skip it.
            _writer.Write(new ClipboardPayload
            {
                Text = _currentPassword,
                IsSensitive = true,
            });

            if (_options.AutoClearSeconds > 0)
            {
                var expiry = DateTimeOffset.UtcNow.AddSeconds(_options.AutoClearSeconds);
                _onSecretCopied?.Invoke(_svc.HashText(_currentPassword), expiry);
            }
            return true;
        }
        catch (COMException)
        {
            StatusText.Text = "Clipboard is busy — try again";
            StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
            StatusText.Visibility = Visibility.Visible;
            return false;
        }
    }

    private void CopyCurrent()
    {
        if (!WritePasswordToClipboard()) return;
        StatusText.Foreground = (Brush)FindResource("Accent");
        StatusText.Text = _options.AutoClearSeconds > 0
            ? "✓ " + LocalizationService.Get("PassGen_CopiedAutoClear", _options.AutoClearSeconds)
            : "✓ " + LocalizationService.Get("PassGen_Copied");
        StatusText.Visibility = Visibility.Visible;
    }

    private void PasteCurrent()
    {
        if (!WritePasswordToClipboard()) return;
        Close();
        _paste.PasteIntoPreviousWindow();
    }
}
