using System.Diagnostics;
using KoAkademyDesktop.Services.Theming;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace KoAkademyDesktop.Views.Common;

/// <summary>
/// Standardized Fluent 2 confirmation modals, inline-validated reason prompts,
/// structured batch/error outcome dialogs, and tactile button busy-state helpers.
/// </summary>
public static class ActionModalHelper
{
    public static async Task<bool> ConfirmAsync(
        XamlRoot? xamlRoot,
        string title,
        string message,
        string confirmText,
        string? consequenceNote = null,
        bool isDanger = false,
        string cancelText = "Cancel")
    {
        if (xamlRoot is null)
        {
            return false;
        }

        var body = new StackPanel { Spacing = 12, MinWidth = 360, MaxWidth = 460 };

        body.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13.5,
        });

        if (!string.IsNullOrWhiteSpace(consequenceNote))
        {
            var noteBorder = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(6),
                Background = ThemeBrushHelper.GetBrush((FrameworkElement)xamlRoot.Content, isDanger ? "KoDangerSoftBrush" : "KoWarningSoftBrush"),
                BorderBrush = ThemeBrushHelper.GetBrush((FrameworkElement)xamlRoot.Content, isDanger ? "KoDangerBrush" : "KoWarningBrush"),
                BorderThickness = new Thickness(1),
            };
            var noteRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            noteRow.Children.Add(new FontIcon
            {
                Glyph = isDanger ? "\uE7BA" : "\uE946",
                FontSize = 14,
                Foreground = ThemeBrushHelper.GetBrush((FrameworkElement)xamlRoot.Content, isDanger ? "KoDangerBrush" : "KoWarningBrush"),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
            });
            noteRow.Children.Add(new TextBlock
            {
                Text = consequenceNote,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = ThemeBrushHelper.GetBrush((FrameworkElement)xamlRoot.Content, isDanger ? "KoDangerBrush" : "KoWarningBrush"),
                MaxWidth = 385,
            });
            noteBorder.Child = noteRow;
            body.Children.Add(noteBorder);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = title,
            Content = body,
            PrimaryButtonText = confirmText,
            CloseButtonText = cancelText,
            DefaultButton = isDanger ? ContentDialogButton.Close : ContentDialogButton.Primary,
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public static async Task<string?> PromptReasonAsync(
        XamlRoot? xamlRoot,
        string title,
        string subtitle,
        string confirmText,
        string placeholder,
        int minLength = 3,
        bool isDanger = false,
        string? initialText = null)
    {
        if (xamlRoot is null)
        {
            return null;
        }

        var errorBar = new InfoBar
        {
            Severity = InfoBarSeverity.Error,
            IsClosable = false,
            IsOpen = false,
        };

        var reasonBox = new TextBox
        {
            Header = minLength > 0 ? "Reason *" : "Reason (optional)",
            PlaceholderText = placeholder,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 82,
            Text = initialText ?? string.Empty,
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 400, MaxWidth = 480 };
        panel.Children.Add(errorBar);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            panel.Children.Add(new TextBlock
            {
                Text = subtitle,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
                Foreground = ThemeBrushHelper.GetBrush((FrameworkElement)xamlRoot.Content, "TextFillColorSecondaryBrush"),
            });
        }

        panel.Children.Add(reasonBox);

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = title,
            Content = panel,
            PrimaryButtonText = confirmText,
            CloseButtonText = "Cancel",
            DefaultButton = isDanger ? ContentDialogButton.Close : ContentDialogButton.Primary,
        };

        string? captured = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var text = reasonBox.Text.Trim();
            if (minLength > 0 && text.Length < minLength)
            {
                args.Cancel = true;
                errorBar.Message = minLength == 1
                    ? "Please enter a reason before continuing."
                    : $"Please enter a reason of at least {minLength} characters.";
                errorBar.IsOpen = true;
                reasonBox.Focus(FocusState.Programmatic);
                return;
            }

            errorBar.IsOpen = false;
            captured = text;
        };

        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary ? captured : null;
    }

    public static async Task ShowOutcomeModalAsync(
        XamlRoot? xamlRoot,
        string title,
        string summary,
        IReadOnlyList<string>? detailLines = null,
        bool isError = false,
        bool isWarning = false,
        string closeText = "Close")
    {
        if (xamlRoot is null)
        {
            return;
        }

        var panel = new StackPanel { Spacing = 12, MinWidth = 400, MaxWidth = 520 };

        var banner = new InfoBar
        {
            IsClosable = false,
            IsOpen = true,
            Severity = isError
                ? InfoBarSeverity.Error
                : isWarning
                    ? InfoBarSeverity.Warning
                    : InfoBarSeverity.Success,
            Message = summary,
        };
        panel.Children.Add(banner);

        if (detailLines is { Count: > 0 })
        {
            var listStack = new StackPanel { Spacing = 6 };
            foreach (var line in detailLines.Take(40))
            {
                var row = new Border
                {
                    Padding = new Thickness(10, 7, 10, 7),
                    CornerRadius = new CornerRadius(5),
                    Background = ThemeBrushHelper.GetBrush((FrameworkElement)xamlRoot.Content, "KoSurfaceSubtleBrush"),
                    BorderBrush = ThemeBrushHelper.GetBrush((FrameworkElement)xamlRoot.Content, "KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = line,
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                    },
                };
                listStack.Children.Add(row);
            }

            if (detailLines.Count > 40)
            {
                listStack.Children.Add(new TextBlock
                {
                    Text = $"… and {detailLines.Count - 40} more item(s).",
                    FontSize = 11.5,
                    Foreground = ThemeBrushHelper.GetBrush((FrameworkElement)xamlRoot.Content, "TextFillColorSecondaryBrush"),
                });
            }

            panel.Children.Add(new ScrollViewer
            {
                MaxHeight = 280,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = listStack,
            });
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = title,
            Content = panel,
            CloseButtonText = closeText,
            DefaultButton = ContentDialogButton.Close,
        };

        await dialog.ShowAsync();
    }

    /// <summary>
    /// Temporarily disables a button, swaps its content to a compact inline ProgressRing + busy label,
    /// executes the async action, and unconditionally restores original content and enabled state in finally.
    /// </summary>
    public static async Task RunButtonBusyAsync(
        Button? button,
        string busyLabel,
        Func<Task> action,
        bool restoreEnabled = true)
    {
        if (button is null)
        {
            await action();
            return;
        }

        if (!button.IsEnabled)
        {
            return;
        }

        var originalContent = button.Content;
        button.IsEnabled = false;
        button.Content = BuildBusyContent(busyLabel);
        try
        {
            await action();
        }
        finally
        {
            button.Content = originalContent;
            if (restoreEnabled)
            {
                button.IsEnabled = true;
            }
        }
    }

    public static async Task<T?> RunButtonBusyAsync<T>(
        Button? button,
        string busyLabel,
        Func<Task<T>> action,
        bool restoreEnabled = true)
    {
        if (button is null)
        {
            return await action();
        }

        if (!button.IsEnabled)
        {
            return default;
        }

        var originalContent = button.Content;
        button.IsEnabled = false;
        button.Content = BuildBusyContent(busyLabel);
        try
        {
            return await action();
        }
        finally
        {
            button.Content = originalContent;
            if (restoreEnabled)
            {
                button.IsEnabled = true;
            }
        }
    }

    public static StackPanel BuildBusyContent(string label)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        row.Children.Add(new ProgressRing
        {
            Width = 13,
            Height = 13,
            IsActive = true,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (!string.IsNullOrWhiteSpace(label))
        {
            row.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        return row;
    }

    public static void OpenFolderAndSelectFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            if (File.Exists(filePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"")
                {
                    UseShellExecute = true,
                });
            }
            else
            {
                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"")
                    {
                        UseShellExecute = true,
                    });
                }
            }
        }
        catch
        {
        }
    }

    public static bool TryCopyToClipboard(string text)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(text ?? string.Empty);
            Clipboard.SetContent(pkg);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
