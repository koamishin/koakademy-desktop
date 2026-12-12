using System.Text.Json;
using KoAkademyDesktop.Core.Models;

var passed = 0;
void Check(bool result, string name)
{
    if (!result) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
    passed++;
}

var target = new BatchEnrollmentTarget(4, 12, 1, 2, "2026 - 2027", 3);
Check(target.PreviewPath ==
    "/api/v1/admin/enrollments/batch/preview?course_id=12&source_year_level=1&target_year_level=2&target_semester=3&school_year=2026%20-%202027",
    "GET includes the exact encoded term and both cohort years");

const string body = """
    {"data":{"course":{"id":12,"code":"SAMPLE","title":"Sample program"},
      "term":{"school_year":"2026-2027","semester":3},"students":[],"subjects":[],"available_sections":[]}}
    """;
var preview = JsonSerializer.Deserialize(body, EnrollmentManagementJsonContext.Default.BatchPreviewEnvelope)?.Data
    ?? throw new InvalidOperationException("Expected preview data.");
Check(target.MatchesResponse(preview), "Server course and term can be verified after year normalization");
Check(!target.MatchesResponse(preview with { Term = null }), "Missing server term fails closed");
Check(!target.MatchesResponse(preview with { Course = null }), "Missing server course fails closed");
Check(!(target with { CourseId = 42 }).MatchesResponse(preview), "Mismatched course is rejected");
Check(!(target with { Semester = 2 }).MatchesResponse(preview), "Mismatched semester is rejected");
Check(!(target with { SchoolYear = "2025 - 2026" }).MatchesResponse(preview), "Mismatched school year is rejected");
Check((target with { SourceYear = 2 }) != target, "A source year edit makes the stored cohort stale");
Check((target with { TargetYear = 3 }) != target, "A target year edit makes the stored cohort stale");
Check((target with { CampusId = 9 }) != target, "A campus switch makes the stored cohort stale");
Check((target with { Semester = 2 }) != target, "A semester switch makes the stored cohort stale");
Check((target with { SchoolYear = "2025 - 2026" }) != target, "A school year switch makes the stored cohort stale");

var request = target.BuildRequest([7, 8], [21], "A", false, true);
using var json = JsonDocument.Parse(JsonSerializer.Serialize(request, EnrollmentManagementJsonContext.Default.BatchEnrollmentExecuteRequest));
var post = json.RootElement;
Check(post.GetProperty("course_id").GetInt32() == 12, "POST uses the previewed course");
Check(post.GetProperty("school_year").GetString() == target.SchoolYear &&
      post.GetProperty("target_semester").GetInt32() == target.Semester,
      "POST uses the same explicit year and semester as GET");
Check(post.GetProperty("target_year_level").GetInt32() == 2 &&
      post.GetProperty("student_ids").GetArrayLength() == 2 &&
      post.GetProperty("subject_ids")[0].GetInt32() == 21,
      "POST preserves the reviewed cohort selection");
Check(!post.TryGetProperty("source_year_level", out _) && !post.TryGetProperty("campus_id", out _),
    "POST does not add unsupported fields to the server contract");
Console.WriteLine($"{passed} enrollment batch checks passed.");
