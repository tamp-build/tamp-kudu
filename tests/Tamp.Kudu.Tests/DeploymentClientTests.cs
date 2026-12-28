using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tamp;
using Tamp.Http;
using Tamp.Kudu;
using Xunit;

namespace Tamp.Kudu.Tests;

public sealed class DeploymentClientTests
{
    private static ApiCredential FakeCred() => ApiCredential.Basic("u", new Secret("pw", "p"));

    [Fact]
    public async Task ZipDeploy_Stream_Sync_Posts_To_ApiZipDeploy_With_Application_Zip_Body()
    {
        var spy = new RecordingHandler { Status = HttpStatusCode.OK };
        using var k = new KuduClient("strata-api-dev", FakeCred(), http: new HttpClient(spy));
        var zip = new MemoryStream(new byte[] { 0x50, 0x4B, 0x03, 0x04 });   // PK.. zip header

        var result = await k.Deployment.ZipDeployAsync(zip, async: false);

        var req = Assert.Single(spy.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("/api/zipdeploy", req.RequestUri!.AbsolutePath);
        Assert.Empty(req.RequestUri.Query);  // no ?isAsync=true for sync mode
        Assert.Equal("application/zip", req.Content!.Headers.ContentType!.MediaType);
        Assert.True(result.IsSuccess);
        Assert.Equal("Success", result.Status);
    }

    [Fact]
    public async Task ZipDeploy_Sync_HttpError_Returns_Failed_Result()
    {
        var spy = new RecordingHandler { Status = HttpStatusCode.Conflict, ResponseBody = "deployment in progress" };
        using var k = new KuduClient("strata-api-dev", FakeCred(), http: new HttpClient(spy));
        var zip = new MemoryStream(new byte[] { 0 });

        var result = await k.Deployment.ZipDeployAsync(zip, async: false);
        Assert.False(result.IsSuccess);
        Assert.Equal("Failed", result.Status);
        Assert.Equal((int)HttpStatusCode.Conflict, result.StatusCode);
        Assert.Equal("deployment in progress", result.LogText);
    }

    // The async contract, from Kudu's source (projectkudu/kudu and Azure-App-Service/KuduLite, both on master):
    //  - DeployStatus.cs: enum { Pending, Building, Deploying, Failed, Success }, so 0..4 on the wire.
    //  - PushDeploymentController: 202 with Location /api/deployments/latest?deployer=...&time=...
    //  - DeploymentController.GetResult: 202 with the in-flight record; once it has ended, 200 with the record.
    private const string StatusPath = "/api/deployments/latest?deployer=ZipDeploy&time=2026-12-28_10-00-00Z";
    private const string Scm = "https://strata-api-dev.scm.azurewebsites.net";

    private static string Record(int status, bool complete) =>
        $$"""
        {"id":"0a1b2c3d4e5f","status":{{status}},"status_text":"","author_email":"N/A","author":"N/A","deployer":"ZipDeploy",
         "message":"Created via a push deployment","progress":"","received_time":"2026-12-28T10:00:00.1234567Z",
         "start_time":"2026-12-28T10:00:00.1234567Z","end_time":{{(complete ? "\"2026-12-28T10:01:00.1234567Z\"" : "null")}},
         "last_success_end_time":null,"complete":{{(complete ? "true" : "false")}},"active":{{(complete ? "true" : "false")}},
         "is_temp":false,"is_readonly":true,"url":"{{Scm}}/api/deployments/latest",
         "log_url":"{{Scm}}/api/deployments/latest/log","site_name":"strata-api-dev"}
        """;

    /// <summary>Kudu that accepts the zip and then gives these answers, in order, at its status URL only.</summary>
    private static ScriptedHandler Kudu(string location, params (HttpStatusCode Http, string Body)[] polls)
    {
        var remaining = new Queue<(HttpStatusCode Http, string Body)>(polls);
        return new ScriptedHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
                return accepted;
            }
            if (remaining.Count == 0) throw new InvalidOperationException("The client polled again after the last scripted answer.");
            var (http, body) = remaining.Dequeue();
            return new HttpResponseMessage(http) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
    }

    private static async Task<ZipDeployResult> DeployAsync(ScriptedHandler kudu)
    {
        using var k = new KuduClient("strata-api-dev", FakeCred(), http: new HttpClient(kudu));
        return await k.Deployment.ZipDeployAsync(new MemoryStream(new byte[] { 0 }), async: true, pollInterval: TimeSpan.FromMilliseconds(1));
    }

