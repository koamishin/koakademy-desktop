using System.Globalization;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Academics;

public sealed record ClassDetailsEditSnapshot(
    int ClassId,
    string SubjectCode,
    string SubjectTitle,
    string Section,
    string? FacultyId,
    string? FacultyName,
    int? RoomId,
    string? RoomName,
    string DeliveryModeRaw,
    int MaximumSlots,
    int EnrolledCount,
    string Classification,
    string? AcademicYear,
    string? GradeLevel,
    string? SchoolYear,
    string? Semester,
    List<int>? CourseCodes = null,
    List<int>? SubjectIds = null,
    int? ShsTrackId = null,
    int? ShsStrandId = null,
    string? AssociatedCourses = null);

public sealed record ClassDetailsEditDraft(
    string SubjectCode,
    string Section,
    string? FacultyId,
    int? RoomId,
    string DeliveryModeRaw,
    int MaximumSlots,
    string Classification,
    string? AcademicYear,
    string? GradeLevel,
    List<int>? CourseCodes = null,
    List<int>? SubjectIds = null,
    int? ShsTrackId = null,
    int? ShsStrandId = null);

public static class ClassDetailsEditorHelper
{
    public const string DeliveryFaceToFace = "face_to_face";
    public const string DeliveryOnlineSync = "online_synchronous";
    public const string DeliveryOnlineAsync = "online";

    public static bool IsOnlineDelivery(string? mode)
    {
        var normalized = NormalizeDeliveryModeRaw(mode);
        return normalized is DeliveryOnlineSync or DeliveryOnlineAsync;
    }

    public static string NormalizeDeliveryModeRaw(string? rawOrDisplay)
    {
        if (string.IsNullOrWhiteSpace(rawOrDisplay))
        {
            return DeliveryFaceToFace;
        }

        var v = rawOrDisplay.Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        if (v.Contains("synchronous", StringComparison.Ordinal) && !v.Contains("asynchronous", StringComparison.Ordinal))
        {
            return DeliveryOnlineSync;
        }
        if (v.Contains("online", StringComparison.Ordinal) || v.Contains("async", StringComparison.Ordinal))
        {
            return DeliveryOnlineAsync;
        }
        return DeliveryFaceToFace;
    }

    public static string FormatDeliveryLabel(string? mode) => NormalizeDeliveryModeRaw(mode) switch
    {
        DeliveryOnlineSync => "Online Synchronous",
        DeliveryOnlineAsync => "Online Asynchronous",
        _ => "Face to Face",
    };

