using KoAkademyDesktop.Core.Models;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class IdMakerPage
{
    private const double MinLayerSide = 12;
    private static readonly (int X, int Y)[] Handles =
        [(-1,-1),(0,-1),(1,-1),(-1,0),(1,0),(-1,1),(0,1),(1,1)];
    private uint? _gesture;
    private IdCardLayer? _transformLayer;
    private (int X, int Y) _handle;
    private Rect _startBox;
    private double _startFont;
    private Point _startPoint;
    private (bool X, bool Y) _activeGuides;
    private record TransformEdit(IdCardTemplate Layout, bool Front, bool Portrait, IdCardLayer Layer, Rect Before, Rect After, double? BeforeFont, double? AfterFont);
    private readonly List<TransformEdit> _undoTransform = [];
    private readonly List<TransformEdit> _redoTransform = [];

    private static Rect Bounds(IdCardLayer a) => new(a.X, a.Y, a.Width, a.Height);
    private double EditorZoom => Math.Max(0.25, CanvasViewer?.ZoomFactor ?? 1);
    private static bool KeyHeld(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private double HandleSize(Rect box) => Math.Min(9 / EditorZoom, Math.Min(box.Width, box.Height) / 3);

    private Point HandlePoint(Rect box, (int X, int Y) handle, double inset) =>
        new(Math.Clamp(box.X + (handle.X + 1) * box.Width / 2, inset, CardWidth - inset),
            Math.Clamp(box.Y + (handle.Y + 1) * box.Height / 2, inset, CardHeight - inset));

    private (int X, int Y) HitResizeHandle(Rect box, Point p)
    {
        var inset = HandleSize(box) / 2;
        var limit = 9 / EditorZoom;
        var best = double.PositiveInfinity;
        (int X, int Y) result = default;
        foreach (var h in Handles)
        {
            var q = HandlePoint(box, h, inset);
            var distance = Math.Pow(p.X - q.X, 2) + Math.Pow(p.Y - q.Y, 2);
            if (distance <= limit * limit && distance < best)
            {
                result = h;
                best = distance;
            }
        }
        return result;
    }

    private void DrawSelection()
    {
        EditSurface.Children.Clear();
        if (TransformReadout is not null)
            TransformReadout.Text = _selected is { } selected
                ? $"{selected.Width:0.#} × {selected.Height:0.#}{(selected.Locked ? " · Locked" : selected.Hidden ? " · Hidden" : _gesture is not null && _handle != default && IsTextLayer(selected) ? $" · Text {selected.FontSize:0.#}" : "")}"
                : "No layer selected";
        if (_selected is not { Hidden: false } layer) return;

        var scale = EditorZoom;
        var edge = BrushFor(layer.Locked ? "#64748B" : "#1379D4");
        var white = BrushFor("#FFFFFF");
        if (_activeGuides.X || _activeGuides.Y)
        {
            var guide = BrushFor("#E23FA9");
            if (_activeGuides.X) Place(EditSurface, new Border { Background = guide }, CardWidth / 2, 0, 1.4 / scale, CardHeight);
            if (_activeGuides.Y) Place(EditSurface, new Border { Background = guide }, 0, CardHeight / 2, CardWidth, 1.4 / scale);
        }
        Place(EditSurface, new Border { BorderBrush = white, BorderThickness = new Thickness(3 / scale) },
            layer.X, layer.Y, layer.Width, layer.Height);
        Place(EditSurface, new Border { BorderBrush = edge, BorderThickness = new Thickness(1.4 / scale) },
            layer.X, layer.Y, layer.Width, layer.Height);
        if (layer.Locked) return;
        var box = Bounds(layer);
        var size = HandleSize(box);
        foreach (var h in Handles)
        {
            var center = HandlePoint(box, h, size / 2);
            Place(EditSurface, new Border { Background = white, BorderBrush = edge, BorderThickness = new Thickness(1.3 / scale) },
                center.X - size / 2, center.Y - size / 2, size, size);
        }
    }

    private void Canvas_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (!CanEdit || _gesture is not null) return;
        var point = e.GetCurrentPoint(EditSurface);
        if (!point.Properties.IsLeftButtonPressed || !point.IsInContact) return;
        CanvasKeyboardHost.Focus(FocusState.Pointer);
        var p = point.Position;
        _handle = _selected is { Locked: false, Hidden: false } a ? HitResizeHandle(Bounds(a), p) : default;
        if (_handle == default)
        {
            bool Hit(IdCardLayer z) => !z.Hidden && Bounds(z).Contains(p);
            _selected = Layers.LastOrDefault(z => !z.Locked && Hit(z)) ?? Layers.LastOrDefault(Hit);
        }
        SyncSelection();
        if (_selected is not { Locked: false, Hidden: false } selected || !EditSurface.CapturePointer(e.Pointer)) return;
        _gesture = e.Pointer.PointerId;
        _transformLayer = selected;
        _startPoint = p;
        _startBox = Bounds(selected);
        _startFont = selected.FontSize;
        e.Handled = true;
    }

    // The stationary edge stays anchored; Alt uses the center as the anchor instead.
    private static Rect ResizeBounds(Rect box, (int X, int Y) h, double dx, double dy,
        double cardWidth, double cardHeight, bool proportional, bool centered)
    {
        var cx = box.X + box.Width / 2;
        var cy = box.Y + box.Height / 2;
        var maxW = centered || h.X == 0 ? 2 * Math.Min(cx, cardWidth - cx) :
            h.X > 0 ? cardWidth - box.X : box.Right;
        var maxH = centered || h.Y == 0 ? 2 * Math.Min(cy, cardHeight - cy) :
            h.Y > 0 ? cardHeight - box.Y : box.Bottom;
        var w = box.Width + h.X * dx * (centered ? 2 : 1);
        var ht = box.Height + h.Y * dy * (centered ? 2 : 1);
        if (proportional)
        {
            var wx = w / box.Width;
            var hy = ht / box.Height;
            var ratio = h.X == 0 ? hy : h.Y == 0 ? wx : Math.Abs(wx - 1) >= Math.Abs(hy - 1) ? wx : hy;
            ratio = Math.Clamp(ratio, Math.Min(1, Math.Max(MinLayerSide / box.Width, MinLayerSide / box.Height)),
                Math.Max(1, Math.Min(maxW / box.Width, maxH / box.Height)));
            w = box.Width * ratio;
            ht = box.Height * ratio;
        }
        else
        {
            w = Math.Clamp(w, MinLayerSide, Math.Max(MinLayerSide, maxW));
            ht = Math.Clamp(ht, MinLayerSide, Math.Max(MinLayerSide, maxH));
        }
        return new Rect(centered || h.X == 0 ? cx - w / 2 : h.X < 0 ? box.Right - w : box.X,
            centered || h.Y == 0 ? cy - ht / 2 : h.Y < 0 ? box.Bottom - ht : box.Y, w, ht);
    }

    private void Canvas_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (!CanEdit || _gesture != e.Pointer.PointerId ||
            _transformLayer is not { Locked: false } a || !ReferenceEquals(_selected, a)) return;
        var p = e.GetCurrentPoint(EditSurface).Position;
        var dx = Math.Round(p.X - _startPoint.X);
        var dy = Math.Round(p.Y - _startPoint.Y);
        _activeGuides = default;
        if (_handle == default)
        {
            var x = _startBox.X + dx;
            var y = _startBox.Y + dy;
            var centerX = (CardWidth - _startBox.Width) / 2;
            var centerY = (CardHeight - _startBox.Height) / 2;
            if (TransformSnap?.IsChecked != false)
            {
                double threshold = 5 / EditorZoom;
                if (Math.Abs(x - centerX) <= threshold) { x = centerX; _activeGuides.X = true; }
                if (Math.Abs(y - centerY) <= threshold) { y = centerY; _activeGuides.Y = true; }
            }
            RenderBounds(a, new Rect(x, y, _startBox.Width, _startBox.Height));
        }
        else
        {
            var scaleType = IsTextLayer(a) && KeyHeld(VirtualKey.Control);
            var keep = (scaleType || KeepProportions?.IsChecked == true) != KeyHeld(VirtualKey.Shift);
            var next = ResizeBounds(_startBox, _handle, dx, dy, CardWidth, CardHeight, keep, KeyHeld(VirtualKey.Menu));
            double? font = IsTextLayer(a) ? (scaleType ? ScaledFont(_startFont, _startBox, next, _handle) : _startFont) : null;
            RenderBounds(a, next, font);
        }
        e.Handled = true;
    }

    private static double ScaledFont(double font, Rect before, Rect after, (int X, int Y) handle)
    {
        var x = after.Width / before.Width;
        var y = after.Height / before.Height;
        var scale = handle.X == 0 ? y : handle.Y == 0 ? x : Math.Min(x, y);
        return Math.Clamp(Math.Round(font * scale, 1, MidpointRounding.AwayFromZero), 8, 72);
    }

    private void RenderBounds(IdCardLayer a, Rect bounds, double? font = null)
    {
        a.X = bounds.X; a.Y = bounds.Y;
        a.Width = bounds.Width; a.Height = bounds.Height;
        if (font is { } size && IsTextLayer(a)) a.FontSize = size;
        Clamp(a);
        if (_elements.TryGetValue(a, out var element))
        {
            Canvas.SetLeft(element, a.X);
            Canvas.SetTop(element, a.Y);
            if (element.Width != a.Width || element.Height != a.Height)
            {
                element.Width = a.Width;
                element.Height = a.Height;
                element.Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry { Rect = new Rect(0, 0, a.Width, a.Height) };
            }
            if (element is TextBlock text)
            {
                text.FontSize = a.FontSize;
                text.MaxLines = Math.Max(1, (int)(a.Height / (a.FontSize * 1.18)));
            }
        }
        DrawSelection();
    }

    private void EndTransform(bool cancel)
    {
        var layer = _transformLayer;
        _gesture = null;
        _transformLayer = null;
        _activeGuides = default;
        if (layer is not null && Layers.Contains(layer))
        {
            double? font = _handle != default && IsTextLayer(layer) ? _startFont : null;
            if (cancel) RenderBounds(layer, _startBox, font);
            else RememberTransform(layer, _startBox, font);
        }
        SyncSelection();
    }

    private void Canvas_Released(object sender, PointerRoutedEventArgs e)
    {
        if (_gesture != e.Pointer.PointerId) return;
        EndTransform(cancel: false);
        EditSurface.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void Canvas_Canceled(object sender, PointerRoutedEventArgs e)
    {
        if (_gesture != e.Pointer.PointerId) return;
        EndTransform(cancel: true);
        EditSurface.ReleasePointerCapture(e.Pointer);
    }

    private void Canvas_CaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_gesture == e.Pointer.PointerId) EndTransform(cancel: true);
    }

    private void RememberTransform(IdCardLayer a, Rect before, double? beforeFont = null)
    {
        var after = Bounds(a);
        var fontChanged = beforeFont.HasValue && beforeFont.Value != a.FontSize;
        if (before.Equals(after) && !fontChanged) return;
        _redoTransform.Clear();
        _undoTransform.Add(new(_layout, _front, _layout.Portrait, a, before, after,
            fontChanged ? beforeFont : null, fontChanged ? a.FontSize : null));
        if (_undoTransform.Count > 50) _undoTransform.RemoveAt(0);
        SyncTransformButtons();
    }

    private bool IsCurrentTransform(TransformEdit t) => ReferenceEquals(t.Layout, _layout) &&
        t.Front == _front && t.Portrait == _layout.Portrait && !t.Layer.Locked && Layers.Contains(t.Layer);

    private void SyncTransformButtons()
    {
        if (UndoTransformButton is null || RedoTransformButton is null) return;
        UndoTransformButton.IsEnabled = _undoTransform.Any(IsCurrentTransform);
        RedoTransformButton.IsEnabled = _redoTransform.Any(IsCurrentTransform);
    }

    private void ResetTransforms()
    {
        _undoTransform.Clear();
        _redoTransform.Clear();
        _gesture = null;
        _transformLayer = null;
        _activeGuides = default;
        SyncTransformButtons();
    }

    private void UndoTransform_Click(object sender, RoutedEventArgs e) => ReplayTransform(redo: false);
    private void RedoTransform_Click(object sender, RoutedEventArgs e) => ReplayTransform(redo: true);

    private void ReplayTransform(bool redo)
    {
        if (!CanEdit || _gesture is not null) return;
        var list = redo ? _redoTransform : _undoTransform;
        int index = list.FindLastIndex(IsCurrentTransform);
        if (index < 0) return;
        var edit = list[index];
        list.RemoveAt(index);
        (redo ? _undoTransform : _redoTransform).Add(edit);
        _selected = edit.Layer;
        RenderBounds(edit.Layer, redo ? edit.After : edit.Before, redo ? edit.AfterFont : edit.BeforeFont);
        SyncSelection();
    }

    private void CenterLayer_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _gesture is not null || _selected is not { Locked: false, Hidden: false } a) return;
        var before = Bounds(a);
        RenderBounds(a, new Rect((CardWidth - a.Width) / 2, (CardHeight - a.Height) / 2, a.Width, a.Height));
        RememberTransform(a, before);
        SyncSelection();
        TransformOptions.Hide();
    }

    private void CanvasKeyboardHost_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!CanEdit) return;
        if (e.Key == VirtualKey.Escape && _gesture is not null)
        {
            EndTransform(cancel: true);
            EditSurface.ReleasePointerCaptures();
            e.Handled = true;
            return;
        }
        if (_gesture is not null) return;
        if (KeyHeld(VirtualKey.Control))
        {
            if (e.Key == VirtualKey.Z) { ReplayTransform(redo: KeyHeld(VirtualKey.Shift)); e.Handled = true; }
            if (e.Key == VirtualKey.Y) { ReplayTransform(redo: true); e.Handled = true; }
            return;
        }
        if (_selected is not { Locked: false, Hidden: false } a) return;
        var delta = e.Key switch
        {
            VirtualKey.Left => (-1,0), VirtualKey.Right => (1,0),
            VirtualKey.Up => (0,-1), VirtualKey.Down => (0,1), _ => (0,0),
        };
        if (delta == (0,0)) return;
        var step = KeyHeld(VirtualKey.Shift) ? 10 : 1;
        var before = Bounds(a);
        RenderBounds(a, new Rect(before.X + delta.Item1 * step, before.Y + delta.Item2 * step, before.Width, before.Height));
        RememberTransform(a, before);
        SyncSelection();
        e.Handled = true;
    }

    private void CanvasViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (EditSurface is null || ZoomPercent is null) return;
        ZoomPercent.Text = $"{CanvasViewer.ZoomFactor:P0}";
        DrawSelection();
    }

