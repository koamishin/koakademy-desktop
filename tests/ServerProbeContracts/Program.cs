using System.Net;
using KoAkademyDesktop.Services.Api;

var checks = 0;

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

Console.WriteLine($"Passed {checks} server probe contract checks.");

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
