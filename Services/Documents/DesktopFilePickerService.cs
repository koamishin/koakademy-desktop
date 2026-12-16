using System.Text;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using WinRT.Interop;

namespace KoAkademyDesktop.Services.Documents;

/// <summary>
/// Modern Windows App SDK (<c>Microsoft.Windows.Storage.Pickers.FileSavePicker</c>) helper
/// that reliably opens Windows File Explorer's Save As dialog across packaged (MSIX),
/// unpackaged, elevated (Administrator), and multi-window (popped-out tab) contexts.
/// </summary>
public static class DesktopFilePickerService
{
    public static Task<string?> SaveBytesWithPickerAsync(
        byte[] bytes,
        string suggestedFileName,
        XamlRoot? xamlRoot = null,
        Window? ownerWindow = null,
        string? fileTypeLabel = null,
        string? extension = null,
        PickerLocationId startLocation = PickerLocationId.Downloads)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var (inferredLabel, inferredExt) = DesktopFileSaveHelper.InferFileType(suggestedFileName, extension);
        var effectiveLabel = string.IsNullOrWhiteSpace(fileTypeLabel) ? inferredLabel : fileTypeLabel.Trim();
        return SaveCoreAsync(bytes, suggestedFileName, effectiveLabel, inferredExt, xamlRoot, ownerWindow, startLocation);
    }

    public static Task<string?> SaveTextWithPickerAsync(
        string content,
        string suggestedFileName,
        XamlRoot? xamlRoot = null,
        Window? ownerWindow = null,
        string? fileTypeLabel = null,
        string? extension = null,
        Encoding? encoding = null,
        PickerLocationId startLocation = PickerLocationId.Downloads)
    {
        ArgumentNullException.ThrowIfNull(content);
        var (inferredLabel, inferredExt) = DesktopFileSaveHelper.InferFileType(suggestedFileName, extension);
        var effectiveLabel = string.IsNullOrWhiteSpace(fileTypeLabel) ? inferredLabel : fileTypeLabel.Trim();
        var effectiveEncoding = encoding ?? (string.Equals(inferredExt, ".csv", StringComparison.OrdinalIgnoreCase)
            ? DesktopFileSaveHelper.Utf8Bom
            : new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var preamble = effectiveEncoding.GetPreamble();
        var bodyBytes = effectiveEncoding.GetBytes(content);
        byte[] bytes;
        if (preamble.Length > 0)
        {
            bytes = new byte[preamble.Length + bodyBytes.Length];
            Buffer.BlockCopy(preamble, 0, bytes, 0, preamble.Length);
            Buffer.BlockCopy(bodyBytes, 0, bytes, preamble.Length, bodyBytes.Length);
        }
        else
        {
            bytes = bodyBytes;
        }

        return SaveCoreAsync(bytes, suggestedFileName, effectiveLabel, inferredExt, xamlRoot, ownerWindow, startLocation);
    }

    public static WindowId ResolveWindowId(XamlRoot? xamlRoot, Window? ownerWindow = null)
    {
        if (xamlRoot?.ContentIslandEnvironment?.AppWindowId is { Value: not 0 } islandWindowId)
        {
            return islandWindowId;
        }

        var targetWindow = ownerWindow ?? App.MainWindowInstance;
        if (targetWindow is not null)
        {
            if (targetWindow.AppWindow?.Id is { Value: not 0 } appWindowId)
            {
                return appWindowId;
            }

            var hwnd = WindowNative.GetWindowHandle(targetWindow);
            if (hwnd != IntPtr.Zero)
            {
                return Win32Interop.GetWindowIdFromWindow(hwnd);
            }
        }

        throw new InvalidOperationException("No active desktop window is available to open the Save As dialog.");
    }

    private static async Task<string?> SaveCoreAsync(
        byte[] bytes,
        string suggestedFileName,
        string fileTypeLabel,
        string extension,
        XamlRoot? xamlRoot,
        Window? ownerWindow,
        PickerLocationId startLocation)
    {
        var windowId = ResolveWindowId(xamlRoot, ownerWindow);
        var baseName = DesktopFileSaveHelper.PrepareSuggestedFileName(suggestedFileName, extension);

        var picker = new FileSavePicker(windowId)
        {
            SuggestedStartLocation = startLocation,
            SuggestedFileName = baseName,
            DefaultFileExtension = extension,
        };

        // Always use a concrete List<string> (never a collection expression like [".xlsx"])
        // so CsWinRT IVector<string> marshaling survives Release PublishTrimmed=True builds.
        picker.FileTypeChoices.Add(fileTypeLabel, new List<string> { extension });

        var picked = await picker.PickSaveFileAsync();
        if (picked is null || string.IsNullOrWhiteSpace(picked.Path))
        {
            return null;
        }

        var targetPath = DesktopFileSaveHelper.EnsureExtension(picked.Path, extension);
        var parentDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        await File.WriteAllBytesAsync(targetPath, bytes);
        return targetPath;
    }
}
