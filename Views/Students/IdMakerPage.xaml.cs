using System.Runtime.InteropServices.WindowsRuntime;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class IdMakerPage : Page
{
    private readonly AppSessionContext _session;
    private readonly StudentManagementService _students;
    private readonly AppFeedbackService _feedback;
    private CancellationTokenSource? _search;
    private int _draftVersion;
    private bool _active;
    private bool _busy;

    public sealed record StudentChoice(string RecordId, string Name, string Number, string Program, string Label)
    {
        public override string ToString() => Label;
    }

    public IdMakerPage()
    {
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _students = App.Services.GetRequiredService<StudentManagementService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();
        InitializeComponent();
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    internal Window? PickerOwner { get; set; }

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        PickerOwner = e.Parameter as Window;
    }

    private bool CanUse => _session.IsAuthenticated && _session.IsSystemAdmin;

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        _active = true;
        _session.ContextChanged += ResetForContext;
        _session.SessionChanged += ResetForContext;
        CheckTemplateScope();
        Reset();
        SyncSelection(true);
        QueueFit();
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _active = false;
        _session.ContextChanged -= ResetForContext;
        _session.SessionChanged -= ResetForContext;
        Reset();
    }

    private void ResetForContext(object? sender, EventArgs e)
    {
        void ClearIfLoaded() { if (_active) { CheckTemplateScope(); Reset(); } }
        if (DispatcherQueue.HasThreadAccess) ClearIfLoaded();
        else DispatcherQueue.TryEnqueue(ClearIfLoaded);
    }

    private void Reset()
    {
        ++_draftVersion;
        _search?.Cancel();
        _search = null;
        ResetStudentSearch();
        NameBox.Text = "";
        NumberBox.Text = "";
        ProgramBox.Text = "";
        SchoolBox.Text = CanUse
            ? _session.Context?.CurrentSchool?.Name ?? _session.Branding?.OrganizationShortName ?? ""
            : "";
        YearBox.Text = _session.Context?.SchoolYearString ?? "";
        ReturnBox.Text = "Please return this card to the school registrar.";
        ClearStudentLink();
        Notice.IsOpen = false;
        Workspace.IsEnabled = DesignerTools.IsEnabled = CanUse && !_busy;
        Redraw();
        if (_active && !CanUse)
            Report(InfoBarSeverity.Warning, "ID Maker requires a KoAkademy administrator account.");
    }

    private void Clear_Click(object sender, RoutedEventArgs e) { if (CanEdit) Reset(); }


    private static string FirstText(string? preferred, string? alternate) =>
        string.IsNullOrWhiteSpace(preferred) ? (alternate ?? "").Trim() : preferred.Trim();

    private async void Photo_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _assetBusy || _choosingInspectorImage) return;
        _choosingInspectorImage = true;
        SyncInspectorMedia();
        var version = _draftVersion;
        PhotoButton.IsEnabled = false;
        try
        {
            var file = await PickImageAsync();
            if (file is null || !CanEdit || version != _draftVersion) return;
            var bytes = await ReadLimitedAsync(file, LocalStudentIdMedia.MaxPhotoBytes);
            var photo = await DecodeAsync(bytes);
            if (!CanEdit || version != _draftVersion) return;
            CancelHydration();
            ++_draftVersion;
            _photo = photo;
            _pickedPhotoBytes = bytes;
            _photoSource = "Chosen file · this card only until saved";
            SyncStudentButtons();
            Notice.IsOpen = false;
            Redraw();
        }
        catch (Exception)
        {
            if (_active && version == _draftVersion) Report(InfoBarSeverity.Error, "Choose a JPG or PNG photo no larger than 12 MB.");
        }
        finally { PhotoButton.IsEnabled = true; _choosingInspectorImage = false; SyncInspectorMedia(); }
    }

    private void RemovePhoto_Click(object sender, RoutedEventArgs e)
    {
        ++_draftVersion;
        CancelHydration();
        _photo = null; _pickedPhotoBytes = null;
        _photoSource = "Cleared from this card";
        SyncStudentButtons();
        Redraw();
    }

    private void Details_Changed(object sender, TextChangedEventArgs e) => Redraw();

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUse || _busy || PickerOwner is not { } owner) return;
        if (!_session.IsDemoPreview && _linkedStudent is not null && !_hasVerifiedLinkedRecord)
        {
            Report(InfoBarSeverity.Warning, "Reload the linked student before exporting this card.");
            return;
        }
        if (string.IsNullOrWhiteSpace(SchoolBox.Text) || string.IsNullOrWhiteSpace(NameBox.Text) ||
            string.IsNullOrWhiteSpace(NumberBox.Text) || (!_session.IsDemoPreview && _photo is null))
        {
            Report(InfoBarSeverity.Warning, "Enter the school, name and student ID number, and choose a photo before exporting.");
            return;
        }

        var version = _draftVersion;
        var audit = CurrentAuditTarget();
        _busy = true;
        Workspace.IsEnabled = DesignerTools.IsEnabled = false;
        try
        {
            var bytes = await RenderPdfAsync();
            if (!_active || !CanUse || version != _draftVersion) return;
            var picker = new FileSavePicker { SuggestedFileName = _session.IsDemoPreview ? "sample-student-id" : "student-id" };
            picker.FileTypeChoices.Add("PDF", [".pdf"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
            var file = await picker.PickSaveFileAsync();
            if (file is null || !_active || !CanUse || version != _draftVersion) return;
            using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
            using var output = stream.AsStreamForWrite();
            output.SetLength(0);
            await output.WriteAsync(bytes);
            await output.FlushAsync();
            var recorded = audit is null ? default : await RecordCardAuditAsync(audit, "pdf_exported");
            if (!_active || version != _draftVersion) return;
            var auditNote = audit is null ? "" : recorded.Server ? " Export recorded in KoAkademy history." :
                recorded.Workstation ? " Export recorded on this PC only." : " Export history could not be saved.";
            Report(audit is not null && !recorded.Server ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                "Saved both sides. This is an export, not a confirmed print." + auditNote);
        }
        catch (Exception)
        {
            if (_active && version == _draftVersion) Report(InfoBarSeverity.Error, "The card could not be exported. Leave the editor open and try saving to a writable folder.");
        }
        finally
        {
            _busy = false;
            Workspace.IsEnabled = DesignerTools.IsEnabled = CanUse && !_busy;
        }
    }

#if DEBUG
    internal async Task<byte[]> ExportSampleForPreviewAsync(bool portrait = true)
    {
        if (!_session.IsDemoPreview) throw new InvalidOperationException("Sample capture requires offline preview.");
        QueryBox.Text = "2024-0192";
        await SearchStudentsAsync(QueryBox.Text, debounce: false);
        if (QueryBox.ItemsSource is not IReadOnlyList<StudentChoice> matches || matches.Count == 0)
            throw new InvalidOperationException("Student picker did not provide matching suggestions.");
        await SelectStudentSuggestionAsync(matches[0]);
        if (NumberBox.Text != "2024-0192" || string.IsNullOrWhiteSpace(NameBox.Text))
            throw new InvalidOperationException("Sample lookup did not populate the card.");
        if (_linkedStudent?.RecordId != "1" || SavePhotoButton.IsEnabled || SaveSignatureButton.IsEnabled)
            throw new InvalidOperationException("Sample binding or media write guard failed.");
        if (_pickedPhotoBytes is not null || _pickedSignatureBytes is not null)
            throw new InvalidOperationException("Unexpected media carried into the fixture student.");
        OrientationBox.SelectedIndex = portrait ? 0 : 1;
        var layoutData = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(_layout, IdCardTemplateJson.Default.IdCardTemplate);
        System.Text.Json.JsonSerializer.Deserialize(layoutData, IdCardTemplateJson.Default.IdCardTemplate)!.Validate();
        if (System.Text.Encoding.UTF8.GetString(layoutData).Contains(NumberBox.Text, StringComparison.Ordinal) ||
            System.Text.Encoding.UTF8.GetString(layoutData).Contains(NameBox.Text, StringComparison.Ordinal))
            throw new InvalidOperationException("Template contains student data.");
        ShowSide(false);
        if (_front || !Layers.Any(l => l.Kind == "return")) throw new InvalidOperationException("Back side did not open.");
        ShowSide(true);
        _selected = Layers.Single(l => l.Kind == "name");
        _selected.X += 3;
        Clamp(_selected);
        Redraw();
        SyncSelection(true);
        VerifyTransformMathForPreview();
        await VerifyLayerInspectorForPreviewAsync();
        await Task.Delay(150);
        var data = await RenderPdfAsync();
        using var stream = new InMemoryRandomAccessStream();
        using var sink = stream.AsStreamForWrite();
        await sink.WriteAsync(data);
        await sink.FlushAsync();
        stream.Seek(0);
        var document = await Windows.Data.Pdf.PdfDocument.LoadFromStreamAsync(stream);
        if (document.PageCount != 2) throw new InvalidOperationException("Expected front and back pages.");
        for (uint i = 0; i < document.PageCount; i++)
        {
            using var page = document.GetPage(i);
            if (Math.Abs(page.Size.Width - (portrait ? 53.98 : 85.6) * 96 / 25.4) > 1 ||
                Math.Abs(page.Size.Height - (portrait ? 85.6 : 53.98) * 96 / 25.4) > 1)
                throw new InvalidOperationException("Export did not preserve CR80 dimensions.");
        }
        return data;
    }
#endif

    private async Task<byte[]> RenderPdfAsync()
    {
        var restoreSide = _front;
        var portrait = _layout.Portrait;
        var pixelWidth = portrait ? Cr80CardPdf.PixelHeight : Cr80CardPdf.PixelWidth;
        var pixelHeight = portrait ? Cr80CardPdf.PixelWidth : Cr80CardPdf.PixelHeight;
        try
        {
            _front = true;
            Redraw();
            await Task.Delay(90);
            var front = await ReadCardPixelsAsync(CardSurface, pixelWidth, pixelHeight);
            _front = false;
            Redraw();
            await Task.Delay(90);
            var back = await ReadCardPixelsAsync(CardSurface, pixelWidth, pixelHeight);
            return Cr80CardPdf.Create(front, back, portrait);
        }
        finally { _front = restoreSide; Redraw(); }
    }

    private static async Task<byte[]> ReadCardPixelsAsync(UIElement card, int width, int height)
    {
        var render = new RenderTargetBitmap();
        await render.RenderAsync(card, width, height);
        if (render.PixelWidth != width || render.PixelHeight != height)
            throw new InvalidOperationException("Card did not render at the expected pixel dimensions.");
        return (await render.GetPixelsAsync()).ToArray();
    }

    private void Report(InfoBarSeverity severity, string message)
    {
        Notice.Severity = severity;
        Notice.Message = message;
        Notice.IsOpen = true;
        _feedback.Show(severity, message, title: "ID Maker");
    }
}
