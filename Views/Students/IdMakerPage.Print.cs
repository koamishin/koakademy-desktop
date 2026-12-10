using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Documents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class IdMakerPage
{
    private enum PrintSides { Both, Front, Back }
    private sealed record CardPrintChoice(CardPrinterOption Printer, PrintSides Sides, CardPrinterService.CardDuplex Duplex, bool Remember);
    private static bool[] PrintPageOrder(PrintSides sides) => sides switch
    {
        PrintSides.Both => [true, false],
        PrintSides.Front => [true],
        PrintSides.Back => [false],
        _ => throw new ArgumentOutOfRangeException(nameof(sides)),
    };
    private sealed record CardPrintRaster(byte[] Pixels, int Width, int Height);

    private async void PrintCard_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || _assetBusy || _auditBusy || XamlRoot is null) return;
        if (_session.IsDemoPreview)
        {
            Report(InfoBarSeverity.Informational, "Offline Preview does not send jobs to a printer. Export a sample PDF instead.");
            return;
        }
        if (_hydrateStudent is not null || _choosingInspectorImage)
        {
            Report(InfoBarSeverity.Informational, "Wait for the student record or image to finish loading before printing.");
            return;
        }
        if (CurrentAuditTarget() is not { } target || string.IsNullOrWhiteSpace(NameBox.Text) ||
            string.IsNullOrWhiteSpace(NumberBox.Text) || string.IsNullOrWhiteSpace(SchoolBox.Text))
        {
            Report(InfoBarSeverity.Warning, "Select a verified student and complete the school's name, student name, and ID number before printing.");
            return;
        }

        var version = _draftVersion;
        var layout = _layout;
        bool Current() => _active && CanUse && version == _draftVersion && ReferenceEquals(layout, _layout) && SameAuditTarget(target);
        _busy = true;
        Workspace.IsEnabled = DesignerTools.IsEnabled = false;
        try
        {
            IReadOnlyList<CardPrinterOption> printers;
            try { printers = await CardPrinterService.ListAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException)
            {
                if (Current()) Report(InfoBarSeverity.Warning, "Windows did not respond while checking printers. Nothing was sent.");
                return;
            }
            if (!Current()) return;
            if (printers.Count == 0)
            {
                Report(InfoBarSeverity.Warning, "No supported ID printer with a CR80 form was found in Windows. Check the HiTi driver and queue, or use Export PDF.");
                return;
            }

            var profiles = App.Services.GetRequiredService<ServerProfileService>();
            var choice = await ChooseCardPrinterAsync(printers, profiles, target.Name);
            if (choice is null || !Current()) return;

            var pageOrder = PrintPageOrder(choice.Sides);
            foreach (var front in pageOrder)
            {
                var layers = front ? layout.Front : layout.Back;
                var sideName = front ? "front" : "back";
                if (!layers.Any(layer => !layer.Hidden))
                {
                    Report(InfoBarSeverity.Warning, $"The {sideName} has no visible layers. Nothing was sent.");
                    return;
                }
                if (_photo is null && layers.Any(l => !l.Hidden && l.Kind == "photo"))
                {
                    Report(InfoBarSeverity.Warning, $"Choose the student photo before printing the {sideName}. Nothing was sent.");
                    return;
                }
            }

            var rasters = new List<CardPrintRaster>(pageOrder.Length);
            foreach (var front in pageOrder)
            {
                rasters.Add(await RenderPrintCardSideAsync(front));
                if (!Current()) return;
            }
            var jobId = await CardPrinterService.SubmitPagesAsync(choice.Printer, rasters.Select(r => r.Pixels).ToArray(),
                rasters[0].Width, rasters[0].Height, choice.Duplex);
            if (jobId <= 0)
            {
                if (Current()) Report(InfoBarSeverity.Error, "Windows did not return a valid print job number. Check the printer queue before trying again.");
                return;
            }

            // A spool job is evidence of submission, not evidence of usable physical output.
            var logged = await RecordCardAuditAsync(target, choice.Sides switch
            {
                PrintSides.Both => "print_submitted_duplex",
                PrintSides.Front => "print_submitted_front",
                _ => "print_submitted_back",
            }, workstationOnly: true);
            if (!Current()) return;

            var remembered = true;
            if (choice.Remember)
            {
                try
                {
                    profiles.UpdatePreferences(p => p with
                    {
                        DefaultCardPrinter = choice.Printer.PrinterName,
                        DefaultCardForm = choice.Printer.PaperName,
                    });
                }
                catch (Exception) { remembered = false; }
            }
            else if (profiles.Preferences.DefaultCardPrinter is not null)
            {
                try { profiles.UpdatePreferences(p => p with { DefaultCardPrinter = null, DefaultCardForm = null }); }
                catch (Exception) { remembered = false; }
            }
            var side = choice.Sides switch
            {
                PrintSides.Both => "Front and back",
                PrintSides.Front => "Front",
                _ => "Back",
            };
            var extra = !logged.Workstation ? " This PC could not save the submission to History." : "";
            if (!remembered) extra += " The printer preference could not be saved.";
            Report(logged.Workstation && remembered ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                $"{side} sent to {choice.Printer.PrinterName} (Windows job #{jobId}). Use Mark printed only after a usable card comes out.{extra}");
        }
        catch (Exception)
        {
            if (Current()) Report(InfoBarSeverity.Error,
                "ID printing could not be completed. Check the selected queue and CR80 card settings. Before retrying, check the queue for an existing job.");
        }
        finally
        {
            _busy = false;
            Workspace.IsEnabled = DesignerTools.IsEnabled = CanUse && _active;
            SyncAuditButtons();
        }
    }

    private async Task<CardPrintChoice?> ChooseCardPrinterAsync(IReadOnlyList<CardPrinterOption> printers,
        ServerProfileService profiles, string name)
    {
        var options = new ComboBox
        {
            Header = "ID printer and card form",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "Choose a compatible printer",
        };
        foreach (var printer in printers)
        {
            options.Items.Add(new ComboBoxItem
            {
                Content = $"{printer.PrinterName} · {printer.PaperName}",
                Tag = printer,
            });
        }

        var prefs = profiles.Preferences;
        int preferred = -1;
        for (var i = 0; i < printers.Count; i++)
        {
            if (string.Equals(printers[i].PrinterName, prefs.DefaultCardPrinter, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(printers[i].PaperName, prefs.DefaultCardForm, StringComparison.OrdinalIgnoreCase))
            {
                preferred = i;
                break;
            }
        }
        options.SelectedIndex = preferred >= 0 ? preferred : printers.Count == 1 ? 0 : -1;

        var side = new ComboBox { Header = "Sides to print", HorizontalAlignment = HorizontalAlignment.Stretch };
        var flip = new ComboBox { Header = "Flip on", HorizontalAlignment = HorizontalAlignment.Stretch };
        flip.Items.Add("Long edge");
        flip.Items.Add("Short edge");
        flip.SelectedIndex = 0;
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        PrintSides? SelectedSides() => (side.SelectedItem as ComboBoxItem)?.Tag is PrintSides value ? value : null;
        void UpdatePageHint()
        {
            var both = SelectedSides() == PrintSides.Both;
            flip.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
            hint.Text = both
                ? "One job, one card: front on page 1, back on page 2. Requires the printer's flipper."
                : options.SelectedItem is ComboBoxItem { Tag: CardPrinterOption { SupportsDuplex: false } }
                    ? "This queue does not report two-sided support. Only one side will be sent."
                    : "Only the selected side will be sent.";
        }
        void SetSideOptions()
        {

            side.Items.Clear();
            if (options.SelectedItem is ComboBoxItem { Tag: CardPrinterOption { SupportsDuplex: true } })
                side.Items.Add(new ComboBoxItem { Content = "Front and back (one card)", Tag = PrintSides.Both });
            side.Items.Add(new ComboBoxItem { Content = "Front only", Tag = PrintSides.Front });
            side.Items.Add(new ComboBoxItem { Content = "Back only", Tag = PrintSides.Back });
            var usefulDefault = _layout.Front.Any(l => !l.Hidden) && _layout.Back.Any(l => !l.Hidden)
                ? PrintSides.Both : _front ? PrintSides.Front : PrintSides.Back;
            var fallback = (ComboBoxItem)side.Items[side.Items.Count - (_front ? 2 : 1)];
            side.SelectedItem = side.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, usefulDefault))
                ?? fallback;
            UpdatePageHint();
        }
        SetSideOptions();
        var remember = new CheckBox { Content = "Remember this printer on this PC", IsChecked = preferred >= 0 };
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(options);
        body.Children.Add(side);
        body.Children.Add(flip);
        body.Children.Add(hint);
        body.Children.Add(remember);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Print ID card",
            Content = body, PrimaryButtonText = "Send to printer",
            CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = options.SelectedIndex >= 0,
        };
        options.SelectionChanged += (_, _) =>
        {
            SetSideOptions();
            dialog.IsPrimaryButtonEnabled = options.SelectedIndex >= 0;
        };
        side.SelectionChanged += (_, _) => UpdatePageHint();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary ||
            options.SelectedItem is not ComboBoxItem { Tag: CardPrinterOption printerOption } ||
            SelectedSides() is not { } sides) return null;
        var duplex = sides != PrintSides.Both ? CardPrinterService.CardDuplex.Simplex :
            flip.SelectedIndex == 1 ? CardPrinterService.CardDuplex.ShortEdge : CardPrinterService.CardDuplex.LongEdge;
        return new CardPrintChoice(printerOption, sides, duplex, remember.IsChecked == true);
    }

    private async Task<CardPrintRaster> RenderPrintCardSideAsync(bool front)
    {
        var restoreSide = _front;
        var portrait = _layout.Portrait;
        var width = portrait ? Cr80CardPdf.PixelHeight : Cr80CardPdf.PixelWidth;
        var height = portrait ? Cr80CardPdf.PixelWidth : Cr80CardPdf.PixelHeight;
        try
        {
            _front = front;
            Redraw();
            await Task.Delay(90);
            return new CardPrintRaster(await ReadCardPixelsAsync(CardSurface, width, height), width, height);
        }
        finally { _front = restoreSide; Redraw(); }
    }