    [Theory]
    [InlineData(4, true, "Success")]
    [InlineData(3, false, "Failed")]
    public async Task ZipDeploy_Async_Polls_Through_Every_In_Flight_State_To_The_Final_One(int final, bool success, string label)
    {
        var kudu = Kudu(Scm + StatusPath,
            (HttpStatusCode.Accepted, Record(0, complete: false)),
            (HttpStatusCode.Accepted, Record(1, complete: false)),
            (HttpStatusCode.Accepted, Record(2, complete: false)),
            (HttpStatusCode.OK, Record(final, complete: true)));

        var result = await DeployAsync(kudu);

        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(label, result.Status);
        Assert.Equal("latest", result.DeploymentId);
        Assert.Equal(Scm + "/api/deployments/latest/log", result.LogText);
        Assert.Equal(5, kudu.Requests.Count);
        Assert.Equal("/api/zipdeploy?isAsync=true", kudu.Requests[0].RequestUri!.PathAndQuery);
        Assert.All(kudu.Requests.Skip(1), r => Assert.Equal(Scm + StatusPath, r.RequestUri!.AbsoluteUri));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ZipDeploy_Async_200_With_An_In_Flight_Status_Is_Not_Final_Even_If_Complete(int inFlight)
    {
        // KuduLite, while the deployment lock is held: 200, the finished record, only its status set back to Pending.
        var kudu = Kudu(Scm + StatusPath,
            (HttpStatusCode.OK, Record(inFlight, complete: true)),
            (HttpStatusCode.OK, Record(4, complete: true)));

        Assert.True((await DeployAsync(kudu)).IsSuccess);
        Assert.Equal(3, kudu.Requests.Count);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ZipDeploy_Async_202_Is_Never_Final(int status)
    {
        var kudu = Kudu(Scm + StatusPath,
            (HttpStatusCode.Accepted, Record(status, complete: true)),
            (HttpStatusCode.OK, Record(4, complete: true)));

        Assert.True((await DeployAsync(kudu)).IsSuccess);
        Assert.Equal(3, kudu.Requests.Count);
    }

    [Theory]
    [InlineData(StatusPath)]                                    // relative
    [InlineData("https://elsewhere.example" + StatusPath)]      // another host must not receive the credentials
    [InlineData("http://strata-api-dev.scm.azurewebsites.net" + StatusPath)]
    public async Task ZipDeploy_Async_Always_Polls_The_Scm_Host(string location)
    {
        var kudu = Kudu(location, (HttpStatusCode.OK, Record(4, complete: true)));
        Assert.True((await DeployAsync(kudu)).IsSuccess);
        Assert.Equal(Scm + StatusPath, kudu.Requests[1].RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData(0, DeployStatus.Pending)]
    [InlineData(1, DeployStatus.Building)]
    [InlineData(2, DeployStatus.Deploying)]
    [InlineData(3, DeployStatus.Failed)]
    [InlineData(4, DeployStatus.Success)]
    public async Task DeploymentEntry_Names_Kudus_Status_Numbers(int wire, DeployStatus expected)
    {
        var spy = new RecordingHandler { ResponseBody = Record(wire, complete: false) };
        using var k = new KuduClient("strata-api-dev", FakeCred(), http: new HttpClient(spy));
        var entry = await k.Deployment.GetStatusAsync("latest");
        Assert.Equal(wire, entry!.Status);
        Assert.Equal(expected, entry.DeployStatus);
    }

    [Fact]
    public async Task ZipDeploy_Path_Rejects_Missing_File()
    {
        using var k = new KuduClient("strata-api-dev", FakeCred(), http: new HttpClient(new RecordingHandler()));
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            k.Deployment.ZipDeployAsync("/no/such/path.zip"));
    }

    [Fact]
    public async Task ZipDeploy_Stream_Rejects_Null()
    {
        using var k = new KuduClient("strata-api-dev", FakeCred(), http: new HttpClient(new RecordingHandler()));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            k.Deployment.ZipDeployAsync((Stream)null!));
    }

    [Fact]
    public async Task GetStatusAsync_Returns_Null_On_404()
    {
        var spy = new RecordingHandler { Status = HttpStatusCode.NotFound };
        using var k = new KuduClient("strata-api-dev", FakeCred(), http: new HttpClient(spy));
        var entry = await k.Deployment.GetStatusAsync("xyz");
        Assert.Null(entry);
    }

    [Fact]
    public async Task GetStatusAsync_Parses_Successful_Response()
    {
        var spy = new RecordingHandler
        {
            ResponseBody = """{"id":"abc","status":4,"status_text":"","complete":true,"site_name":"strata-api-dev"}"""
        };
        using var k = new KuduClient("strata-api-dev", FakeCred(), http: new HttpClient(spy));
        var entry = await k.Deployment.GetStatusAsync("abc");
        Assert.NotNull(entry);
        Assert.Equal("abc", entry!.Id);
        Assert.Equal(4, entry.Status);
        Assert.Equal("", entry.StatusText);
        Assert.True(entry.Complete);
    }

    [Fact]
    public async Task ListAsync_Returns_All_Deployments()
    {
        var spy = new RecordingHandler
        {
            ResponseBody = """[{"id":"d1","status":4},{"id":"d2","status":3}]"""
        };
        using var k = new KuduClient("strata-api-dev", FakeCred(), http: new HttpClient(spy));
        var list = await k.Deployment.ListAsync();
        Assert.Equal(2, list.Count);
        Assert.Equal("d1", list[0].Id);
        Assert.Equal(3, list[1].Status);
    }

    [Fact]
    public void ExtractDeploymentIdFromLocation_Pulls_Last_Path_Segment()
    {
        Assert.Equal("abc-123",
            DeploymentClient.ExtractDeploymentIdFromLocation(new Uri("https://x.scm.azurewebsites.net/api/deployments/abc-123")));
        Assert.Equal("xyz",
            DeploymentClient.ExtractDeploymentIdFromLocation(new Uri("https://x/api/deployments/xyz/")));
        Assert.Null(DeploymentClient.ExtractDeploymentIdFromLocation(null));
    }

    // ---- helpers ----

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public string? ResponseBody { get; set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null) await request.Content.LoadIntoBufferAsync();
            Requests.Add(request);
            var resp = new HttpResponseMessage(Status);
            if (ResponseBody is not null)
            {
                resp.Content = new StringContent(ResponseBody, Encoding.UTF8, "application/json");
            }
            return resp;
        }
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _script;
        public List<HttpRequestMessage> Requests { get; } = new();
        public ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> script) => _script = script;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null) await request.Content.LoadIntoBufferAsync();
            Requests.Add(request);
            return _script(request);
        }
    }
}
