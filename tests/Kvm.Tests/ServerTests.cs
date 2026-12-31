using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Kvm;
using Kvm.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kvm.Tests;

public sealed class ServerTests : IAsyncLifetime
{
    private readonly ManagerFixture _fx = new(settings: new KvmSettings { DisableEthernet = true });
    private WebApplication? _app;

    private TestServer Server => (TestServer)_app!.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>();

    private async Task StartAsync(string? user = null, string? password = null, KvmManager? manager = null)
    {
        _app = KvmServer.Build(manager ?? _fx.Manager, new ServerOptions { User = user, Password = password, LogLevel = LogLevel.None },
            builder => builder.WebHost.UseTestServer());
        await _app.StartAsync();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        _fx.Dispose();
    }

    [Fact]
    public async Task ServesHealthStatusAndTemplatesWithCors()
    {
        await StartAsync();
        var client = Server.CreateClient();

        var health = await client.GetAsync("/health");
        Assert.Equal("OK", await health.Content.ReadAsStringAsync());
        Assert.Equal("*", health.Headers.GetValues("Access-Control-Allow-Origin").Single());

        var status = JsonNode.Parse(await client.GetStringAsync("/api/status"))!;
        Assert.NotNull(status["video"]);

        var index = await client.GetAsync("/");
        Assert.Equal("text/html", index.Content.Headers.ContentType!.MediaType);
        Assert.Contains("/common.js", await index.Content.ReadAsStringAsync());
        Assert.Contains("mobile.js", await client.GetStringAsync("/mobile"));
    }