#if DEBUG
    internal async Task VerifyPrintRasterForPreviewAsync()
    {
        if (!_session.IsDemoPreview) throw new InvalidOperationException("Print smoke requires offline preview.");
        var originalSide = _front;
        var order = PrintPageOrder(PrintSides.Both);
        if (!order.SequenceEqual(new[] { true, false }) ||
            !PrintPageOrder(PrintSides.Front).SequenceEqual(new[] { true }) ||
            !PrintPageOrder(PrintSides.Back).SequenceEqual(new[] { false }))
            throw new InvalidOperationException("Card print page order is incorrect.");
        var front = await RenderPrintCardSideAsync(order[0]);
        var back = await RenderPrintCardSideAsync(order[1]);
        var testQueue = new CardPrinterOption("Test", "Test", "CR80", 560, 540, 856) { SupportsDuplex = true };
        CardPrinterService.ValidatePages(testQueue, new[] { front.Pixels, back.Pixels }, front.Width, front.Height,
            CardPrinterService.CardDuplex.LongEdge);
        CardPrinterService.ValidatePages(testQueue, new[] { back.Pixels }, back.Width, back.Height,
            CardPrinterService.CardDuplex.Simplex);
        var expectedWidth = _layout.Portrait ? Cr80CardPdf.PixelHeight : Cr80CardPdf.PixelWidth;
        if (_front != originalSide || front.Width != expectedWidth || back.Width != expectedWidth ||
            front.Pixels.Length != front.Width * front.Height * 4 ||
            back.Pixels.Length != back.Width * back.Height * 4 ||
            front.Pixels.AsSpan().SequenceEqual(back.Pixels))
            throw new InvalidOperationException("Direct print raster did not preserve both independent card sides.");
    }
#endif
}
