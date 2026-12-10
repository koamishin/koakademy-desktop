using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Documents;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class IdMakerPage
{
    private IdCardTemplate _layout = IdCardTemplate.Starter();
    private Dictionary<IdCardLayer, BitmapImage> _art = new();
    private readonly Dictionary<IdCardLayer, FrameworkElement> _elements = new();
    private BitmapImage? _photo, _signature;
    private IdCardLayer? _selected;
    private bool _front = true, _syncUi, _fitMode = true;
    private List<IdCardLayer> Layers => _front ? _layout.Front : _layout.Back;
    private double CardWidth => _layout.Portrait ? 270 : 428;
    private double CardHeight => _layout.Portrait ? 428 : 270;
    private bool CanEdit => _active && CanUse && !_busy;

    private static Brush BrushFor(string hex)
    {
        var color = uint.Parse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return new SolidColorBrush(ColorHelper.FromArgb(255, (byte)(color >> 16), (byte)(color >> 8), (byte)color));
    }

    private void Redraw()
    {
        if (CardHost is null || EditSurface is null || NameBox is null) return;
        SyncInspectorFieldValue();
        CardHost.Width = CardWidth;
        CardHost.Height = CardHeight;
        CardSurface.Clip = new RectangleGeometry { Rect = new Rect(0, 0, CardWidth, CardHeight) };
        CardSurface.Children.Clear();
        _elements.Clear();
        foreach (var layer in Layers.Where(layer => !layer.Hidden))
        {
            FrameworkElement element;
            switch (layer.Kind)
            {
                case "shape":
                    element = new Border { Background = BrushFor(layer.Color) };
                    break;
                case "photo":
                case "signature":
                case "art":
                case "background":
                    var source = layer.Kind switch
                    {
                        "photo" => _photo,
                        "signature" => _signature,
                        _ => _art.GetValueOrDefault(layer),
                    };
                    if (source is not null)
                        element = new Image { Source = source, Stretch = layer.Kind is "signature" or "art" ? Stretch.Uniform : Stretch.UniformToFill };
                    else if (layer.Kind == "photo")
                        element = new Border
                        {
                            Background = BrushFor("#DCE5F1"),
                            Child = new TextBlock { Text = "STUDENT PHOTO", Foreground = BrushFor("#314D70"),
                                FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                        };
                    else continue;
                    break;
                default:
                    var value = layer.Kind switch
                    {
                        "name" => FirstText(NameBox.Text, "Student name"),
                        "number" => FirstText(NumberBox.Text, "Student number"),
                        "program" => ProgramBox.Text.Trim(),
                        "year" => YearBox.Text.Trim(),
                        "school" => FirstText(SchoolBox.Text, "School name"),
                        "return" => ReturnBox.Text.Trim(),
                        _ => layer.Text,
                    };
                    element = new TextBlock
                    {
                        Text = value, FontSize = layer.FontSize, FontWeight = layer.Bold ? FontWeights.Bold : FontWeights.Normal,
                        Foreground = BrushFor(layer.Color), TextWrapping = TextWrapping.Wrap,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        TextAlignment = layer.Center ? TextAlignment.Center : TextAlignment.Left,
                        MaxLines = Math.Max(1, (int)(layer.Height / (layer.FontSize * 1.18))),
                    };
                    break;
            }
            Place(CardSurface, element, layer.X, layer.Y, layer.Width, layer.Height, clip: true);
            _elements[layer] = element;
        }

        if (_session.IsDemoPreview)
        {
            var stamp = new Border
            {
                Background = BrushFor("#F9D482"),
                Child = new TextBlock { Text = "SAMPLE · NOT AN OFFICIAL ID", Foreground = BrushFor("#102C4D"),
                    FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center },
            };
            Place(CardSurface, stamp, 0, CardHeight - 23, CardWidth, 23);
        }
        DrawSelection();
    }

    private static void Place(Canvas target, FrameworkElement child, double x, double y, double width, double height, bool clip = false)
    {
        child.IsHitTestVisible = false;
        child.Width = width;
        child.Height = height;
        if (clip) child.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };
        Canvas.SetLeft(child, x);
        Canvas.SetTop(child, y);
        target.Children.Add(child);
    }

    private void SyncSelection(bool rebuildList = false)
    {
        _syncUi = true;
        try
        {
            if (rebuildList)
            {
                LayersList.Items.Clear();
                for (var i = Layers.Count - 1; i >= 0; i--)
                {
                    var layer = Layers[i];
                    var item = new ListViewItem { Tag = layer };
                    SetLayerListLabel(item, layer);
                    LayersList.Items.Add(item);
                }
            }
            LayersList.SelectedItem = LayersList.Items.OfType<ListViewItem>().FirstOrDefault(it => ReferenceEquals(it.Tag, _selected));
            var active = _selected;
            Inspector.Visibility = active is null ? Visibility.Collapsed : Visibility.Visible;
            InspectorEmpty.Visibility = active is null ? Visibility.Visible : Visibility.Collapsed;
            if (active is { } a)
            {
                var text = IsTextLayer(a);
                LayerTypeLabel.Text = LayerKindLabel(a.Kind);
                InspectorHint.Visibility = Visibility.Visible;
                InspectorHint.Text = a.Kind switch
                {
                    "art" or "background" => "Image stored with this template.",
                    "photo" => "Student photos stay out of reusable templates.",
                    "signature" => "Student signatures stay out of reusable templates.",
                    "text" => "Same text on every card using this layout.",
                    "shape" => "A solid block of color.",
                    _ => "Edits affect this card only, not the KoAkademy record or saved template.",
                };
                LayerTitle.Text = a.Title;
                LayerText.Visibility = a.Kind == "text" ? Visibility.Visible : Visibility.Collapsed;
                LayerText.Text = a.Text;
                SyncContextualInspector(a);
                SyncLayerBounds(a);
                AppearancePanel.Visibility = text || a.Kind == "shape" ? Visibility.Visible : Visibility.Collapsed;
                TypographyPanel.Visibility = BoldBox.Visibility = text ? Visibility.Visible : Visibility.Collapsed;
                UpdateLayerSwatch(a);
                FontBox.Value = a.FontSize;
                BoldBox.IsChecked = a.Bold;
                AlignmentBox.SelectedIndex = a.Center ? 1 : 0;
                LayerVisibleBox.IsChecked = !a.Hidden;
                LockBox.IsChecked = a.Locked;
            }
            DrawSelection();
            SyncTransformButtons();
        }
        finally { _syncUi = false; }
    }

    private void LayerSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncUi || !CanEdit) return;
        _selected = (LayersList.SelectedItem as ListViewItem)?.Tag as IdCardLayer;
        SyncSelection();
    }

    private static bool IsTextLayer(IdCardLayer a) =>
        a.Kind is not ("photo" or "signature" or "art" or "background" or "shape");

    private IdCardLayer? EditableInspectorLayer => !_syncUi && CanEdit ? _selected : null;

    private void SyncLayerBounds(IdCardLayer a)
    {
        LayerX.IsEnabled = LayerY.IsEnabled = LayerWidth.IsEnabled = LayerHeight.IsEnabled = !a.Locked;
        LayerX.Maximum = CardWidth;
        LayerY.Maximum = CardHeight;
        LayerWidth.Maximum = CardWidth;
        LayerHeight.Maximum = CardHeight;
        LayerX.Value = a.X;
        LayerY.Value = a.Y;
        LayerWidth.Value = a.Width;
        LayerHeight.Value = a.Height;
    }

    private void UpdateLayerListLabel(IdCardLayer a)
    {
        if (LayersList.SelectedItem is ListViewItem item && ReferenceEquals(item.Tag, a))
            SetLayerListLabel(item, a);
    }

    private void LayerTitle_Changed(TextBox sender, TextBoxTextChangingEventArgs e)
    {
        if (EditableInspectorLayer is not { } a || string.IsNullOrWhiteSpace(sender.Text)) return;
        a.Title = sender.Text.Trim();
        UpdateLayerListLabel(a);
    }

    private void LayerTitle_LostFocus(object sender, RoutedEventArgs e)
    {
        if (EditableInspectorLayer is { } a) LayerTitle.Text = a.Title;
    }

    private void LayerSource_Click(object sender, RoutedEventArgs e)
    {
        if (EditableInspectorLayer is not { } a) return;
        if (a.Kind is not ("photo" or "signature")) return;
        RailSelector.SelectedItem = MediaRailItem;
        if (a.Kind == "photo") PhotoButton.StartBringIntoView();
        if (a.Kind == "signature") SignatureButton.StartBringIntoView();
    }

    private void LayerText_Changed(TextBox sender, TextBoxTextChangingEventArgs e)
    {
        if (EditableInspectorLayer is not { Kind: "text" } a) return;
        a.Text = sender.Text;
        Redraw();
    }

    private void LayerNumber_Changed(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (EditableInspectorLayer is not { } a || !double.IsFinite(e.NewValue)) return;
        var value = e.NewValue;
        if (ReferenceEquals(sender, FontBox))
        {
            if (!IsTextLayer(a)) return;
            var beforeFont = a.FontSize;
            a.FontSize = Math.Clamp(value, 8, 72);
            RememberTransform(a, Bounds(a), beforeFont);
        }
        else
        {
            if (a.Locked) return;
            var before = Bounds(a);
            if (ReferenceEquals(sender, LayerX)) a.X = Math.Clamp(value, 0, CardWidth - a.Width);
            else if (ReferenceEquals(sender, LayerY)) a.Y = Math.Clamp(value, 0, CardHeight - a.Height);
            else if (ReferenceEquals(sender, LayerWidth)) a.Width = Math.Clamp(value, 12, CardWidth - a.X);
            else if (ReferenceEquals(sender, LayerHeight)) a.Height = Math.Clamp(value, 12, CardHeight - a.Y);
            _syncUi = true;
            try { SyncLayerBounds(a); }
            finally { _syncUi = false; }
            RememberTransform(a, before);
        }
        Redraw();
    }

    private void LayerAlignment_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (EditableInspectorLayer is not { } a || !IsTextLayer(a) || AlignmentBox.SelectedIndex < 0) return;
        a.Center = AlignmentBox.SelectedIndex == 1;
        Redraw();
    }

    private void LayerBold_Click(object sender, RoutedEventArgs e)
    {
        if (EditableInspectorLayer is not { } a || !IsTextLayer(a)) return;
        a.Bold = BoldBox.IsChecked == true;
        Redraw();
    }

    private void LayerVisibility_Click(object sender, RoutedEventArgs e)
    {
        if (EditableInspectorLayer is not { } a) return;
        a.Hidden = LayerVisibleBox.IsChecked != true;
        UpdateLayerListLabel(a);
        Redraw();
    }

    private void LayerLock_Click(object sender, RoutedEventArgs e)
    {
        if (EditableInspectorLayer is not { } a) return;
        a.Locked = LockBox.IsChecked == true;
        _syncUi = true;
        try { SyncLayerBounds(a); }
        finally { _syncUi = false; }
        UpdateLayerListLabel(a);
        SyncTransformButtons();
        DrawSelection();
    }

    private IdCardLayer? _colorTarget;

    private void UpdateLayerSwatch(IdCardLayer a)
    {
        LayerColorSwatch.Background = BrushFor(a.Color);
        LayerColorLabel.Text = a.Color.ToUpperInvariant();
    }

    private void LayerColorFlyout_Opening(object sender, object e)
    {
        _colorTarget = EditableInspectorLayer;
        if (_colorTarget is { } a) LayerColorPicker.Color = ((SolidColorBrush)BrushFor(a.Color)).Color;
    }

    private void SetLayerColor_Click(object sender, RoutedEventArgs e)
    {
        if (EditableInspectorLayer is { } a && ReferenceEquals(a, _colorTarget) && (IsTextLayer(a) || a.Kind == "shape"))
        {
            var c = LayerColorPicker.Color;
            a.Color = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            UpdateLayerSwatch(a);
            Redraw();
        }
        LayerColorFlyout.Hide();
    }


