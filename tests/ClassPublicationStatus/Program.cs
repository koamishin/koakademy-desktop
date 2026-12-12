using System.Text.Json;
using KoAkademyDesktop.Core.Models;

var passed = 0;
void Check(bool success, string name)
{
    if (!success) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
    passed++;
}
ClassGradeReleaseStatusDto? Read(string body) =>
    JsonSerializer.Deserialize(body, ClassManagementJsonContext.Default.ClassGradeReleaseStatusEnvelope)?.Data;

Check(ClassGradePublication.StatusPath(732) == "/api/v1/admin/grade-releases/732", "exact route for an older class");
const string response = """
    {"data":{"id":"732","school_year":"2025 - 2026","semester":2,"enrolled_count":3,
    "linked_subject_count":3,"graded_count":2,"finalized_count":2,"verified_count":1,
    "published_count":1,"is_published":false,"requires_publish":true}}
    """;
var partial = Read(response) ?? throw new InvalidOperationException("Missing data");
Check(partial.SchoolYear == "2025 - 2026" && partial.Semester == 2 && partial.LinkedSubjectCount == 3 &&
    partial.GradedCount == 2 && partial.FinalizedCount == 2 && partial.VerifiedCount == 1,
    "deserialize term and server-side readiness counts");
Check(ClassGradePublication.Label(ClassGradePublication.Validate(732, partial)) == "Publication: 1/3 students published", "partial progress");
Check(ClassGradePublication.Label(ClassGradePublication.Validate(732, partial with { PublishedCount = 0 })) ==
    "Publication: 0/3 students published", "known zero is not unknown");
Check(ClassGradePublication.Label(ClassGradePublication.Validate(732, partial with { PublishedCount = 3, IsPublished = true })) ==
    "Publication: 3/3 students published", "full publication");
Check(ClassGradePublication.Label(ClassGradePublication.Validate(732, partial with { EnrolledCount = 0, PublishedCount = 0 })) ==
    "Publication: no enrolled students", "empty class is not published");
Check(ClassGradePublication.Label(ClassGradePublication.Validate(732, partial with { RequiresPublish = false })) ==
    "Publication: not required by server policy", "policy bypass owns the label, not an inferred count");
Check(ClassGradePublication.Label(ClassGradePublication.Validate(732, Read("""{"error":true,"message":"Class not found."}"""))) ==
    "Publication status unavailable", "404/unsupported cannot become unpublished");
Check(ClassGradePublication.Validate(999, partial) is null, "wrong class rejected");
Check(ClassGradePublication.Validate(732, partial with { SchoolYear = null }) is null, "missing term rejected");
Check(ClassGradePublication.Validate(732, partial with { Semester = 9 }) is null, "invalid semester rejected");
Check(ClassGradePublication.Validate(732, partial with { RequiresPublish = null }) is null, "missing publish policy rejected");
Check(ClassGradePublication.Validate(732, Read("""{"data":{"id":"732","school_year":"2025 - 2026","semester":2}}""")) is null,
    "incomplete success cannot infer zero or unpublished");
Check(ClassGradePublication.Validate(732, partial with { PublishedCount = 6 }) is null, "impossible count rejected");
Check(ClassGradePublication.Validate(732, partial with { IsPublished = true }) is null, "contradictory published flag rejected");
Console.WriteLine($"{passed} class publication checks passed.");
