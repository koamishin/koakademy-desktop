using System.Runtime.InteropServices.WindowsRuntime;
using KoAkademyDesktop.Services.Documents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class IdMakerPage
{
    private sealed record AuditTarget(string Scope, string RecordId, string Name, string? Operator);
    private readonly record struct AuditSave(bool Workstation, bool Server);
    private bool _auditBusy;

    private AuditTarget? CurrentAuditTarget() =>
        CanUse && _active && _hasVerifiedLinkedRecord && _linkedStudent is { } linked && StudentMediaScope() is { } scope
            ? new AuditTarget(scope, linked.RecordId, linked.Name, _session.User?.Name)
            : null;

    private bool SameAuditTarget(AuditTarget target) =>
        CurrentAuditTarget() is { } current && current.Scope == target.Scope && current.RecordId == target.RecordId;

    private void SyncAuditButtons()
    {
        if (HistoryButton is null || RecordRequestButton is null || RecordUpdatedButton is null ||
            RecordPrintedButton is null || SaveServerSignatureButton is null) return;
        var enabled = !_auditBusy && !_assetBusy && CurrentAuditTarget() is not null;
        HistoryButton.IsEnabled = RecordRequestButton.IsEnabled = RecordUpdatedButton.IsEnabled = RecordPrintedButton.IsEnabled = enabled;
        SaveServerSignatureButton.IsEnabled = enabled && _signature is not null && (_pickedSignatureBytes is not null || (_hasLocalSignature && !_usingServerSignature));
    }

    private DesktopDocumentService IdDocuments => App.Services.GetRequiredService<DesktopDocumentService>();

    private async Task<AuditSave> RecordCardAuditAsync(AuditTarget target, string type, bool workstationOnly = false)
    {
        var operation = Guid.NewGuid();
        var row = new StudentIdAuditEvent(operation, type, DateTimeOffset.UtcNow, target.Operator);
        var workstation = false;
        var server = false;
        try
        {
            await new WorkstationIdAudit(target.Scope, target.RecordId).AppendAsync(row);
            workstation = true;
        }
        catch (Exception) { /* The server may still be available. */ }
        if (!workstationOnly && SameAuditTarget(target))
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
                server = await IdDocuments.RecordIdAuditAsync(target.RecordId, new StudentIdAuditRequest(operation, type), timeout.Token) is not null;
            }
            catch (Exception) { /* Keep the workstation record; do not misreport a server save. */ }
        }
        return new AuditSave(workstation, server);
    }

    private async void RecordRequest_Click(object sender, RoutedEventArgs e) =>
        await ConfirmAuditAsync("request_recorded", "Record an ID request", "This records a request only. It does not export or print a card.");

    private async void RecordUpdated_Click(object sender, RoutedEventArgs e) =>
        await ConfirmAuditAsync("card_updated", "Record a card update", "Record that you updated this student's card. This saves the audit event, not a copy of the card.");

    private async void RecordPrinted_Click(object sender, RoutedEventArgs e) =>
        await ConfirmAuditAsync("print_confirmed", "Confirm a physical print",
            "Only confirm after the printer produced a usable card. A PDF export or sending a job to the printer is not a confirmed print.");

    private async Task ConfirmAuditAsync(string type, string title, string explanation)
    {
        if (!CanEdit || _auditBusy || CurrentAuditTarget() is not { } target) return;
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = title,
            Content = new TextBlock { Text = $"{target.Name}\n\n{explanation}", TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "Record", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || !SameAuditTarget(target)) return;
        _auditBusy = true; SyncAuditButtons();
        try
        {
            var result = await RecordCardAuditAsync(target, type);
            if (SameAuditTarget(target)) ReportAuditOutcome(result);
        }
        finally { _auditBusy = false; SyncAuditButtons(); }
    }

    private void ReportAuditOutcome(AuditSave result)
    {
        if (result.Server) Report(InfoBarSeverity.Success, "Recorded in KoAkademy history.");
        else if (result.Workstation) Report(InfoBarSeverity.Warning, "Recorded on this PC only. KoAkademy did not confirm the event.");
        else Report(InfoBarSeverity.Error, "Could not save this event on this PC or in KoAkademy.");
    }

    private static string EventLabel(string type) => type switch
    {
        "request_recorded" => "ID requested",
        "card_updated" => "Card updated",
        "pdf_exported" => "PDF exported",
        "print_submitted_duplex" => "Front and back sent together to Windows print queue",
        "print_submitted_front" => "Front sent to Windows print queue",
        "print_submitted_back" => "Back sent to Windows print queue",
        "print_confirmed" => "Physical print confirmed by staff",
        "signature_updated" => "Signature saved to KoAkademy",
        "photo_saved_local" => "Photo saved on this PC",
        "signature_saved_local" => "Signature saved on this PC",
        "photo_removed_local" => "Saved photo removed from this PC",
        "signature_removed_local" => "Saved signature removed from this PC",
        _ => "ID activity",
    };

    private async void History_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _auditBusy || CurrentAuditTarget() is not { } target) return;
        _auditBusy = true; SyncAuditButtons();
        try
        {
            IReadOnlyList<StudentIdAuditEvent> local = [];
            StudentIdAuditPage? page = null;
            var remoteRows = new List<StudentIdAuditEvent>();
            var localUnavailable = false;
            try { local = await new WorkstationIdAudit(target.Scope, target.RecordId).ReadRecentAsync(); }
            catch (Exception) { localUnavailable = true; }
            if (SameAuditTarget(target))
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
                    page = await IdDocuments.ReadIdAuditAsync(target.RecordId, timeout.Token);
                    if (page?.Data is { } rows) remoteRows.AddRange(rows);
                }
                catch (Exception) { }
            }
            if (!SameAuditTarget(target)) return;
            var items = new ListView { SelectionMode = ListViewSelectionMode.None, MinHeight = 180, MaxHeight = 375 };
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var more = new Button { Content = "Load older server events", Visibility = Visibility.Collapsed };
            void ShowRows(string? error = null)
            {
                items.Items.Clear();
                var remote = remoteRows.ToLookup(x => x.OperationId);
                var ordered = remoteRows.Concat(local.Where(x => !remote.Contains(x.OperationId)))
                    .DistinctBy(x => x.OperationId).OrderByDescending(x => x.OccurredAt);
                foreach (var row in ordered.Take(500))
                {
                    var origin = remote.Contains(row.OperationId) ? "KoAkademy" : "This PC";
                    var actor = row.ActorName ?? (row.ActorId is > 0 ? $"Staff #{row.ActorId}" : null);
                    var block = new StackPanel { Spacing = 2, Margin = new Thickness(0, 5, 0, 5) };
                    block.Children.Add(new TextBlock { Text = EventLabel(row.EventType), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                    block.Children.Add(new TextBlock { Text = $"{row.OccurredAt.ToLocalTime():g} · {origin}" +
                        (string.IsNullOrWhiteSpace(actor) ? "" : $" · {actor}"), TextWrapping = TextWrapping.Wrap });
                    items.Items.Add(block);
                }
                var text = page is null ? "Server history is unavailable. Showing only records on this PC." : "Recent KoAkademy and workstation events.";
                if (localUnavailable) text += " Workstation history could not be read.";
                if (items.Items.Count == 0) text += " No events are available.";
                status.Text = error is null ? text : text + " " + error;
                more.Visibility = page?.Meta is { } meta && meta.CurrentPage < meta.LastPage && remoteRows.Count < 450
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            more.Click += async (_, _) =>
            {
                if (!SameAuditTarget(target) || page?.Meta is not { } meta || !more.IsEnabled) return;
                more.IsEnabled = false;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
                    var next = await IdDocuments.ReadIdAuditAsync(target.RecordId, timeout.Token, meta.CurrentPage + 1);
                    if (!SameAuditTarget(target)) return;
                    if (next?.Meta?.CurrentPage != meta.CurrentPage + 1 || next.Data is not { } rows)
                    {
                        ShowRows("Could not load older events.");
                        return;
                    }
                    page = next;
                    remoteRows.AddRange(rows);
                    ShowRows();
                }
                catch (Exception) { ShowRows("Could not load older events."); }
                finally { more.IsEnabled = true; }
            };
            ShowRows();
            var content = new StackPanel { Spacing = 10, MaxWidth = 560 };
            content.Children.Add(status);
            content.Children.Add(items);
            content.Children.Add(more);
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = $"ID history · {target.Name}", Content = content, CloseButtonText = "Done" };
            await dialog.ShowAsync();
        }
        finally { _auditBusy = false; SyncAuditButtons(); }
    }

    private async Task<BitmapImage?> ReadSignatureFromKoAkademyAsync(string studentId, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var image = await IdDocuments.ReadServerSignatureAsync(studentId, timeout.Token);
            return image is null ? null : await DecodeAsync(image);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    private async void SaveServerSignature_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _auditBusy || CurrentAuditTarget() is not { } target ||
            (_signature is null || (_pickedSignatureBytes is null && (!_hasLocalSignature || _usingServerSignature)))) return;
        var version = _draftVersion;
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "Save signature to KoAkademy?",
            Content = new TextBlock { Text = $"This uploads the selected signature for {target.Name}, replaces their current ID Maker signature, and records the update in history.", TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "Save to KoAkademy", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || !SameAuditTarget(target) || version != _draftVersion) return;
        _auditBusy = true; SyncAuditButtons();
        try
        {
            var bytes = _pickedSignatureBytes ?? await LocalStudentIdMedia.ReadAsync(target.Scope, target.RecordId, true);
            if (bytes is null) throw new InvalidDataException("No signature file was selected.");
            var png = await PrepareSignaturePngAsync(bytes);
            if (!SameAuditTarget(target) || version != _draftVersion) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var receipt = await IdDocuments.UploadServerSignatureAsync(target.RecordId, png, Guid.NewGuid(), timeout.Token);
            if (receipt is null)
            {
                if (SameAuditTarget(target)) Report(InfoBarSeverity.Warning, "KoAkademy did not confirm this save. Check server access or use Save signature on this PC.");
                return;
            }
            try { await new WorkstationIdAudit(target.Scope, target.RecordId).AppendAsync(receipt); } catch (Exception) { }
            if (!SameAuditTarget(target) || version != _draftVersion) return;
            var bitmap = await DecodeAsync(png);
            if (!SameAuditTarget(target) || version != _draftVersion) return;
            _signature = bitmap;
            _usingServerSignature = true;
            _pickedSignatureBytes = null;
            _signatureSource = "Saved signature · KoAkademy";
            SyncStudentButtons(); Redraw();
            Report(InfoBarSeverity.Success, "Signature saved to KoAkademy and recorded in history.");
        }
        catch (Exception)
        {
            if (SameAuditTarget(target)) Report(InfoBarSeverity.Error, "The signature save could not be verified. Use a clear JPG or PNG and check the server before retrying.");
        }
        finally { _auditBusy = false; SyncAuditButtons(); }
    }

    private static async Task<byte[]> PrepareSignaturePngAsync(byte[] bytes)
    {
        using var source = new InMemoryRandomAccessStream();
        await source.WriteAsync(bytes.AsBuffer());
        source.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(source);
        if (decoder.DecoderInformation.CodecId != BitmapDecoder.JpegDecoderId &&
            decoder.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId ||
            (ulong)decoder.PixelWidth * decoder.PixelHeight > 32_000_000)
            throw new InvalidDataException("Unsupported signature image.");
        var scale = Math.Min(1.0, 900.0 / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var width = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * scale));
        var height = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * scale));
        var transform = new BitmapTransform { ScaledWidth = width, ScaledHeight = height };
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, width, height, 96, 96, pixels.DetachPixelData());
        await encoder.FlushAsync();
        if (output.Size == 0 || output.Size > DesktopDocumentService.ServerSignatureLimit) throw new InvalidDataException("Signature is too large.");
        output.Seek(0);
        using var reader = new DataReader(output.GetInputStreamAt(0));
        var result = new byte[(int)output.Size];
        if (await reader.LoadAsync((uint)result.Length) != result.Length) throw new InvalidDataException("Signature could not be read.");
        reader.ReadBytes(result);
        return result;
    }
}
