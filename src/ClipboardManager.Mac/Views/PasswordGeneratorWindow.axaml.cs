using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using ClipboardManager.Core.Models;
using ClipboardManager.Core.Platform;
using ClipboardManager.Core.Services;
using ClipboardManager.Mac.Platform;

namespace ClipboardManager.Mac.Views;

/// <summary>Cryptographically secure password &amp; passphrase generator window for macOS (Avalonia).</summary>
public partial class PasswordGeneratorWindow : Window
{
    private readonly ClipboardService _svc;
    private readonly IClipboardWriter _writer;
    private readonly MacPasteSimulator _paste;
    private readonly string _settingsPath;
    private readonly bool _canPaste;
    private readonly Action<string, DateTimeOffset?>? _onSecretCopied;

    private readonly PasswordGeneratorOptions _options;
    private string _currentPassword = "";
    private bool _masked;
    private bool _initializing = true;

    private static readonly int[] AutoClearValues = { 0, 15, 30, 60, 120 };
    private static readonly string[] SeparatorValues = { "-", ".", "_", " ", "" };

    public PasswordGeneratorWindow()
    {
        // Parameterless constructor for Avalonia XAML previewer/loader
        _svc = null!;
        _writer = null!;
        _paste = null!;
        _settingsPath = "";
        _options = new PasswordGeneratorOptions();
        InitializeComponent();
    }

    internal PasswordGeneratorWindow(
        ClipboardService svc,
        IClipboardWriter writer,
        MacPasteSimulator paste,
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
        AutoClearLabel.Text = "🔒 " + LocalizationService.Get("PassGen_AutoClear");
        SecurityNoticeText.Text = LocalizationService.Get("PassGen_SecurityNotice");
        RegenerateButton.Content = LocalizationService.Get("PassGen_Regenerate");
        CopyButton.Content = LocalizationService.Get("PassGen_Copy");
        PasteButton.Content = LocalizationService.Get("PassGen_Paste");
        ToolTip.SetTip(ToggleMaskButton, LocalizationService.Get("PassGen_ToggleMask"));
        ToolTip.SetTip(RefreshIconButton, LocalizationService.Get("PassGen_Regenerate"));

        SeparatorCombo.ItemsSource = new[]
        {
            LocalizationService.Get("PassGen_SepHyphen"),
            LocalizationService.Get("PassGen_SepPeriod"),
            LocalizationService.Get("PassGen_SepUnderscore"),
            LocalizationService.Get("PassGen_SepSpace"),
            LocalizationService.Get("PassGen_SepNone"),
        };

        var autoClearLabels = new string[AutoClearValues.Length];
        for (int i = 0; i < AutoClearValues.Length; i++)
        {
            autoClearLabels[i] = AutoClearValues[i] == 0
                ? LocalizationService.Get("PassGen_AutoClearOff")
                : LocalizationService.Get("PassGen_AutoClearSec", AutoClearValues[i]);
        }
        AutoClearCombo.ItemsSource = autoClearLabels;

        if (!_canPaste)
        {
            PasteButton.IsVisible = false;
            CopyButton.Classes.Add("accent");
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
        AutoClearCombo.SelectedIndex = clearIdx >= 0 ? clearIdx : 2;

        ApplyModeUi();
    }

    private void WireEvents()
    {
        ModeRandomButton.Click += (_, _) => SetMode(PasswordMode.Random);
        ModePassphraseButton.Click += (_, _) => SetMode(PasswordMode.Passphrase);

        LengthSlider.PropertyChanged += (_, e) =>
        {
            if (_initializing || e.Property != Slider.ValueProperty) return;
            int val = (int)Math.Round(LengthSlider.Value);
            if (_options.Length == val) return;
            _options.Length = val;
            LengthValueText.Text = val.ToString();
            SaveAndRegenerate();
        };

        Preset12.Click += (_, _) => LengthSlider.Value = 12;
        Preset16.Click += (_, _) => LengthSlider.Value = 16;
        Preset24.Click += (_, _) => LengthSlider.Value = 24;
        Preset32.Click += (_, _) => LengthSlider.Value = 32;

        void OnCharSetChanged(CheckBox source)
        {
            if (_initializing) return;
            bool upper = UpperCheck.IsChecked == true;
            bool lower = LowerCheck.IsChecked == true;
            bool digits = DigitsCheck.IsChecked == true;
            bool symbols = SymbolsCheck.IsChecked == true;

            if (!upper && !lower && !digits && !symbols)
            {
                _initializing = true;
                source.IsChecked = true;
                _initializing = false;
                return;
            }

            _options.IncludeUppercase = upper;
            _options.IncludeLowercase = lower;
            _options.IncludeDigits = digits;
            _options.IncludeSymbols = symbols;
            SaveAndRegenerate();
        }

        UpperCheck.IsCheckedChanged += (_, _) => OnCharSetChanged(UpperCheck);
        LowerCheck.IsCheckedChanged += (_, _) => OnCharSetChanged(LowerCheck);
        DigitsCheck.IsCheckedChanged += (_, _) => OnCharSetChanged(DigitsCheck);
        SymbolsCheck.IsCheckedChanged += (_, _) => OnCharSetChanged(SymbolsCheck);

        ExcludeAmbiguousCheck.IsCheckedChanged += (_, _) =>
        {
            if (_initializing) return;
            _options.ExcludeAmbiguous = ExcludeAmbiguousCheck.IsChecked == true;
            SaveAndRegenerate();
        };

        WordCountSlider.PropertyChanged += (_, e) =>
        {
            if (_initializing || e.Property != Slider.ValueProperty) return;
            int val = (int)Math.Round(WordCountSlider.Value);
            if (_options.WordCount == val) return;
            _options.WordCount = val;
            WordCountValueText.Text = val.ToString();
            SaveAndRegenerate();
        };

        SeparatorCombo.SelectionChanged += (_, _) =>
        {
            if (_initializing || SeparatorCombo.SelectedIndex < 0) return;
            _options.Separator = SeparatorValues[SeparatorCombo.SelectedIndex];
            SaveAndRegenerate();
        };

        CapitalizeCheck.IsCheckedChanged += (_, _) =>
        {
            if (_initializing) return;
            _options.CapitalizeWords = CapitalizeCheck.IsChecked == true;
            SaveAndRegenerate();
        };

        IncludeNumberCheck.IsCheckedChanged += (_, _) =>
        {
            if (_initializing) return;
            _options.IncludeNumber = IncludeNumberCheck.IsChecked == true;
            SaveAndRegenerate();
        };

        AutoClearCombo.SelectionChanged += (_, _) =>
        {
            if (_initializing || AutoClearCombo.SelectedIndex < 0) return;
            _options.AutoClearSeconds = AutoClearValues[AutoClearCombo.SelectedIndex];
            SaveOptions();
        };

        ToggleMaskButton.Click += (_, _) =>
        {
            _masked = !_masked;
            RenderPasswordDisplay();
        };

        RefreshIconButton.Click += (_, _) => Regenerate();
        RegenerateButton.Click += (_, _) => Regenerate();
        CopyButton.Click += (_, _) => CopyCurrent();
        PasteButton.Click += (_, _) => PasteCurrent();

        KeyDown += OnDialogKeyDown;
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        bool hasCmd = e.KeyModifiers.HasFlag(KeyModifiers.Meta) || e.KeyModifiers.HasFlag(KeyModifiers.Control);

        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (_canPaste) PasteCurrent();
            else CopyCurrent();
            e.Handled = true;
        }
        else if (hasCmd && e.Key == Key.C)
        {
            CopyCurrent();
            e.Handled = true;
        }
        else if (e.Key == Key.F5 || (hasCmd && e.Key == Key.R))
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
        RandomOptionsPanel.IsVisible = isRandom;
        PassphraseOptionsPanel.IsVisible = !isRandom;

        if (isRandom)
        {
            if (!ModeRandomButton.Classes.Contains("accent")) ModeRandomButton.Classes.Add("accent");
            ModePassphraseButton.Classes.Remove("accent");
        }
        else
        {
            ModeRandomButton.Classes.Remove("accent");
            if (!ModePassphraseButton.Classes.Contains("accent")) ModePassphraseButton.Classes.Add("accent");
        }
    }

