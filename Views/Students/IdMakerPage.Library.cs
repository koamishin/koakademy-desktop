using System.Text.Json;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class IdMakerPage
{
    private LocalIdTemplate? _localTemplate;
    private string? _lastLibraryScope;

    private LocalIdTemplateLibrary LibraryForCurrentContext() => new(
        _session.IsDemoPreview ? "offline-preview" : _session.ActiveServer?.BaseUrl.TrimEnd('/') ?? "local",
        _session.Context?.CurrentSchoolId);

    private void CheckTemplateScope()
    {
        var scope = CanUse ? LibraryForCurrentContext().Scope : null;
        if (string.Equals(scope, _lastLibraryScope, StringComparison.Ordinal)) return;
        _lastLibraryScope = scope;
        _localTemplate = null;
        ResetTransforms();
        _layout = IdCardTemplate.Starter();
        _art.Clear();
        _selected = null;
        _front = true;
        _syncUi = true;
        try
        {
            OrientationBox.SelectedIndex = 0;
            FrontTab.IsChecked = true;
            BackTab.IsChecked = false;
        }
        finally { _syncUi = false; }
        UpdateTemplateLabel();
        SyncSelection(true);
        if (_fitMode) QueueFit();
    }

    private void UpdateTemplateLabel() =>
        TemplateLabel.Text = _localTemplate?.Name ?? "Unsaved template";

    private bool CurrentLibrary(LocalIdTemplateLibrary library) =>
        CanEdit && string.Equals(LibraryForCurrentContext().Scope, library.Scope, StringComparison.Ordinal);

    private async Task<Dictionary<IdCardLayer, BitmapImage>> LoadArtworkAsync(IdCardTemplate layout)
    {
        layout.Validate();
        var assets = new Dictionary<IdCardLayer, BitmapImage>();
        foreach (var layer in layout.Front.Concat(layout.Back).Where(l => l.Artwork is not null))
            assets[layer] = await DecodeAsync(layer.Artwork!);
        return assets;
    }

    private void ActivateTemplate(IdCardTemplate layout, Dictionary<IdCardLayer, BitmapImage> assets, LocalIdTemplate saved)
    {
        ResetTransforms();
        _layout = layout;
        _art = assets;
        _localTemplate = saved;
        if (_fitMode) QueueFit();
        _syncUi = true;
        try { OrientationBox.SelectedIndex = layout.Portrait ? 0 : 1; }
        finally { _syncUi = false; }
        ShowSide(true);
        UpdateTemplateLabel();
    }

    private async void ImportTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || PickerOwner is not { } window) return;
        var library = LibraryForCurrentContext();
        var version = _draftVersion;
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".json");
            picker.FileTypeFilter.Add(".mds");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            var file = await picker.PickSingleFileAsync();
            if (file is null || !CurrentLibrary(library) || version != _draftVersion) return;
            var raw = await ReadLimitedAsync(file, IdCardTemplate.MaxTemplateBytes);
            IdCardTemplate layout;
            IReadOnlyList<string> warnings = [];
            if (file.FileType.Equals(".mds", StringComparison.OrdinalIgnoreCase))
                (layout, warnings) = CardDesireeTemplateImporter.Import(raw);
            else
                layout = JsonSerializer.Deserialize(raw, IdCardTemplateJson.Default.IdCardTemplate) ??
                    throw new InvalidDataException("The file is not a KoAkademy template.");
            var assets = await LoadArtworkAsync(layout);
            if (!CurrentLibrary(library) || version != _draftVersion) return;
            var saved = await library.SaveAsync(layout, Path.GetFileNameWithoutExtension(file.Name));
            if (!CurrentLibrary(library) || version != _draftVersion) return;
            ActivateTemplate(layout, assets, saved);
            Report(warnings.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                warnings.Count == 0 ? $"Imported and saved as “{saved.Name}”." :
                $"Imported and saved as “{saved.Name}”. Review before printing: {string.Join(" ", warnings.Take(5))}");
        }
        catch (NotSupportedException ex)
        {
            if (_active) Report(InfoBarSeverity.Warning, ex.Message);
        }
        catch (Exception)
        {
            if (_active) Report(InfoBarSeverity.Error, "This file could not be imported. No template was saved and the original file was not modified.");
        }
    }

    private async void SaveTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        var library = LibraryForCurrentContext();
        try
        {
            var original = _localTemplate;
            var name = original?.Name ?? await AskTemplateNameAsync("Save to template library", "");
            if (name is null || !CurrentLibrary(library)) return;
            var saved = await library.SaveAsync(_layout, name, original?.Id);
            if (!CurrentLibrary(library)) return;
            _localTemplate = saved;
            UpdateTemplateLabel();
            Report(InfoBarSeverity.Success, $"Saved “{saved.Name}” to your local template library.");
        }
        catch (Exception) { if (_active) Report(InfoBarSeverity.Error, "Could not save this template. Check local storage and keep the template under 20 MB."); }
    }

    private async Task<string?> AskTemplateNameAsync(string title, string name)
    {
        var field = new TextBox { Text = name, Header = "Template name", MaxLength = 52 };
        var dialog = new ContentDialog { Title = title, Content = field, XamlRoot = XamlRoot,
            PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name) };
        field.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(field.Text);
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? field.Text.Trim() : null;
    }

    private async void TemplateLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        var library = LibraryForCurrentContext();
        try
        {
            var archived = new ToggleSwitch { Header = "Archived templates", OffContent = "Show active", OnContent = "Show archived" };
            var items = new ListView { MinHeight = 90, MaxHeight = 240, SelectionMode = ListViewSelectionMode.Single };
            var name = new TextBox { PlaceholderText = "New name", MaxLength = 52 };
            var rename = new Button { Content = "Rename" };
            var copy = new Button { Content = "Duplicate" };
            var archive = new Button { Content = "Archive" };
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { rename, copy, archive } };
            var content = new StackPanel { Spacing = 8, MinWidth = 300, Children = { archived, items, name, buttons, status } };
            var dialog = new ContentDialog { Title = "Local templates", XamlRoot = XamlRoot, Content = content,
                PrimaryButtonText = "Open", CloseButtonText = "Done", DefaultButton = ContentDialogButton.Primary };
            LocalIdTemplate? Chosen() => (items.SelectedItem as ListViewItem)?.Tag as LocalIdTemplate;
            void UpdateButtons()
            {
                var has = Chosen() is not null;
                dialog.IsPrimaryButtonEnabled = has && !archived.IsOn;
                name.IsEnabled = rename.IsEnabled = copy.IsEnabled = archive.IsEnabled = has;
                archive.Content = archived.IsOn ? "Restore" : "Archive";
            }
            void Refresh(Guid? select = null)
            {
                items.Items.Clear();
                foreach (var entry in library.List(archived.IsOn))
                {
                    var option = new ListViewItem { Tag = entry, Content = $"{entry.Name}   ·   {entry.UpdatedAt.LocalDateTime:g}" };
                    items.Items.Add(option);
                    if (entry.Id == select) items.SelectedItem = option;
                }
                status.Text = items.Items.Count == 0
                    ? archived.IsOn ? "No archived templates." : "No saved templates. Import a file or save your current layout."
                    : "Templates are stored on this PC for the current KoAkademy site and school.";
                name.Text = Chosen()?.Name ?? "";
                UpdateButtons();
            }
            items.SelectionChanged += (_, _) => { name.Text = Chosen()?.Name ?? ""; UpdateButtons(); };
            archived.Toggled += (_, _) => Refresh();
            rename.Click += (_, _) =>
            {
                if (!CurrentLibrary(library) || Chosen() is not { } entry || string.IsNullOrWhiteSpace(name.Text)) return;
                try
                {
                    var renamed = library.Rename(entry, name.Text.Trim());
                    if (entry.Id == _localTemplate?.Id) { _localTemplate = renamed; UpdateTemplateLabel(); }
                    Refresh(entry.Id);
                    status.Text = $"Renamed to “{renamed.Name}”.";
                }
                catch (Exception) { status.Text = "Could not rename this template."; }
            };
            copy.Click += async (_, _) =>
            {
                if (!CurrentLibrary(library) || Chosen() is not { } entry) return;
                copy.IsEnabled = false;
                try
                {
                    var duplicate = await library.DuplicateAsync(entry);
                    if (!CurrentLibrary(library)) return;
                    archived.IsOn = false;
                    Refresh(duplicate.Id);
                    status.Text = $"Created “{duplicate.Name}”.";
                }
                catch (Exception) { status.Text = "Could not duplicate this template."; }
                finally { UpdateButtons(); }
            };
            archive.Click += (_, _) =>
            {
                if (!CurrentLibrary(library) || Chosen() is not { } entry) return;
                try
                {
                    library.SetArchived(entry, !entry.Archived);
                    if (entry.Id == _localTemplate?.Id && !entry.Archived) { _localTemplate = null; UpdateTemplateLabel(); }
                    Refresh();
                    status.Text = entry.Archived ? "Restored to active templates." : "Archived. Use Show archived to restore it.";
                }
                catch (Exception) { status.Text = "Could not move the template."; }
            };
            Refresh(_localTemplate?.Id);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || Chosen() is not { Archived: false } selected ||
                !CurrentLibrary(library)) return;
            var layout = await library.ReadAsync(selected.Id);
            var assets = await LoadArtworkAsync(layout);
            if (!CurrentLibrary(library)) return;
            ActivateTemplate(layout, assets, selected);
            Report(InfoBarSeverity.Success, $"Opened “{selected.Name}”.");
        }
        catch (Exception) { if (_active) Report(InfoBarSeverity.Error, "Could not open the template library or selected template."); }
    }

    private void Shortcut_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        try
        {
            IdMakerShortcutService.CreateDesktopShortcut();
            Report(InfoBarSeverity.Success, $"Desktop shortcut ready: {BrandConfig.AppName} ID Maker.");
        }
        catch (Exception) { Report(InfoBarSeverity.Error, "Could not create a desktop shortcut for this installation."); }
    }
