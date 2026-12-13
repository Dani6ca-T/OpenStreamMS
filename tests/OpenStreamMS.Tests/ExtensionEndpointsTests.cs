using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using OpenStreamMS.Core.Api;
using OpenStreamMS.Services.Extensions;

namespace OpenStreamMS.Tests;

/// <summary>Subir un .zip a /api/extensions/preview/file con Kestrel de verdad (su límite de cuerpo es de 30 MB).</summary>
public class ExtensionEndpointsTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("osms-ext-ep-").FullName;
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("no network in this test");
    }

    async Task<(WebApplication App, HttpClient Client)> Start()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(new ExtensionManager(_root, new GitHubSource(new NoNetwork()), new Version(1, 6, 0)));
        var app = builder.Build();
        app.MapExtensionApi();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()), Timeout = TimeSpan.FromMinutes(2) });
    }

    static byte[] Zip(int padBytes)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("osms-extension.json").Open()))
                w.Write("""{ "id": "big", "name": "Big", "apps": [ { "name": "Big app" } ] }""");
            if (padBytes > 0)
            {
                using var s = zip.CreateEntry("data.bin", CompressionLevel.NoCompression).Open();
                s.Write(RandomNumberGenerator.GetBytes(padBytes));
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task ZipLargerThanKestrelsDefaultLimit_IsAccepted()
    {
        var (app, client) = await Start();
        await using var _ = app;
        using var __ = client;

        var zip = Zip(35 * 1024 * 1024);
        using var content = new ByteArrayContent(zip);
        content.Headers.ContentType = new("application/zip");
        var res = await client.PostAsync("/api/extensions/preview/file?name=big.zip", content);
        Assert.True(res.StatusCode == HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        var p = (await res.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("big", p["id"]!.GetValue<string>());
        Assert.Equal("big.zip", p["fileName"]!.GetValue<string>());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(zip)), p["sha256"]!.GetValue<string>());
    }

    [Fact]
    public async Task NotAZip_IsAProblemNotAServerError()
    {
        var (app, client) = await Start();
        await using var _ = app;
        using var __ = client;

        var res = await client.PostAsync("/api/extensions/preview/file?name=x.zip", new ByteArrayContent("hello"u8.ToArray()));
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.False(Directory.EnumerateDirectories(Path.Combine(_root, "_staging")).Any());
    }
}
