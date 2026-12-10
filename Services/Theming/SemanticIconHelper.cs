using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;

namespace KoAkademyDesktop.Services.Theming;

public enum SemanticIconTone
{
    Blue,
    Emerald,
    Amber,
    Purple,
    Rose,
    Teal,
    Indigo,
    Cyan,
    Orange,
}

/// <summary>
/// Centralized Fluent 2 semantic icon palette and automatic action/menu icon decorator.
/// Uses theme-reactive <see cref="Style"/> resources from <c>Styles/DesignTokens.xaml</c>
/// so every colored <see cref="FontIcon"/> updates automatically when Light/Dark theme toggles.
/// </summary>
public static class SemanticIconHelper
{
    private static readonly ConditionalWeakTable<FlyoutBase, object> HookedFlyouts = new();
    private static readonly ConditionalWeakTable<ButtonBase, object> DecoratedButtons = new();

    public static string GetBrushKey(SemanticIconTone tone) => tone switch
    {
        SemanticIconTone.Blue => "KoIconBlueBrush",
        SemanticIconTone.Emerald => "KoIconEmeraldBrush",
        SemanticIconTone.Amber => "KoIconAmberBrush",
        SemanticIconTone.Purple => "KoIconPurpleBrush",
        SemanticIconTone.Rose => "KoIconRoseBrush",
        SemanticIconTone.Teal => "KoIconTealBrush",
        SemanticIconTone.Indigo => "KoIconIndigoBrush",
        SemanticIconTone.Cyan => "KoIconCyanBrush",
        SemanticIconTone.Orange => "KoIconOrangeBrush",
        _ => "KoIconBlueBrush",
    };

    public static string GetStyleKey(SemanticIconTone tone) => tone switch
    {
        SemanticIconTone.Blue => "KoIconBlueStyle",
        SemanticIconTone.Emerald => "KoIconEmeraldStyle",
        SemanticIconTone.Amber => "KoIconAmberStyle",
        SemanticIconTone.Purple => "KoIconPurpleStyle",
        SemanticIconTone.Rose => "KoIconRoseStyle",
        SemanticIconTone.Teal => "KoIconTealStyle",
        SemanticIconTone.Indigo => "KoIconIndigoStyle",
        SemanticIconTone.Cyan => "KoIconCyanStyle",
        SemanticIconTone.Orange => "KoIconOrangeStyle",
        _ => "KoIconBlueStyle",
    };

    public static SemanticIconTone GetNavTone(string? routeTag) => (routeTag ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "overview" or "dashboard" or "home" => SemanticIconTone.Blue,
        "enrollments" => SemanticIconTone.Indigo,
        "enrollments.create" => SemanticIconTone.Emerald,
        "enrollments.batch" => SemanticIconTone.Indigo,
        "enrollments.waitlists" => SemanticIconTone.Amber,
        "enrollments.period" => SemanticIconTone.Cyan,
        "students" => SemanticIconTone.Teal,
        "students.create" => SemanticIconTone.Emerald,
        "students.batch" => SemanticIconTone.Cyan,
        "students.documents" => SemanticIconTone.Purple,
        "students.duplicates" => SemanticIconTone.Orange,
        "finance" => SemanticIconTone.Emerald,
        "academics" => SemanticIconTone.Purple,
        "administration" => SemanticIconTone.Indigo,
        "administration.id-maker" or "id-maker" => SemanticIconTone.Orange,
        "profile" => SemanticIconTone.Teal,
        "settings" => SemanticIconTone.Cyan,
        _ => SemanticIconTone.Blue,
    };

    public static SemanticIconTone GetQuickSearchKindTone(string? kind) => (kind ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "student" or "students" => SemanticIconTone.Teal,
        "enrollment" or "enrollments" => SemanticIconTone.Indigo,
        "class" or "classes" or "faculty" or "academics" => SemanticIconTone.Purple,
        "finance" or "payment" or "billing" or "receipt" => SemanticIconTone.Emerald,
        "document" or "documents" => SemanticIconTone.Purple,
        "command" or "action" => SemanticIconTone.Amber,
        "settings" => SemanticIconTone.Cyan,
        "admin" or "user" or "users" => SemanticIconTone.Indigo,
        _ => SemanticIconTone.Blue,
    };

    public static Brush GetBrush(FrameworkElement scope, SemanticIconTone tone)
        => ThemeBrushHelper.GetBrush(scope, GetBrushKey(tone));

    public static Style? TryGetIconStyle(SemanticIconTone tone)
    {
        var key = GetStyleKey(tone);
        if (Application.Current?.Resources is null)
        {
            return null;
        }

        return TryFindStyle(Application.Current.Resources, key);
    }

