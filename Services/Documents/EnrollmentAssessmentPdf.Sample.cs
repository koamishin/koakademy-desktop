using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Documents;

internal static partial class EnrollmentAssessmentPdf
{
    // A preview must work without accessing a real enrollment.
    internal static EnrollmentDetailDto CreateSample()
    {
        var subjects = new List<EnrollmentSubjectItemDto>
        {
            Subject("GE 10", "Living in the IT Era", Slot("Mon", "11:00 AM–12:00 PM"), Slot("Wed", "11:00 AM–12:00 PM")),
            Subject("GE 11", "Philippine Popular Culture", Slot("Thu", "8:00 AM–9:30 AM")),
            Subject("GE 12", "The Entrepreneurial Mind", Slot("Thu", "9:30 AM–11:00 AM")),
            Subject("GE 7", "Purposive Communication", Slot("Mon", "8:00 AM–9:00 AM"), Slot("Tue", "8:00 AM–9:00 AM", true), Slot("Wed", "8:00 AM–9:00 AM")),
            Subject("GE 9", "Rizal's Life and Works", Slot("Mon", "10:00 AM–11:00 AM"), Slot("Tue", "10:00 AM–11:00 AM", true), Slot("Wed", "10:00 AM–11:00 AM")),
            Subject("ACCT 1", "Fundamentals of Accounting", Slot("Fri", "9:00 AM–12:00 PM")),
            Subject("THC 4", "Philippine Culture and Tourism Geography", Slot("Mon", "1:00 PM–2:00 PM"), Slot("Wed", "1:00 PM–2:00 PM", true)),
        };
        return new EnrollmentDetailDto(
            Id: "sample", StudentRecordId: "sample", StudentName: "Santos, Ana María", StudentId: "SAMPLE-01",
            Email: "", Phone: "", Program: "BSHM", ProgramTitle: "Bachelor of Science in Hospitality Management", CourseId: "",
            SchoolYear: "2026–2027", Semester: 2, YearLevel: 1, Status: "Enrolled",
            TerminalOutcome: "completed", IsCancelled: false, IsTrashed: false, IsCompleted: true,
            StageIndex: 2, StageTotal: 3, NextStageStatus: "", NextStageLabel: "", PipelineSteps: [],
            OverallTuition: 11575, TotalPaid: 2500, Balance: 9075, Downpayment: 2500, Discount: 0,
            Remarks: "", CreatedAt: "", Subjects: subjects, ActiveHolds: [],
            GrossLectureFee: 7875, TotalLectures: 7875, TotalTuition: 7875, MiscellaneousFee: 3700, PaymentStatus: "Downpayment");
    }

    private static EnrollmentSubjectItemDto Subject(string code, string title, params ScheduleSlotDto[] slots) =>
        new(code, code, code, code, title, 3, "A", "", Schedules: [.. slots],
            EnrolledLectureUnits: 3, EnrolledLaboratoryUnits: 0, LectureFee: 1125);

    private static ScheduleSlotDto Slot(string day, string time, bool online = false) =>
        new(day, "", "", time, online ? null : "Room 201", IsOnline: online);
}