    public static List<ClassFormSubjectDto> FilterSubjectsForCourses(
        IReadOnlyList<ClassFormSubjectDto>? allSubjects,
        IReadOnlyCollection<int>? selectedCourseIds)
    {
        if (allSubjects is null || allSubjects.Count == 0 || selectedCourseIds is null || selectedCourseIds.Count == 0)
        {
            return [];
        }

        var courseSet = selectedCourseIds.Where(id => id > 0).ToHashSet();
        if (courseSet.Count == 0) return [];

        return allSubjects
            .Where(s => courseSet.Contains(s.CourseId))
            .OrderBy(s => s.Code, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.CourseCode, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<int> PruneInvalidSubjectIds(
        IReadOnlyCollection<int>? selectedSubjectIds,
        IReadOnlyList<ClassFormSubjectDto>? allSubjects,
        IReadOnlyCollection<int>? selectedCourseIds)
    {
        if (selectedSubjectIds is null || selectedSubjectIds.Count == 0)
        {
            return [];
        }

        var allowed = FilterSubjectsForCourses(allSubjects, selectedCourseIds)
            .Select(s => s.Id)
            .ToHashSet();

        return selectedSubjectIds
            .Where(id => id > 0 && allowed.Contains(id))
            .Distinct()
            .ToList();
    }

    public static string BuildAutoSubjectCode(
        IReadOnlyCollection<int>? selectedSubjectIds,
        IReadOnlyList<ClassFormSubjectDto>? allSubjects)
    {
        if (selectedSubjectIds is null || selectedSubjectIds.Count == 0 || allSubjects is null || allSubjects.Count == 0)
        {
            return string.Empty;
        }

        var byId = allSubjects.ToDictionary(s => s.Id);
        var codes = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in selectedSubjectIds)
        {
            if (byId.TryGetValue(id, out var subj) && !string.IsNullOrWhiteSpace(subj.Code))
            {
                var trimmed = subj.Code.Trim();
                if (seen.Add(trimmed))
                {
                    codes.Add(trimmed);
                }
            }
        }

        return string.Join(", ", codes);
    }

    public static string? InferUnanimousAcademicYear(
        IReadOnlyCollection<int>? selectedSubjectIds,
        IReadOnlyList<ClassFormSubjectDto>? allSubjects)
    {
        if (selectedSubjectIds is null || selectedSubjectIds.Count == 0 || allSubjects is null || allSubjects.Count == 0)
        {
            return null;
        }

        var set = selectedSubjectIds.ToHashSet();
        var years = allSubjects
            .Where(s => set.Contains(s.Id) && s.AcademicYear is >= 1 and <= 4)
            .Select(s => s.AcademicYear!.Value)
            .Distinct()
            .ToList();

        return years.Count == 1 ? years[0].ToString(CultureInfo.InvariantCulture) : null;
    }

    public static List<ClassFormShsStrandDto> FilterStrandsForTrack(
        IReadOnlyList<ClassFormShsStrandDto>? allStrands,
        int? trackId)
    {
        if (allStrands is null || trackId is null or <= 0)
        {
            return [];
        }

        return allStrands
            .Where(s => s.TrackId == trackId.Value)
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<ClassFormShsSubjectDto> FilterShsSubjectsForStrand(
        IReadOnlyList<ClassFormShsSubjectDto>? allShsSubjects,
        int? strandId)
    {
        if (allShsSubjects is null || strandId is null or <= 0)
        {
            return [];
        }

        return allShsSubjects
            .Where(s => s.StrandId == strandId.Value)
            .OrderBy(s => s.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static ClassDetailsEditSnapshot FromWorkspaceRow(
        EnrichedClassRow row,
        IReadOnlyList<FacultyItemDto> availableFaculty,
        IReadOnlyList<ClassRoomDto> availableRooms,
        string? activeSchoolYear = null,
        int? activeSemester = null)
    {
        var facultyId = ResolveFacultyId(
            row.Base.FacultyId ?? row.Schedules.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.FacultyId))?.FacultyId,
            row.FacultyName,
            availableFaculty);

        var roomId = ResolveRoomId(row.Base.RoomId, null, availableRooms)
            ?? row.PrimaryRoomId
            ?? ResolveRoomId(
                row.Schedules.FirstOrDefault(s => !s.IsOnline && !string.IsNullOrWhiteSpace(s.RoomId))?.RoomId,
                row.RoomName,
                availableRooms);

        var deliveryRaw = NormalizeDeliveryModeRaw(
            row.Base.DeliveryModeRaw
            ?? row.Schedules.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.DeliveryModeRaw))?.DeliveryModeRaw
            ?? row.DeliveryMode);

        if (IsOnlineDelivery(deliveryRaw))
        {
            roomId = null;
        }

        var courseCodes = NormalizeIdList(row.Base.CourseCodes);
        var subjectIds = NormalizeIdList(row.Base.SubjectIds);
        if (subjectIds.Count == 0 && row.Base.SubjectId is > 0)
        {
            subjectIds = [row.Base.SubjectId.Value];
        }

        return new ClassDetailsEditSnapshot(
            ClassId: row.NumericId,
            SubjectCode: row.SubjectCode?.Trim() ?? string.Empty,
            SubjectTitle: row.SubjectTitle?.Trim() ?? string.Empty,
            Section: row.Section?.Trim() ?? string.Empty,
            FacultyId: facultyId,
            FacultyName: IsMissingValue(row.FacultyName) ? null : row.FacultyName.Trim(),
            RoomId: roomId,
            RoomName: IsMissingValue(row.RoomName) ? null : row.RoomName.Trim(),
            DeliveryModeRaw: deliveryRaw,
            MaximumSlots: Math.Max(1, row.Capacity),
            EnrolledCount: Math.Max(0, row.EnrolledCount),
            Classification: NormalizeClassification(row.Base.Classification ?? row.Classification),
            AcademicYear: string.IsNullOrWhiteSpace(row.Base.AcademicYear) ? null : row.Base.AcademicYear.Trim(),
            GradeLevel: string.IsNullOrWhiteSpace(row.Base.GradeLevel) ? null : row.Base.GradeLevel.Trim(),
            SchoolYear: string.IsNullOrWhiteSpace(activeSchoolYear) ? null : activeSchoolYear.Trim(),
            Semester: activeSemester is > 0 ? activeSemester.Value.ToString(CultureInfo.InvariantCulture) : null,
            CourseCodes: courseCodes,
            SubjectIds: subjectIds,
            ShsTrackId: row.Base.ShsTrackId is > 0 ? row.Base.ShsTrackId : null,
            ShsStrandId: row.Base.ShsStrandId is > 0 ? row.Base.ShsStrandId : null,
            AssociatedCourses: row.Base.AssociatedCourses);
    }