    private void SaveAndRegenerate()
    {
        SaveOptions();
        Regenerate();
    }

    private void SaveOptions()
    {
        if (_svc is null) return;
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
        StatusText.IsVisible = false;
    }

    private void RenderPasswordDisplay()
    {
        PasswordDisplay.Inlines?.Clear();
        PasswordDisplay.FontSize = _currentPassword.Length switch
        {
            > 44 => 14.0,
            > 28 => 15.0,
            _ => 16.0,
        };
        var inlines = new InlineCollection();
        if (_masked)
        {
            inlines.Add(new Run(new string('•', Math.Min(_currentPassword.Length, 32))));
            PasswordDisplay.Inlines = inlines;
            return;
        }

        var digitBrush = new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7));
        var symbolBrush = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06));

        foreach (char c in _currentPassword)
        {
            var run = new Run(c.ToString());
            if (char.IsDigit(c)) run.Foreground = digitBrush;
            else if (!char.IsLetter(c)) run.Foreground = symbolBrush;
            inlines.Add(run);
        }
        PasswordDisplay.Inlines = inlines;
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
        var inactiveBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
        var bars = new[] { StrengthBar1, StrengthBar2, StrengthBar3, StrengthBar4, StrengthBar5 };
        for (int i = 0; i < bars.Length; i++)
        {
            bars[i].Background = i < strength.Score ? activeBrush : inactiveBrush;
        }

        StrengthLabel.Text = LocalizationService.Get(key);
        StrengthLabel.Foreground = activeBrush;
        EntropyLabel.Text = LocalizationService.Get("PassGen_Entropy", Math.Round(strength.EntropyBits));
    }

    private void WritePasswordToClipboard()
    {
        // IsSensitive = true marks NSPasteboard ConcealedType + TransientType and skips ACM history capture.
        _writer.Write(new ClipboardPayload
        {
            Text = _currentPassword,
            IsSensitive = true,
        });

        if (_options.AutoClearSeconds > 0 && _svc is not null)
        {
            var expiry = DateTimeOffset.UtcNow.AddSeconds(_options.AutoClearSeconds);
            _onSecretCopied?.Invoke(_svc.HashText(_currentPassword), expiry);
        }
    }

    private void CopyCurrent()
    {
        WritePasswordToClipboard();
        StatusText.Text = _options.AutoClearSeconds > 0
            ? "✓ " + LocalizationService.Get("PassGen_CopiedAutoClear", _options.AutoClearSeconds)
            : "✓ " + LocalizationService.Get("PassGen_Copied");
        StatusText.IsVisible = true;
    }

    private void PasteCurrent()
    {
        WritePasswordToClipboard();
        Close();
        _paste.PasteIntoPreviousWindow();
    }
}