    public static FontIcon CreateIcon(string glyph, SemanticIconTone tone, double fontSize = 14)
    {
        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = fontSize,
        };
        ApplyTone(icon, tone);
        return icon;
    }

    public static FontIconSource CreateIconSource(string glyph, SemanticIconTone tone, FrameworkElement scope, double fontSize = 14)
    {
        return new FontIconSource
        {
            Glyph = glyph,
            FontSize = fontSize,
            Foreground = GetBrush(scope, tone),
        };
    }

    public static void ApplyTone(FontIcon icon, SemanticIconTone tone)
    {
        var style = TryGetIconStyle(tone);
        if (style is not null)
        {
            icon.Style = style;
        }
        else
        {
            icon.Foreground = GetBrush(icon, tone);
        }
    }

    public static void ApplyTone(IconElement icon, SemanticIconTone tone)
    {
        if (icon is FontIcon fontIcon)
        {
            ApplyTone(fontIcon, tone);
            return;
        }

        icon.Foreground = GetBrush(icon, tone);
    }

    public static StackPanel CreateActionContent(
        string label,
        string glyph,
        SemanticIconTone tone,
        double iconSize = 12,
        double textSize = 12,
        FontWeight? fontWeight = null,
        double spacing = 6)
    {
        var text = new TextBlock
        {
            Text = label,
            FontSize = textSize,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (fontWeight.HasValue)
        {
            text.FontWeight = fontWeight.Value;
        }

        var icon = CreateIcon(glyph, tone, iconSize);
        icon.VerticalAlignment = VerticalAlignment.Center;

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = spacing,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { icon, text },
        };
    }

    public static MenuFlyoutItem CreateMenuItem(
        string text,
        string glyph,
        SemanticIconTone tone,
        RoutedEventHandler? onClick = null)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            Icon = CreateIcon(glyph, tone, 13),
        };
        if (onClick is not null)
        {
            item.Click += onClick;
        }

        return item;
    }

    /// <summary>
    /// Walks a loaded page or container and applies theme-reactive semantic colors to uncolored
    /// action icons, menu flyout items, and plain-text action buttons while strictly preserving
    /// solid primary/accent button contrast and explicitly colored status icons.
    /// </summary>
    public static void EnhanceVisualTree(DependencyObject? root)
    {
        if (root is null)
        {
            return;
        }

        var visited = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        EnhanceNode(root, insideSolidAccentButton: false, visited);
    }

    public static void EnhanceFlyout(FlyoutBase? flyout)
    {
        if (flyout is null)
        {
            return;
        }

        if (flyout is MenuFlyout menuFlyout)
        {
            EnhanceMenuItems(menuFlyout.Items);
        }
        else if (flyout is Flyout panelFlyout && panelFlyout.Content is not null)
        {
            EnhanceVisualTree(panelFlyout.Content);
        }
    }

    public static void HookFlyoutEnhancement(FlyoutBase? flyout)
    {
        if (flyout is null || HookedFlyouts.TryGetValue(flyout, out _))
        {
            return;
        }

        HookedFlyouts.Add(flyout, new object());
        flyout.Opening += (sender, _) =>
        {
            if (sender is FlyoutBase fb)
            {
                EnhanceFlyout(fb);
            }
        };
    }

    private static void EnhanceMenuItems(IList<MenuFlyoutItemBase> items)
    {
        foreach (var entry in items)
        {
            switch (entry)
            {
                case MenuFlyoutItem menuItem:
                    EnhanceMenuFlyoutItem(menuItem);
                    break;
                case MenuFlyoutSubItem subItem:
                    if (subItem.Icon is FontIcon subIcon && IsUnstyledIcon(subIcon))
                    {
                        var tone = InferTone(subIcon.Glyph, subItem.Text);
                        ApplyTone(subIcon, tone);
                    }
                    else if (subItem.Icon is null && TryInferActionIcon(subItem.Text, out var subGlyph, out var subTone))
                    {
                        subItem.Icon = CreateIcon(subGlyph, subTone, 13);
                    }
                    EnhanceMenuItems(subItem.Items);
                    break;
            }
        }
    }

    public static void EnhanceMenuFlyoutItem(MenuFlyoutItem menuItem)
    {
        if (menuItem.Icon is FontIcon existingFontIcon)
        {
            if (IsUnstyledIcon(existingFontIcon))
            {
                ApplyTone(existingFontIcon, InferTone(existingFontIcon.Glyph, menuItem.Text));
            }
            return;
        }

        if (menuItem.Icon is SymbolIcon existingSymbolIcon)
        {
            if (existingSymbolIcon.ReadLocalValue(IconElement.ForegroundProperty) == DependencyProperty.UnsetValue)
            {
                var tone = InferToneFromTextOrSymbol(existingSymbolIcon.Symbol, menuItem.Text);
                ApplyTone(existingSymbolIcon, tone);
            }
            return;
        }

        if (menuItem.Icon is null && TryInferActionIcon(menuItem.Text, out var glyph, out var inferredTone))
        {
            menuItem.Icon = CreateIcon(glyph, inferredTone, 13);
        }
    }

    private static void EnhanceNode(DependencyObject node, bool insideSolidAccentButton, HashSet<DependencyObject> visited)
    {
        if (!visited.Add(node))
        {
            return;
        }

        if (node is FrameworkElement fe && fe.ContextFlyout is not null)
        {
            HookFlyoutEnhancement(fe.ContextFlyout);
            EnhanceFlyout(fe.ContextFlyout);
        }

        var nextSolidButton = insideSolidAccentButton;

        if (node is Button button)
        {
            if (button.Flyout is not null)
            {
                HookFlyoutEnhancement(button.Flyout);
                EnhanceFlyout(button.Flyout);
            }

            nextSolidButton = IsSolidAccentOrPrimaryButton(button);
            if (!nextSolidButton)
            {
                TryDecoratePlainTextActionButton(button);
            }
        }
        else if (node is DropDownButton dropDown)
        {
            if (dropDown.Flyout is not null)
            {
                HookFlyoutEnhancement(dropDown.Flyout);
                EnhanceFlyout(dropDown.Flyout);
            }

            nextSolidButton = IsSolidAccentOrPrimaryButton(dropDown);
            if (!nextSolidButton)
            {
                TryDecoratePlainTextActionButton(dropDown);
            }
        }
        else if (node is SplitButton splitButton)
        {
            if (splitButton.Flyout is not null)
            {
                HookFlyoutEnhancement(splitButton.Flyout);
                EnhanceFlyout(splitButton.Flyout);
            }

            if (splitButton.Content is DependencyObject splitContent)
            {
                EnhanceNode(splitContent, false, visited);
            }
        }
        else if (node is CommandBar commandBar)
        {
            foreach (var cmd in commandBar.PrimaryCommands)
            {
                if (cmd is DependencyObject cmdObj)
                {
                    EnhanceNode(cmdObj, false, visited);
                }
            }
            foreach (var cmd in commandBar.SecondaryCommands)
            {
                if (cmd is DependencyObject cmdObj)
                {
                    EnhanceNode(cmdObj, false, visited);
                }
            }
        }
        else if (node is ToggleButton toggleButton)
        {
            nextSolidButton = IsSolidAccentOrPrimaryButton(toggleButton);
        }
        else if (node is AppBarButton appBarButton)
        {
            if (appBarButton.Flyout is not null)
            {
                HookFlyoutEnhancement(appBarButton.Flyout);
                EnhanceFlyout(appBarButton.Flyout);
            }

            if (appBarButton.Icon is FontIcon abIcon && IsUnstyledIcon(abIcon))
            {
                ApplyTone(abIcon, InferTone(abIcon.Glyph, appBarButton.Label));
            }
            else if (appBarButton.Icon is SymbolIcon abSym
                && abSym.ReadLocalValue(IconElement.ForegroundProperty) == DependencyProperty.UnsetValue)
            {
                ApplyTone(abSym, InferToneFromTextOrSymbol(abSym.Symbol, appBarButton.Label));
            }
        }
        else if (node is FontIcon fontIcon && !insideSolidAccentButton)
        {
            if (IsUnstyledIcon(fontIcon))
            {
                var contextLabel = FindActionLabelNearIcon(fontIcon);
                if (TryInferToneStrict(fontIcon.Glyph, contextLabel, out var tone))
                {
                    ApplyTone(fontIcon, tone);
                }
            }
        }
        else if (node is SymbolIcon symbolIcon && !insideSolidAccentButton)
        {
            if (symbolIcon.ReadLocalValue(IconElement.ForegroundProperty) == DependencyProperty.UnsetValue)
            {
                var contextLabel = FindActionLabelNearIcon(symbolIcon);
                ApplyTone(symbolIcon, InferToneFromTextOrSymbol(symbolIcon.Symbol, contextLabel));
            }
        }

        // Traverse logical content first (covers collapsed or unmeasured panels/buttons)
        if (node is ContentControl contentControl && contentControl.Content is DependencyObject contentObj)
        {
            EnhanceNode(contentObj, nextSolidButton, visited);
        }
        else if (node is Border border && border.Child is not null)
        {
            EnhanceNode(border.Child, nextSolidButton, visited);
        }
        else if (node is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                EnhanceNode(child, nextSolidButton, visited);
            }
        }
        else if (node is SplitView splitView)
        {
            if (splitView.Pane is not null)
            {
                EnhanceNode(splitView.Pane, false, visited);
            }
            if (splitView.Content is not null)
            {
                EnhanceNode(splitView.Content, false, visited);
            }
        }
        else if (node is ScrollViewer scrollViewer && scrollViewer.Content is DependencyObject svContent)
        {
            EnhanceNode(svContent, nextSolidButton, visited);
        }
        else if (node is Expander expander)
        {
            if (expander.Header is DependencyObject headerObj)
            {
                EnhanceNode(headerObj, false, visited);
            }
            if (expander.Content is DependencyObject expContent)
            {
                EnhanceNode(expContent, false, visited);
            }
        }
        else if (node is InfoBar infoBar && infoBar.ActionButton is not null)
        {
            EnhanceNode(infoBar.ActionButton, false, visited);
        }

        // Also walk realized visual children
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is not null)
            {
                EnhanceNode(child, nextSolidButton, visited);
            }
        }
    }

    private static void TryDecoratePlainTextActionButton(ButtonBase button)
    {
        if (DecoratedButtons.TryGetValue(button, out _))
        {
            return;
        }

        string rawLabel;
        double textSize;
        FontWeight textWeight;
        Brush? textForeground = null;

        if (button.Content is string strLabel)
        {
            rawLabel = strLabel;
            textSize = button.FontSize > 0 ? button.FontSize : 12.5;
            textWeight = button.FontWeight;
        }
        else if (button.Content is TextBlock tb && string.IsNullOrEmpty(tb.Name))
        {
            rawLabel = tb.Text ?? string.Empty;
            textSize = tb.FontSize > 0 ? tb.FontSize : 12;
            textWeight = tb.FontWeight;
            if (tb.ReadLocalValue(TextBlock.ForegroundProperty) != DependencyProperty.UnsetValue)
            {
                textForeground = tb.Foreground;
            }
        }
        else
        {
            return;
        }

        var label = rawLabel.Trim();
        if (label.Length < 2 || label.Length > 42)
        {
            return;
        }

        // Skip narrow icon-sized or fixed tiny chip buttons
        if (!double.IsNaN(button.Width) && button.Width <= 44)
        {
            return;
        }

        // Skip pure numeric / pagination buttons or single-character glyphs
        if (int.TryParse(label, out _) || label.All(c => !char.IsLetter(c)))
        {
            return;
        }

        if (!TryInferPlainButtonActionIcon(label, out var glyph, out var tone))
        {
            return;
        }

        DecoratedButtons.Add(button, new object());
        var iconSize = Math.Clamp(textSize - 0.5, 10.5, 13.5);
        var textBlock = new TextBlock
        {
            Text = rawLabel,
            FontSize = textSize,
            FontWeight = textWeight,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (textForeground is not null)
        {
            textBlock.Foreground = textForeground;
        }
        var icon = CreateIcon(glyph, tone, iconSize);
        icon.VerticalAlignment = VerticalAlignment.Center;

        button.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { icon, textBlock },
        };
    }

    private static bool IsSolidAccentOrPrimaryButton(ButtonBase button)
    {
        if (button.Style is not null && Application.Current?.Resources is not null)
        {
            var primaryStyle = TryFindStyle(Application.Current.Resources, "KoPrimaryButtonStyle");
            if (ReferenceEquals(button.Style, primaryStyle))
            {
                return true;
            }

            if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accentObj)
                && ReferenceEquals(button.Style, accentObj))
            {
                return true;
            }
        }

        // If a button explicitly sets a solid opaque non-transparent Background locally, keep its foreground contrast intact
        if (button.ReadLocalValue(Control.BackgroundProperty) != DependencyProperty.UnsetValue
            && button.Background is SolidColorBrush bg
            && bg.Color.A >= 200)
        {
            return true;
        }

        return false;
    }

    private static bool IsUnstyledIcon(FontIcon icon)
    {
        return icon.Style is null
            && icon.ReadLocalValue(IconElement.ForegroundProperty) == DependencyProperty.UnsetValue;
    }

    private static string FindActionLabelNearIcon(IconElement icon)
    {
        var current = VisualTreeHelper.GetParent(icon) ?? icon.Parent;
        var depth = 0;
        while (current is not null && depth < 5)
        {
            if (current is Panel panel)
            {
                foreach (var child in panel.Children)
                {
                    if (child is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
                    {
                        return tb.Text;
                    }
                }
            }

            if (current is ButtonBase btn)
            {
                var tooltip = ToolTipService.GetToolTip(btn)?.ToString();
                if (!string.IsNullOrWhiteSpace(tooltip))
                {
                    return tooltip;
                }

                var autoName = AutomationProperties.GetName(btn);
                if (!string.IsNullOrWhiteSpace(autoName))
                {
                    return autoName;
                }

                break;
            }

            current = VisualTreeHelper.GetParent(current) ?? (current as FrameworkElement)?.Parent;
            depth++;
        }

        return string.Empty;
    }

    public static SemanticIconTone InferTone(string? glyph, string? label)
    {
        if (TryInferToneStrict(glyph, label, out var tone))
        {
            return tone;
        }

        return SemanticIconTone.Blue;
    }

    private static bool TryInferToneStrict(string? glyph, string? label, out SemanticIconTone tone)
    {
        // 1. Check semantic text keywords first when present (most accurate for action intent)
        if (!string.IsNullOrWhiteSpace(label) && TryInferToneFromText(label, out tone))
        {
            return true;
        }

        // 2. Fall back to Segoe Fluent Icons glyph classification
        if (!string.IsNullOrWhiteSpace(glyph))
        {
            switch (glyph)
            {
                // Destructive / Cancel / Trash / Sign Out / Close / Block
                case "\uE74D": // Delete
                case "\uE711": // Cancel/Close
                case "\uF3B1": // SignOut
                case "\uE738": // Remove
                case "\uECE4": // BlockContact / Hold
                case "\uEB90": // StatusErrorFull
                case "\uE8F8": // Unsubscribe / Ban
                    tone = SemanticIconTone.Rose;
                    return true;

                // Create / Add / Save / Approve / Verify / Money / Cash / Checkmark
                case "\uE710": // Add
                case "\uE8FA": // AddFriend / Add Student
                case "\uE74E": // Save
                case "\uE73E": // CheckMark / Approve
                case "\uE930": // Completed / Verified
                case "\uE8C7": // PaymentCard / Finance
                case "\uEAFD": // Money / Currency
                case "\uE777": // Restore / Rotate
                    tone = SemanticIconTone.Emerald;
                    return true;

                // Edit / Print / Export / Warning / Lock / Bell / Clock / Waitlist
                case "\uE70F": // Edit
                case "\uE749": // Print
                case "\uEDE1": // Export
                case "\uE7BA": // Warning
                case "\uE72E": // Lock
                case "\uEA8F": // Ringer / Notifications
                case "\uE916": // Stopwatch / Waitlist
                case "\uE706": // Brightness / Sun
                    tone = SemanticIconTone.Amber;
                    return true;

                // Documents / Academics / Analytics / Books / Reports / Cards / Activity / OCR / Paint
                case "\uE8A5": // Document
                case "\uE82D": // Dictionary / Academics / Book
                case "\uE9D9": // Diagnostic / Analytics
                case "\uE9D2": // AreaChart / Report
                case "\uE8EF": // ReportDocument / Reading
                case "\uF0E2": // GridView / Cards / Board
                case "\uE81C": // History / Activity
                case "\uE790": // Color / Personalization
                case "\uE8B9": // Camera / Photo
                case "\uE9F5": // Page / Document
                    tone = SemanticIconTone.Purple;
                    return true;

                // Refresh / Sync / Calendar / Schedule / Import / Download / Settings / Filter / Scan
                case "\uE72C": // Refresh
                case "\uE895": // Sync
                case "\uE787": // Calendar / Schedule / Period
                case "\uE896": // Download
                case "\uE898": // Upload / Import
                case "\uE713": // Settings
                case "\uE71C": // Filter
                case "\uED14": // QR / Barcode Scanner
                case "\uE8EA": // Devices
                case "\uE708": // QuietHours / Moon
                    tone = SemanticIconTone.Cyan;
                    return true;

                // Students / People / Profile / Contacts / Portal
                case "\uE716": // People / Students
                case "\uE77B": // Contact / Profile
                case "\uE779": // ContactInfo / ID Card
                case "\uE774": // Globe / Portal
                case "\uE8D4": // Group
                    tone = SemanticIconTone.Teal;
                    return true;

                // Enrollments / Bulk / Batch / Security / Shield / Admin / Key
                case "\uE7BE": // Education / Enrollments
                case "\uE8FD": // BulletedList / Bulk / Pipeline / Table
                case "\uEA18": // Shield / Security / Admin
                case "\uE72F": // Permissions / Key
                case "\uE8D7": // DefenderApp / Governance
                case "\uE90F": // Repair / Tools
                    tone = SemanticIconTone.Indigo;
                    return true;

                // Duplicate / Merge / Transfer / Pop Out / Undo / External / Switch
                case "\uEA3C": // Merge / Duplicates
                case "\uE8A7": // OpenInNewWindow / Pop Out
                case "\uE7A7": // Undo
                case "\uE8AB": // Switch / Transfer
                case "\uE8C8": // Copy
                case "\uE724": // Send / Mail
                case "\uE715": // Mail
                    tone = SemanticIconTone.Orange;
                    return true;

                // Dashboard / Home / View / Search / Split / Eye / Open / Info / More / Back
                case "\uE80F": // Home / Dashboard
                case "\uE721": // Search / Find
                case "\uE8A0": // Split / ViewAll
                case "\uE7B3": // Preview / Eye
                case "\uE8E5": // OpenFile
                case "\uE8B7": // Folder
                case "\uE946": // Info
                case "\uE712": // More
                case "\uE72B": // Back
                case "\uE72A": // Forward
                case "\uE737": // FavoriteList / Workspace
                    tone = SemanticIconTone.Blue;
                    return true;
            }
        }

        tone = SemanticIconTone.Blue;
        return false;
    }

    private static SemanticIconTone InferToneFromTextOrSymbol(Symbol symbol, string? text)
    {
        if (!string.IsNullOrWhiteSpace(text) && TryInferToneFromText(text, out var textTone))
        {
            return textTone;
        }

        return symbol switch
        {
            Symbol.Delete or Symbol.Cancel or Symbol.Remove or Symbol.Clear or Symbol.BlockContact => SemanticIconTone.Rose,
            Symbol.Add or Symbol.AddFriend or Symbol.Save or Symbol.Accept => SemanticIconTone.Emerald,
            Symbol.Edit or Symbol.Print or Symbol.SaveLocal or Symbol.Important => SemanticIconTone.Amber,
            Symbol.Document or Symbol.Library or Symbol.Page or Symbol.Preview => SemanticIconTone.Purple,
            Symbol.Refresh or Symbol.Sync or Symbol.Download or Symbol.Upload or Symbol.Calendar or Symbol.Setting or Symbol.Filter => SemanticIconTone.Cyan,
            Symbol.People or Symbol.Contact or Symbol.Account => SemanticIconTone.Teal,
            Symbol.Permissions or Symbol.ProtectedDocument or Symbol.List => SemanticIconTone.Indigo,
            Symbol.Undo or Symbol.Redo or Symbol.Copy or Symbol.Send or Symbol.Mail or Symbol.Switch => SemanticIconTone.Orange,
            _ => SemanticIconTone.Blue,
        };
    }

    private static bool TryInferToneFromText(string text, out SemanticIconTone tone)
    {
        var lower = text.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(lower))
        {
            tone = SemanticIconTone.Blue;
            return false;
        }

        if (ContainsAny(lower, "delete", "trash", "remove", "cancel", "reject", "drop", "void", "revoke", "suspend", "sign out", "logout", "log out", "clear", "purge", "force delete", "block", "deactivate", "unpublish"))
        {
            tone = SemanticIconTone.Rose;
            return true;
        }

        if (ContainsAny(lower, "add ", "new ", "create", "save", "approve", "verify", "confirm", "restore", "pay", "post payment", "payment", "cash", "drawer", "finance", "tuition", "enroll", "complete", "mark all read", "publish", "activate", "release", "accept", "apply", "grant", "clear hold", "walk-in"))
        {
            tone = SemanticIconTone.Emerald;
            return true;
        }

        if (ContainsAny(lower, "edit", "update", "print", "export", "csv", "lock", "waitlist", "notify", "notification", "remind", "reminder", "hold", "warning", "pending"))
        {
            tone = SemanticIconTone.Amber;
            return true;
        }

        if (ContainsAny(lower, "document", "docs", "tor", "transcript", "grade", "report", "certificate", "cor", "assessment", "x-reading", "analytics", "class", "faculty", "ocr", "activity", "audit", "preview", "board", "cards", "personalization", "template"))
        {
            tone = SemanticIconTone.Purple;
            return true;
        }

        if (ContainsAny(lower, "refresh", "reload", "sync", "retry", "schedule", "timetable", "calendar", "period", "window", "import", "upload", "download", "setting", "filter", "scan", "qr", "barcode", "device", "check update", "test connection"))
        {
            tone = SemanticIconTone.Cyan;
            return true;
        }

        if (ContainsAny(lower, "duplicate", "merge", "shift", "transfer", "undo", "reopen", "pop out", "regenerate", "resend", "send ", "email", "mail", "copy", "id maker", "id card", "re-enroll", "reenroll", "switch"))
        {
            tone = SemanticIconTone.Orange;
            return true;
        }

        if (ContainsAny(lower, "student", "profile", "portal", "roster", "people", "contact", "guardian"))
        {
            tone = SemanticIconTone.Teal;
            return true;
        }

        if (ContainsAny(lower, "batch", "bulk", "cohort", "role", "security", "2fa", "mfa", "password", "permission", "governance", "access", "admin", "pipeline"))
        {
            tone = SemanticIconTone.Indigo;
            return true;
        }

        if (ContainsAny(lower, "view", "open", "details", "dossier", "overview", "dashboard", "inspect", "search", "find", "table", "split", "more", "folder", "back"))
        {
            tone = SemanticIconTone.Blue;
            return true;
        }

        tone = SemanticIconTone.Blue;
        return false;
    }

    private static bool TryInferActionIcon(string? text, out string glyph, out SemanticIconTone tone)
    {
        var lower = (text ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(lower))
        {
            glyph = "\uE712";
            tone = SemanticIconTone.Blue;
            return false;
        }

        if (ContainsAny(lower, "force delete", "delete", "trash", "remove", "drop")) { glyph = "\uE74D"; tone = SemanticIconTone.Rose; return true; }
        if (ContainsAny(lower, "cancel", "reject", "void", "revoke", "suspend", "dismiss", "clear")) { glyph = "\uE711"; tone = SemanticIconTone.Rose; return true; }
        if (ContainsAny(lower, "sign out", "log out")) { glyph = "\uF3B1"; tone = SemanticIconTone.Rose; return true; }
        if (ContainsAny(lower, "restore")) { glyph = "\uE777"; tone = SemanticIconTone.Emerald; return true; }
        if (ContainsAny(lower, "undo", "reopen")) { glyph = "\uE7A7"; tone = SemanticIconTone.Orange; return true; }
        if (ContainsAny(lower, "print")) { glyph = "\uE749"; tone = SemanticIconTone.Amber; return true; }
        if (ContainsAny(lower, "export", "csv")) { glyph = "\uEDE1"; tone = SemanticIconTone.Amber; return true; }
        if (ContainsAny(lower, "download", "save assessment", "save pdf")) { glyph = "\uE896"; tone = SemanticIconTone.Cyan; return true; }
        if (ContainsAny(lower, "import", "upload")) { glyph = "\uE898"; tone = SemanticIconTone.Cyan; return true; }
        if (ContainsAny(lower, "resend", "send ", "email", "mail")) { glyph = "\uE715"; tone = SemanticIconTone.Orange; return true; }
        if (ContainsAny(lower, "regenerate", "retry", "sync", "refresh", "reload")) { glyph = "\uE72C"; tone = SemanticIconTone.Cyan; return true; }
        if (ContainsAny(lower, "shift", "transfer", "re-enroll", "reenroll")) { glyph = "\uE8AB"; tone = SemanticIconTone.Orange; return true; }
        if (ContainsAny(lower, "duplicate", "merge")) { glyph = "\uEA3C"; tone = SemanticIconTone.Orange; return true; }
        if (ContainsAny(lower, "copy")) { glyph = "\uE8C8"; tone = SemanticIconTone.Orange; return true; }
        if (ContainsAny(lower, "pop out", "new window")) { glyph = "\uE8A7"; tone = SemanticIconTone.Orange; return true; }
        if (ContainsAny(lower, "schedule", "timetable", "study load", "period", "window")) { glyph = "\uE787"; tone = SemanticIconTone.Cyan; return true; }
        if (ContainsAny(lower, "finance", "tuition", "payment", "pay ", "soa", "statement of account", "billing", "cash", "drawer")) { glyph = "\uE8C7"; tone = SemanticIconTone.Emerald; return true; }
        if (ContainsAny(lower, "tor", "transcript", "grade", "certificate", "cor", "assessment", "registration form", "document", "report", "x-reading")) { glyph = "\uE8A5"; tone = SemanticIconTone.Purple; return true; }
        if (ContainsAny(lower, "portal", "link")) { glyph = "\uE774"; tone = SemanticIconTone.Teal; return true; }
        if (ContainsAny(lower, "student id", "id card", "id maker")) { glyph = "\uE779"; tone = SemanticIconTone.Orange; return true; }
        if (ContainsAny(lower, "edit", "update", "change", "rename", "status")) { glyph = "\uE70F"; tone = SemanticIconTone.Amber; return true; }
        if (ContainsAny(lower, "verify", "approve", "confirm", "mark all read", "publish", "complete", "activate")) { glyph = "\uE73E"; tone = SemanticIconTone.Emerald; return true; }
        if (ContainsAny(lower, "enroll", "quick enroll")) { glyph = "\uE7BE"; tone = SemanticIconTone.Emerald; return true; }
        if (ContainsAny(lower, "add", "new", "create")) { glyph = "\uE710"; tone = SemanticIconTone.Emerald; return true; }
        if (ContainsAny(lower, "save")) { glyph = "\uE74E"; tone = SemanticIconTone.Emerald; return true; }
        if (ContainsAny(lower, "hold", "lock")) { glyph = "\uE72E"; tone = SemanticIconTone.Amber; return true; }
        if (ContainsAny(lower, "batch", "bulk")) { glyph = "\uE8FD"; tone = SemanticIconTone.Indigo; return true; }
        if (ContainsAny(lower, "waitlist")) { glyph = "\uE916"; tone = SemanticIconTone.Amber; return true; }
        if (ContainsAny(lower, "preview", "view", "open", "inspect", "dossier")) { glyph = "\uE7B3"; tone = SemanticIconTone.Blue; return true; }

        glyph = "\uE712";
        tone = SemanticIconTone.Blue;
        return false;
    }

    /// <summary>
    /// Conservative action-verb matcher for plain text <see cref="Button"/> controls so
    /// filter chips, tabs, pagination numbers, and arbitrary data labels are never polluted.
    /// </summary>
    private static bool TryInferPlainButtonActionIcon(string label, out string glyph, out SemanticIconTone tone)
    {
        var lower = label.Trim().ToLowerInvariant();

        // Explicit exclusion list for filter/view pills and non-action buttons
        if (lower is "all" or "none" or "active" or "inactive" or "pending" or "verified" or "enrolled"
            or "cancelled" or "trashed" or "online" or "offline" or "admins" or "suspended" or "prints"
            or "payments" or "files" or "yes" or "no" or "ok" or "light" or "dark" or "system"
            or "compact" or "standard" or "comfortable" or "front" or "back" or "college" or "shs")
        {
            glyph = string.Empty;
            tone = SemanticIconTone.Blue;
            return false;
        }

        // Exact / prefix action matches
        if (StartsOrEquals(lower, "delete", "remove", "trash", "move to trash", "force delete", "drop")) { glyph = "\uE74D"; tone = SemanticIconTone.Rose; return true; }
        if (StartsOrEquals(lower, "cancel", "reject", "void", "revoke", "suspend", "clear", "dismiss", "close", "unpublish", "deactivate")) { glyph = "\uE711"; tone = SemanticIconTone.Rose; return true; }
        if (StartsOrEquals(lower, "sign out", "log out", "disconnect")) { glyph = "\uF3B1"; tone = SemanticIconTone.Rose; return true; }
        if (StartsOrEquals(lower, "save", "apply")) { glyph = "\uE74E"; tone = SemanticIconTone.Emerald; return true; }
        if (StartsOrEquals(lower, "add", "new", "create", "register", "assign", "grant", "enroll")) { glyph = "\uE710"; tone = SemanticIconTone.Emerald; return true; }
        if (StartsOrEquals(lower, "approve", "verify", "confirm", "publish", "mark all read", "mark read", "complete", "activate", "release")) { glyph = "\uE73E"; tone = SemanticIconTone.Emerald; return true; }
        if (StartsOrEquals(lower, "restore")) { glyph = "\uE777"; tone = SemanticIconTone.Emerald; return true; }
        if (StartsOrEquals(lower, "pay", "post payment", "record payment", "collect")) { glyph = "\uE8C7"; tone = SemanticIconTone.Emerald; return true; }
        if (StartsOrEquals(lower, "edit", "update", "change", "modify", "rename")) { glyph = "\uE70F"; tone = SemanticIconTone.Amber; return true; }
        if (StartsOrEquals(lower, "print", "reprint")) { glyph = "\uE749"; tone = SemanticIconTone.Amber; return true; }
        if (StartsOrEquals(lower, "export")) { glyph = "\uEDE1"; tone = SemanticIconTone.Amber; return true; }
        if (StartsOrEquals(lower, "lock", "hold", "place hold")) { glyph = "\uE72E"; tone = SemanticIconTone.Amber; return true; }
        if (StartsOrEquals(lower, "remind", "notify")) { glyph = "\uEA8F"; tone = SemanticIconTone.Amber; return true; }
        if (StartsOrEquals(lower, "download")) { glyph = "\uE896"; tone = SemanticIconTone.Cyan; return true; }
        if (StartsOrEquals(lower, "import", "upload", "browse", "choose file", "pick")) { glyph = "\uE898"; tone = SemanticIconTone.Cyan; return true; }
        if (StartsOrEquals(lower, "refresh", "reload", "sync", "retry", "recheck", "test")) { glyph = "\uE72C"; tone = SemanticIconTone.Cyan; return true; }
        if (StartsOrEquals(lower, "scan")) { glyph = "\uED14"; tone = SemanticIconTone.Cyan; return true; }
        if (StartsOrEquals(lower, "preview", "generate")) { glyph = "\uE7B3"; tone = SemanticIconTone.Purple; return true; }
        if (StartsOrEquals(lower, "undo", "reopen", "reset")) { glyph = "\uE7A7"; tone = SemanticIconTone.Orange; return true; }
        if (StartsOrEquals(lower, "copy")) { glyph = "\uE8C8"; tone = SemanticIconTone.Orange; return true; }
        if (StartsOrEquals(lower, "send", "resend", "email")) { glyph = "\uE715"; tone = SemanticIconTone.Orange; return true; }
        if (StartsOrEquals(lower, "merge", "duplicate")) { glyph = "\uEA3C"; tone = SemanticIconTone.Orange; return true; }
        if (StartsOrEquals(lower, "transfer", "shift", "switch")) { glyph = "\uE8AB"; tone = SemanticIconTone.Orange; return true; }
        if (StartsOrEquals(lower, "open", "view", "inspect", "manage", "configure", "details", "dossier", "check")) { glyph = "\uE8A7"; tone = SemanticIconTone.Blue; return true; }
        if (StartsOrEquals(lower, "search", "find")) { glyph = "\uE721"; tone = SemanticIconTone.Blue; return true; }
        if (StartsOrEquals(lower, "select all")) { glyph = "\uE8B3"; tone = SemanticIconTone.Indigo; return true; }
        if (StartsOrEquals(lower, "back to")) { glyph = "\uE72B"; tone = SemanticIconTone.Blue; return true; }

        glyph = string.Empty;
        tone = SemanticIconTone.Blue;
        return false;
    }

    private static bool StartsOrEquals(string value, params string[] prefixes)
    {
        foreach (var prefix in prefixes)
        {
            if (value.Equals(prefix, StringComparison.Ordinal)
                || value.StartsWith(prefix + " ", StringComparison.Ordinal)
                || value.StartsWith(prefix + "...", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static Style? TryFindStyle(ResourceDictionary dict, string key)
    {
        if (dict.TryGetValue(key, out var val) && val is Style found)
        {
            return found;
        }

        foreach (var merged in dict.MergedDictionaries)
        {
            var nested = TryFindStyle(merged, key);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
