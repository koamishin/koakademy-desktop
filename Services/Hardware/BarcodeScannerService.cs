using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using KoAkademyDesktop.Services.Auth;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace KoAkademyDesktop.Services.Hardware;

public enum ScanCodeKind
{
    StudentId = 0,
    DocumentControlNo = 1,
    ReceiptNumber = 2,
    VerificationUrl = 3,
    Generic = 4,
}

public sealed class BarcodeScanEventArgs(
    string rawValue,
    string normalizedToken,
    ScanCodeKind kind,
    DateTimeOffset scannedAt) : EventArgs
{
    public string RawValue { get; } = rawValue;
    public string NormalizedToken { get; } = normalizedToken;
    public ScanCodeKind Kind { get; } = kind;
    public DateTimeOffset ScannedAt { get; } = scannedAt;
}

/// <summary>
/// Global USB HID keyboard-wedge barcode &amp; QR scanner listener.
/// Detects rapid scanner keystroke bursts (&lt;45 ms inter-keystroke timing ending in Enter)
/// without interfering with normal human typing in text inputs.
/// </summary>
public sealed partial class BarcodeScannerService
{
    private const long MaxInterKeystrokeMs = 55;
    private const double MaxAverageKeystrokeMs = 45.0;
    private const int MinScanLength = 4;

    private readonly ServerProfileService _profileService;
    private readonly StringBuilder _buffer = new();
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

    private UIElement? _attachedRoot;
    private long _lastKeystrokeMs;
    private long _burstStartMs;
    private int _burstCharCount;

    public BarcodeScannerService(ServerProfileService profileService)
    {
        _profileService = profileService;
    }

    public event EventHandler<BarcodeScanEventArgs>? ScanDetected;

    public bool IsEnabled => _profileService.Preferences.EnableGlobalBarcodeScanner;

    public void AttachToRoot(UIElement root)
    {
        if (_attachedRoot is not null)
        {
            _attachedRoot.CharacterReceived -= Root_CharacterReceived;
            _attachedRoot.PreviewKeyDown -= Root_PreviewKeyDown;
        }

        _attachedRoot = root;
        _attachedRoot.CharacterReceived += Root_CharacterReceived;
        _attachedRoot.PreviewKeyDown += Root_PreviewKeyDown;
    }

    public void SimulateScan(string rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return;
        }

        var args = ParseScan(rawValue.Trim());
        ScanDetected?.Invoke(this, args);
    }

    public static BarcodeScanEventArgs ParseScan(string rawValue)
    {
        var trimmed = rawValue.Trim();
        var kind = ScanCodeKind.Generic;
        var token = trimmed;

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            kind = ScanCodeKind.VerificationUrl;
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0)
            {
                token = Uri.UnescapeDataString(segments[^1]);
            }
        }
        else if (trimmed.StartsWith("OR-", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("TX-", StringComparison.OrdinalIgnoreCase))
        {
            kind = ScanCodeKind.ReceiptNumber;
        }
        else if (trimmed.StartsWith("KOA-", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("COR-", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ASM-", StringComparison.OrdinalIgnoreCase))
        {
            kind = ScanCodeKind.DocumentControlNo;
        }
        else if (trimmed.StartsWith("ID:", StringComparison.OrdinalIgnoreCase))
        {
            kind = ScanCodeKind.StudentId;
            token = trimmed[3..].Trim();
        }
        else if (trimmed.StartsWith("STU:", StringComparison.OrdinalIgnoreCase))
        {
            kind = ScanCodeKind.StudentId;
            token = trimmed[4..].Trim();
        }
        else if (trimmed.Contains('@', StringComparison.Ordinal) || StudentIdRegex().IsMatch(trimmed))
        {
            kind = ScanCodeKind.StudentId;
        }

        return new BarcodeScanEventArgs(trimmed, token, kind, DateTimeOffset.Now);
    }

    private void Root_CharacterReceived(UIElement sender, CharacterReceivedRoutedEventArgs args)
    {
        if (!IsEnabled || IsEditableControlFocused(sender.XamlRoot))
        {
            ResetBuffer();
            return;
        }

        var ch = args.Character;
        if (ch is '\r' or '\n')
        {
            TryCommitBuffer();
            return;
        }

        if (ch < 32 || ch > 126)
        {
            return;
        }

        var now = _stopwatch.ElapsedMilliseconds;
        if (_buffer.Length == 0 || (now - _lastKeystrokeMs) > MaxInterKeystrokeMs)
        {
            _buffer.Clear();
            _burstStartMs = now;
            _burstCharCount = 0;
        }

        _buffer.Append(ch);
        _burstCharCount++;
        _lastKeystrokeMs = now;
    }

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!IsEnabled || IsEditableControlFocused(_attachedRoot?.XamlRoot))
        {
            return;
        }

        if (args.Key == VirtualKey.Enter && _buffer.Length >= MinScanLength)
        {
            if (TryCommitBuffer())
            {
                args.Handled = true;
            }
        }
    }

    private bool TryCommitBuffer()
    {
        var raw = _buffer.ToString().Trim();
        var count = _burstCharCount;
        var elapsed = Math.Max(1, _lastKeystrokeMs - _burstStartMs);
        ResetBuffer();

        if (raw.Length < MinScanLength || count < MinScanLength)
        {
            return false;
        }

        var avgMs = (double)elapsed / Math.Max(1, count - 1);
        if (avgMs > MaxAverageKeystrokeMs)
        {
            return false;
        }

        var parsed = ParseScan(raw);
        ScanDetected?.Invoke(this, parsed);
        return true;
    }

    private void ResetBuffer()
    {
        _buffer.Clear();
        _burstCharCount = 0;
        _burstStartMs = 0;
        _lastKeystrokeMs = 0;
    }

    private static bool IsEditableControlFocused(XamlRoot? xamlRoot)
    {
        if (xamlRoot is null)
        {
            return false;
        }

        var focused = FocusManager.GetFocusedElement(xamlRoot);
        return focused is TextBox or PasswordBox or RichEditBox or AutoSuggestBox or NumberBox;
    }

    [GeneratedRegex(@"^(?:[A-Z]{2,5}-)?\d{4}-\d{3,6}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StudentIdRegex();
}
