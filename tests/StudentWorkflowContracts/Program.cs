using System.Text.Json;
using KoAkademyDesktop.Core.Helpers;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Documents;

var checks = 0;
var json = StudentManagementJsonContext.Default;

var scan = JsonSerializer.Deserialize("""
    {"data":{"clusters":[{"id":"email:student@example.test","match_type":"email","match_label":"Exact Email Match",
        "match_value":"student@example.test","students":[
            {"id":21,"student_id":"000021","full_name":"Sample Student","birth_date":null,"program":null},
            {"id":55,"student_id":null,"full_name":"Other Student","email":"student@example.test","program":"BSCS"}
        ]}],"stats":{"total_clusters":1,"email_clusters":1,"identity_clusters":0,"affected_students":2}}}
    """, json.StudentDuplicatesEnvelope)!;
Check(scan.Data?.Clusters[0].Students[0].Id == "21", "Duplicate scan reads numeric primary keys");
Check(scan.Data?.Stats.AffectedStudents == 2, "Duplicate scan reads authoritative cluster counts");

var preview = JsonSerializer.Deserialize("""
    {"data":{"source_id":"21","source_name":"Sample Student","source_student_id":"000021",
       "target_id":"55","target_name":"Other Student","target_student_id":"000055",
       "records_to_transfer":{"enrollments_count":1,"documents_count":2,"holds_count":3,"status_records_count":4},
       "warnings":["Transfer blocked"],"safe_to_proceed":false}}
    """, json.DuplicateTransferPreviewEnvelope)!;
Check(preview.Data?.SafeToProceed == false, "Merge preview retains the server's blocked status");
Check(preview.Data?.RecordsToTransfer.Total == 10, "Merge preview counts documents, holds, and status records");

var curriculum = JsonSerializer.Deserialize("""
    {"data":[{"year":1,"semesters":[{"semester":2,"subjects":[
        {"id":81,"code":"CS101","title":"Programming","units":"3.5"}
    ]}]}]}
    """, json.CourseCurriculumEnvelope)!;
Check(curriculum.Data?[0].Semesters[0].Subjects[0] is { Id: "81", Units: 3.5 },
    "Target program reads numeric subject IDs and decimal units");

var undo = JsonSerializer.Deserialize("""
    {"data":{"id":"21","id_changes":[{"id":"9","old_student_id":"000020","new_student_id":"000021",
        "changed_by":"registrar@example.test","changed_at":"Dec 11, 2026","is_undone":true}]}}
    """, json.StudentDetailEnvelope)!;
Check(undo.Data?.IdChanges?[0] is { OldStudentId: "000020", IsUndone: true }, "Audit history retains reverted IDs and leading zeroes");

var hub = JsonSerializer.Deserialize("""
    {"data":{"students":[{"id":21,"student_id":"20260021","full_name":"Maria Santos","email":"maria@example.test",
        "student_type":"college","academic_year":"1st Year","course_code":"BSCS","dynamic_count":1,
        "summary":{"required_total":4,"compliant_count":3,"verified_count":2,"physical_count":1,"waived_count":0,
            "pending_review_count":1,"rejected_count":0,"missing_count":0,"dynamic_count":1,"compliance_percent":75,"is_complete":false},
        "slots":[{"key":"birth_certificate","label":"PSA Birth Certificate","short_label":"Birth Cert","description":"","accepted":".pdf",
            "required":true,"status":"pending_review","is_compliant":false,"has_file":true,"file_name":"birth.pdf",
            "preview_url":"https://campus.example.test/api/v1/admin/students/21/documents/fixed/birth_certificate/file?preview=1",
            "download_url":"https://campus.example.test/api/v1/admin/students/21/documents/fixed/birth_certificate/file",
            "file_revision":"rev1"}]}],
        "meta":{"current_page":1,"per_page":25,"total":1,"last_page":1,"has_more":false},
        "matrix_columns":[{"key":"birth_certificate","label":"PSA Birth Certificate","short_label":"Birth Cert","required":true}],
        "column_stats":[{"key":"birth_certificate","label":"PSA Birth Certificate","short_label":"Birth Cert","required":true,
            "compliant":0,"pending_review":1,"rejected":0,"missing":0,"applicable":1,"compliance_percent":0}],
        "kpis":{"total_students":1,"fully_compliant":0,"pending_review":1,"missing_required":0,"rejected_count":0}}}
    """, json.StudentDocumentsHubEnvelope)!;
Check(hub.Data?.Students.Count == 1 && hub.Data.Students[0].Id == "21", "Documents hub deserializes server matrix rows");
Check(hub.Data?.Students[0].Slots[0].PreviewUrl?.Contains("/api/v1/admin/students/21/documents/fixed/birth_certificate/file") == true,
    "Documents hub retains authenticated API file URLs");
