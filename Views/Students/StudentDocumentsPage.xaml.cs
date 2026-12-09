using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class StudentDocumentsPage : Page
{
    private readonly StudentManagementService _studentService;
    private readonly DesktopDocumentService _documentService;

    private string _studentId = "1";
    private StudentDetailDto? _detail;
    private StudentDocumentDossierDto? _dossier;
    private string _activeStudioTab = "checklist";
    private bool _isLoading;

    public StudentDocumentsPage()
    {
        InitializeComponent();
        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _documentService = App.Services.GetRequiredService<DesktopDocumentService>();

        ActualThemeChanged += (_, _) => RenderAll();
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
        LoadingRing.IsActive = true;
        LoadingRing.Visibility = Visibility.Visible;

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
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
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
        StudioTabOfficialText.Text = $"Official Registrar PDFs ({_dossier.OfficialDocuments.Count})";
        ApplyStudioTabSelection();

        RenderFixedSlots(_dossier.Slots);
        RenderDynamicDocs(_dossier.DynamicDocuments);
        RenderOfficialDocs(_dossier.OfficialDocuments);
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
        StudioTabChecklistBtn.Style = _activeStudioTab == "checklist" ? primaryStyle : null;
        StudioTabVaultBtn.Style = _activeStudioTab == "vault" ? primaryStyle : null;
        StudioTabOfficialBtn.Style = _activeStudioTab == "official" ? primaryStyle : null;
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
        var card = new Border
        {
            Padding = new Thickness(16),
            Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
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

        // File metadata or empty state
        var metaBox = new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(6),
            Background = BrushOf("KoSurfaceSubtleBrush"),
        };
        var metaStack = new StackPanel { Spacing = 2 };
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
            metaStack.Children.Add(new TextBlock { Text = $"No digital file uploaded · Accepted: {slot.Accepted}", FontSize = 11.5, Foreground = BrushOf("TextFillColorTertiaryBrush") });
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
            var prevBtn = new Button { Height = 28, Padding = new Thickness(9, 0, 9, 0), Content = new TextBlock { Text = "Preview", FontSize = 11.5 } };
            prevBtn.Click += async (_, _) => await PreviewFixedSlotAsync(slot);
            row1.Children.Add(prevBtn);
        }

        var upBtn = new Button { Height = 28, Padding = new Thickness(9, 0, 9, 0), Content = new TextBlock { Text = slot.HasFile ? "Replace File" : "Upload File", FontSize = 11.5 } };
        upBtn.Click += async (_, _) => await UploadFixedSlotAsync(slot.Key);
        row1.Children.Add(upBtn);

        if (slot.Status != "verified")
        {
            var verBtn = new Button { Height = 28, Padding = new Thickness(9, 0, 9, 0), Style = (Style)Application.Current.Resources["AccentButtonStyle"], Content = new TextBlock { Text = "Verify", FontSize = 11.5 } };
            verBtn.Click += async (_, _) => await ReviewSlotAsync(slot.Key, "verify", null, true);
            row1.Children.Add(verBtn);
        }

        var moreBtn = new Button { Height = 28, Padding = new Thickness(9, 0, 9, 0), Content = new TextBlock { Text = "More ▾", FontSize = 11.5 } };
        var flyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };

        var mReject = new MenuFlyoutItem { Text = "Reject & Request Re-upload..." };
        mReject.Click += async (_, _) => await OpenRejectDialogAsync(slot);
        flyout.Items.Add(mReject);

        var mPhys = new MenuFlyoutItem { Text = "Mark Physical Copy on File" };
        mPhys.Click += async (_, _) => await ReviewSlotAsync(slot.Key, "physical", null, false);
        flyout.Items.Add(mPhys);

        var mWaive = new MenuFlyoutItem { Text = "Waive Requirement..." };
        mWaive.Click += async (_, _) => await OpenWaiveDialogAsync(slot);
        flyout.Items.Add(mWaive);

        var mReset = new MenuFlyoutItem { Text = "Reset Status to Missing" };
        mReset.Click += async (_, _) => await ReviewSlotAsync(slot.Key, "reset", null, false);
        flyout.Items.Add(mReset);

        if (slot.HasFile)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var mRemove = new MenuFlyoutItem { Text = "Remove Uploaded File" };
            mRemove.Click += async (_, _) => await RemoveFixedSlotFileAsync(slot.Key);
            flyout.Items.Add(mRemove);
        }

        if (slot.History is { Count: > 0 })
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var mHist = new MenuFlyoutItem { Text = $"Audit History ({slot.History.Count})" };
            mHist.Click += async (_, _) => await ShowSlotHistoryDialogAsync(slot);
            flyout.Items.Add(mHist);
        }

        moreBtn.Flyout = flyout;
        row1.Children.Add(moreBtn);
        sp.Children.Add(row1);

        card.Child = sp;
        return card;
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
            var prev = new Button { Height = 28, Padding = new Thickness(10, 0, 10, 0), Content = new TextBlock { Text = "Preview", FontSize = 11.5 } };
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

            var del = new Button { Height = 28, Padding = new Thickness(10, 0, 10, 0), Content = new TextBlock { Text = "Delete", FontSize = 11.5, Foreground = BrushOf("KoDangerBrush") } };
            del.Click += async (_, _) =>
            {
                var res = await _studentService.DeleteDynamicDocumentAsync(_studentId, doc.Id);
                if (res.IsSuccess && res.Data is not null)
                {
                    _dossier = res.Data;
                    RenderAll();
                    ShowBanner(InfoBarSeverity.Success, $"Deleted {doc.Type}.");
                }
                else
                {
                    ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Delete failed.");
                }
            };
            btns.Children.Add(del);
            Grid.SetColumn(btns, 1);
            g.Children.Add(btns);
            border.Child = g;
            DynamicDocsPanel.Children.Add(border);
        }
    }

    private void RenderOfficialDocs(List<StudentOfficialDocumentDto> docs)
    {
        var list = docs.Count > 0
            ? docs
            :
            [
                new StudentOfficialDocumentDto("tor", "Transcript of Records (TOR)", "Official academic history, grades, and cumulative GWA.", $"/api/v1/admin/students/{_studentId}/tor"),
                new StudentOfficialDocumentDto("soa", "Statement of Account (SOA)", "Tuition assessment breakdown, payments, and remaining balance.", $"/api/v1/admin/students/{_studentId}/soa"),
                new StudentOfficialDocumentDto("schedule", "Study Schedule / Class Load", "Current term enrolled subjects and weekly timetable.", $"/api/v1/admin/students/{_studentId}/schedule"),
            ];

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

            var btn = new Button { Height = 28, Padding = new Thickness(10, 0, 10, 0), Content = new TextBlock { Text = "Preview / Print PDF", FontSize = 11.5 } };
            btn.Click += async (_, _) => await PreviewUrlAsync(
                doc.Url,
                $"{doc.Key}_{_detail?.StudentId ?? _studentId}.pdf",
                $"{doc.Label} — {_detail?.FullName ?? "Student"}",
                [
                    doc.Label.ToUpperInvariant(),
                    $"Student: {_detail?.FullName ?? _studentId} · ID: {_detail?.StudentId ?? ""}",
                    $"Program: {_detail?.Program ?? ""} · {_detail?.YearLevel ?? ""}",
                    doc.Description,
                ]);
            sp.Children.Add(btn);
            card.Child = sp;

            Grid.SetRow(card, i / cols);
            Grid.SetColumn(card, i % cols);
            OfficialDocsGrid.Children.Add(card);
        }
    }

    // =========================================================================
    // ACTIONS & DIALOGS
    // =========================================================================

    private async Task ReviewSlotAsync(string slotKey, string action, string? reason, bool notify)
    {
        var res = await _studentService.ReviewDocumentSlotAsync(_studentId, slotKey, action, reason, notify);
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
        var sp = new StackPanel { Spacing = 10, MinWidth = 420 };
        var presetCombo = new ComboBox { Header = "Rejection Preset", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var p in StudentManagementService.DocumentRejectionPresets) presetCombo.Items.Add(p);
        var reasonBox = new TextBox { Header = "Rejection Feedback", AcceptsReturn = true, Height = 76 };
        presetCombo.SelectionChanged += (_, _) => { if (presetCombo.SelectedItem is string s) reasonBox.Text = s; };
        var notify = new CheckBox { Content = "Notify student by email & portal alert", IsChecked = true };
        sp.Children.Add(presetCombo);
        sp.Children.Add(reasonBox);
        sp.Children.Add(notify);

        var dlg = new ContentDialog
        {
            Title = $"Reject {slot.Label}",
            Content = sp,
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
        await ReviewSlotAsync(slot.Key, "reject", reasonBox.Text.Trim(), notify.IsChecked == true);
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
        var file = await PickFileAsync();
        if (file is null) return;
        var bytes = await File.ReadAllBytesAsync(file.Path);
        var res = await _studentService.UploadFixedDocumentAsync(_studentId, slotKey, file.Name, bytes, file.ContentType);
        if (res.IsSuccess && res.Data is not null)
        {
            _dossier = res.Data;
            RenderAll();
            ShowBanner(InfoBarSeverity.Success, $"Uploaded & verified {file.Name}.");
        }
        else
        {
            ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Upload failed.");
        }
    }

    private async Task RemoveFixedSlotFileAsync(string slotKey)
    {
        var res = await _studentService.RemoveFixedDocumentAsync(_studentId, slotKey);
        if (res.IsSuccess && res.Data is not null)
        {
            _dossier = res.Data;
            RenderAll();
            ShowBanner(InfoBarSeverity.Success, "Removed uploaded file.");
        }
        else
        {
            ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not remove file.");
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
        var file = await PickFileAsync();
        if (file is null) return;

        var bytes = await File.ReadAllBytesAsync(file.Path);
        var res = await _studentService.UploadDynamicDocumentAsync(_studentId, docType, file.Name, bytes, file.ContentType);
        if (res.IsSuccess && res.Data is not null)
        {
            _dossier = res.Data;
            RenderAll();
            ShowBanner(InfoBarSeverity.Success, $"Uploaded {docType} ({file.Name}).");
        }
        else
        {
            ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Upload failed.");
        }
    }

    private async Task PreviewFixedSlotAsync(StudentDocumentSlotDto slot)
    {
        await PreviewUrlAsync(
            slot.PreviewUrl ?? $"/api/v1/admin/students/{_studentId}/documents/fixed/{slot.Key}",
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

    private void EditStudent_Click(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(StudentFormPage), new StudentFormNavArgs(_studentId, IsEdit: true));

    private async void RemindMissing_Click(object sender, RoutedEventArgs e)
    {
        var ids = int.TryParse(_studentId, out var id) ? new List<int> { id } : null;
        var res = await _studentService.SendBulkDocumentRemindersAsync(ids);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Reminder sent.") : (res.ErrorMessage ?? "Failed."));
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

    private void ShowBanner(InfoBarSeverity severity, string message)
    {
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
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
