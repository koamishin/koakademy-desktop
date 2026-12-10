using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class IdMakerPage
{
    private void ResetStudentSearch()
    {
        if (QueryBox is null) return;
        QueryBox.IsSuggestionListOpen = false;
        QueryBox.ItemsSource = null;
        QueryBox.Text = "";
        SetStudentSearchStatus("");
    }

    private void SetStudentSearchStatus(string text)
    {
        StudentSearchStatus.Text = text;
        StudentSearchStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void StudentQuery_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput || !_active || !CanUse) return;
        await SearchStudentsAsync(sender.Text, debounce: true);
    }

    private async void StudentQuery_Submitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (!_active || !CanEdit) return;
        if (args.ChosenSuggestion is StudentChoice choice)
            await SelectStudentSuggestionAsync(choice);
        else
            await SearchStudentsAsync(args.QueryText, debounce: false);
    }

    private async Task SearchStudentsAsync(string text, bool debounce)
    {
        _search?.Cancel();
        _search = null;
        QueryBox.ItemsSource = null;
        QueryBox.IsSuggestionListOpen = false;
        SetStudentSearchStatus("");
        if (!CanEdit) return;

        var query = text.Trim();
        if (debounce && _linkedStudent is { } linked &&
            string.Equals(query, FirstText(linked.Name, linked.Number).Trim(), StringComparison.OrdinalIgnoreCase)) return;
        if (query.Length is < 2 or > 100)
        {
            if (!debounce || query.Length > 100)
                SetStudentSearchStatus(query.Length < 2 ? "Enter at least two characters." : "Search is limited to 100 characters.");
            return;
        }

        using var operation = new CancellationTokenSource();
        _search = operation;
        bool Current() => ReferenceEquals(_search, operation) && !operation.IsCancellationRequested && CanEdit &&
            string.Equals(QueryBox.Text.Trim(), query, StringComparison.Ordinal);
        try
        {
            if (debounce) await Task.Delay(300, operation.Token);
            if (!Current()) return;
            SetStudentSearchStatus("Searching KoAkademy…");
            var response = await _students.GetDirectoryWorkspaceAsync(query: query, perPage: 20, ct: operation.Token);
            if (!Current()) return;
            if (!response.IsSuccess || response.Data is null)
            {
                SetStudentSearchStatus("Couldn’t reach the student directory. Try again.");
                return;
            }

            var choices = (response.Data.Data ?? []).Where(student => !student.IsTrashed).DistinctBy(student => student.Id).Select(student =>
            {
                var number = FirstText(student.StudentId, student.Lrn);
                var program = string.Join(" · ", new[] { FirstText(student.ProgramTitle, student.Program), student.YearLevel }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
                var label = string.Join(" · ", new[] { student.FullName, number, program }.Where(value => !string.IsNullOrWhiteSpace(value)));
                return new StudentChoice(student.Id, student.FullName, number, program, label);
            }).ToArray();
            QueryBox.ItemsSource = choices;
            if (choices.Length == 0)
                SetStudentSearchStatus("No matching students. Try a different name or ID.");
            else
            {
                SetStudentSearchStatus(choices.Length == 20 ? "20 matches shown. Narrow the search or select a student." : "Select a student from the suggestions.");
                if (StudentSearchHasFocus()) QueryBox.IsSuggestionListOpen = true;
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception)
        {
            if (Current()) SetStudentSearchStatus("Couldn’t load students. Try again.");
        }
        finally
        {
            if (ReferenceEquals(_search, operation)) _search = null;
        }
    }

    private bool StudentSearchHasFocus()
    {
        if (QueryBox.XamlRoot is not { } root) return false;
        for (var focused = FocusManager.GetFocusedElement(root) as DependencyObject;
             focused is not null; focused = VisualTreeHelper.GetParent(focused))
        {
            if (ReferenceEquals(focused, QueryBox)) return true;
        }
        return false;
    }

    private async Task SelectStudentSuggestionAsync(StudentChoice student)
    {
        if (!CanEdit || QueryBox.ItemsSource is not IReadOnlyList<StudentChoice> matches ||
            !matches.Any(choice => ReferenceEquals(choice, student))) return;
        _search?.Cancel();
        _search = null;
        QueryBox.IsSuggestionListOpen = false;
        QueryBox.Text = FirstText(student.Name, student.Number);
        QueryBox.ItemsSource = null;
        SetStudentSearchStatus("");
        await BindStudentAsync(student);
    }

    private void FindStudentShortcut_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!CanEdit) return;
        var textBox = Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(QueryBox))
            .Select(index => VisualTreeHelper.GetChild(QueryBox, index)).Select(FindTextInput).FirstOrDefault(child => child is not null);
        if (textBox is not null)
        {
            textBox.Focus(FocusState.Keyboard);
            textBox.SelectAll();
        }
        else QueryBox.Focus(FocusState.Keyboard);
        args.Handled = true;

        static TextBox? FindTextInput(DependencyObject node)
        {
            if (node is TextBox text) return text;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (FindTextInput(VisualTreeHelper.GetChild(node, i)) is { } match) return match;
            return null;
        }
    }

    private void PrintPrimary_Click(SplitButton sender, SplitButtonClickEventArgs args)
    {
        if (CanEdit) PrintCard_Click(sender, new RoutedEventArgs());
    }

    private void PrintShortcut_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!CanEdit) return;
        args.Handled = true;
        PrintCard_Click(PrintCardButton, new RoutedEventArgs());
    }
}