    [Theory]
    [InlineData("/style.css", "text/css")]
    [InlineData("/common.js", "text/javascript")]
    [InlineData("/mobile/mobile.css", "text/css")]
    [InlineData("/manifest.json", "application/json")]
    [InlineData("/favicon.ico", "image/x-icon")]
    public async Task ServesEmbeddedAssets(string path, string mediaType)
    {
        await StartAsync();

        var response = await Server.CreateClient().GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mediaType, response.Content.Headers.ContentType!.MediaType);
        Assert.NotEmpty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task UnknownPathsReturn404()
    {
        await StartAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await Server.CreateClient().GetAsync("/nope.js")).StatusCode);
    }

    [Fact]
    public async Task BasicAuthProtectsEverything()
    {
        await StartAsync("admin", "secret");
        var client = Server.CreateClient();

        var denied = await client.GetAsync("/style.css");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal("Basic realm=\"Login Required\"", denied.Headers.WwwAuthenticate.Single().ToString());

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String("admin:wrong"u8.ToArray()));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/health")).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String("admin:secret"u8.ToArray()));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task VideoStreamIs503WhenNotRunning()
    {
        await StartAsync();

        var response = await Server.CreateClient().GetAsync("/video.mjpg");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Stream not available", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task VideoStreamUsesMultipartMjpeg()
    {
        var device = Path.GetTempFileName();
        try
        {
            using var fx = new ManagerFixture(videoDevice: device);
            await StartAsync(manager: fx.Manager);

            var response = await Server.CreateClient().GetAsync("/video.mjpg");
            var body = Encoding.ASCII.GetString(await response.Content.ReadAsByteArrayAsync());

            Assert.Equal("multipart/x-mixed-replace; boundary=mjpegboundary", response.Content.Headers.ContentType!.ToString());
            Assert.StartsWith("--mjpegboundary\r\nContent-Type: image/jpeg\r\nContent-Length: 1200\r\n\r\n", body);
        }
        finally
        {
            File.Delete(device);
        }
    }

    [Theory]
    [InlineData("""{"quality":"jpeg:70"}""", true, "Video quality set")]
    [InlineData("""{"quality":""}""", false, "No quality specified")]
    [InlineData("""{"quality":"999x999"}""", false, "Unsupported quality")]
    [InlineData("""{"quality":"jpeg:0"}""", false, "Failed to set video quality")]
    public async Task SetsVideoQuality(string body, bool success, string message)
    {
        await StartAsync();

        var response = await Server.CreateClient().PostAsync("/api/video/quality", new StringContent(body));
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

        Assert.Equal((success, message), ((bool)json["success"]!, (string)json["message"]!));
    }

    [Fact]
    public async Task InvalidQualityBodyIsReported()
    {
        await StartAsync();

        var json = JsonNode.Parse(await (await Server.CreateClient().PostAsync("/api/video/quality", new StringContent("{"))).Content.ReadAsStringAsync())!;

        Assert.StartsWith("Invalid request:", (string)json["message"]!);
    }

    [Fact]
    public async Task EthernetEndpointsAreForbiddenWhenDisabled()
    {
        await StartAsync();

        var response = await Server.CreateClient().PostAsync("/api/ethernet/enable", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("""{"success":false,"message":"Ethernet is disabled"}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task StorageEndpointsAreForbiddenWhenDisabled()
    {
        using var fx = new ManagerFixture(settings: new KvmSettings { DisableMassStorage = true });
        await StartAsync(manager: fx.Manager);

        var response = await Server.CreateClient().GetAsync("/api/storage/images");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task UploadsSelectsAndDeletesImages()
    {
        await StartAsync();
        var client = Server.CreateClient();

        var form = new MultipartFormDataContent { { new ByteArrayContent(new byte[512]), "file", "test disk.iso" } };
        var upload = JsonNode.Parse(await (await client.PostAsync("/api/storage/upload", form)).Content.ReadAsStringAsync())!;
        Assert.Equal("test_disk.img", (string?)upload["filename"]);

        var select = JsonNode.Parse(await (await client.PostAsync("/api/storage/select", new StringContent("""{"image":"test_disk.img"}"""))).Content.ReadAsStringAsync())!;
        Assert.True((bool)select["success"]!);
        Assert.Equal(2, _fx.Gadget.SetupCalls);
        Assert.True(_fx.Gadget.LastSetup.MassStorage);

        var list = JsonNode.Parse(await client.GetStringAsync("/api/storage/images"))!;
        Assert.Equal("test_disk.img", (string?)list["selected"]);
        Assert.Equal(["test_disk.img"], list["images"]!.AsArray().Select(n => (string?)n));

        var blocked = await client.DeleteAsync("/api/storage/images/test_disk.img");
        Assert.Equal(HttpStatusCode.InternalServerError, blocked.StatusCode);

        await client.PostAsync("/api/storage/select", new StringContent("""{"image":null}"""));
        var deleted = await client.DeleteAsync("/api/storage/images/test_disk.img");
        Assert.Equal("""{"success":true,"message":"Image deleted successfully"}""", await deleted.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task UploadWithoutFileIs400()
    {
        await StartAsync();

        var response = await Server.CreateClient().PostAsync("/api/storage/upload", new StringContent("x"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GzipUploadsAreDecompressed()
    {
        await StartAsync();
        var raw = Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray();
        var compressed = new MemoryStream();
        await using (var gzip = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            await gzip.WriteAsync(raw);
        }

        var form = new MultipartFormDataContent { { new ByteArrayContent(compressed.ToArray()), "file", "image.gz" } };
        var response = await Server.CreateClient().PostAsync("/api/storage/upload", form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(raw, await File.ReadAllBytesAsync(Path.Combine(_fx.Manager.MassStorage!.ImagesDirectory, "image.img")));
    }

    [Fact]
    public async Task WebSocketSendsInitialStateAndAnswersPing()
    {
        await StartAsync();
        var ws = await Server.CreateWebSocketClient().ConnectAsync(new Uri(Server.BaseAddress, "/ws/input"), CancellationToken.None);

        var first = await ReceiveAsync(ws);
        var second = await ReceiveAsync(ws);
        Assert.Equal("status", (string?)first["type"]);
        Assert.Equal("device_status", (string?)second["type"]);
        Assert.Equal("No video device available", (string?)second["video"]!["message"]);

        await ws.SendAsync("""{"type":"ping"}"""u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
        Assert.Equal("pong", (string?)(await ReceiveAsync(ws))["type"]);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
    }

    [Fact]
    public async Task WebSocketWarnsWhenMouseIsDisabled()
    {
        using var fx = new ManagerFixture(settings: new KvmSettings { DisableMouse = true });
        await StartAsync(manager: fx.Manager);
        var ws = await Server.CreateWebSocketClient().ConnectAsync(new Uri(Server.BaseAddress, "/ws/input"), CancellationToken.None);

        var first = await ReceiveAsync(ws);

        Assert.Equal("""{"type":"warning","message":"Mouse input is disabled"}""", first.ToJsonString());
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
    }

    [Fact]
    public async Task ReleaseKeysReturnsJsonResult()
    {
        await StartAsync();

        var json = await (await Server.CreateClient().PostAsync("/api/release-keys", null)).Content.ReadAsStringAsync();

        Assert.Equal("""{"success":true,"message":"Released 0 keys and 0 mouse buttons"}""", json);
    }

    private static async Task<JsonNode> ReceiveAsync(WebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await ws.ReceiveAsync(buffer, cts.Token);
        return JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, result.Count))!;
    }
}
