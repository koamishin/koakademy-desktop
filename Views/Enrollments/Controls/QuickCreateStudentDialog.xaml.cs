using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KoAkademyDesktop.Views.Enrollments.Controls;

public sealed partial class QuickCreateStudentDialog : ContentDialog
{
    private readonly StudentManagementService _studentService;
    private readonly List<CourseOptionDto> _courses;

    public EnrollmentStudentOptionDto? CreatedStudent { get; private set; }

    public QuickCreateStudentDialog(List<CourseOptionDto> courses)
    {
        InitializeComponent();
        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _courses = courses;

        foreach (var c in _courses)
        {
            CourseCombo.Items.Add(new ComboBoxItem { Content = c.DisplayLabel, Tag = c.Id });
        }
        if (CourseCombo.Items.Count > 0) CourseCombo.SelectedIndex = 0;

        PrimaryButtonClick += QuickCreateStudentDialog_PrimaryButtonClick;
    }

    private async void QuickCreateStudentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        DialogErrorBar.IsOpen = false;

        var first = FirstNameBox.Text.Trim();
        var last = LastNameBox.Text.Trim();
        var email = EmailBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(last))
        {
            args.Cancel = true;
            DialogErrorBar.Message = "First name and last name are required.";
            DialogErrorBar.IsOpen = true;
            return;
        }
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@') || !email.Contains('.'))
        {
            args.Cancel = true;
            DialogErrorBar.Message = "Enter a valid student email address.";
            DialogErrorBar.IsOpen = true;
            return;
        }
        var courseIdStr = (CourseCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (_courses.Count > 0 && string.IsNullOrWhiteSpace(courseIdStr))
        {
            args.Cancel = true;
            DialogErrorBar.Message = "Select a Program / Course before registering the student.";
            DialogErrorBar.IsOpen = true;
            return;
        }

        var deferral = args.GetDeferral();
        IsPrimaryButtonEnabled = false;
        SavingIndicatorRow.Visibility = Visibility.Visible;
        try
        {
            int? courseId = int.TryParse(courseIdStr, out var cid) ? cid : null;
            var yearLevel = int.TryParse((YearLevelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var yl) ? yl : 1;
            var gender = (GenderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Male";
            var studentType = (StudentTypeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "college";
            var studentNo = string.IsNullOrWhiteSpace(StudentNumberBox.Text) ? null : StudentNumberBox.Text.Trim();

            var req = new CreateStudentRequest(
                StudentId: studentNo,
                Lrn: null,
                FirstName: first,
                MiddleName: string.IsNullOrWhiteSpace(MiddleNameBox.Text) ? null : MiddleNameBox.Text.Trim(),
                LastName: last,
                Suffix: null,
                StudentType: studentType,
                Status: "active",
                CourseId: courseId,
                AcademicYear: yearLevel,
                Email: email,
                Phone: string.IsNullOrWhiteSpace(PhoneBox.Text) ? null : PhoneBox.Text.Trim(),
                Gender: gender,
                BirthDate: null,
                Address: null,
                Remarks: "Quick-registered during enrollment intake");

            var res = await _studentService.CreateStudentWithIdAsync(req);
            if (!res.IsSuccess)
            {
                args.Cancel = true;
                DialogErrorBar.Message = res.ErrorMessage ?? "Could not create student record.";
                DialogErrorBar.IsOpen = true;
                return;
            }

            if (string.IsNullOrWhiteSpace(res.Data.CreatedId))
            {
                args.Cancel = true;
                DialogErrorBar.Message = "Student was created but no numeric record ID was returned. Please search for the student manually.";
                DialogErrorBar.IsOpen = true;
                return;
            }

            var createdId = res.Data.CreatedId;
            var courseObj = _courses.FirstOrDefault(c => c.Id == courseIdStr);
            var fullName = string.Join(" ", new[] { first, MiddleNameBox.Text.Trim(), last }.Where(s => !string.IsNullOrWhiteSpace(s)));
            CreatedStudent = new EnrollmentStudentOptionDto(
                Id: createdId,
                StudentId: studentNo ?? createdId,
                FullName: fullName,
                CourseId: courseIdStr ?? string.Empty,
                CourseCode: courseObj?.Code ?? string.Empty,
                AcademicYear: yearLevel);
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            DialogErrorBar.Message = ex.Message;
            DialogErrorBar.IsOpen = true;
        }
        finally
        {
            SavingIndicatorRow.Visibility = Visibility.Collapsed;
            IsPrimaryButtonEnabled = true;
            deferral.Complete();
        }
    }
}
