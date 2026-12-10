using KoAkademyDesktop.Services.Theming;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace KoAkademyDesktop.Views.Auth.Controls;

public sealed partial class OtpCodeInput : UserControl
{
    private readonly TextBox[] _boxes;
    private bool _suppressEvents;
    private bool _hasError;
    private int _focusedIndex = -1;
    private string _lastCompletedCode = string.Empty;

    public OtpCodeInput()
    {
        InitializeComponent();
        _boxes = [Digit0, Digit1, Digit2, Digit3, Digit4, Digit5];
        Loaded += (_, _) => UpdateCellVisuals();
        ActualThemeChanged += (_, _) => UpdateCellVisuals();
    }

    public event EventHandler<string>? CodeChanged;

    public event EventHandler<string>? CodeCompleted;

    public event EventHandler? EnterPressed;

    public string Code
    {
        get => string.Concat(_boxes.Select(b => b.Text.Trim()));
        set => SetCodeInternal(value ?? string.Empty, notify: false, focusEnd: false);
    }

    public bool IsComplete => Code.Length == 6;

    public void Clear()
    {
        _hasError = false;
        _lastCompletedCode = string.Empty;
        SetCodeInternal(string.Empty, notify: true, focusEnd: false);
    }

    public void FocusFirst()
    {
        Digit0.Focus(FocusState.Programmatic);
        Digit0.SelectAll();
    }

    public void SetErrorState(bool hasError)
    {
        _hasError = hasError;
        if (hasError)
        {
            _lastCompletedCode = string.Empty;
        }
        UpdateCellVisuals();
    }