#if DEBUG
    internal async Task VerifyTemplateLibraryForPreviewAsync(string outputDir)
    {
        if (!_session.IsDemoPreview) throw new InvalidOperationException("Template smoke requires offline preview.");
        VerifyContextualInspectorForPreview();
        var library = new LocalIdTemplateLibrary("fixture", 1, Path.Combine(outputDir, "library-test-" + Guid.NewGuid().ToString("N")));
        var saved = await library.SaveAsync(_layout, "Sample template");
        if (library.List(false).Single().Id != saved.Id) throw new InvalidOperationException("Local template not listed.");
        var rename = library.Rename(saved, "Sample renamed");
        var duplicate = await library.DuplicateAsync(rename);
        if (duplicate.Id == rename.Id || (await library.ReadAsync(duplicate.Id)).Front.Count != _layout.Front.Count)
            throw new InvalidOperationException("Template was not duplicated.");
        var archived = library.SetArchived(duplicate, true);
        if (library.List(true).Single().Id != archived.Id || library.List(false).Any(e => e.Id == duplicate.Id))
            throw new InvalidOperationException("Template was not archived.");
        library.SetArchived(archived, false);
        if (library.List(false).Count != 2 || library.List(true).Count != 0)
            throw new InvalidOperationException("Template was not restored.");
        var importedPath = Environment.GetEnvironmentVariable("KOAKADEMY_ID_MAKER_SMOKE_MDS");
        if (!string.IsNullOrWhiteSpace(importedPath))
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(Path.GetFullPath(importedPath));
            var (layout, warnings) = CardDesireeTemplateImporter.Import(await ReadLimitedAsync(file, IdCardTemplate.MaxTemplateBytes));
            var assets = await LoadArtworkAsync(layout);
            var imported = await library.SaveAsync(layout, "Legacy review fixture");
            var reloaded = await library.ReadAsync(imported.Id);
            if (assets.Count == 0 || reloaded.Front.Count == 0)
                throw new InvalidOperationException("Legacy template did not round-trip.");
            // Output only counts; no sample record values or file contents.
            await File.WriteAllTextAsync(Path.Combine(outputDir, "legacy-test.txt"),
                $"Layers: {layout.Front.Count} front, {layout.Back.Count} back. Warnings: {warnings.Count}. Native JSON reopened.");
        }
        await File.WriteAllTextAsync(Path.Combine(outputDir, "library-test.txt"), "Save, list, rename, duplicate, archive, restore: passed.");
    }
#endif
}
