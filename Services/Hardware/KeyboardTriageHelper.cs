using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace KoAkademyDesktop.Services.Hardware;

public static class KeyboardTriageHelper
{
    public static bool ShouldIgnoreTriageKey(XamlRoot? xamlRoot)
    {
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        if (ctrl || alt)
        {
            return true;
        }

        if (xamlRoot is null)
        {
            return false;
        }

        var focused = FocusManager.GetFocusedElement(xamlRoot);
        return focused is TextBox or PasswordBox or RichEditBox or AutoSuggestBox or NumberBox or ComboBox;
    }

    public static int MoveListSelection(ListView listView, int itemCount, int delta)
    {
        if (itemCount <= 0 || listView.Items.Count == 0)
        {
            return -1;
        }

        var maxIdx = Math.Min(itemCount, listView.Items.Count) - 1;
        var current = listView.SelectedIndex;
        int next;
        if (current < 0)
        {
            next = delta >= 0 ? 0 : maxIdx;
        }
        else
        {
            next = Math.Clamp(current + delta, 0, maxIdx);
        }

        listView.SelectedIndex = next;
        listView.ScrollIntoView(listView.Items[next]);
        return next;
    }
}
