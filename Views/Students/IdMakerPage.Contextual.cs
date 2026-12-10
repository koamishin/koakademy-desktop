using KoAkademyDesktop.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class IdMakerPage
{
    private bool _syncInspectorField;
    private bool _choosingInspectorImage;

    private static string LayerKindLabel(string kind) => kind switch
    {
        "text" => "Fixed text",
        "shape" => "Color rectangle",
        "photo" => "Student photo",
        "signature" => "Student signature",
        "art" => "Template image",
        "background" => "Background image",
        "name" => "Student name",
        "number" => "Student number",
        "program" => "Program or grade",
        "year" => "School year",
        "school" => "School name",
        "return" => "Return information",
        _ => "Card field",
    };

    private static void SetLayerListLabel(ListViewItem item, IdCardLayer layer)
    {
        var detail = LayerKindLabel(layer.Kind) + (layer.Locked ? " · Locked" : "") + (layer.Hidden ? " · Hidden" : "");
        if (item.Content is not StackPanel row)
        {
            row = new StackPanel { Spacing = 2 };
            row.Children.Add(new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 160 });
            row.Children.Add(new TextBlock { FontSize = 11, Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
            item.Content = row;
        }
        ((TextBlock)row.Children[0]).Text = layer.Title;
        ((TextBlock)row.Children[1]).Text = detail;
        AutomationProperties.SetName(item, $"{layer.Title}, {detail}");
    }

    private TextBox? CardField(string? kind) => kind switch
    {
        "name" => NameBox,
        "number" => NumberBox,
        "program" => ProgramBox,
        "year" => YearBox,
        "school" => SchoolBox,
        "return" => ReturnBox,
        _ => null,
    };

    private void SyncContextualInspector(IdCardLayer layer)
    {
        var field = CardField(layer.Kind);
        LayerFieldValue.Visibility = field is null ? Visibility.Collapsed : Visibility.Visible;
        if (field is not null)
        {
            LayerFieldValue.Header = LayerKindLabel(layer.Kind);
            if (LayerFieldValue.Text != field.Text) LayerFieldValue.Text = "";
            LayerFieldValue.MaxLength = field.MaxLength;
            LayerFieldValue.AcceptsReturn = field.AcceptsReturn;
            SyncInspectorFieldValue();
        }
        SyncInspectorMedia();
    }

    private void SyncInspectorFieldValue()
    {
        if (_syncInspectorField || LayerFieldValue is null || CardField(_selected?.Kind) is not { } field) return;
        _syncInspectorField = true;
        try { if (LayerFieldValue.Text != field.Text) LayerFieldValue.Text = field.Text; }
        finally { _syncInspectorField = false; }
    }

    private void LayerFieldValue_Changed(TextBox sender, TextBoxTextChangingEventArgs e)
    {
        if (_syncInspectorField || EditableInspectorLayer is not { } layer || CardField(layer.Kind) is not { } field) return;
        if (field.Text != sender.Text) field.Text = sender.Text;
    }

    private void SyncInspectorMedia()
    {
        if (LayerImageActions is null) return;
        var kind = _selected?.Kind;
        var personal = kind is "photo" or "signature";
        LayerImageActions.Visibility = personal || kind is "art" or "background" ? Visibility.Visible : Visibility.Collapsed;
        LayerSourceButton.Visibility = personal ? Visibility.Visible : Visibility.Collapsed;
        LayerClearMedia.Visibility = personal ? Visibility.Visible : Visibility.Collapsed;
        LayerClearMedia.IsEnabled = !_assetBusy && !_choosingInspectorImage && (kind == "photo" ? _photo is not null : _signature is not null);
        LayerChooseImage.IsEnabled = !_assetBusy && !_choosingInspectorImage;
        LayerImageSource.Text = kind switch
        {
            "photo" => _photoSource,
            "signature" => _signatureSource,
            _ => "The image is shared by this template. Use only approved artwork.",
        };
        LayerChooseImage.Content = kind switch
        {
            "photo" => _photo is null ? "Choose photo for this card" : "Replace photo for this card",
            "signature" => _signature is null ? "Choose signature for this card" : "Replace signature for this card",
            _ => "Replace template image",
        };
    }

    private void LayerClearMedia_Click(object sender, RoutedEventArgs e)
    {
        if (_assetBusy || _choosingInspectorImage || EditableInspectorLayer is not { } layer) return;
        if (layer.Kind == "photo") RemovePhoto_Click(sender, e);
        else if (layer.Kind == "signature") RemoveSignature_Click(sender, e);
    }

    private async void LayerChooseImage_Click(object sender, RoutedEventArgs e)
    {
        if (_assetBusy || _choosingInspectorImage || EditableInspectorLayer is not { } layer) return;
        if (layer.Kind == "photo") { Photo_Click(sender, e); return; }
        if (layer.Kind == "signature") { Signature_Click(sender, e); return; }
        if (layer.Kind is not ("art" or "background")) return;

        var version = _draftVersion;
        bool Current() => CanEdit && version == _draftVersion && ReferenceEquals(_selected, layer) && Layers.Contains(layer);
        _choosingInspectorImage = true;
        SyncInspectorMedia();
        try
        {
            var file = await PickImageAsync();
            if (file is null || !Current()) return;
            var bytes = await ReadLimitedAsync(file, IdCardTemplate.MaxArtworkBytes);
            var bitmap = await DecodeAsync(bytes);
            if (!Current()) return;
            layer.Artwork = bytes;
            _art[layer] = bitmap;
            Redraw();
            Report(InfoBarSeverity.Success, "Image replaced. Save the template to keep this change.");
        }
        catch (Exception)
        {
            if (Current()) Report(InfoBarSeverity.Error, "Choose an approved JPG or PNG artwork file no larger than 3 MB.");
        }
        finally
        {
            _choosingInspectorImage = false;
            SyncInspectorMedia();
        }
    }

#if DEBUG
    private void VerifyContextualInspectorForPreview()
    {
        var prior = _selected;
        var name = Layers.First(a => a.Kind == "name");
        var photo = Layers.First(a => a.Kind == "photo");
        var nameValue = NameBox.Text;
        try
        {
            _selected = name;
            SyncSelection();
            if (LayerFieldValue.Visibility != Visibility.Visible || LayerImageActions.Visibility != Visibility.Collapsed ||
                LayerFieldValue.Text != nameValue)
                throw new InvalidOperationException("Student name inspector did not show the current card field.");
            LayerFieldValue.Text = "Offline inspector fixture";
            if (NameBox.Text != LayerFieldValue.Text || name.Text == LayerFieldValue.Text)
                throw new InvalidOperationException("Inline field failed to update just the current card data.");
            _selected = photo;
            SyncSelection();
            if (LayerFieldValue.Visibility != Visibility.Collapsed || LayerImageActions.Visibility != Visibility.Visible ||
                LayerImageSource.Text != _photoSource || LayerSourceButton.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Photo inspector did not expose its source and media actions.");
        }
        finally
        {
            NameBox.Text = nameValue;
            _selected = prior;
            SyncSelection();
        }
    }
#endif
}