    public void PlayErrorShake()
    {
        SetErrorState(true);
        if (EnterpriseVisualHelper.ReduceAnimations)
        {
            return;
        }

        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(0), Value = 0 });
        anim.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(45), Value = -8 });
        anim.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(95), Value = 8 });
        anim.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(145), Value = -5 });
        anim.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(195), Value = 5 });
        anim.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(240), Value = 0 });

        var sb = new Storyboard();
        Storyboard.SetTarget(anim, ShakeTransform);
        Storyboard.SetTargetProperty(anim, "X");
        sb.Children.Add(anim);
        sb.Begin();
    }

    public async Task<bool> PasteFromClipboardAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text))
            {
                return false;
            }

            var raw = await content.GetTextAsync();
            var digits = new string((raw ?? string.Empty).Where(char.IsDigit).Take(6).ToArray());
            if (digits.Length == 0)
            {
                return false;
            }

            _hasError = false;
            SetCodeInternal(digits, notify: true, focusEnd: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void Digit_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && TryGetIndex(tb, out var idx))
        {
            _focusedIndex = idx;
            tb.SelectAll();
            UpdateCellVisuals();
        }
    }

    private void Digit_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && TryGetIndex(tb, out var idx) && _focusedIndex == idx)
        {
            _focusedIndex = -1;
            UpdateCellVisuals();
        }
    }

    private void Digit_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TextBox tb || !TryGetIndex(tb, out var idx))
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Enter:
                e.Handled = true;
                EnterPressed?.Invoke(this, EventArgs.Empty);
                return;

            case VirtualKey.Back:
                if (string.IsNullOrEmpty(tb.Text) && idx > 0)
                {
                    e.Handled = true;
                    _hasError = false;
                    _suppressEvents = true;
                    _boxes[idx - 1].Text = string.Empty;
                    _suppressEvents = false;
                    _boxes[idx - 1].Focus(FocusState.Programmatic);
                    NotifyCodeChanged(allowAutoComplete: false);
                }
                return;

            case VirtualKey.Left:
                if (idx > 0)
                {
                    e.Handled = true;
                    _boxes[idx - 1].Focus(FocusState.Programmatic);
                    _boxes[idx - 1].SelectAll();
                }
                return;

            case VirtualKey.Right:
                if (idx < _boxes.Length - 1)
                {
                    e.Handled = true;
                    _boxes[idx + 1].Focus(FocusState.Programmatic);
                    _boxes[idx + 1].SelectAll();
                }
                return;
        }
    }

    private void Digit_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents || sender is not TextBox tb || !TryGetIndex(tb, out var idx))
        {
            return;
        }

        _hasError = false;
        var digits = new string((tb.Text ?? string.Empty).Where(char.IsDigit).ToArray());

        if (digits.Length == 0)
        {
            if (!string.IsNullOrEmpty(tb.Text))
            {
                _suppressEvents = true;
                tb.Text = string.Empty;
                _suppressEvents = false;
            }
            NotifyCodeChanged(allowAutoComplete: false);
            return;
        }

        if (digits.Length > 1)
        {
            // Full 6-digit paste into any box fills from index 0; shorter pastes fill from current box
            var start = digits.Length >= _boxes.Length ? 0 : idx;
            _suppressEvents = true;
            var cursor = start;
            foreach (var ch in digits)
            {
                if (cursor >= _boxes.Length)
                {
                    break;
                }
                _boxes[cursor].Text = ch.ToString();
                cursor++;
            }
            _suppressEvents = false;

            var focusIdx = Math.Min(cursor, _boxes.Length - 1);
            _boxes[focusIdx].Focus(FocusState.Programmatic);
            _boxes[focusIdx].SelectionStart = _boxes[focusIdx].Text.Length;
            NotifyCodeChanged(allowAutoComplete: true);
            return;
        }

        if (tb.Text != digits)
        {
            _suppressEvents = true;
            tb.Text = digits;
            tb.SelectionStart = 1;
            _suppressEvents = false;
        }

        if (idx < _boxes.Length - 1)
        {
            _boxes[idx + 1].Focus(FocusState.Programmatic);
            _boxes[idx + 1].SelectAll();
        }

        NotifyCodeChanged(allowAutoComplete: true);
    }

    private void SetCodeInternal(string value, bool notify, bool focusEnd)
    {
        var digits = new string(value.Where(char.IsDigit).Take(_boxes.Length).ToArray());
        _suppressEvents = true;
        for (var i = 0; i < _boxes.Length; i++)
        {
            _boxes[i].Text = i < digits.Length ? digits[i].ToString() : string.Empty;
        }
        _suppressEvents = false;

        if (focusEnd)
        {
            var focusIdx = Math.Clamp(digits.Length > 0 ? digits.Length - 1 : 0, 0, _boxes.Length - 1);
            _boxes[focusIdx].Focus(FocusState.Programmatic);
            _boxes[focusIdx].SelectionStart = _boxes[focusIdx].Text.Length;
        }

        UpdateCellVisuals();
        if (notify)
        {
            NotifyCodeChanged(allowAutoComplete: digits.Length == _boxes.Length);
        }
    }

    private void NotifyCodeChanged(bool allowAutoComplete)
    {
        UpdateCellVisuals();
        var code = Code;
        CodeChanged?.Invoke(this, code);

        if (code.Length < _boxes.Length)
        {
            _lastCompletedCode = string.Empty;
            return;
        }

        if (allowAutoComplete && code.Length == _boxes.Length && code != _lastCompletedCode)
        {
            _lastCompletedCode = code;
            CodeCompleted?.Invoke(this, code);
        }
    }

    private void UpdateCellVisuals()
    {
        var dangerBorder = ThemeBrushHelper.GetBrush(this, "KoDangerBrush");
        var dangerBg = ThemeBrushHelper.GetBrush(this, "KoDangerSoftBrush");
        var accentBorder = ThemeBrushHelper.GetBrush(this, "KoBrandAccentBrush");
        var accentBg = ThemeBrushHelper.GetBrush(this, "KoBrandAccentSoftBrush");
        var filledBorder = ThemeBrushHelper.GetBrush(this, "KoIconEmeraldBrush");
        var defaultBorder = ThemeBrushHelper.GetBrush(this, "CardStrokeColorDefaultBrush");
        var subtleBg = ThemeBrushHelper.GetBrush(this, "KoSurfaceSubtleBrush");
        var cardBg = ThemeBrushHelper.GetBrush(this, "KoSurfaceCardBrush");

        for (var i = 0; i < _boxes.Length; i++)
        {
            var box = _boxes[i];
            var isFilled = !string.IsNullOrEmpty(box.Text);
            var isFocused = i == _focusedIndex;

            if (_hasError)
            {
                box.BorderBrush = dangerBorder;
                box.BorderThickness = new Thickness(1.5);
                box.Background = dangerBg;
            }
            else if (isFocused)
            {
                box.BorderBrush = accentBorder;
                box.BorderThickness = new Thickness(1.5);
                box.Background = accentBg;
            }
            else if (isFilled)
            {
                box.BorderBrush = filledBorder;
                box.BorderThickness = new Thickness(1.25);
                box.Background = cardBg;
            }
            else
            {
                box.BorderBrush = defaultBorder;
                box.BorderThickness = new Thickness(1);
                box.Background = subtleBg;
            }
        }
    }

    private static bool TryGetIndex(TextBox tb, out int idx)
    {
        if (tb.Tag is string s && int.TryParse(s, out idx))
        {
            return true;
        }

        idx = -1;
        return false;
    }
}
