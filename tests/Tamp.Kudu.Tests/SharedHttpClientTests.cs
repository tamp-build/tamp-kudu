using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tamp.Http;
using Xunit;

namespace Tamp.Kudu.Tests;

/// <summary>
/// Clients that share one <see cref="HttpClient"/> must each send to their own host with their own credential (#33).
/// With Tamp.Http before 0.3.1, the first client's host received the later clients' requests.
/// </summary>
public sealed class SharedHttpClientTests
{
    private const string ScmHost = "strata-api-dev.scm.azurewebsites.net";
    private const string SlotHost = "strata-api-dev-staging.scm.azurewebsites.net";
    private const string ArmHost = "management.azure.com";

    private static readonly string ScmAuth = Basic("made-up-scm-password");
    private static readonly string SlotAuth = Basic("made-up-slot-password");
    private const string ArmAuth = "Bearer made-up-arm-token";

    private static string Basic(string password)
        => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("$strata-api-dev:" + password));

    private static KuduClient Kudu(HttpClient http) => new("strata-api-dev",
        ApiCredential.Basic("$strata-api-dev", new Secret("pw", "made-up-scm-password")), http: http);

    private static KuduClient Slot(HttpClient http) => new("strata-api-dev",
        ApiCredential.Basic("$strata-api-dev", new Secret("slot-pw", "made-up-slot-password")), slot: "staging", http: http);

    private static ManagementClient Arm(HttpClient http) => new("sub", "rg", "strata-api-dev",
        ApiCredential.Bearer(new Secret("arm", "made-up-arm-token")), http: http);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Kudu_And_Management_Each_Reach_Their_Own_Host_With_Their_Own_Credential(bool kuduFirst)
    {
        var seen = new Recorder();
        using var http = new HttpClient(seen);
        KuduClient kudu;
        ManagementClient arm;
        if (kuduFirst) { kudu = Kudu(http); arm = Arm(http); }
        else { arm = Arm(http); kudu = Kudu(http); }

        await arm.RestartAsync();
        await kudu.Command.ExecuteAsync("ls");
        await arm.ListAppSettingsAsync();

        Assert.Equal([(ArmHost, ArmAuth), (ScmHost, ScmAuth), (ArmHost, ArmAuth)], seen.HostsAndCredentials);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_Kudu_Endpoint_Group_Stays_On_The_Client_It_Was_Called_On(bool slotFirst)
    {
        var seen = new Recorder();
        using var http = new HttpClient(seen);
        var first = slotFirst ? Slot(http) : Kudu(http);
        var second = slotFirst ? Kudu(http) : Slot(http);

        foreach (var (client, host, auth) in new[]
        {
            (first, slotFirst ? SlotHost : ScmHost, slotFirst ? SlotAuth : ScmAuth),
            (second, slotFirst ? ScmHost : SlotHost, slotFirst ? ScmAuth : SlotAuth),
        })
        {
            seen.Requests.Clear();

            // Upload, run and delete: all three on one site, or the script runs where it was not uploaded.
            await client.Command.ExecuteBashScriptAsync("migrate.sh", "#!/bin/bash");
            await client.Settings.SetAsync(new Dictionary<string, string> { ["K"] = "V" });
            await client.Settings.DeleteAsync("K");
            await client.Deployment.ListAsync();

            Assert.Equal(6, seen.Requests.Count);
            Assert.All(seen.HostsAndCredentials, r => Assert.Equal((host, auth), r));
        }
    }

    [Fact]
    public async Task A_Shared_HttpClient_Is_Not_Modified_And_Each_Request_Names_Only_Its_Own_Client()
    {
        var seen = new Recorder();
        using var http = new HttpClient(seen);
        var kudu = Kudu(http);
        var arm = Arm(http);

        await kudu.Command.ExecuteAsync("ls");
        await kudu.Vfs.ListAsync("site/wwwroot");
        await arm.RestartAsync();

        Assert.Null(http.BaseAddress);
        Assert.Empty(http.DefaultRequestHeaders);
        Assert.All(seen.Requests, r => Assert.Equal("application/json", r.Headers.Accept.ToString()));
        Assert.Equal(["Tamp.Kudu", "Tamp.Kudu", "Tamp.Kudu.Management"],
            seen.Requests.Select(r => Assert.Single(r.Headers.UserAgent).Product!.Name));
    }

    private sealed class Recorder : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public IEnumerable<(string Host, string Credential)> HostsAndCredentials
            => Requests.Select(r => (r.RequestUri!.Host, r.Headers.Authorization!.ToString()));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var path = request.RequestUri!.AbsolutePath;
            var isList = request.Method == HttpMethod.Get && (path == "/api/deployments" || path.StartsWith("/api/vfs/", StringComparison.Ordinal));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(isList ? "[]" : "{}", Encoding.UTF8, "application/json"),
            });
        }
    }
}