Check(hub.Data?.Kpis.PendingReview == 1 && hub.Data.Meta.PerPage == 25, "Documents hub reads authoritative KPIs and pagination");

var sample = hub.Data!.Students[0];
var documentSlot = sample.Slots[0] with { Status = "missing" };
var missing = sample with { Slots = [documentSlot] };
var rejected = sample with { Id = "22", Slots = [documentSlot with { Status = "rejected" }] };
var optional = sample with { Id = "23", Slots = [documentSlot with { Required = false }] };
var otherDocument = sample with { Id = "24", Slots = [documentSlot with { Key = "form_138" }] };
var inconsistent = sample with { Id = "25", Slots = [documentSlot with { IsCompliant = true }] };
var verified = sample with { Id = "26", Slots = [documentSlot with { Status = "verified" }] };
var malformed = missing with { Id = "not-an-id" };
Check(DocumentReminderRecipients.ForVisibleRows(hub.Data with { Students = [sample] }, documentSlot.Key).Count == 0,
    "A document waiting for staff review does not trigger reminders");
Check(DocumentReminderRecipients.ForVisibleRows(hub.Data with { Students = [optional, otherDocument, inconsistent, malformed, verified] }, documentSlot.Key).Count == 0,
    "Optional, unrelated, compliant, malformed-ID and verified rows are excluded");
var recipients = DocumentReminderRecipients.ForVisibleRows(
    hub.Data with { Students = [missing, rejected, missing, optional, otherDocument, sample] }, documentSlot.Key.ToUpperInvariant());
Check(recipients.SequenceEqual([21, 22]), "Only distinct matching recipients on the current page are selected");
var partialFallback = hub.Data with { Students = [missing, rejected], UsesLegacyFallback = true };
Check(!DocumentReminderRecipients.SupportsReminders(partialFallback) && !DocumentReminderRecipients.SupportsReminders(null),
    "Selection reminders cannot use unverified fallback or absent results");
Check(DocumentReminderRecipients.ForVisibleRows(partialFallback, documentSlot.Key).Count == 0,
    "Legacy fallback missing/rejected statuses cannot yield column reminder recipients");
var reminderPayload = JsonSerializer.Serialize(new BulkRemindDocsRequest(recipients, documentSlot.Key), json.BulkRemindDocsRequest);
using var reminderJson = JsonDocument.Parse(reminderPayload);
Check(reminderJson.RootElement.GetProperty("student_ids").EnumerateArray().Select(x => x.GetInt32()).SequenceEqual([21, 22])
    && reminderJson.RootElement.GetProperty("document_key").GetString() == "birth_certificate",
    "The server receives explicit student primary keys and the requested document, not a cohort request");

const string server = "https://campus.example.test";
const string document = "/api/v1/admin/students/21/tor";
Check(DocumentRequestUri.Resolve(server, document)?.AbsoluteUri == $"{server}{document}", "Relative PDF link resolves against the connected server");
Check(DocumentRequestUri.Resolve(server, $"{server}{document}?preview=1")?.Query == "?preview=1", "Same-origin absolute links keep their query");
Check(DocumentRequestUri.Resolve($"{server}/koakademy", document)?.AbsolutePath == $"/koakademy{document}", "Relative PDF link preserves server base path");
Check(DocumentRequestUri.Resolve(server, "https://other.example.test/api/tor") is null, "External host is rejected");
Check(DocumentRequestUri.Resolve(server, "//other.example.test/api/tor") is null, "Protocol-relative external host is rejected");
Check(DocumentRequestUri.Resolve(server, "http://campus.example.test/api/tor") is null, "An HTTPS document cannot downgrade to HTTP");
Check(DocumentRequestUri.Resolve(server, "https://campus.example.test:8443/api/tor") is null, "A different port is a different origin");
Check(DocumentRequestUri.Resolve(server, "https://name@campus.example.test/api/tor") is null, "A document URL cannot include credentials");