#if DEBUG
    internal Action SelectLayerForSnapshot(string kind)
    {
        if (!_session.IsDemoPreview) throw new InvalidOperationException("Inspector screenshots require offline preview.");
        var previous = _selected;
        _selected = Layers.First(layer => layer.Kind == kind);
        SyncSelection();
        return () => { _selected = previous; SyncSelection(); };
    }

    private void VerifyTransformMathForPreview()
    {
        var b = new Rect(50, 60, 100, 80);
        static void Equal(Rect actual, Rect expected)
        {
            if (Math.Abs(actual.X - expected.X) > .01 || Math.Abs(actual.Y - expected.Y) > .01 ||
                Math.Abs(actual.Width - expected.Width) > .01 || Math.Abs(actual.Height - expected.Height) > .01)
                throw new InvalidOperationException($"Transform expected {expected}, received {actual}.");
        }
        foreach (var h in Handles)
        {
            var r = ResizeBounds(b, h, h.X * 20, h.Y * 10, 270, 428, false, false);
            Equal(r, new Rect(50 - (h.X < 0 ? 20 : 0), 60 - (h.Y < 0 ? 10 : 0),
                100 + Math.Abs(h.X) * 20, 80 + Math.Abs(h.Y) * 10));
        }
        var scaled = ResizeBounds(b, (1,1), 50, 0, 270, 428, true, false);
        Equal(scaled, new Rect(50,60,150,120));
        if (ScaledFont(20, b, scaled, (1,1)) != 30 || ScaledFont(60, b, scaled, (1,1)) != 72)
            throw new InvalidOperationException("Font scaling or bounds were incorrect.");
        Equal(ResizeBounds(b, (1,0), 20, 0, 270, 428, false, true), new Rect(30,60,140,80));
        Equal(ResizeBounds(b, (-1,0), 500, 0, 270, 428, false, false), new Rect(138,60,12,80));
        Equal(ResizeBounds(b, (-1,0), -500, 0, 270, 428, false, false), new Rect(0,60,150,80));
        if (_selected is not { Locked: false, Hidden: false } layer)
            throw new InvalidOperationException("The transform smoke test requires the sample name layer.");
        DrawSelection();
        if (EditSurface.Children.Count != 10)
            throw new InvalidOperationException("The overlay did not render eight resize handles.");
        foreach (var handle in Handles)
        {
            var point = HandlePoint(Bounds(layer), handle, HandleSize(Bounds(layer)) / 2);
            if (HitResizeHandle(Bounds(layer), point) != handle)
                throw new InvalidOperationException("An overlay handle did not match its hit target.");
        }
        var before = Bounds(layer);
        var changed = new Rect(before.X, before.Y, before.Width - 3, before.Height);
        var beforeFont = layer.FontSize;
        var afterFont = beforeFont + 3;
        RenderBounds(layer, changed, afterFont);
        if (_elements.GetValueOrDefault(layer) is not TextBlock txt || txt.FontSize != afterFont)
            throw new InvalidOperationException("The canvas did not reflect the resized font.");
        RememberTransform(layer, before, beforeFont);
        if (!UndoTransformButton.IsEnabled)
            throw new InvalidOperationException("A resize did not enable Undo.");
        ReplayTransform(false);
        Equal(Bounds(layer), before);
        if (layer.FontSize != beforeFont) throw new InvalidOperationException("Undo did not restore the original font.");
        if (!RedoTransformButton.IsEnabled)
            throw new InvalidOperationException("Undo did not enable Redo.");
        ReplayTransform(true);
        Equal(Bounds(layer), changed);
        if (layer.FontSize != afterFont) throw new InvalidOperationException("Redo did not restore the scaled font.");
        ReplayTransform(false);
        ResetTransforms();
    }
#endif
}
