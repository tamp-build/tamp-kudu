using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Tamp;
using Tamp.Http;
using Xunit;

namespace Tamp.Kudu.Tests;

/// <summary>VFS calls over a real socket, against a server that applies Kudu's own rules (see <see cref="FakeKudu"/>).</summary>
public sealed class VfsWireTests
{
    private const string Script = "site/wwwroot/migrate.sh";

    private static KuduClient Client(FakeKudu server)
        => new("strata-api-dev", ApiCredential.Basic("u", new Secret("pw", "p")), http: server.CreateHttpClient());

    private static string[] IfMatchLines(FakeKudu server)
        => server.RawHeads.SelectMany(h => h.Split("\r\n"))
            .Where(l => l.StartsWith("If-Match", StringComparison.OrdinalIgnoreCase)).ToArray();

    // ---- #19: If-Match on the wire ----

    [Fact]
    public async Task Upload_Writes_The_Bare_Wildcard_On_The_Wire()
    {
        using var server = new FakeKudu();
        using var k = Client(server);
        await k.Vfs.UploadTextAsync(Script, "v1");
        Assert.Equal("If-Match: *", Assert.Single(IfMatchLines(server)));
    }

    [Fact]
    public async Task Delete_Writes_The_Bare_Wildcard_On_The_Wire()
    {
        using var server = new FakeKudu();
        using var k = Client(server);
        await k.Vfs.DeleteAsync(Script);
        Assert.Equal("If-Match: *", Assert.Single(IfMatchLines(server)));
    }

    [Fact]
    public async Task Upload_Replaces_An_Existing_File()
    {
        using var server = new FakeKudu();
        server.Files[Script] = "v1";
        using var k = Client(server);
        await k.Vfs.UploadTextAsync(Script, "v2");
        Assert.Equal("v2", server.Files[Script]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_Removes_An_Existing_File(bool kuduLite)
    {
        using var server = new FakeKudu(kuduLite);
        server.Files[Script] = "v1";
        using var k = Client(server);
        Assert.True(await k.Vfs.DeleteAsync(Script));
        Assert.Empty(server.Files);
    }

    [Fact]
    public async Task ExecuteBashScript_Twice_Runs_The_New_Script_And_Leaves_Nothing_Behind()
    {
        using var server = new FakeKudu();
        using var k = Client(server);

        Assert.Equal("v1", (await k.Command.ExecuteBashScriptAsync("migrate.sh", "v1")).Output);
        Assert.Empty(server.Files);
        Assert.Equal("v2", (await k.Command.ExecuteBashScriptAsync("migrate.sh", "v2")).Output);
        Assert.Empty(server.Files);
    }

    // ---- #18: a refused upload throws ----

    [Fact]
    public async Task Upload_Without_Overwrite_Throws_412_For_An_Existing_File()
    {
        using var server = new FakeKudu();
        server.Files[Script] = "v1";
        using var k = Client(server);

        var e = await Assert.ThrowsAsync<ApiClientException>(() => k.Vfs.UploadTextAsync(Script, "v2", overwrite: false));

        Assert.Equal(HttpStatusCode.PreconditionFailed, e.StatusCode);
        Assert.Contains("requires an If-Match header", e.ResponseBody);
        Assert.Equal("v1", server.Files[Script]);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(409)]
    [InlineData(412)]
    public async Task Upload_Throws_ApiClientException_With_Kudus_Answer(int status)
    {
        using var server = new FakeKudu { RefusePut = (status, "kudu says no") };
        using var k = Client(server);

        var e = await Assert.ThrowsAsync<ApiClientException>(() => k.Vfs.UploadTextAsync(Script, "v1"));

        Assert.Equal(status, (int)e.StatusCode);
        Assert.Equal("kudu says no", e.ResponseBody);
        Assert.Equal("PUT", e.RequestMethod);
        Assert.Contains("/api/vfs/" + Script, e.RequestUri);
        Assert.Contains($"-> {status}", e.Message);
    }

    [Fact]
    public async Task Upload_Throws_ApiServerException_On_5xx()
    {
        using var server = new FakeKudu { RefusePut = (503, "down") };
        using var k = Client(server);
        var e = await Assert.ThrowsAsync<ApiServerException>(() => k.Vfs.UploadTextAsync(Script, "v1"));
        Assert.Equal("down", e.ResponseBody);
    }

    [Fact]
    public async Task Upload_Error_Body_Is_Capped()
    {
        using var server = new FakeKudu { RefusePut = (409, new string('x', 100)) };
        using var k = Client(server);
        k.MaxCapturedErrorBodyBytes = 10;
        var e = await Assert.ThrowsAsync<ApiClientException>(() => k.Vfs.UploadTextAsync(Script, "v1"));
        Assert.Equal(new string('x', 10), e.ResponseBody);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(409)]
    [InlineData(412)]
    public async Task ExecuteBashScript_Does_Not_Run_Anything_When_The_Upload_Failed(int status)
    {
        using var server = new FakeKudu { RefusePut = (status, "kudu says no") };
        server.Files[Script] = "stale script of an earlier run";
        using var k = Client(server);

        await Assert.ThrowsAsync<ApiClientException>(() => k.Command.ExecuteBashScriptAsync("migrate.sh", "v2"));

        // The PUT and nothing else: no POST /api/command, no DELETE of a file this call did not write.
        Assert.Equal($"PUT /api/vfs/{Script} HTTP/1.1", Assert.Single(server.RequestLines));
    }
}