// CourseOptionCatalogParser real-world grouping & curriculum year tests
var realCatalog = new List<CourseOptionDto>
{
    new("1", "ACT(2022-2023)LADDERIZED BSIT", "Associate in Computer Technology (Ladderized BSIT) Specialized in Application Development"),
    new("2", "BARTENDING NC II", "Bartending NC II"),
    new("3", "BPP-NCII", "Bread & Pastry Production NC II"),
    new("4", "BSBA (2009 - 2010)", "Bachelor of Science in Business Administration"),
    new("5", "BSBA (2015 - 2016)", "Bachelor of Science in Business Administration"),
    new("6", "BSBA (2018 - 2019) ABM", "Bachelor of Science in Business Administration"),
    new("7", "BSBA (2018 - 2019) NON-ABM", "Bachelor of Science in Business Administration"),
    new("8", "BSBA (2024 - 2025) ABM", "Bachelor of Science in Business Administration"),
    new("9", "BSBA (2024 - 2025) NON-ABM", "Bachelor of Science in Business Administration"),
    new("10", "BSHM (2018 - 2019) ABM", "Bachelor of Science in Hospitality Management"),
    new("11", "BSHM (2018 - 2019) NON-ABM", "Bachelor of Science in Hospitality Management"),
    new("12", "BSHM (2024 - 2025) ABM", "Bachelor of Science in Hospitality Management"),
    new("13", "BSHM (2024 - 2025) NON-ABM", "Bachelor of Science in Hospitality Management"),
};

var groups = CourseOptionCatalogParser.BuildGroups(realCatalog);
Check(groups.Count == 5, $"13 real courses consolidate into 5 clean program families (got {groups.Count})");

var bsba = groups.First(g => g.BaseCode == "BSBA");
Check(bsba.TotalCount == 6, "All 6 BSBA rows consolidate into one BSBA family");
Check(bsba.YearBuckets.Count == 4, "BSBA organizes into 4 descending curriculum year buckets");
Check(bsba.YearBuckets[0].YearLabel == "2024–2025" && bsba.YearBuckets[0].IsLatest, "BSBA latest curriculum year 2024–2025 sorts first");
Check(bsba.YearBuckets[0].Options.Select(o => o.Track).SequenceEqual(["ABM", "NON-ABM"]), "BSBA 2024–2025 preserves ABM and NON-ABM tracks cleanly");
Check(bsba.YearBuckets[3].YearLabel == "2009–2010" && !bsba.YearBuckets[3].IsLatest, "BSBA legacy 2009–2010 sorts last");

var act = groups.First(g => g.BaseCode == "ACT");
Check(act.CategoryKey == "associate" && act.LatestYearLabel == "2022–2023", "ACT extracts compact year without spaces and classifies as Associate");
Check(act.PrimaryOption.Track == "Ladderized BSIT", $"ACT formats track cleanly (got '{act.PrimaryOption.Track}')");
Check(act.PrimaryOption.Specialization.StartsWith("Specialized in"), "ACT separates specialization subtitle cleanly");

var tesdaOnly = CourseOptionCatalogParser.FilterForStudentType(realCatalog, "tesda");
Check(tesdaOnly.Count == 2 && tesdaOnly.All(c => c.Id is "2" or "3"), "TESDA filter isolates NC II qualifications even when curriculum_kind is null");

var collegeOnly = CourseOptionCatalogParser.FilterForStudentType(realCatalog, "college");
Check(collegeOnly.Count == 11 && collegeOnly.All(c => c.Id is not ("2" or "3")), "College filter excludes TESDA NC II qualifications");

var bestDefault = CourseOptionCatalogParser.PickBestDefaultCourse(collegeOnly);
Check(bestDefault?.Id == "8", $"Best default picks latest BSBA 2024–2025 curriculum instead of legacy 2009–2010 (got {bestDefault?.Code})");

// Regression check: null miscellaneous_fee / miscellaneous_fee_fallback from PHP API must not crash enrollment options deserialization
var optsEnv = JsonSerializer.Deserialize("""
    {"data":{"school_year":"2026 - 2027","semester":2,"courses":[{"id":"1","code":"BSBA","title":"BSBA","lec_per_unit":null,"lab_per_unit":"120.5","miscellaneous_fee":null}],
     "students":[],"pipeline_steps":[],"payment_methods":[],"billing_defaults":{"modular_fee":2400,"default_downpayment":3500,"miscellaneous_fee_fallback":null}}}
    """, EnrollmentManagementJsonContext.Default.EnrollmentOptionsEnvelope);
Check(optsEnv?.Data?.Courses?.Count == 1
    && optsEnv.Data.Courses[0].MiscellaneousFee == 0
    && optsEnv.Data.Courses[0].LecPerUnit == 0
    && optsEnv.Data.Courses[0].LabPerUnit == 120.5
    && optsEnv.Data.BillingDefaults?.MiscellaneousFeeFallback == 0,
    "EnrollmentOptionsEnvelope handles null and string numeric fee fields without throwing");

Console.WriteLine($"Passed {checks} student workflow contract checks.");

void Check(bool result, string description)
{
    if (!result) throw new InvalidOperationException(description);
    checks++;
}
