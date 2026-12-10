using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class IdMakerPage
{
    private void RailSelector_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (LayersPane is null || CardDataPane is null || MediaPane is null) return;
        var selection = sender.SelectedItem;
        LayersPane.Visibility = ReferenceEquals(selection, LayerRailItem) || selection is null
            ? Visibility.Visible : Visibility.Collapsed;
        CardDataPane.Visibility = ReferenceEquals(selection, CardDataRailItem)
            ? Visibility.Visible : Visibility.Collapsed;
        MediaPane.Visibility = ReferenceEquals(selection, MediaRailItem)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowStudentMedia_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        RailSelector.SelectedItem = MediaRailItem;
        PhotoButton.StartBringIntoView();
    }

    private void StudioRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (EditorScroller is null || e.NewSize.Width <= 0) return;
        var width = e.NewSize.Width;
        var controlsNarrow = width < 1020;
        var docksBelow = width < 790;
        var docksStacked = width < 568;

        StudioBadge.Visibility = width < 520 ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetRow(StudentWorkflow, controlsNarrow ? 1 : 0);
        Grid.SetColumn(StudentWorkflow, controlsNarrow ? 0 : 1);
        StudentWorkflowColumn.Width = controlsNarrow ? new GridLength(0) : GridLength.Auto;

        EditorScroller.VerticalScrollMode = docksBelow ? ScrollMode.Enabled : ScrollMode.Disabled;
        EditorScroller.VerticalScrollBarVisibility = docksBelow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        CanvasRow.Height = docksBelow ? new GridLength(Math.Clamp(e.NewSize.Height - 220, 270, 395)) : new GridLength(1, GridUnitType.Star);
        SecondaryRow.Height = docksBelow ? GridLength.Auto : new GridLength(0);
        TertiaryRow.Height = docksBelow && docksStacked ? GridLength.Auto : new GridLength(0);

        LayersColumn.Width = docksBelow ? new GridLength(1, GridUnitType.Star) : new GridLength(width < 1050 ? 205 : 230);
        PropertiesColumn.Width = docksBelow ? new GridLength(0) : new GridLength(width < 1050 ? 240 : 268);
        CanvasColumn.Width = new GridLength(1, GridUnitType.Star);

        Grid.SetColumn(CanvasDock, docksBelow ? 0 : 1);
        Grid.SetColumnSpan(CanvasDock, docksBelow ? 2 : 1);
        Grid.SetRow(LayersDock, docksBelow ? 1 : 0);
        Grid.SetColumnSpan(LayersDock, docksBelow && docksStacked ? 2 : 1);
        Grid.SetRow(PropertiesDock, docksBelow ? (docksStacked ? 2 : 1) : 0);
        Grid.SetColumn(PropertiesDock, docksBelow ? (docksStacked ? 0 : 1) : 2);
        Grid.SetColumnSpan(PropertiesDock, docksBelow && docksStacked ? 2 : 1);
        LayersDock.MaxHeight = PropertiesDock.MaxHeight = docksBelow ? 420 : double.PositiveInfinity;
    }
}
