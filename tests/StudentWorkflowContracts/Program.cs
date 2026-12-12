using System.Net;
using System.Text.Json;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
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

var genericWebsite = new ProbeFixture(
    (HttpStatusCode.NotFound, "{}", "application/json"),
    (HttpStatusCode.NotFound, "{}", "application/json"));
var wrongHost = await RunProbe(genericWebsite);
Check(!wrongHost.IsReachable && wrongHost.ErrorMessage?.Contains("API could not be verified") == true,
    "A generic web server with no API does not appear connected");
Check(!genericWebsite.RootRequested, "The website home page cannot substitute for a KoAkademy API");

var proxy = await RunProbe(new ProbeFixture(
    (HttpStatusCode.OK, "<html><title>Proxy Login</title></html>", "text/html"),
    (HttpStatusCode.OK, "{}", "application/json")));
Check(!proxy.IsReachable && proxy.ErrorMessage?.Contains("API could not be verified") == true,
    "HTTP 200 HTML and an empty JSON object are not KoAkademy responses");

var emptyBodies = await RunProbe(new ProbeFixture(
    (HttpStatusCode.OK, "null", "application/json"),
    (HttpStatusCode.OK, """{"data":{}}""", "application/json")));
Check(!emptyBodies.IsReachable, "Empty but syntactically valid JSON envelopes are not accepted");

var modern = await RunProbe(new ProbeFixture(
    (HttpStatusCode.OK, """{"api_version":1,"server_version":"1.36.0","institution":{"name":"Sample College"}}""", "application/json"),
    (HttpStatusCode.NotFound, """{"message":"Public website settings API is disabled","data":null}""", "application/json")));
Check(modern is { IsReachable: true, InstitutionName: "Sample College" },
    "A valid mobile config works when public settings are disabled");

var legacySettings = await RunProbe(new ProbeFixture(
    (HttpStatusCode.NotFound, "{}", "application/json"),
    (HttpStatusCode.OK, """{"data":{"school_portal_title":"Sample Campus Portal"}}""", "application/json")));
Check(legacySettings is { IsReachable: true, InstitutionName: "Sample Campus Portal" },
    "Recognizable public settings remain a fallback when mobile config is unavailable");

Console.WriteLine($"Passed {checks} student workflow and server contract checks.");

static async Task<ServerProbeResult> RunProbe(ProbeFixture fixture)
{
    using var http = new HttpClient(fixture);
    return await new KoAkademyApiClient(http).ProbeServerAsync("https://campus.example.test");
}

void Check(bool result, string description)
{
    if (!result) throw new InvalidOperationException(description);
    checks++;
}


sealed class ProbeFixture(
    (HttpStatusCode Status, string Body, string MediaType) mobile,
    (HttpStatusCode Status, string Body, string MediaType) settings) : HttpMessageHandler
{
    public bool RootRequested { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath;
        var fixture = path switch
        {
            "/api/v1/public/mobile-config" => mobile,
            "/api/v1/public/settings" => settings,
            "/" => (HttpStatusCode.OK, "<html><title>Unrelated Website</title></html>", "text/html"),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}"),
        };
        if (path == "/") RootRequested = true;
        return Task.FromResult(new HttpResponseMessage(fixture.Item1)
        {
            Content = new StringContent(fixture.Item2, System.Text.Encoding.UTF8, fixture.Item3),
        });
    }
}
