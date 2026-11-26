using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RightToolbox.Tests;

public sealed class MockLocalSend : IAsyncDisposable
{
    private WebApplication app = null!;
    private X509Certificate2 certificate = null!;
    private readonly Dictionary<string, JsonElement> files = [];
    public List<byte[]> Uploaded { get; } = [];
    public int Port { get; private set; }
    public int Preparations { get; private set; }
    public int ChecksumsVerified { get; private set; }
    public bool Reject { get; set; }

    public static async Task<MockLocalSend> StartAsync()
    {
        var peer = new MockLocalSend();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        peer.certificate = RightToolbox.Worker.TlsCertificates.Create(request);
        var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(peer.certificate)));
        peer.app = builder.Build();
        peer.app.MapPost("/api/localsend/v2/register", () => Results.Json(new { alias = "Test Receiver", version = "2.0", deviceType = "desktop" }));
        peer.app.MapPost("/api/localsend/v2/prepare-upload", async (HttpContext context) =>
        {
            peer.Preparations++;
            if (peer.Reject) return Results.StatusCode(403);
            using var metadata = await JsonDocument.ParseAsync(context.Request.Body);
            foreach (var entry in metadata.RootElement.GetProperty("files").EnumerateObject()) peer.files[entry.Name] = entry.Value.Clone();
            return Results.Json(new { sessionId = "session/with spaces", files = peer.files.Keys.ToDictionary(id => id, _ => "token/+?&") });
        });
        peer.app.MapPost("/api/localsend/v2/upload", async (HttpContext context) =>
        {
            var id = context.Request.Query["fileId"].ToString();
            if (context.Request.Query["sessionId"] != "session/with spaces" || context.Request.Query["token"] != "token/+?&" || !peer.files.TryGetValue(id, out var metadata)) return Results.StatusCode(403);
            using var buffer = new MemoryStream(); await context.Request.Body.CopyToAsync(buffer); var bytes = buffer.ToArray();
            if (metadata.GetProperty("size").GetInt64() != bytes.Length || metadata.GetProperty("sha256").GetString() != Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()) return Results.StatusCode(422);
            peer.Uploaded.Add(bytes); peer.ChecksumsVerified++; return Results.Ok();
        });
        peer.app.MapPost("/api/localsend/v2/cancel", () => Results.Ok());
        await peer.app.StartAsync();
        var addresses = peer.app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        peer.Port = new Uri(addresses.Single()).Port; return peer;
    }
    public async ValueTask DisposeAsync() { await app.StopAsync(); await app.DisposeAsync(); certificate.Dispose(); }
}
