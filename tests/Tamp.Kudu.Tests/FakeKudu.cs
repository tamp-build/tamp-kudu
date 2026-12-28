using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Tamp.Kudu.Tests;

/// <summary>
/// A Kudu stand-in on a loopback socket, so that tests see the bytes the client really sends. The VFS
/// answers follow <c>Kudu.Services/Editor/VfsController.cs</c> in projectkudu/kudu (Windows) and
/// Azure-App-Service/KuduLite (Linux):
/// <list type="bullet">
///   <item>PUT of a new file: 201, whatever the headers.</item>
///   <item>PUT of an existing file: 412 without <c>If-Match</c>, 412 when no value matches, else 204.</item>
///   <item>DELETE: 404 for no file, 412 without <c>If-Match</c>, 412 (Windows) or 409 (KuduLite) when no value
///         matches, else 200.</item>
///   <item>A value matches when it is the file's ETag or <c>etag == EntityTagHeaderValue.Any</c>.</item>
/// </list>
/// <c>POST /api/command</c> "runs" <c>bash /home/&lt;file&gt;</c> by returning that file's content as the output.
/// </summary>
internal sealed class FakeKudu : IDisposable
{
    private const string MissingIfMatch = "Updating an existing resource requires an If-Match header carrying a single, strong ETag.";
    private const string EtagMismatch = "ETag does not represent the latest state of the resource.";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly bool _kuduLite;

    public FakeKudu(bool kuduLite = false)
    {
        _kuduLite = kuduLite;
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    /// <summary>Files by their vfs path, e.g. <c>site/wwwroot/x.sh</c>.</summary>
    public ConcurrentDictionary<string, string> Files { get; } = new();

    /// <summary>The header block of every request, exactly as received.</summary>
    public ConcurrentQueue<string> RawHeads { get; } = new();

    /// <summary>When set, every PUT is refused with this status and body.</summary>
    public (int Status, string Body)? RefusePut { get; set; }

    /// <summary>An HttpClient that uses .NET's real handler, with the SCM host redirected to this server.</summary>
    public HttpClient CreateHttpClient()
        => new(new Redirect(((IPEndPoint)_listener.LocalEndpoint).Port) { InnerHandler = new SocketsHttpHandler { UseProxy = false } });

    public string[] RequestLines => RawHeads.Select(h => h.Split("\r\n")[0]).ToArray();

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                using var connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                await HandleAsync(connection.GetStream());
            }
        }
        catch (Exception e) when (_stop.IsCancellationRequested && e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Dispose stops the listener.
        }
    }

    private async Task HandleAsync(NetworkStream stream)
    {
        var received = new List<byte>();
        while (!EndsWithBlankLine(received))
        {
            var one = new byte[1];
            if (await stream.ReadAsync(one, _stop.Token) == 0) return;
            received.Add(one[0]);
        }
        var head = Encoding.ASCII.GetString(received.ToArray());
        RawHeads.Enqueue(head);

        var body = new byte[int.Parse(Header(head, "Content-Length") ?? "0")];
        await stream.ReadExactlyAsync(body, _stop.Token);

        var requestLine = head.Split(' ');
        var (status, answer) = Answer(requestLine[0], requestLine[1], Header(head, "If-Match"), Encoding.UTF8.GetString(body));
        var payload = Encoding.UTF8.GetBytes(answer);
        // 204 must not carry a Content-Length.
        var length = status == 204 ? "" : $"Content-Length: {payload.Length}\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(HttpStatusCode)status}\r\n{length}Connection: close\r\n\r\n"), _stop.Token);
        await stream.WriteAsync(payload, _stop.Token);
    }

    private (int Status, string Body) Answer(string method, string path, string? ifMatch, string body)
    {
        if (method == "POST" && path == "/api/command")
        {
            var command = JsonDocument.Parse(body).RootElement.GetProperty("command").GetString()!;
            return Files.TryGetValue(command.Replace("bash /home/", ""), out var script)
                ? (200, JsonSerializer.Serialize(new { Output = script, Error = "", ExitCode = 0 }))
                : (200, JsonSerializer.Serialize(new { Output = "", Error = "No such file or directory", ExitCode = 127 }));
        }

        var file = path.Replace("/api/vfs/", "");
        var exists = Files.ContainsKey(file);
        switch (method)
        {
            case "PUT" when RefusePut is { } refusal:
                return refusal;
            case "PUT":
                if (exists && ifMatch is null) return (412, MissingIfMatch);
                if (exists && !Matches(ifMatch!)) return (412, EtagMismatch);
                Files[file] = body;
                return (exists ? 204 : 201, "");
            case "DELETE":
                if (!exists) return (404, $"'{file}' not found.");
                if (ifMatch is null) return (412, MissingIfMatch);
                if (!Matches(ifMatch)) return (_kuduLite ? 409 : 412, EtagMismatch);
                Files.TryRemove(file, out _);
                return (200, "");
            default:
                return (405, "");
        }
    }

    // Kudu's own expression, on .NET's own parser. No test sends a real ETag, so that half always fails.
    private static bool Matches(string ifMatch)
    {
        using var request = new HttpRequestMessage();
        request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        var currentEtag = new EntityTagHeaderValue("\"0123456789abcdef\"");
        return request.Headers.IfMatch.Any(etag => etag == EntityTagHeaderValue.Any || currentEtag.Equals(etag));
    }

    private static bool EndsWithBlankLine(List<byte> b)
        => b.Count >= 4 && b[^4] == '\r' && b[^3] == '\n' && b[^2] == '\r' && b[^1] == '\n';

    private static string? Header(string head, string name)
        => head.Split("\r\n").FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..].Trim();

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }

    private sealed class Redirect(int port) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri = new UriBuilder(request.RequestUri!) { Scheme = "http", Host = "127.0.0.1", Port = port }.Uri;
            return base.SendAsync(request, ct);
        }
    }
}