#if DEBUG
    private async Task VerifyLayerInspectorForPreviewAsync()
    {
        if (!_session.IsDemoPreview) throw new InvalidOperationException("Inspector smoke requires offline preview.");
        var original = _selected;
        var probe = new IdCardLayer
        {
            Title = "Inspector test", Kind = "text", Text = "Before",
            X = 10, Y = 10, Width = 110, Height = 40, FontSize = 16, Color = "#102C4D",
        };
        Layers.Add(probe);
        try
        {
            _selected = probe;
            SyncSelection(true);
            if (LayerLayoutExpander.IsExpanded || LayerText.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Initial inspector disclosure or content was incorrect.");
            LayerTitle.Text = "Renamed fixture";
            LayerText.Text = "Updated immediately";
            await Task.Delay(150);
            if (probe.Title != "Renamed fixture" || probe.Text != "Updated immediately" ||
                _elements.GetValueOrDefault(probe) is not TextBlock rendered || rendered.Text != probe.Text)
                throw new InvalidOperationException($"Text and canvas did not update together (rename={probe.Title == "Renamed fixture"}, content={probe.Text == "Updated immediately"}, rendered={_elements.GetValueOrDefault(probe) is TextBlock block && block.Text == probe.Text}).");

            FontBox.Value = 20;
            AlignmentBox.SelectedIndex = 1;
            LayerVisibleBox.IsChecked = false;
            LayerVisibility_Click(LayerVisibleBox, new RoutedEventArgs());
            await Task.Delay(150);
            if (probe.FontSize != 20 || !probe.Center || !probe.Hidden || _elements.ContainsKey(probe))
                throw new InvalidOperationException("Live appearance or visibility did not apply.");
            LayerVisibleBox.IsChecked = true;
            LayerVisibility_Click(LayerVisibleBox, new RoutedEventArgs());
            LayerLayoutExpander.IsExpanded = true;
            LayerX.Value = 24;
            LockBox.IsChecked = true;
            LayerLock_Click(LockBox, new RoutedEventArgs());
            LayerX.Value = 40;
            if (probe.X != 24 || LayerX.IsEnabled)
                throw new InvalidOperationException("Position lock did not protect geometry.");
            LockBox.IsChecked = false;
            LayerLock_Click(LockBox, new RoutedEventArgs());
            LayerX.Value = 36;
            if (probe.X != 36 || !LayerX.IsEnabled)
                throw new InvalidOperationException("Unlock did not restore position edits.");

            _selected = Layers.Single(l => l.Kind == "photo");
            SyncSelection(true);
            if (AppearancePanel.Visibility != Visibility.Collapsed || LayerImageActions.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Photo layer presented unrelated controls.");
            LayerSource_Click(LayerSourceButton, new RoutedEventArgs());
            if (RailSelector.SelectedItem != MediaRailItem)
                throw new InvalidOperationException("Media source shortcut did not switch tabs.");
            _selected = Layers.Single(l => l.Kind == "name");
            SyncSelection(true);
            if (LayerText.Visibility != Visibility.Collapsed || LayerFieldValue.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Linked text did not show the inline field.");
        }
        finally
        {
            Layers.Remove(probe);
            RailSelector.SelectedItem = LayerRailItem;
            LayerLayoutExpander.IsExpanded = false;
            _selected = original;
            Redraw();
            SyncSelection(true);
        }
    }
#endif

    private void Clamp(IdCardLayer a)
    {
        a.Width = Math.Clamp(a.Width, 12, CardWidth);
        a.Height = Math.Clamp(a.Height, 12, CardHeight);
        a.X = Math.Clamp(a.X, 0, CardWidth - a.Width);
        a.Y = Math.Clamp(a.Y, 0, CardHeight - a.Height);
    }

    private void Front_Click(object sender, RoutedEventArgs e) => ShowSide(true);
    private void Back_Click(object sender, RoutedEventArgs e) => ShowSide(false);

    private void ShowSide(bool front)
    {
        if (!CanEdit) return;
        _front = front;
        _selected = null;
        FrontTab.IsChecked = front; BackTab.IsChecked = !front;
        Redraw();
        SyncSelection(true);
    }

    private void Orientation_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncUi || !CanEdit) return;
        var portrait = OrientationBox.SelectedIndex == 0;
        if (_layout.Portrait == portrait) return;
        var oldWidth = CardWidth; var oldHeight = CardHeight;
        ResetTransforms();
        _layout.Portrait = portrait;
        if (_fitMode) QueueFit();
        foreach (var a in _layout.Front.Concat(_layout.Back))
        {
            a.X *= CardWidth / oldWidth; a.Width *= CardWidth / oldWidth;
            a.Y *= CardHeight / oldHeight; a.Height *= CardHeight / oldHeight;
            Clamp(a);
        }
        Redraw();
        SyncSelection();
    }

    private void CanvasViewer_SizeChanged(object sender, SizeChangedEventArgs e) { if (_fitMode) QueueFit(); }

    private void QueueFit()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_active || !_fitMode || CanvasViewer.ActualWidth <= 0 || CanvasViewer.ActualHeight <= 0) return;
            var fit = Math.Min(CanvasViewer.ActualWidth / (CardWidth + 56), CanvasViewer.ActualHeight / (CardHeight + 56));
            CanvasViewer.ChangeView(0, 0, (float)Math.Clamp(fit, 0.25, 1.0), disableAnimation: true);
        });
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Zoom(CanvasViewer.ZoomFactor - 0.15f);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Zoom(CanvasViewer.ZoomFactor + 0.15f);
    private void ZoomReset_Click(object sender, RoutedEventArgs e) { _fitMode = true; QueueFit(); }
    private void Zoom(float factor) { _fitMode = false; CanvasViewer.ChangeView(null, null, Math.Clamp(factor, 0.25f, 2.5f)); }

    private void Raise_Click(object sender, RoutedEventArgs e) => MoveLayer(1);
    private void Lower_Click(object sender, RoutedEventArgs e) => MoveLayer(-1);
    private void MoveLayer(int step)
    {
        if (!CanEdit || _selected is not { } a) return;
        var i = Layers.IndexOf(a);
        var next = i + step;
        if (i < 0 || next < 0 || next >= Layers.Count) return;
        (Layers[i], Layers[next]) = (Layers[next], Layers[i]);
        Redraw();
        SyncSelection(true);
    }

    private void DeleteLayer_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _selected is not { Locked: false } a) return;
        Layers.Remove(a);
        _art.Remove(a);
        _selected = null;
        Redraw();
        SyncSelection(true);
    }

    private async void AddLayer_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || AddType.SelectedItem is not ComboBoxItem item || item.Tag is not string kind) return;
        var target = Layers;
        if (target.Count >= IdCardTemplate.MaxLayers)
        {
            Report(InfoBarSeverity.Warning, "A card side can have up to 40 layers.");
            return;
        }
        var a = new IdCardLayer { Kind = kind, Title = item.Content?.ToString() ?? "Layer", X = 20, Y = 22,
            Width = 150, Height = kind is "photo" or "signature" or "art" ? 95 : 44, Text = kind == "text" ? "New text" : "" };
        var version = _draftVersion;
        try
        {
            if (kind is "art" or "background")
            {
                var file = await PickImageAsync();
                if (file is null || !CanEdit || version != _draftVersion || !ReferenceEquals(target, Layers)) return;
                a.Artwork = await ReadLimitedAsync(file, IdCardTemplate.MaxArtworkBytes);
                var bmp = await DecodeAsync(a.Artwork);
                if (!CanEdit || version != _draftVersion || !ReferenceEquals(target, Layers)) return;
                if (target.Count >= IdCardTemplate.MaxLayers) return;
                _art[a] = bmp;
            }
            if (kind == "background")
            {
                a.X = 0; a.Y = 0; a.Width = CardWidth; a.Height = CardHeight; a.Locked = true;
                target.Insert(0, a);
            }
            else { Clamp(a); target.Add(a); }
            _selected = a;
            Redraw();
            SyncSelection(true);
        }
        catch (Exception)
        {
            if (_active) Report(InfoBarSeverity.Error, "Choose an approved JPG or PNG artwork file no larger than 3 MB.");
        }
    }

    private async Task<StorageFile?> PickImageAsync()
    {
        if (PickerOwner is not { } window) return null;
        var picker = new FileOpenPicker();
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg" }) picker.FileTypeFilter.Add(ext);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
        return await picker.PickSingleFileAsync();
    }

    private static async Task<byte[]> ReadLimitedAsync(StorageFile file, int limit)
    {
        using var source = await file.OpenReadAsync();
        if (source.Size == 0 || source.Size > (ulong)limit) throw new InvalidDataException();
        using var reader = new DataReader(source.GetInputStreamAt(0));
        var data = new byte[(int)source.Size];
        if (await reader.LoadAsync((uint)data.Length) != data.Length) throw new InvalidDataException();
        reader.ReadBytes(data);
        return data;
    }

    private static async Task<BitmapImage> DecodeAsync(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        if (decoder.DecoderInformation.CodecId != BitmapDecoder.JpegDecoderId &&
            decoder.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId ||
            (ulong)decoder.PixelWidth * decoder.PixelHeight > 32_000_000)
            throw new InvalidDataException("Unsupported image.");
        stream.Seek(0);
        var image = new BitmapImage { DecodePixelType = DecodePixelType.Physical };
        if (decoder.PixelWidth >= decoder.PixelHeight)
            image.DecodePixelWidth = (int)Math.Min(1400u, decoder.PixelWidth);
        else
            image.DecodePixelHeight = (int)Math.Min(1400u, decoder.PixelHeight);
        await image.SetSourceAsync(stream);
        return image;
    }

    private async void ExportTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || PickerOwner is not { } window) return;
        var version = _draftVersion;
        try
        {
            _layout.Validate();
            var raw = JsonSerializer.SerializeToUtf8Bytes(_layout, IdCardTemplateJson.Default.IdCardTemplate);
            if (raw.Length > IdCardTemplate.MaxTemplateBytes) throw new InvalidDataException();
            var picker = new FileSavePicker { SuggestedFileName = _localTemplate?.Name ?? "student-id-template" };
            picker.FileTypeChoices.Add("KoAkademy card template", [".json"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            var file = await picker.PickSaveFileAsync();
            if (file is null || version != _draftVersion || !CanEdit) return;
            await FileIO.WriteBytesAsync(file, raw);
            Report(InfoBarSeverity.Success, "Template file exported without bound student data, photo, or signature.");
        }
        catch (Exception) { if (_active) Report(InfoBarSeverity.Error, "Couldn’t save the template. Keep it under 20 MB."); }
    }

    private async void Signature_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _assetBusy || _choosingInspectorImage) return;
        _choosingInspectorImage = true;
        SyncInspectorMedia();
        var version = _draftVersion;
        try
        {
            var file = await PickImageAsync();
            if (file is null || !CanEdit || version != _draftVersion) return;
            var bytes = await ReadLimitedAsync(file, LocalStudentIdMedia.MaxSignatureBytes);
            var image = await DecodeAsync(bytes);
            if (!CanEdit || version != _draftVersion) return;
            CancelHydration();
            ++_draftVersion;
            _signature = image;
            _usingServerSignature = false;
            _pickedSignatureBytes = bytes;
            _signatureSource = "Chosen file · this card only until saved";
            SyncStudentButtons();
            Redraw();
        }
        catch (Exception) { if (_active) Report(InfoBarSeverity.Error, "Choose a JPG or PNG signature image no larger than 3 MB."); }
        finally { _choosingInspectorImage = false; SyncInspectorMedia(); }
    }

    private void RemoveSignature_Click(object sender, RoutedEventArgs e)
    {
        ++_draftVersion;
        CancelHydration();
        _signature = null; _pickedSignatureBytes = null; _usingServerSignature = false;
        _signatureSource = "Cleared from this card";
        SyncStudentButtons();
        Redraw();
    }
}