    public static ClassDetailsEditSnapshot FromDossierBundle(ClassDossierBundle bundle)
    {
        var d = bundle.Detail;
        var facultyList = bundle.AvailableFaculty ?? [];
        var facultyId = ResolveFacultyId(
            d.FacultyId ?? bundle.Schedules.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.FacultyId))?.FacultyId,
            d.FacultyName,
            facultyList);

        var roomId = ResolveRoomId(
            d.RoomId ?? bundle.Schedules.FirstOrDefault(s => !s.IsOnline && !string.IsNullOrWhiteSpace(s.RoomId))?.RoomId,
            d.RoomName,
            bundle.AvailableRooms);

        var deliveryRaw = NormalizeDeliveryModeRaw(
            d.DeliveryModeRaw
            ?? bundle.Schedules.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.DeliveryModeRaw))?.DeliveryModeRaw
            ?? d.DeliveryMode);

        if (IsOnlineDelivery(deliveryRaw))
        {
            roomId = null;
        }

        var activeEnrolled = bundle.Enrollments.Count > 0
            ? bundle.Enrollments.Count(e => e.IsActive)
            : d.EnrolledCount;

        var classification = !string.IsNullOrWhiteSpace(d.Classification)
            ? NormalizeClassification(d.Classification)
            : InferClassification(d.Section, d.SubjectCode, d.SubjectTitle);

        var courseCodes = NormalizeIdList(d.CourseCodes);
        var subjectIds = NormalizeIdList(d.SubjectIds);
        if (subjectIds.Count == 0 && d.SubjectId is > 0)
        {
            subjectIds = [d.SubjectId.Value];
        }

        return new ClassDetailsEditSnapshot(
            ClassId: int.TryParse(d.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0,
            SubjectCode: d.SubjectCode?.Trim() ?? string.Empty,
            SubjectTitle: d.SubjectTitle?.Trim() ?? string.Empty,
            Section: d.Section?.Trim() ?? string.Empty,
            FacultyId: facultyId,
            FacultyName: IsMissingValue(d.FacultyName) ? null : d.FacultyName!.Trim(),
            RoomId: roomId,
            RoomName: IsMissingValue(d.RoomName) ? null : d.RoomName!.Trim(),
            DeliveryModeRaw: deliveryRaw,
            MaximumSlots: Math.Max(1, d.Capacity),
            EnrolledCount: Math.Max(0, activeEnrolled),
            Classification: classification,
            AcademicYear: string.IsNullOrWhiteSpace(d.AcademicYear) ? null : d.AcademicYear.Trim(),
            GradeLevel: string.IsNullOrWhiteSpace(d.GradeLevel) ? null : d.GradeLevel.Trim(),
            SchoolYear: string.IsNullOrWhiteSpace(d.SchoolYear) ? null : d.SchoolYear.Trim(),
            Semester: d.Semester > 0 ? d.Semester.ToString(CultureInfo.InvariantCulture) : null,
            CourseCodes: courseCodes,
            SubjectIds: subjectIds,
            ShsTrackId: d.ShsTrackId is > 0 ? d.ShsTrackId : null,
            ShsStrandId: d.ShsStrandId is > 0 ? d.ShsStrandId : null,
            AssociatedCourses: d.AssociatedCourses);
    }

    public static bool HasChanges(ClassDetailsEditDraft draft, ClassDetailsEditSnapshot original)
    {
        var delivery = NormalizeDeliveryModeRaw(draft.DeliveryModeRaw);
        var effectiveRoomId = IsOnlineDelivery(delivery) ? null : draft.RoomId;
        var effectiveFacId = string.IsNullOrWhiteSpace(draft.FacultyId) ? null : draft.FacultyId.Trim();
        var effectiveClass = NormalizeClassification(draft.Classification);
        var effectiveAcadYear = effectiveClass == "college" && !string.IsNullOrWhiteSpace(draft.AcademicYear)
            ? draft.AcademicYear.Trim()
            : null;
        var effectiveGradeLevel = effectiveClass == "shs" && !string.IsNullOrWhiteSpace(draft.GradeLevel)
            ? draft.GradeLevel.Trim()
            : null;

        var origCourses = NormalizeIdList(original.CourseCodes);
        var draftCourses = effectiveClass == "college" ? NormalizeIdList(draft.CourseCodes) : [];
        var origSubjects = NormalizeIdList(original.SubjectIds);
        var draftSubjects = effectiveClass == "college" ? NormalizeIdList(draft.SubjectIds) : [];
        var draftTrackId = effectiveClass == "shs" && draft.ShsTrackId is > 0 ? draft.ShsTrackId : null;
        var draftStrandId = effectiveClass == "shs" && draft.ShsStrandId is > 0 ? draft.ShsStrandId : null;

        return !string.Equals(draft.SubjectCode.Trim(), original.SubjectCode.Trim(), StringComparison.Ordinal)
            || !string.Equals(draft.Section.Trim(), original.Section.Trim(), StringComparison.Ordinal)
            || !string.Equals(effectiveFacId ?? string.Empty, original.FacultyId ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            || effectiveRoomId != original.RoomId
            || !string.Equals(delivery, original.DeliveryModeRaw, StringComparison.OrdinalIgnoreCase)
            || draft.MaximumSlots != original.MaximumSlots
            || !string.Equals(effectiveClass, original.Classification, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(effectiveAcadYear ?? string.Empty, original.AcademicYear ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(effectiveGradeLevel ?? string.Empty, original.GradeLevel ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            || !SameIdSet(draftCourses, origCourses)
            || !SameIdSet(draftSubjects, origSubjects)
            || draftTrackId != original.ShsTrackId
            || draftStrandId != original.ShsStrandId;
    }

    public static (UpdateClassDetailsRequest? Request, string? ErrorMessage) ValidateAndBuildRequest(
        ClassDetailsEditDraft draft,
        ClassDetailsEditSnapshot original,
        ClassFormOptionsDto? catalog = null)
    {
        var classification = NormalizeClassification(draft.Classification);
        var courseCodes = classification == "college" ? NormalizeIdList(draft.CourseCodes) : null;
        var subjectIds = classification == "college" ? NormalizeIdList(draft.SubjectIds) : null;

        var subjectCode = (draft.SubjectCode ?? string.Empty).Trim();
        if (classification == "college" && string.IsNullOrWhiteSpace(subjectCode) && subjectIds is { Count: > 0 })
        {
            subjectCode = BuildAutoSubjectCode(subjectIds, catalog?.Subjects);
        }

        if (string.IsNullOrWhiteSpace(subjectCode))
        {
            return (null, classification == "shs"
                ? "Select an SHS subject or enter a subject code before saving."
                : "Select at least one subject or enter a subject code before saving.");
        }

        var section = (draft.Section ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(section))
        {
            return (null, "Enter a section name (e.g., A, B, or BSCS-3A) before saving.");
        }

        if (draft.MaximumSlots < 1 || draft.MaximumSlots > 500)
        {
            return (null, "Maximum slots must be between 1 and 500.");
        }

        if (classification == "college")
        {
            var hasCourseSelection = courseCodes is { Count: > 0 };
            var hasSubjectSelection = subjectIds is { Count: > 0 };
            var origCourses = NormalizeIdList(original.CourseCodes);
            var origSubjects = NormalizeIdList(original.SubjectIds);
            var curriculumChanged = !SameIdSet(courseCodes ?? [], origCourses) || !SameIdSet(subjectIds ?? [], origSubjects);

            if (curriculumChanged && hasCourseSelection && !hasSubjectSelection && catalog?.Subjects is { Count: > 0 })
            {
                return (null, "Select at least one subject associated with the chosen program(s).");
            }

            if (hasSubjectSelection && !hasCourseSelection)
            {
                return (null, "Select at least one associated program/course for the chosen subject(s).");
            }

            if (hasCourseSelection && hasSubjectSelection && catalog?.Subjects is { Count: > 0 })
            {
                var allowedSubjectIds = FilterSubjectsForCourses(catalog.Subjects, courseCodes)
                    .Select(s => s.Id)
                    .ToHashSet();
                if (subjectIds!.Any(id => !allowedSubjectIds.Contains(id)))
                {
                    return (null, "Every selected subject must belong to one of the selected programs.");
                }
            }
        }

        var delivery = NormalizeDeliveryModeRaw(draft.DeliveryModeRaw);
        var isOnline = IsOnlineDelivery(delivery);
        var facultyId = string.IsNullOrWhiteSpace(draft.FacultyId) ? null : draft.FacultyId.Trim();
        int? roomId = isOnline ? null : (draft.RoomId is > 0 ? draft.RoomId : null);

        var academicYear = classification == "college" && !string.IsNullOrWhiteSpace(draft.AcademicYear)
            ? draft.AcademicYear.Trim()
            : null;
        if (classification == "college" && subjectIds is { Count: > 0 } && catalog?.Subjects is { Count: > 0 })
        {
            var unanimous = InferUnanimousAcademicYear(subjectIds, catalog.Subjects);
            if (!string.IsNullOrWhiteSpace(unanimous))
            {
                academicYear = unanimous;
            }
        }

        var gradeLevel = classification == "shs" && !string.IsNullOrWhiteSpace(draft.GradeLevel)
            ? draft.GradeLevel.Trim()
            : null;

        var origCoursesNorm = NormalizeIdList(original.CourseCodes);
        var origSubjectsNorm = NormalizeIdList(original.SubjectIds);
        var sendCollegeCurriculum = classification == "college"
            && ((courseCodes is { Count: > 0 } || subjectIds is { Count: > 0 })
                || !SameIdSet(courseCodes ?? [], origCoursesNorm)
                || !SameIdSet(subjectIds ?? [], origSubjectsNorm));

        var request = new UpdateClassDetailsRequest(
            SubjectCode: subjectCode,
            Section: section,
            FacultyId: facultyId,
            RoomId: roomId,
            DeliveryMode: delivery,
            MaximumSlots: draft.MaximumSlots,
            Classification: classification,
            AcademicYear: academicYear,
            GradeLevel: gradeLevel,
            SchoolYear: null,
            Semester: null,
            CourseCodes: sendCollegeCurriculum ? (courseCodes ?? []) : null,
            SubjectId: sendCollegeCurriculum && subjectIds is { Count: > 0 } ? subjectIds[0] : null,
            SubjectIds: sendCollegeCurriculum ? (subjectIds ?? []) : null,
            ShsTrackId: classification == "shs" && draft.ShsTrackId is > 0 ? draft.ShsTrackId : null,
            ShsStrandId: classification == "shs" && draft.ShsStrandId is > 0 ? draft.ShsStrandId : null);

        return (request, null);
    }

    public static string? ResolveFacultyId(
        string? rawFacultyId,
        string? facultyName,
        IReadOnlyList<FacultyItemDto> availableFaculty)
    {
        if (!string.IsNullOrWhiteSpace(rawFacultyId))
        {
            var trimmed = rawFacultyId.Trim();
            var matchById = availableFaculty.FirstOrDefault(f =>
                string.Equals(f.Id, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(f.FacultyId, trimmed, StringComparison.OrdinalIgnoreCase));
            return matchById?.Id ?? trimmed;
        }

        if (!IsMissingValue(facultyName))
        {
            var needle = facultyName!.Trim();
            var matchByName = availableFaculty.FirstOrDefault(f =>
                string.Equals(f.FullName?.Trim(), needle, StringComparison.OrdinalIgnoreCase));
            return matchByName?.Id;
        }

        return null;
    }

    public static int? ResolveRoomId(
        string? rawRoomId,
        string? roomName,
        IReadOnlyList<ClassRoomDto> availableRooms)
    {
        if (!string.IsNullOrWhiteSpace(rawRoomId)
            && int.TryParse(rawRoomId.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            return parsed;
        }

        if (!IsMissingValue(roomName))
        {
            var needle = roomName!.Trim();
            var match = availableRooms.FirstOrDefault(r =>
                string.Equals(r.Name?.Trim(), needle, StringComparison.OrdinalIgnoreCase));
            if (match is not null
                && int.TryParse(match.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var matchedId)
                && matchedId > 0)
            {
                return matchedId;
            }
        }

        return null;
    }

    public static List<int> NormalizeIdList(IEnumerable<int>? ids) =>
        ids is null ? [] : ids.Where(id => id > 0).Distinct().ToList();

    private static bool SameIdSet(IReadOnlyCollection<int> a, IReadOnlyCollection<int> b) =>
        a.Count == b.Count && a.ToHashSet().SetEquals(b);

    private static string NormalizeClassification(string? value) =>
        string.Equals(value?.Trim(), "shs", StringComparison.OrdinalIgnoreCase) ? "shs" : "college";

    private static string InferClassification(string? section, string? code, string? title)
    {
        var probe = $"{section} {code} {title}";
        if (probe.Contains("SHS", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("Grade 11", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("Grade 12", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("G11", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("G12", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("HUMSS", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("STEM", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("ABM", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("TVL", StringComparison.OrdinalIgnoreCase))
        {
            return "shs";
        }
        return "college";
    }

    private static bool IsMissingValue(string? value) =>
        string.IsNullOrWhiteSpace(value)
        || value.Trim() is "TBA" or "Unassigned" or "N/A" or "—" or "-";
}
