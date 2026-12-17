using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class StudentDocumentsPage : Page
{
    private readonly StudentManagementService _studentService;
    private readonly DesktopDocumentService _documentService;
    private readonly AppFeedbackService _feedback;

    private string _studentId = "1";
    private StudentDetailDto? _detail;
    private StudentDocumentDossierDto? _dossier;
    private string _activeStudioTab = "checklist";
    private bool _isLoading;

    private static readonly string[] AllowedDocExtensions = [".pdf", ".jpg", ".jpeg", ".png", ".webp"];

    public StudentDocumentsPage()
    {
        InitializeComponent();
        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _documentService = App.Services.GetRequiredService<DesktopDocumentService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        ActualThemeChanged += (_, _) => RenderAll();
    }

    private async void AccelRefresh_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await LoadDossierAsync();
    }

    private void AccelTab1_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _activeStudioTab = "checklist";
        ApplyStudioTabSelection();
    }

    private void AccelTab2_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _activeStudioTab = "vault";
        ApplyStudioTabSelection();
    }

    private void AccelTab3_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _activeStudioTab = "official";
        ApplyStudioTabSelection();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is StudentDocumentsNavArgs args)
        {
            _studentId = args.StudentId;
        }
        else if (e.Parameter is string s && !string.IsNullOrWhiteSpace(s))
        {
            _studentId = s;
        }

        await LoadDossierAsync();
    }

    private async Task LoadDossierAsync()
    {
        if (_isLoading) return;
        _isLoading = true;
        var showSkeleton = _dossier is null;
        if (showSkeleton)
        {
            LoadingSkeleton.Visibility = Visibility.Visible;
            StudioChecklistPanel.Visibility = Visibility.Collapsed;
        }

        try
        {
            var detailTask = _studentService.GetStudentDetailAsync(_studentId);
            var dossierTask = _studentService.GetDocumentDossierAsync(_studentId);
            await Task.WhenAll(detailTask, dossierTask);

            if (detailTask.Result.IsSuccess && detailTask.Result.Data is not null)
            {
                _detail = detailTask.Result.Data;
            }
            if (dossierTask.Result.IsSuccess && dossierTask.Result.Data is not null)
            {
                _dossier = dossierTask.Result.Data;
            }
            else if (_detail?.Dossier is not null)
            {
                _dossier = _detail.Dossier;
            }
            else
            {
                ShowBanner(InfoBarSeverity.Error, dossierTask.Result.ErrorMessage ?? "Could not load student document dossier.");
            }

            RenderAll();
        }
        finally
        {
            _isLoading = false;
            LoadingSkeleton.Visibility = Visibility.Collapsed;
            if (showSkeleton)
            {
                StudioChecklistPanel.Visibility = Visibility.Visible;
            }
        }
    }

    private void RenderAll()
    {
        if (_detail is not null)
        {
            BreadcrumbStudentText.Text = $"{_detail.FullName} · Documents";
            HeroAvatar.DisplayName = _detail.FullName;
            HeroNameText.Text = _detail.FullName;
            HeroSubtitleText.Text = $"{_detail.StudentId} · {_detail.Program} · {_detail.YearLevel} · {_detail.StudentTypeLabel} · {_detail.Email}";
        }

        if (_dossier is null) return;

        var sum = _dossier.Summary;
        HeroComplianceText.Text = $"{sum.CompliantCount} / {sum.RequiredTotal} ({sum.CompliancePercent}%)";
        HeroComplianceBar.Value = sum.CompliancePercent;
        HeroBreakdownText.Text = $"{sum.VerifiedCount} verified · {sum.PhysicalCount} physical · {sum.WaivedCount} waived · {sum.PendingReviewCount} pending review · {sum.RejectedCount} rejected · {sum.MissingCount} missing";

        StudioTabChecklistText.Text = $"Required Checklist ({_dossier.Slots.Count})";
        StudioTabVaultText.Text = $"Additional Vault ({_dossier.DynamicDocuments.Count})";
        ApplyStudioTabSelection();

        RenderFixedSlots(_dossier.Slots);
        RenderDynamicDocs(_dossier.DynamicDocuments);
        var officialCount = RenderOfficialDocs(_dossier.OfficialDocuments);
        StudioTabOfficialText.Text = $"Official Registrar PDFs ({officialCount})";
    }

    private void StudioTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            _activeStudioTab = tag;
            ApplyStudioTabSelection();
        }
    }

    private void ApplyStudioTabSelection()
    {
        StudioChecklistPanel.Visibility = _activeStudioTab == "checklist" ? Visibility.Visible : Visibility.Collapsed;
        StudioVaultPanel.Visibility = _activeStudioTab == "vault" ? Visibility.Visible : Visibility.Collapsed;
        StudioOfficialPanel.Visibility = _activeStudioTab == "official" ? Visibility.Visible : Visibility.Collapsed;

        var primaryStyle = (Style)Application.Current.Resources["KoPrimaryButtonStyle"];
        void ApplyTab(Button b, bool active)
        {
            if (active)
            {
                b.ClearValue(Button.BackgroundProperty);
                b.Style = primaryStyle;
            }
            else
            {
                b.Style = null;
                b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
        }
        ApplyTab(StudioTabChecklistBtn, _activeStudioTab == "checklist");
        ApplyTab(StudioTabVaultBtn, _activeStudioTab == "vault");
        ApplyTab(StudioTabOfficialBtn, _activeStudioTab == "official");
    }

    private void RenderFixedSlots(List<StudentDocumentSlotDto> slots)
    {
        FixedSlotsGrid.Children.Clear();
        FixedSlotsGrid.ColumnDefinitions.Clear();
        FixedSlotsGrid.RowDefinitions.Clear();

        FixedSlotsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        FixedSlotsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rows = (int)Math.Ceiling(slots.Count / 2.0);
        for (var r = 0; r < rows; r++) FixedSlotsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < slots.Count; i++)
        {
            var card = BuildFixedSlotCard(slots[i]);
            Grid.SetRow(card, i / 2);
            Grid.SetColumn(card, i % 2);
            FixedSlotsGrid.Children.Add(card);
        }
    }

    private Border BuildFixedSlotCard(StudentDocumentSlotDto slot)
    {
        var capturedSlot = slot;
        var card = new Border
        {
            Padding = new Thickness(16),
            Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
            AllowDrop = true,
            ContextFlyout = BuildFixedSlotContextMenu(capturedSlot),
        };
        card.DragOver += (_, args) =>
        {
            if (args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                args.AcceptedOperation = DataPackageOperation.Copy;
                args.DragUIOverride.Caption = capturedSlot.HasFile
                    ? $"Replace & verify {capturedSlot.Label}"
                    : $"Upload & verify {capturedSlot.Label}";
                args.DragUIOverride.IsCaptionVisible = true;
                card.BorderBrush = BrushOf("KoBrandAccentBrush");
                card.BorderThickness = new Thickness(2);
            }
        };
        card.DragLeave += (_, _) =>
        {
            card.ClearValue(Border.BorderBrushProperty);
            card.ClearValue(Border.BorderThicknessProperty);
        };
        card.Drop += async (_, args) =>
        {
            card.ClearValue(Border.BorderBrushProperty);
            card.ClearValue(Border.BorderThicknessProperty);
            await HandleFixedSlotDropAsync(args, capturedSlot);
        };

        var sp = new StackPanel { Spacing = 8 };

        // Header
        var top = new Grid { ColumnSpacing = 8 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Spacing = 2 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        titleRow.Children.Add(new TextBlock { Text = slot.Label, FontSize = 14, FontWeight = FontWeights.SemiBold });
        if (slot.Required)
        {
            titleRow.Children.Add(BuildPill("Required", BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorSecondaryBrush")));
        }
        titleStack.Children.Add(titleRow);
        titleStack.Children.Add(new TextBlock { Text = slot.Description, FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
        top.Children.Add(titleStack);

        var (bg, fg) = GetDocStatusBrushes(slot.Status);
        var stPill = BuildPill(StudentManagementService.FormatDocStatus(slot.Status), bg, fg);
        stPill.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(stPill, 1);
        top.Children.Add(stPill);
        sp.Children.Add(top);

        // File metadata or Native Explorer Drag-and-Drop callout
        var metaBox = new Border
        {
            Padding = new Thickness(11, 9, 11, 9),
            CornerRadius = new CornerRadius(6),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(slot.HasFile ? 0 : 1),
        };
        var metaStack = new StackPanel { Spacing = 3 };
        if (slot.HasFile)
        {
            metaStack.Children.Add(new TextBlock { Text = slot.FileName ?? "Uploaded file", FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            var infoParts = new List<string>();
            if (slot.FileSize.HasValue) infoParts.Add(FormatBytes(slot.FileSize));
            if (!string.IsNullOrWhiteSpace(slot.UploadedAtLabel)) infoParts.Add($"Uploaded {slot.UploadedAtLabel}");
            if (!string.IsNullOrWhiteSpace(slot.VerifierName)) infoParts.Add($"By {slot.VerifierName}");
            metaStack.Children.Add(new TextBlock { Text = string.Join(" · ", infoParts), FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
        }
        else
        {
            var dropRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
            dropRow.Children.Add(new FontIcon { Glyph = "\uE898", FontSize = 13, Foreground = BrushOf("KoBrandAccentTextBrush") });
            dropRow.Children.Add(new TextBlock
            {
                Text = "Drop PDF or image from Explorer here, or click Upload File",
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                TextWrapping = TextWrapping.Wrap,
            });
            metaStack.Children.Add(dropRow);
            metaStack.Children.Add(new TextBlock
            {
                Text = $"Accepted: {slot.Accepted}",
                FontSize = 10.5,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
            });
        }

        if (!string.IsNullOrWhiteSpace(slot.RejectionReason))
        {
            metaStack.Children.Add(new TextBlock { Text = $"Rejection Reason: {slot.RejectionReason}", FontSize = 11.5, Foreground = BrushOf("KoDangerBrush"), TextWrapping = TextWrapping.Wrap });
        }
        if (!string.IsNullOrWhiteSpace(slot.WaiverReason))
        {
            metaStack.Children.Add(new TextBlock { Text = $"Waiver Note: {slot.WaiverReason}", FontSize = 11.5, Foreground = BrushOf("KoInfoBrush"), TextWrapping = TextWrapping.Wrap });
        }
        metaBox.Child = metaStack;
        sp.Children.Add(metaBox);

        // Primary Action Row
        var row1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (slot.HasFile)
        {
            var prevBtn = new Button
            {
                Height = 28,
                Padding = new Thickness(9, 0, 9, 0),
                Content = SemanticIconHelper.CreateActionContent("Preview", "\uE7B3", SemanticIconTone.Purple, 11, 11.5, spacing: 5),
            };
            prevBtn.Click += async (_, _) => await PreviewFixedSlotAsync(capturedSlot);
            row1.Children.Add(prevBtn);
        }

        var upBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(9, 0, 9, 0),
            Content = SemanticIconHelper.CreateActionContent(slot.HasFile ? "Replace File" : "Upload File", "\uE898", SemanticIconTone.Cyan, 11, 11.5, spacing: 5),
        };
        upBtn.Click += async (_, _) => await UploadFixedSlotAsync(capturedSlot.Key);
        row1.Children.Add(upBtn);

        if (slot.Status != "verified")
        {
            var verBtn = new Button
            {
                Height = 28,
                Padding = new Thickness(9, 0, 9, 0),
                Style = (Style)Application.Current.Resources["KoPrimaryButtonStyle"],
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE73E", FontSize = 11 },
                        new TextBlock { Text = "Verify", FontSize = 11.5 },
                    },
                },
            };
            verBtn.Click += async (_, _) => await ReviewSlotAsync(capturedSlot.Key, "verify", null, true, capturedSlot.FileRevision);
            row1.Children.Add(verBtn);
        }

        var moreBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(9, 0, 9, 0),
            Content = SemanticIconHelper.CreateActionContent("More", "\uE712", SemanticIconTone.Blue, 11, 11.5, spacing: 5),
            Flyout = BuildFixedSlotContextMenu(capturedSlot),
        };
        row1.Children.Add(moreBtn);
        sp.Children.Add(row1);

        card.Child = sp;
        return card;
    }

    private MenuFlyout BuildFixedSlotContextMenu(StudentDocumentSlotDto slot)
    {
        var flyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };

        if (slot.HasFile)
        {
            var mPreview = SemanticIconHelper.CreateMenuItem("Preview Document", "\uE7B3", SemanticIconTone.Purple);
            mPreview.Click += async (_, _) => await PreviewFixedSlotAsync(slot);
            flyout.Items.Add(mPreview);
        }

        var mUpload = SemanticIconHelper.CreateMenuItem(slot.HasFile ? "Replace File..." : "Upload File...", "\uE898", SemanticIconTone.Cyan);
        mUpload.Click += async (_, _) => await UploadFixedSlotAsync(slot.Key);
        flyout.Items.Add(mUpload);

        if (slot.Status != "verified")
        {
            var mVerify = SemanticIconHelper.CreateMenuItem("Verify Document", "\uE73E", SemanticIconTone.Emerald);
            mVerify.Click += async (_, _) => await ReviewSlotAsync(slot.Key, "verify", null, true, slot.FileRevision);
            flyout.Items.Add(mVerify);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());

        var mReject = SemanticIconHelper.CreateMenuItem("Reject & Request Re-upload...", "\uE711", SemanticIconTone.Rose);
        mReject.Click += async (_, _) => await OpenRejectDialogAsync(slot);
        flyout.Items.Add(mReject);

        var mPhys = SemanticIconHelper.CreateMenuItem("Mark Physical Copy on File", "\uE8A5", SemanticIconTone.Indigo);
        mPhys.Click += async (_, _) => await ReviewSlotAsync(slot.Key, "physical", null, false);
        flyout.Items.Add(mPhys);

        var mWaive = SemanticIconHelper.CreateMenuItem("Waive Requirement...", "\uE730", SemanticIconTone.Amber);
        mWaive.Click += async (_, _) => await OpenWaiveDialogAsync(slot);
        flyout.Items.Add(mWaive);

        var mReset = SemanticIconHelper.CreateMenuItem("Reset Status to Missing", "\uE777", SemanticIconTone.Orange);
        mReset.Click += async (_, _) => await ReviewSlotAsync(slot.Key, "reset", null, false);
        flyout.Items.Add(mReset);

        if (slot.HasFile)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var mRemove = SemanticIconHelper.CreateMenuItem("Remove Uploaded File", "\uE74D", SemanticIconTone.Rose);
            mRemove.Click += async (_, _) => await RemoveFixedSlotFileAsync(slot.Key);
            flyout.Items.Add(mRemove);
        }

        if (slot.History is { Count: > 0 })
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var mHist = SemanticIconHelper.CreateMenuItem($"Audit History ({slot.History.Count})", "\uE81C", SemanticIconTone.Purple);
            mHist.Click += async (_, _) => await ShowSlotHistoryDialogAsync(slot);
            flyout.Items.Add(mHist);
        }

        return flyout;
    }

    private async Task HandleFixedSlotDropAsync(DragEventArgs e, StudentDocumentSlotDto slot)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var file = items.OfType<StorageFile>().FirstOrDefault();
        if (file is null) return;

        var ext = Path.GetExtension(file.Name).ToLowerInvariant();
        if (!AllowedDocExtensions.Contains(ext))
        {
            ShowBanner(InfoBarSeverity.Warning, $"Unsupported file \"{file.Name}\". Drop a PDF, JPG, PNG, or WEBP file.");
            return;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(file.Path);
            var ct = ext == ".pdf" ? "application/pdf" : (ext == ".png" ? "image/png" : "image/jpeg");
            var res = await _studentService.UploadFixedDocumentAsync(_studentId, slot.Key, file.Name, bytes, ct);
            if (res.IsSuccess && res.Data is not null)
            {
                _dossier = res.Data;
                RenderAll();
                ShowBanner(InfoBarSeverity.Success, $"Dropped & verified {file.Name} into {slot.Label}.");
            }
            else
            {
                ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Upload failed.");
            }
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Drop upload failed: {ex.Message}");
        }
    }

    private void VaultDropZone_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Add to Student Additional Vault";
            e.DragUIOverride.IsCaptionVisible = true;
            VaultDropZone.BorderBrush = BrushOf("KoBrandAccentBrush");
            VaultDropZone.Background = BrushOf("KoBrandAccentSoftBrush");
        }
    }

    private void VaultDropZone_DragLeave(object sender, DragEventArgs e)
    {
        VaultDropZone.BorderBrush = BrushOf("KoHairlineBorderBrush");
        VaultDropZone.Background = BrushOf("KoSurfaceSubtleBrush");
    }

    private async void VaultDropZone_Drop(object sender, DragEventArgs e)
    {
        VaultDropZone_DragLeave(sender, e);
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;

        var items = await e.DataView.GetStorageItemsAsync();
        var files = items.OfType<StorageFile>()
            .Where(f => AllowedDocExtensions.Contains(Path.GetExtension(f.Name).ToLowerInvariant()))
            .ToList();

        if (files.Count == 0)
        {
            ShowBanner(InfoBarSeverity.Warning, "Drop one or more PDF, JPG, PNG, or WEBP files.");
            return;
        }

        var uploadedCount = 0;
        foreach (var file in files)
        {
            try
            {
                var docType = InferVaultCategoryFromFileName(file.Name);
                var bytes = await File.ReadAllBytesAsync(file.Path);
                var ext = Path.GetExtension(file.Name).ToLowerInvariant();
                var ct = ext == ".pdf" ? "application/pdf" : (ext == ".png" ? "image/png" : "image/jpeg");
                var res = await _studentService.UploadDynamicDocumentAsync(_studentId, docType, file.Name, bytes, ct);
                if (res.IsSuccess && res.Data is not null)
                {
                    _dossier = res.Data;
                    uploadedCount++;
                }
            }
            catch
            {
                // Continue uploading remaining dropped files
            }
        }

        RenderAll();
        ShowBanner(
            uploadedCount > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Error,
            uploadedCount > 0
                ? $"Uploaded {uploadedCount} file{(uploadedCount == 1 ? "" : "s")} from Explorer into Additional Vault."
                : "Could not upload dropped file(s).");
    }

    private static string InferVaultCategoryFromFileName(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        if (lower.Contains("med") || lower.Contains("health") || lower.Contains("xray") || lower.Contains("clinic")) return "Medical Certificate";
        if (lower.Contains("scholar") || lower.Contains("grant") || lower.Contains("ched") || lower.Contains("tes")) return "Scholarship Award Letter";
        if (lower.Contains("consent") || lower.Contains("parent") || lower.Contains("waiver")) return "Parental Consent Form";
        if (lower.Contains("affidavit") || lower.Contains("notar")) return "Affidavit / Sworn Statement";
        if (lower.Contains("transfer") || lower.Contains("dismissal") || lower.Contains("honorable")) return "Transfer Credential";
        if (lower.Contains("marriage") || lower.Contains("psa") || lower.Contains("birth")) return "Civil Registry Document";
        return Path.GetFileNameWithoutExtension(fileName).Replace('_', ' ').Replace('-', ' ').Trim();
    }

    private void RenderDynamicDocs(List<StudentDynamicDocumentDto> docs)
    {
        DynamicDocsPanel.Children.Clear();
        if (docs.Count == 0)
        {
            DynamicDocsPanel.Children.Add(new TextBlock { Text = "No additional supporting documents uploaded yet.", FontSize = 12.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            return;
        }

        foreach (var doc in docs)
        {
            var border = new Border
            {
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            };
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2 };
            left.Children.Add(new TextBlock { Text = doc.Type, FontSize = 13, FontWeight = FontWeights.SemiBold });
            left.Children.Add(new TextBlock { Text = $"{doc.FileName} · {FormatBytes(doc.FileSize)} · {doc.CreatedAtLabel ?? ""}", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            g.Children.Add(left);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var prev = new Button
            {
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                Content = SemanticIconHelper.CreateActionContent("Preview", "\uE7B3", SemanticIconTone.Purple, 11, 11.5, spacing: 5),
            };
            prev.Click += async (_, _) => await PreviewUrlAsync(
                doc.PreviewUrl ?? $"/api/v1/admin/students/{_studentId}/documents/dynamic/{doc.Id}",
                doc.FileName,
                $"{doc.Type} — {_detail?.FullName ?? "Student"}",
                [
                    $"Student: {_detail?.FullName ?? _studentId} ({_detail?.StudentId ?? ""})",
                    $"Supporting Document: {doc.Type}",
                    $"File: {doc.FileName} ({FormatBytes(doc.FileSize)})",
                    $"Uploaded: {doc.CreatedAtLabel ?? "—"}",
                ]);
            btns.Children.Add(prev);

            var del = new Button
            {
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                Content = SemanticIconHelper.CreateActionContent("Delete", "\uE74D", SemanticIconTone.Rose, 11, 11.5, spacing: 5),
            };
            var capturedDoc = doc;
            del.Click += async (_, _) =>
            {
                if (!await ActionModalHelper.ConfirmAsync(
                    XamlRoot,
                    "Delete Supporting Document?",
                    $"Permanently delete \"{capturedDoc.Type}\" ({capturedDoc.FileName})?",
                    "Delete Document",
                    isDanger: true))
                {
                    return;
                }

                await ActionModalHelper.RunButtonBusyAsync(del, "Deleting...", async () =>
                {
                    using var progress = _feedback.BeginProgress("Deleting Document", $"Removing {capturedDoc.Type}...");
                    var res = await _studentService.DeleteDynamicDocumentAsync(_studentId, capturedDoc.Id);
                    if (res.IsSuccess && res.Data is not null)
                    {
                        _dossier = res.Data;
                        RenderAll();
                        var ok = $"Deleted {capturedDoc.Type}.";
                        progress.CompleteSuccess("Document Deleted", ok);
                        SetLocalBanner(InfoBarSeverity.Success, ok);
                    }
                    else
                    {
                        var err = res.ErrorMessage ?? "Delete failed.";
                        progress.CompleteError("Delete Failed", err);
                        SetLocalBanner(InfoBarSeverity.Error, err);
                    }
                });
            };
            btns.Children.Add(del);
            Grid.SetColumn(btns, 1);
            g.Children.Add(btns);
            border.Child = g;
            DynamicDocsPanel.Children.Add(border);
        }
    }

    private int RenderOfficialDocs(List<StudentOfficialDocumentDto> docs)
    {
        var list = docs.Count > 0
            ? docs
            :
            [
                new StudentOfficialDocumentDto("tor", "Transcript of Records (TOR)", "Official academic history, grades, and cumulative GWA.", $"/api/v1/admin/students/{_studentId}/tor"),
                new StudentOfficialDocumentDto("soa", "Statement of Account (SOA)", "Tuition assessment breakdown, payments, and remaining balance.", $"/api/v1/admin/students/{_studentId}/soa"),
            ];
        if (_detail is not null)
        {
            list = [.. list.Where(doc => doc.Key != "schedule"), new StudentOfficialDocumentDto(
                "schedule", "Study Schedule / Class Load", "Current term enrolled subjects and weekly timetable.", "")];
        }

        OfficialDocsGrid.Children.Clear();
        OfficialDocsGrid.ColumnDefinitions.Clear();
        OfficialDocsGrid.RowDefinitions.Clear();

        var cols = Math.Min(3, list.Count);
        for (var c = 0; c < cols; c++) OfficialDocsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var rows = (int)Math.Ceiling(list.Count / (double)cols);
        for (var r = 0; r < rows; r++) OfficialDocsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < list.Count; i++)
        {
            var doc = list[i];
            var card = new Border
            {
                Padding = new Thickness(14),
                CornerRadius = new CornerRadius(8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
            };
            var sp = new StackPanel { Spacing = 8 };
            sp.Children.Add(new TextBlock { Text = doc.Label, FontSize = 13.5, FontWeight = FontWeights.SemiBold });
            sp.Children.Add(new TextBlock { Text = doc.Description, FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });

            var btn = new Button
            {
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                Content = SemanticIconHelper.CreateActionContent(
                    doc.Key == "export_zip" ? "Download ZIP" : "Preview / Print PDF", "\uE749", SemanticIconTone.Amber, 11, 11.5, spacing: 5),
            };
            btn.Click += async (_, _) => await ActionModalHelper.RunButtonBusyAsync(btn, "Preparing...", () => OpenOfficialDocumentAsync(doc));
            sp.Children.Add(btn);
            card.Child = sp;

            Grid.SetRow(card, i / cols);
            Grid.SetColumn(card, i % cols);
            OfficialDocsGrid.Children.Add(card);
        }

        return list.Count;
    }

    private async Task OpenOfficialDocumentAsync(StudentOfficialDocumentDto doc)
    {
        var detail = _detail;
        var studentNumber = detail?.StudentId ?? _studentId;
        var title = $"{doc.Label} — {detail?.FullName ?? "Student"}";
        try
        {
            if (doc.Key == "schedule" && detail is not null)
            {
                var term = string.IsNullOrWhiteSpace(detail.CurrentSchoolYear)
                    ? "Current Term" : $"{detail.CurrentSchoolYear} · Semester {detail.CurrentSemester}";
                var schedule = await _documentService.RenderStudentScheduleAsync(detail, detail.EnrolledClasses ?? [], term);
                await new DocumentPreviewDialog(schedule) { XamlRoot = XamlRoot }.ShowAsync();
                return;
            }

            if (doc.Key == "export_zip")
            {
                var archive = await _documentService.FetchDocumentAsync(doc.Url, $"Documents_{studentNumber}.zip", title);
                if (!archive.IsSuccess || !archive.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    ShowBanner(InfoBarSeverity.Error, archive.ErrorMessage ?? "A ZIP archive is available only from the connected server.");
                    return;
                }

                var path = await DesktopFilePickerService.SaveBytesWithPickerAsync(
                    archive.Bytes,
                    archive.FileName,
                    xamlRoot: XamlRoot,
                    ownerWindow: App.MainWindowInstance,
                    fileTypeLabel: "ZIP Archive",
                    extension: ".zip");
                if (string.IsNullOrWhiteSpace(path)) return;
                _feedback.ShowSuccess("Documents Saved", $"Saved {Path.GetFileName(path)}.", "Show in Folder", () => ActionModalHelper.OpenFolderAndSelectFile(path));
                return;
            }

            await PreviewUrlAsync(doc.Url, $"{doc.Key}_{studentNumber}.pdf", title,
                [doc.Label, $"Student: {detail?.FullName ?? _studentId} · ID: {studentNumber}", doc.Description]);
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Could not open {doc.Label}: {ex.Message}");
        }
    }

    // =========================================================================
    // ACTIONS & DIALOGS
    // =========================================================================

    private async Task ReviewSlotAsync(string slotKey, string action, string? reason, bool notify, string? fileRevision = null)
    {
        var res = await _studentService.ReviewDocumentSlotAsync(_studentId, slotKey, action, reason, notify, expectedFileRevision: fileRevision);
        if (res.IsSuccess && res.Data is not null)
        {
            _dossier = res.Data;
            RenderAll();
            ShowBanner(InfoBarSeverity.Success, $"Document '{slotKey}' updated ({action}).");
        }
        else
        {
            ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Update failed.");
        }
    }

    private async Task OpenRejectDialogAsync(StudentDocumentSlotDto slot)
    {
        var sp = new StackPanel { Spacing = 10, Width = 440 };
        var reasonBox = new TextBox
        {
            Header = "Rejection Feedback *",
            PlaceholderText = "Select a quick preset above or type a clear instruction for the student...",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 76,
        };

        sp.Children.Add(new TextBlock { Text = "Quick Rejection Reasons", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
        var chips = new StackPanel { Spacing = 5 };
        foreach (var preset in StudentManagementService.DocumentRejectionPresets)
        {
            var capPreset = preset;
            var chip = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 5, 10, 5),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                Content = new TextBlock { Text = capPreset, FontSize = 11.5, TextWrapping = TextWrapping.Wrap },
            };
            chip.Click += (_, _) => reasonBox.Text = capPreset;
            chips.Children.Add(chip);
        }
        sp.Children.Add(chips);
        sp.Children.Add(reasonBox);

        var notifyToggle = new ToggleSwitch { IsOn = true, MinWidth = 0, OnContent = "Notify", OffContent = "Silent" };
        var notifyRow = new Grid { Padding = new Thickness(12, 8, 12, 8), CornerRadius = new CornerRadius(6), Background = BrushOf("KoSurfaceSubtleBrush") };
        notifyRow.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "Notify student automatically", FontSize = 12, FontWeight = FontWeights.SemiBold },
                new TextBlock { Text = "Emails the feedback and requests a fresh upload.", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") },
            },
        });
        notifyToggle.HorizontalAlignment = HorizontalAlignment.Right;
        notifyRow.Children.Add(notifyToggle);
        sp.Children.Add(notifyRow);

        var dlg = new ContentDialog
        {
            Title = $"Reject · {slot.Label}",
            Content = new ScrollViewer { Content = sp, MaxHeight = 460, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            PrimaryButtonText = "Reject Document",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(reasonBox.Text))
        {
            ShowBanner(InfoBarSeverity.Warning, "Enter a rejection reason.");
            return;
        }
        await ReviewSlotAsync(slot.Key, "reject", reasonBox.Text.Trim(), notifyToggle.IsOn);
    }

    private async Task OpenWaiveDialogAsync(StudentDocumentSlotDto slot)
    {
        var reasonBox = new TextBox
        {
            Header = "Waiver Justification (required)",
            PlaceholderText = "e.g., Approved by Registrar for transferee credential equivalency",
            AcceptsReturn = true,
            Height = 76,
            MinWidth = 400,
        };
        var dlg = new ContentDialog
        {
            Title = $"Waive {slot.Label}",
            Content = reasonBox,
            PrimaryButtonText = "Waive Requirement",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(reasonBox.Text))
        {
            ShowBanner(InfoBarSeverity.Warning, "Provide a waiver reason.");
            return;
        }
        await ReviewSlotAsync(slot.Key, "waive", reasonBox.Text.Trim(), false);
    }

    private async Task ShowSlotHistoryDialogAsync(StudentDocumentSlotDto slot)
    {
        var sp = new StackPanel { Spacing = 8, MinWidth = 420 };
        foreach (var h in slot.History ?? [])
        {
            var item = new Border { Padding = new Thickness(10, 6, 10, 6), CornerRadius = new CornerRadius(6), Background = BrushOf("KoSurfaceSubtleBrush") };
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(new TextBlock { Text = $"{h.Event.Replace('_', ' ')} ({h.Status ?? "—"})", FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            stack.Children.Add(new TextBlock { Text = $"{h.Actor ?? "System"} · {h.At ?? "—"}{(string.IsNullOrWhiteSpace(h.FileName) ? "" : $" · {h.FileName}")}", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            if (!string.IsNullOrWhiteSpace(h.Reason))
            {
                stack.Children.Add(new TextBlock { Text = $"Note: {h.Reason}", FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
            }
            item.Child = stack;
            sp.Children.Add(item);
        }

        var dlg = new ContentDialog
        {
            Title = $"{slot.Label} — Audit History",
            Content = new ScrollViewer { Content = sp, MaxHeight = 400 },
            CloseButtonText = "Close",
            XamlRoot = XamlRoot,
        };
        await dlg.ShowAsync();
    }

    private async Task UploadFixedSlotAsync(string slotKey)
    {
        try
        {
            var file = await PickFileAsync();
            if (file is null) return;
            using var progress = _feedback.BeginProgress("Uploading Document", $"Uploading {file.Name}...");
            var bytes = await File.ReadAllBytesAsync(file.Path);
            var res = await _studentService.UploadFixedDocumentAsync(_studentId, slotKey, file.Name, bytes, file.ContentType);
            if (res.IsSuccess && res.Data is not null)
            {
                _dossier = res.Data;
                RenderAll();
                var ok = $"Uploaded & verified {file.Name}.";
                progress.CompleteSuccess("Document Uploaded", ok);
                SetLocalBanner(InfoBarSeverity.Success, ok);
            }
            else
            {
                var err = res.ErrorMessage ?? "Upload failed.";
                progress.CompleteError("Upload Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Could not read file for upload: {ex.Message}");
        }
    }

    private async Task RemoveFixedSlotFileAsync(string slotKey)
    {
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            "Remove Uploaded Document?",
            "Remove the uploaded file for this required document slot?",
            "Remove File",
            isDanger: true))
        {
            return;
        }

        using var progress = _feedback.BeginProgress("Removing File", "Deleting uploaded document...");
        var res = await _studentService.RemoveFixedDocumentAsync(_studentId, slotKey);
        if (res.IsSuccess && res.Data is not null)
        {
            _dossier = res.Data;
            RenderAll();
            const string ok = "Removed uploaded file.";
            progress.CompleteSuccess("File Removed", ok);
            SetLocalBanner(InfoBarSeverity.Success, ok);
        }
        else
        {
            var err = res.ErrorMessage ?? "Could not remove file.";
            progress.CompleteError("Remove Failed", err);
            SetLocalBanner(InfoBarSeverity.Error, err);
        }
    }

    private async void UploadDynamic_Click(object sender, RoutedEventArgs e)
    {
        var typeCombo = new ComboBox { Header = "Document Category / Title", HorizontalAlignment = HorizontalAlignment.Stretch, IsEditable = true, MinWidth = 360 };
        foreach (var p in StudentManagementService.DynamicDocumentPresetTypes) typeCombo.Items.Add(p);
        typeCombo.SelectedIndex = 0;

        var dlg = new ContentDialog
        {
            Title = "Upload Additional Supporting Document",
            Content = typeCombo,
            PrimaryButtonText = "Choose File & Upload",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var docType = string.IsNullOrWhiteSpace(typeCombo.Text) ? (typeCombo.SelectedItem?.ToString() ?? "Supporting Document") : typeCombo.Text.Trim();
        try
        {
            var file = await PickFileAsync();
            if (file is null) return;

            using var progress = _feedback.BeginProgress("Uploading Document", $"Uploading {docType} ({file.Name})...");
            var bytes = await File.ReadAllBytesAsync(file.Path);
            var res = await _studentService.UploadDynamicDocumentAsync(_studentId, docType, file.Name, bytes, file.ContentType);
            if (res.IsSuccess && res.Data is not null)
            {
                _dossier = res.Data;
                RenderAll();
                var ok = $"Uploaded {docType} ({file.Name}).";
                progress.CompleteSuccess("Document Uploaded", ok);
                SetLocalBanner(InfoBarSeverity.Success, ok);
            }
            else
            {
                var err = res.ErrorMessage ?? "Upload failed.";
                progress.CompleteError("Upload Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Could not read file for upload: {ex.Message}");
        }
    }

    private async Task PreviewFixedSlotAsync(StudentDocumentSlotDto slot)
    {
        await PreviewUrlAsync(
            slot.PreviewUrl ?? StudentManagementService.BuildFixedDocumentPreviewUrl(_studentId, slot.Key, preview: true),
            slot.FileName ?? $"{slot.Key}.pdf",
            $"{slot.Label} — {_detail?.FullName ?? "Student"}",
            [
                $"Student: {_detail?.FullName ?? _studentId} ({_detail?.StudentId ?? ""})",
                $"Document Slot: {slot.Label}",
                $"Status: {StudentManagementService.FormatDocStatus(slot.Status)}",
                $"File: {slot.FileName ?? "—"} ({FormatBytes(slot.FileSize)})",
                $"Uploaded: {slot.UploadedAtLabel ?? "—"} · Verifier: {slot.VerifierName ?? "Pending"}",
            ]);
    }

    private async Task PreviewUrlAsync(string apiPath, string fileName, string title, List<string> previewLines)
    {
        var fetched = await _documentService.FetchDocumentAsync(apiPath, fileName, title, previewLines: previewLines);
        if (!fetched.IsSuccess)
        {
            ShowBanner(InfoBarSeverity.Error, fetched.ErrorMessage ?? "Could not preview document.");
            return;
        }
        var dlg = new DocumentPreviewDialog(fetched) { XamlRoot = XamlRoot };
        await dlg.ShowAsync();
    }

    private async Task<Windows.Storage.StorageFile?> PickFileAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".pdf");
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".webp");
        if (App.MainWindowInstance is not null)
        {
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));
        }
        return await picker.PickSingleFileAsync();
    }

    private void BackToHub_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else Frame.Navigate(typeof(StudentDocumentsHubPage));
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadDossierAsync();

    private void OpenProfile_Click(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(StudentDetailPage), new StudentDetailNavArgs(_studentId));

    private void OpenProfileNewTab_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is not null)
        {
            App.MainWindowInstance.OpenPageInTab("students", typeof(StudentDetailPage), new StudentDetailNavArgs(_studentId), _detail?.FullName ?? "Student Profile", "\uE77B");
        }
        else
        {
            OpenProfile_Click(sender, e);
        }
    }

    private void EditStudent_Click(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(StudentFormPage), new StudentFormNavArgs(_studentId, IsEdit: true));

    private async void RemindMissing_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(_studentId, out var id) || id <= 0)
        {
            ShowBanner(InfoBarSeverity.Error, "Cannot send reminder because this student does not have a valid server ID.");
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Sending...", async () =>
        {
            using var progress = _feedback.BeginProgress("Sending Reminder", $"Sending missing-document reminder to {_detail?.FullName ?? "student"}...");
            var res = await _studentService.SendBulkDocumentRemindersAsync([id]);
            if (res.IsSuccess)
            {
                var ok = res.Data ?? "Missing-document reminder sent.";
                progress.CompleteSuccess("Reminder Sent", ok);
                SetLocalBanner(InfoBarSeverity.Success, ok);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not send reminder.";
                progress.CompleteError("Reminder Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        });
    }

    private Border BuildPill(string text, Brush bg, Brush fg) => new()
    {
        Background = bg,
        Style = (Style)Application.Current.Resources["KoPillBadgeStyle"],
        Child = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = fg },
    };

    private (Brush Bg, Brush Fg) GetDocStatusBrushes(string status) => (status ?? "").ToLowerInvariant() switch
    {
        "verified" or "physical_on_file" => (BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush")),
        "waived" => (BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush")),
        "pending_review" => (BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush")),
        "rejected" => (BrushOf("KoDangerSoftBrush"), BrushOf("KoDangerBrush")),
        _ => (BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorSecondaryBrush")),
    };

    private void SetLocalBanner(InfoBarSeverity severity, string message)
    {
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
    }

    private void ShowBanner(InfoBarSeverity severity, string message)
    {
        SetLocalBanner(severity, message);
        _feedback.Show(severity, message);
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private static string FormatBytes(long? bytes)
    {
        if (!bytes.HasValue || bytes <= 0) return "—";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.00} MB";
    }
}
