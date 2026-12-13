using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Security;
using KoAkademyDesktop.Services.Sync;

var tempRoot = Path.Combine(Path.GetTempPath(), $"koakademy_mirror_test_{Guid.NewGuid():N}");
var failures = 0;

void Assert(bool condition, string name, string? detail = null)
{
    if (condition)
    {
        Console.WriteLine($"PASS: {name}");
    }
    else
    {
        failures++;
        Console.Error.WriteLine($"FAIL: {name}" + (detail is null ? string.Empty : $" — {detail}"));
    }
}

try
{
    using var store = new LocalMirrorStore(tempRoot);

    // 1. Source-gen JSON deserialization + full hydrate apply
    const string fullJson = """
    {
      "data": {
        "students": {
          "upserts": [
            { "id": "10", "student_id": "2026-0192", "full_name": "Elena Marquez", "email": "elena@school.edu", "program": "BSCS", "year_level": "2nd Year", "status": "Active", "updated_at": "2026-12-13T09:00:00Z" },
            { "id": "11", "student_id": "2026-0444", "full_name": "Marco Villanueva", "email": "marco@school.edu", "program": "BSIT", "year_level": "1st Year", "status": "Active", "updated_at": "2026-12-13T09:01:00Z" }
          ],
          "deleted_ids": [],
          "has_more": false
        },
        "enrollments": {
          "upserts": [
            { "id": "50", "student_record_id": "10", "student_id": "2026-0192", "student_name": "Elena Marquez", "program": "BSCS", "year_level": 2, "school_year": "2026 - 2027", "semester": 1, "status": "Enrolled", "overall_tuition": 30000, "total_paid": 15000, "balance": 15000, "updated_at": "2026-12-13T09:02:00Z" }
          ],
          "deleted_ids": [],
          "has_more": false
        },
        "classes": {
          "upserts": [
            { "id": "201", "subject_code": "CS 301", "subject_title": "Software Engineering", "section": "BSCS-3A", "school_year": "2026 - 2027", "semester": 1, "faculty_name": "Prof. Navarro", "room_name": "Lab 204", "enrolled_count": 32, "capacity": 40, "updated_at": "2026-12-13T09:03:00Z" }
          ],
          "deleted_ids": [],
          "has_more": false
        },
        "faculty": {
          "upserts": [
            { "id": "301", "faculty_id": "FAC-100", "full_name": "Prof. Rafael Navarro", "email": "r.navarro@school.edu", "department": "CS", "position": "Instructor", "status": "active", "updated_at": "2026-12-13T09:04:00Z" }
          ],
          "deleted_ids": [],
          "has_more": false
        },
        "courses": {
          "upserts": [
            { "id": "401", "code": "BSCS", "title": "BS Computer Science", "department": "CCS", "updated_at": "2026-12-13T09:05:00Z" }
          ],
          "deleted_ids": [],
          "has_more": false
        }
      },
      "meta": {
        "mode": "full",
        "school_id": 1,
        "school_year": "2026 - 2027",
        "semester": 1,
        "next_cursor": "2026-12-13T09:05:00+00:00",
        "has_more": false,
        "counts": { "upserts": 6, "deleted": 0 }
      }
    }
    """;

    var envelope = JsonSerializer.Deserialize(fullJson, DeltaSyncJsonContext.Default.DeltaSyncEnvelope);
    Assert(envelope is not null && envelope.Data is not null, "Source-gen DeltaSyncEnvelope deserializes cleanly");

    var applied = store.ApplyDelta("srv1|1", envelope!);
    Assert(applied == 6, "Full hydrate applies all 6 records", $"got {applied}");

    var stats = store.GetStats("srv1|1");
    Assert(stats.TotalRecords == 6 && stats.StudentsCount == 2 && stats.EnrollmentsCount == 1 && stats.ClassesCount == 1 && stats.FacultyCount == 1 && stats.CoursesCount == 1,
        "Mirror stats track counts per entity");
    Assert(store.GetCursor("srv1|1") == "2026-12-13T09:05:00+00:00", "Sync cursor persisted accurately");

    // 2. Safe FTS5 prefix search with punctuation & exact code ranking
    var idHits = store.Search("srv1|1", "2026-0192");
    Assert(idHits.Count >= 2 && idHits[0].PrimaryCode == "2026-0192", "FTS5 hyphenated ID query matches and ranks exact code first");

    var specialHits = store.Search("srv1|1", "BSCS (3A) \"Software\"");
    Assert(specialHits.Any(h => h.Kind == "Class" && h.Id == "201"), "FTS5 query sanitizer safely handles quotes and parentheses");

    var prefixHits = store.Search("srv1|1", "Villa");
    Assert(prefixHits.Count == 1 && prefixHits[0].Id == "11", "FTS5 prefix search finds Marco Villanueva");

    // 3. Cross-tenant isolation (school 2 has zero records from school 1)
    var school2Hits = store.Search("srv1|2", "Elena");
    Assert(school2Hits.Count == 0, "Per-tenant SQLite files isolate school 1 from school 2");

    // 4. Incremental delta upsert + soft-delete removal
    var deltaEnv = new DeltaSyncEnvelope(
        Data: new DeltaSyncDataDto(
            Students: new DeltaSyncStudentsSliceDto(
                Upserts: [new DeltaStudentDto("12", "2026-0777", "Clara Santos", "clara@school.edu", null, null, "BSA", "BS Accountancy", "3rd Year", "Active", "2026-12-13T09:10:00Z")],
                DeletedIds: ["11"],
                HasMore: false)),
        Meta: new DeltaSyncMetaDto("delta", 1, "2026 - 2027", 1, "2026-12-13T09:05:00+00:00", "2026-12-13T09:10:00+00:00", false, new DeltaSyncCountsDto(1, 1)));

    store.ApplyDelta("srv1|1", deltaEnv);
    Assert(store.Search("srv1|1", "Villanueva").Count == 0, "Delta deleted_ids removed from mirror and FTS5 index");
    Assert(store.Search("srv1|1", "Clara").Any(h => h.Id == "12"), "Delta upserts immediately searchable in FTS5");
    Assert(store.GetCursor("srv1|1") == "2026-12-13T09:10:00+00:00", "Delta advances persisted cursor");

    // 5. Performance check: bulk upsert 2,000 students + FTS5 query
    var bulkRows = Enumerable.Range(1, 2000).Select(i => new MirrorRecordRow(
        Kind: "Student",
        Id: $"bulk-{i}",
        PrimaryCode: $"2026-{i:D4}",
        Title: $"Student Record {i} Dela Cruz",
        Subtitle: "BSCS · 2nd Year · Active",
        Keywords: $"2026-{i:D4} student{i}@school.edu BSCS",
        NavigationHint: $"2026-{i:D4}",
        Status: "Active",
        Balance: 0,
        UpdatedAtUtc: DateTimeOffset.UtcNow)).ToList();

    var swWrite = Stopwatch.StartNew();
    store.UpsertRecords("srv1|perf", bulkRows);
    swWrite.Stop();

    var swSearch = Stopwatch.StartNew();
    var perfHits = store.Search("srv1|perf", "2026-1987");
    swSearch.Stop();

    Assert(perfHits.Count == 1 && perfHits[0].Id == "bulk-1987", "2,000-row FTS5 search finds exact student");
    Assert(swSearch.ElapsedMilliseconds < 50, $"2,000-row FTS5 search is sub-50ms ({swSearch.ElapsedMilliseconds}ms; 2k upsert took {swWrite.ElapsedMilliseconds}ms)");

    // 6. ConditionalGetEtagHandler + DesktopEtagCache verification
    var etagCache = new DesktopEtagCache();
    var mockInner = new MockEtagServerHandler();
    var handler = new ConditionalGetEtagHandler(etagCache) { InnerHandler = mockInner };
    using var client = new HttpClient(handler);

    // First call -> 200 OK + stores ETag
    using var req1 = new HttpRequestMessage(HttpMethod.Get, "https://vps.example/api/v1/admin/students/options");
    req1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "token-a");
    req1.Headers.Add("X-KoAkademy-School", "1");
    using var resp1 = await client.SendAsync(req1);
    var body1 = await resp1.Content.ReadAsStringAsync();
    Assert(resp1.StatusCode == HttpStatusCode.OK && body1.Contains("school-1-v1"), "Initial ETag GET returns 200 and caches payload");

    // Second call with same token+school -> sends If-None-Match -> server returns 304 -> client transparently replays 200
    using var req2 = new HttpRequestMessage(HttpMethod.Get, "https://vps.example/api/v1/admin/students/options");
    req2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "token-a");
    req2.Headers.Add("X-KoAkademy-School", "1");
    using var resp2 = await client.SendAsync(req2);
    var body2 = await resp2.Content.ReadAsStringAsync();
    var hitHeader = resp2.Headers.TryGetValues("X-KoAkademy-Cache", out var hv) ? hv.FirstOrDefault() : null;
    Assert(resp2.StatusCode == HttpStatusCode.OK && body2 == body1 && hitHeader == "HIT-304" && mockInner.NotModifiedCount == 1,
        "Second GET replays cached JSON transparently on 304 Not Modified");

    // Third call for school 2 -> must NOT send school 1's ETag or leak school 1's body
    using var req3 = new HttpRequestMessage(HttpMethod.Get, "https://vps.example/api/v1/admin/students/options");
    req3.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "token-a");
    req3.Headers.Add("X-KoAkademy-School", "2");
    using var resp3 = await client.SendAsync(req3);
    var body3 = await resp3.Content.ReadAsStringAsync();
    Assert(resp3.StatusCode == HttpStatusCode.OK && body3.Contains("school-2-v1") && !resp3.Headers.Contains("X-KoAkademy-Cache"),
        "ETag cache strictly isolates different X-KoAkademy-School headers");
}
finally
{
    try { Directory.Delete(tempRoot, recursive: true); } catch { }
}

if (failures > 0)
{
    Console.Error.WriteLine($"FAILED {failures} test(s).");
    Environment.Exit(1);
}

Console.WriteLine("ALL LocalMirrorSync & ETag tests passed.");

sealed class MockEtagServerHandler : HttpMessageHandler
{
    public int NotModifiedCount { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var school = request.Headers.TryGetValues("X-KoAkademy-School", out var vals) ? vals.FirstOrDefault() ?? "0" : "0";
        var currentTag = $"\"etag-school-{school}-v1\"";

        if (request.Headers.IfNoneMatch.Any(t => string.Equals(t.ToString(), currentTag, StringComparison.Ordinal)))
        {
            NotModifiedCount++;
            var notMod = new HttpResponseMessage(HttpStatusCode.NotModified);
            notMod.Headers.ETag = EntityTagHeaderValue.Parse(currentTag);
            return Task.FromResult(notMod);
        }

        var ok = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"{{\"data\":\"school-{school}-v1\"}}", Encoding.UTF8, "application/json"),
        };
        ok.Headers.ETag = EntityTagHeaderValue.Parse(currentTag);
        return Task.FromResult(ok);
    }
}
