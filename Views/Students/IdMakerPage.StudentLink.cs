using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class IdMakerPage
{
    private StudentChoice? _linkedStudent;
    private CancellationTokenSource? _hydrateStudent;
    private byte[]? _pickedPhotoBytes;
    private byte[]? _pickedSignatureBytes;
    private bool _hasLocalPhoto;
    private bool _hasLocalSignature, _usingServerSignature;
    private bool _assetBusy, _hasVerifiedLinkedRecord;
    private string _photoSource = "No student photo";
    private string _signatureSource = "No student signature";

    private string? StudentMediaScope()
    {
        if (!CanUse || _session.IsDemoPreview || _session.ActiveServer is not { } server ||
            _session.User is not { Id: > 0 } user || _session.Context?.CurrentSchoolId is not > 0)
            return null; // Do not save actual media to preview or an ambiguous school scope.
        var host = server.BaseUrl.TrimEnd('/');
        return FormattableString.Invariant($"{host.Length}:{host}:{_session.Context.CurrentSchoolId.Value}:{user.Id}");
    }

    private void CancelHydration()
    {
        var pending = _hydrateStudent;
        _hydrateStudent = null;
        pending?.Cancel();
    }

    private void ClearStudentLink()
    {
        CancelHydration();
        _linkedStudent = null;
        _hasVerifiedLinkedRecord = false;
        ClearCardMedia();
        StudentSyncStatus.Text = "Select a student to link this card to their KoAkademy record.";
        SyncStudentButtons();
    }

    private void ClearCardMedia()
    {
        _photo = null; _signature = null;
        _pickedPhotoBytes = null; _pickedSignatureBytes = null;
        _hasLocalPhoto = false; _hasLocalSignature = false; _usingServerSignature = false;
        _photoSource = "No student photo"; _signatureSource = "No student signature";
    }

    private void SyncStudentButtons()
    {
        if (PhotoSourceLabel is null || SignatureSourceLabel is null) return;
        var linked = _linkedStudent is not null;
        var canSave = linked && _hasVerifiedLinkedRecord && !_assetBusy && StudentMediaScope() is not null;
        RefreshStudentButton.IsEnabled = linked && !_assetBusy;
        SavePhotoButton.IsEnabled = canSave && _pickedPhotoBytes is not null;
        SaveSignatureButton.IsEnabled = canSave && _pickedSignatureBytes is not null;
        ForgetPhotoButton.IsEnabled = canSave && _hasLocalPhoto;
        ForgetSignatureButton.IsEnabled = canSave && _hasLocalSignature;
        PhotoSourceLabel.Text = _photoSource;
        SignatureSourceLabel.Text = _signatureSource;
        SyncAuditButtons();
        SyncInspectorMedia();
    }

    private async void RefreshStudent_Click(object sender, RoutedEventArgs e)
    {
        if (_linkedStudent is not { } student || !CanEdit || _assetBusy) return;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Reload student record?",
            Content = "This replaces card-only field edits and unsaved image picks with the latest KoAkademy information and any saved workstation images.",
            PrimaryButtonText = "Reload", CloseButtonText = "Keep editing", DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary ||
            !CanEdit || !ReferenceEquals(student, _linkedStudent)) return;
        await BindStudentAsync(student);
    }

    private async Task BindStudentAsync(StudentChoice student)
    {
        if (!_active || !CanUse || _busy) return;
        CancelHydration();
        var version = ++_draftVersion;
        using var operation = new CancellationTokenSource();
        _hydrateStudent = operation;
        var scope = StudentMediaScope();
        _linkedStudent = student;
        _hasVerifiedLinkedRecord = false;
        ClearCardMedia();
        NameBox.Text = student.Name ?? "";
        NumberBox.Text = student.Number;
        ProgramBox.Text = student.Program;
        YearBox.Text = _session.Context?.SchoolYearString ?? "";
        StudentSyncStatus.Text = "Loading the linked student record…";
        Notice.IsOpen = false;
        SyncStudentButtons();
        Redraw();

        bool Current() => _active && CanUse && version == _draftVersion &&
            ReferenceEquals(_linkedStudent, student) && ReferenceEquals(operation, _hydrateStudent);
        try
        {
            // Keep demonstration data independent of the student's real media.
            if (_session.IsDemoPreview)
            {
                StudentSyncStatus.Text = "Linked to a sample student. No real student records are used.";
                return;
            }

            var detailResult = await _students.GetStudentDetailAsync(student.RecordId, operation.Token, bypassCache: true, hydrateChecklist: false);
            if (!Current()) return;
            if (!detailResult.IsSuccess || detailResult.Data is not { IsTrashed: false } detail ||
                !string.Equals(detail.Id, student.RecordId, StringComparison.Ordinal))
            {
                _linkedStudent = null;
                NameBox.Text = ""; NumberBox.Text = ""; ProgramBox.Text = "";
                StudentSyncStatus.Text = "The live record could not be verified. Search again before issuing a card.";
                return;
            }

            _hasVerifiedLinkedRecord = true;
            NameBox.Text = FirstText(detail.FullName, student.Name);
            NumberBox.Text = FirstText(detail.StudentId, detail.Lrn);
            ProgramBox.Text = string.Join(" · ", new[] { FirstText(detail.ProgramTitle, detail.Program), detail.YearLevel }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
            StudentSyncStatus.Text = $"Linked to {NameBox.Text} · refreshed at {DateTime.Now:t}";
            Redraw();
            var savedPhoto = scope is null ? null : await ReadSavedSafelyAsync(scope, student.RecordId, false, operation.Token);
            if (!Current()) return;
            if (savedPhoto is not null)
            {
                _photo = savedPhoto;
                _hasLocalPhoto = true;
                _photoSource = "Saved photo · this PC";
            }
            var savedSign = scope is null ? null : await ReadSavedSafelyAsync(scope, student.RecordId, true, operation.Token);
            if (!Current()) return;
            if (savedSign is not null)
            {
                _signature = savedSign;
                _hasLocalSignature = true;
                _signatureSource = "Saved signature · this PC";
            }
            SyncStudentButtons();
            Redraw();

            var serverSignature = await ReadSignatureFromKoAkademyAsync(student.RecordId, operation.Token);
            if (!Current()) return;
            if (serverSignature is not null)
            {
                _signature = serverSignature;
                _usingServerSignature = true;
                _signatureSource = "Saved signature · KoAkademy";
            }

            if (_photo is null)
            {
                var dossier = await _students.GetDocumentDossierAsync(student.RecordId, operation.Token);
                if (!Current()) return;
                var slot = dossier.Data?.Slots?.FirstOrDefault(s =>
                    StudentManagementService.MapSlotKeyToBackendDocumentType(s.Key) == "picture_1x1" &&
                    s.HasFile && string.Equals(s.Status, "verified", StringComparison.OrdinalIgnoreCase));
                if (dossier.IsSuccess && slot is not null)
                {
                    var docs = App.Services.GetRequiredService<DesktopDocumentService>();
                    var bytes = await docs.FetchIdPhotoAsync(student.RecordId, operation.Token);
                    if (!Current()) return;
                    if (bytes is not null)
                    {
                        var image = await DecodeAsync(bytes);
                        if (!Current()) return;
                        _photo = image;
                        _photoSource = "Verified 1×1 photo · KoAkademy";
                    }
                }
                if (_photo is null) _photoSource = "No verified JPG/PNG from KoAkademy. Choose a photo.";
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception)
        {
            if (Current())
            {
                if (!_hasVerifiedLinkedRecord)
                    StudentSyncStatus.Text = "The live record could not be verified. Reload the student before issuing a card.";
                else
                    StudentSyncStatus.Text = "Student linked. An image could not be loaded; choose a file or reload.";
            }
        }
        finally
        {
            if (ReferenceEquals(_hydrateStudent, operation))
            {
                _hydrateStudent = null;
                SyncStudentButtons();
                Redraw();
            }
        }
    }

    private static async Task<BitmapImage?> ReadSavedSafelyAsync(string scope, string id, bool signature, CancellationToken ct)
    {
        try
        {
            var saved = await LocalStudentIdMedia.ReadAsync(scope, id, signature, ct);
            return saved is null ? null : await DecodeAsync(saved);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
    }

    private async void SavePhotoForStudent_Click(object sender, RoutedEventArgs e) => await SaveMediaAsync(false);
    private async void SaveSignatureForStudent_Click(object sender, RoutedEventArgs e) => await SaveMediaAsync(true);

    private async Task SaveMediaAsync(bool signature)
    {
        if (!CanEdit || _assetBusy || !_hasVerifiedLinkedRecord || StudentMediaScope() is not { } scope || _linkedStudent is not { } student ||
            (signature ? _pickedSignatureBytes : _pickedPhotoBytes) is not { } bytes) return;
        _assetBusy = true;
        var version = _draftVersion;
        SyncStudentButtons();
        try
        {
            var audit = CurrentAuditTarget();
            await LocalStudentIdMedia.SaveAsync(scope, student.RecordId, signature, bytes);
            if (audit is not null) await RecordCardAuditAsync(audit, signature ? "signature_saved_local" : "photo_saved_local", workstationOnly: true);
            if (!_active || version != _draftVersion) return;
            if (signature) { _hasLocalSignature = true; _pickedSignatureBytes = null; _signatureSource = "Saved signature · this PC"; }
            else { _hasLocalPhoto = true; _pickedPhotoBytes = null; _photoSource = "Saved photo · this PC"; }
        }
        catch (Exception)
        {
            if (_active && version == _draftVersion)
                Report(InfoBarSeverity.Error, "Could not save this image for the student on this PC.");
        }
        finally { _assetBusy = false; SyncStudentButtons(); }
    }

    private async void ForgetPhoto_Click(object sender, RoutedEventArgs e) => await ForgetMediaAsync(false);
    private async void ForgetSignature_Click(object sender, RoutedEventArgs e) => await ForgetMediaAsync(true);

    private async Task ForgetMediaAsync(bool signature)
    {
        if (!CanEdit || _assetBusy || !_hasVerifiedLinkedRecord || StudentMediaScope() is not { } scope || _linkedStudent is not { } student) return;
        var kind = signature ? "signature" : "photo";
        var version = _draftVersion;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = $"Remove the saved {kind}?",
            Content = "Only the copy saved by ID Maker on this Windows account will be removed. KoAkademy records won't change.",
            PrimaryButtonText = "Remove saved copy", CloseButtonText = "Keep it", DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary || !CanEdit || version != _draftVersion) return;
        _assetBusy = true;
        SyncStudentButtons();
        try
        {
            var audit = CurrentAuditTarget();
            await LocalStudentIdMedia.RemoveAsync(scope, student.RecordId, signature);
            if (audit is not null) await RecordCardAuditAsync(audit, signature ? "signature_removed_local" : "photo_removed_local", workstationOnly: true);
            if (!_active || version != _draftVersion) return;
            if (signature) { _hasLocalSignature = false; if (!_usingServerSignature) { _pickedSignatureBytes = null; _signature = null; _signatureSource = "No student signature"; } }
            else { _hasLocalPhoto = false; _pickedPhotoBytes = null; _photo = null; _photoSource = "Reload for the verified KoAkademy photo, or choose a photo."; }
            Redraw();
        }
        catch (Exception)
        {
            if (_active && version == _draftVersion) Report(InfoBarSeverity.Error, "Could not remove the saved image.");
        }
        finally { _assetBusy = false; SyncStudentButtons(); }
    }
}
