using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kvm.Infrastructure;
using Kvm;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Kvm.Web;

public sealed record ServerOptions
{
    public string Bind { get; init; } = "0.0.0.0";
    public int Port { get; init; } = 3000;
    public string? User { get; init; }
    public string? Password { get; init; }
    public LogLevel LogLevel { get; init; } = LogLevel.Information;
}

/// <summary>Builds the HTTP/WebSocket server (Kestrel replaces Kemal) with the same routes as the Crystal version.</summary>
public static class KvmServer
{
    /// <summary>
    /// For requests that last as long as the client stays: also cancelled when the server stops, which would otherwise
    /// wait for them until its shutdown timeout (30 seconds).
    /// </summary>
    private static CancellationTokenSource EndOfRequest(HttpContext ctx) => CancellationTokenSource.CreateLinkedTokenSource(
        ctx.RequestAborted, ctx.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);

    private static readonly ILogger Log = KvmLog.For("http");

    public const string AuthRealm = "Login Required";

    public static WebApplication Build(KvmManager manager, ServerOptions options, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        KvmLog.Configure(builder.Logging, options.LogLevel);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = null; // disk images can be several GB
            kestrel.AddServerHeader = false;
            if (options.Bind is "0.0.0.0" or "*")
            {
                kestrel.ListenAnyIP(options.Port);
            }
            else if (options.Bind is "localhost")
            {
                kestrel.ListenLocalhost(options.Port);
            }
            else if (IPAddress.TryParse(options.Bind, out var address))
            {
                kestrel.Listen(address, options.Port);
            }
            else
            {
                kestrel.Listen(Dns.GetHostAddresses(options.Bind)[0], options.Port);
            }
        });
        configure?.Invoke(builder);

        var app = builder.Build();
        app.UseWebSockets();
        app.Use(CorsAndAuth(options));
        app.Use(ServeEmbeddedAssets);
        MapEndpoints(app, manager);
        return app;
    }

    private static Func<HttpContext, RequestDelegate, Task> CorsAndAuth(ServerOptions options)
    {
        var authEnabled = options.User is not null && options.Password is not null;
        var expected = authEnabled ? Encoding.UTF8.GetBytes($"{options.User}:{options.Password}") : [];
        return async (context, next) =>
        {
            context.Response.Headers.AccessControlAllowOrigin = "*";
            if (authEnabled && !IsAuthorized(context.Request, expected))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = $"Basic realm=\"{AuthRealm}\"";
                await context.Response.WriteAsync("Could not verify your access level for that URL.\nYou have to login with proper credentials");
                return;
            }

            await next(context);
        };
    }

    internal static bool IsAuthorized(HttpRequest request, byte[] expected)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var decoded = Convert.FromBase64String(header["Basic ".Length..].Trim());
            return CryptographicOperations.FixedTimeEquals(decoded, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static async Task ServeEmbeddedAssets(HttpContext context, RequestDelegate next)
    {
        var method = context.Request.Method;
        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
            EmbeddedAssets.TryGetAsset(context.Request.Path.Value ?? string.Empty, out var content, out var contentType))
        {
            context.Response.ContentType = contentType;
            context.Response.ContentLength = content.Length;
            context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            if (HttpMethods.IsGet(method))
            {
                await context.Response.Body.WriteAsync(content);
            }

            return;
        }

        await next(context);
    }

    private static Task Json(HttpContext context, JsonNode node, int status = StatusCodes.Status200OK)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(node.ToJsonString());
    }

    private static JsonObject Result(bool success, string? message) => new() { ["success"] = success, ["message"] = message };

    private static JsonObject Result(OpResult result) => Result(result.Success, result.Message);

    private static async Task<JsonElement> ReadJsonBody(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(context.RequestAborted);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    private static Task Html(HttpContext context, byte[] page)
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        return context.Response.Body.WriteAsync(page).AsTask();
    }

    private static void MapEndpoints(WebApplication app, KvmManager manager)
    {
        // --- Main interface (templates rendered once: their only dynamic part is the CH9329 input count) ---
        var appPage = TemplateRenderer.Render(EmbeddedAssets.Template("app.ecr"), manager.Ch9329InputCount);
        var mobilePage = TemplateRenderer.Render(EmbeddedAssets.Template("mobile.ecr"), manager.Ch9329InputCount);
        app.MapGet("/", (HttpContext ctx) => Html(ctx, appPage));
        app.MapGet("/mobile", (HttpContext ctx) => Html(ctx, mobilePage));
        app.MapPost("/api/release-keys", (HttpContext ctx) => Json(ctx, Result(manager.ReleaseAllKeys())));

        // --- KVM input switch (sends --ch9329-kvm-input-key-sequence with "#" replaced by the slot) ---
        app.MapPost("/api/switch", async (HttpContext ctx) =>
        {
            JsonObject response;
            try
            {
                var body = await ReadJsonBody(ctx);
                int? slot = null;
                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("slot", out var s))
                {
                    slot = s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var value) ? value : throw new FormatException("slot is not an integer");
                }

                var count = manager.Ch9329InputCount;
                response = slot is { } n && n >= 1 && n <= count
                    ? Result(manager.SwitchKvmInput(n))
                    : Result(false, $"Slot must be between 1 and {count}");
            }
            catch (Exception ex)
            {
                response = Result(false, $"Invalid request: {ex.Message}");
            }

            await Json(ctx, response);
        });

        // --- Status ---
        app.MapGet("/api/status", (HttpContext ctx) =>
        {
            Log.LogDebug("/api/status called");
            return Json(ctx, manager.Status());
        });
        app.MapGet("/api/time", (HttpContext ctx) => Json(ctx, new JsonObject { ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }));
        app.MapGet("/health", (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            return ctx.Response.WriteAsync("OK");
        });

        MapVideo(app, manager);
        MapAudio(app, manager);
        MapEthernet(app, manager);
        MapStorage(app, manager);

        // --- WebSocket input ---
        app.Map("/ws/input", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            using var ending = EndOfRequest(ctx);
            await InputSocketHandler.RunAsync(socket, manager, ending.Token);
        });
    }

    private static void MapVideo(WebApplication app, KvmManager manager)
    {
        app.MapGet("/video.mjpg", async (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "multipart/x-mixed-replace; boundary=mjpegboundary";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Connection = "close";
            if (!manager.VideoRunning)
            {
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.Response.WriteAsync("Stream not available");
                return;
            }

            ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            try
            {
                using var ending = EndOfRequest(ctx);
                if (!await manager.VideoCapture.StreamToAsync(ctx.Response.Body, ending.Token) && !ctx.Response.HasStarted)
                {
                    // Capture stopped between the check above and client registration.
                    ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    ctx.Response.ContentType = "text/plain; charset=utf-8";
                    await ctx.Response.WriteAsync("Stream not available");
                }
            }
            catch (Exception ex)
            {
                Log.LogError(ex, "MJPEG streaming error");
            }
        });

        app.MapPost("/api/video/quality", async (HttpContext ctx) =>
        {
            JsonObject response;
            try
            {
                var body = await ReadJsonBody(ctx);
                string? quality = null;
                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("quality", out var q))
                {
                    quality = q.ValueKind == JsonValueKind.String ? q.GetString() : throw new FormatException("quality is not a string");
                }

                if (string.IsNullOrWhiteSpace(quality))
                {
                    response = Result(false, "No quality specified");
                }
                else if (!quality.StartsWith("jpeg:", StringComparison.Ordinal) && !quality.StartsWith("fps:", StringComparison.Ordinal) &&
                         !manager.AvailableQualities.Contains(quality))
                {
                    response = Result(false, "Unsupported quality");
                }
                else if (manager.SetVideoQuality(quality))
                {
                    response = Result(true, "Video quality set");
                    response["selected"] = manager.SelectedQuality;
                }
                else
                {
                    response = Result(false, "Failed to set video quality");
                }
            }
            catch (Exception ex)
            {
                response = Result(false, $"Invalid request: {ex.Message}");
            }

            await Json(ctx, response);
        });

        app.MapPost("/api/video/start", (HttpContext ctx) =>
        {
            var success = manager.StartVideoStream();
            return Json(ctx, Result(success, success ? "Video stream started" : "Failed to start video stream"));
        });

        app.MapPost("/api/video/stop", (HttpContext ctx) =>
        {
            manager.StopVideoStream();
            return Json(ctx, Result(true, "Video stream stopped"));
        });

        app.MapGet("/api/latency-test", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-cache";
            if (!manager.VideoRunning)
            {
                return Json(ctx, Result(false, "Video not running"));
            }

            return Json(ctx, new JsonObject
            {
                ["success"] = true,
                ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["device"] = manager.VideoDevice,
            });
        });

        app.MapPost("/api/video/redetect-device", async (HttpContext ctx) =>
        {
            var oldDevice = manager.VideoDevice;
            Log.LogInformation("Manual video device re-detection requested. Current device: {Device}", oldDevice);
            if (manager.VideoDeviceAvailable())
            {
                var available = new JsonObject
                {
                    ["success"] = true,
                    ["message"] = "Current video device is available",
                    ["device"] = oldDevice,
                    ["available"] = true,
                };
                bool force;
                try
                {
                    var body = await ReadJsonBody(ctx);
                    force = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("force", out var f) &&
                            (f.ValueKind is JsonValueKind.True or JsonValueKind.False ? f.GetBoolean() : throw new FormatException("force is not a boolean"));
                }
                catch
                {
                    await Json(ctx, available);
                    return;
                }

                if (!force)
                {
                    await Json(ctx, available);
                    return;
                }

                Log.LogInformation("Forcing video device re-detection even though current device exists");
                var success = manager.HandleVideoDeviceFailure();
                var newDevice = manager.VideoDevice;
                if (success && newDevice != oldDevice)
                {
                    await Json(ctx, new JsonObject
                    {
                        ["success"] = true,
                        ["message"] = "Successfully switched to different video device",
                        ["old_device"] = oldDevice,
                        ["new_device"] = newDevice,
                    });
                }
                else if (success)
                {
                    await Json(ctx, new JsonObject { ["success"] = true, ["message"] = "Re-detection completed, same device selected", ["device"] = oldDevice });
                }
                else
                {
                    await Json(ctx, new JsonObject { ["success"] = false, ["message"] = "Failed to find alternative video device", ["device"] = oldDevice });
                }

                return;
            }

            Log.LogWarning("Current video device {Device} is not available, attempting re-detection...", oldDevice);
            var switched = manager.HandleVideoDeviceFailure();
            var response = new JsonObject
            {
                ["success"] = switched,
                ["message"] = switched ? "Successfully switched video device" : "Failed to find alternative video device",
                ["old_device"] = oldDevice,
            };
            if (switched)
            {
                response["new_device"] = manager.VideoDevice;
            }

            await Json(ctx, response);
        });
    }

    private static void MapAudio(WebApplication app, KvmManager manager)
    {
        app.MapGet("/audio.ogg", async (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "audio/ogg";
            ctx.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            ctx.Response.Headers.Pragma = "no-cache";
            ctx.Response.Headers.Expires = "0";
            ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            using var ending = EndOfRequest(ctx);
            await manager.AudioStreamer.StreamToAsync(ctx.Response.Body, ending.Token);
        });
    }

    private static void MapEthernet(WebApplication app, KvmManager manager)
    {
        app.MapPost("/api/ethernet/enable", (HttpContext ctx) => manager.DisableEthernet
            ? Json(ctx, Result(false, "Ethernet is disabled"), StatusCodes.Status403Forbidden)
            : Json(ctx, Result(manager.EnableEcm())));

        app.MapPost("/api/ethernet/disable", (HttpContext ctx) => manager.DisableEthernet
            ? Json(ctx, Result(false, "Ethernet is disabled"), StatusCodes.Status403Forbidden)
            : Json(ctx, Result(manager.DisableEcm())));
    }

    private static void MapStorage(WebApplication app, KvmManager manager)
    {
        static Task Disabled(HttpContext ctx) => Json(ctx, Result(false, "Mass storage is disabled"), StatusCodes.Status403Forbidden);
        static Task Unavailable(HttpContext ctx) => Json(ctx, Result(false, "Mass storage manager not available"), StatusCodes.Status500InternalServerError);

        app.MapGet("/api/storage/images", (HttpContext ctx) =>
        {
            if (manager.DisableMassStorage)
            {
                return Disabled(ctx);
            }

            if (manager.MassStorage is not { } storage)
            {
                return Unavailable(ctx);
            }

            var images = new JsonArray(storage.AvailableImages().Select(img => (JsonNode?)JsonValue.Create(Path.GetFileName(img))).ToArray());
            var selected = storage.SelectedImage is { } s ? Path.GetFileName(s) : null;
            return Json(ctx, new JsonObject { ["success"] = true, ["images"] = images, ["selected"] = selected });
        });

        app.MapPost("/api/storage/select", async (HttpContext ctx) =>
        {
            if (manager.DisableMassStorage)
            {
                await Disabled(ctx);
                return;
            }

            try
            {
                var body = await ReadJsonBody(ctx);
                string? image = null;
                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("image", out var img) && img.ValueKind != JsonValueKind.Null)
                {
                    image = img.ValueKind == JsonValueKind.String ? img.GetString() : img.GetRawText();
                }

                if (string.IsNullOrWhiteSpace(image))
                {
                    image = null;
                }

                var (success, rawImage, message) = manager.EnsureDecompressedImage(image);
                if (!success)
                {
                    await Json(ctx, Result(false, message));
                    return;
                }

                if (manager.MassStorage is not { } storage)
                {
                    await Json(ctx, Result(false, "Mass storage manager not available"));
                    return;
                }

                var selection = storage.SelectImage(rawImage);
                manager.SetupHidDevices();
                await Json(ctx, selection.Success
                    ? new JsonObject { ["success"] = true, ["selected"] = selection.Selected }
                    : Result(false, selection.Message));
            }
            catch (Exception ex)
            {
                await Json(ctx, Result(false, $"Invalid request: {ex.Message}"));
            }
        });

        app.MapPost("/api/storage/upload", async (HttpContext ctx) =>
        {
            if (manager.DisableMassStorage)
            {
                await Disabled(ctx);
                return;
            }

            string? tempPath = null;
            try
            {
                var upload = await ReceiveUploadAsync(ctx, manager.MassStorage?.ImagesDirectory ?? "disk-images");
                if (upload is null)
                {
                    await Json(ctx, Result(false, "No file uploaded"), StatusCodes.Status400BadRequest);
                    return;
                }

                tempPath = upload.Value.TempPath;
                var (success, message, fileName) = manager.UploadAndDecompressImage(tempPath, upload.Value.FileName);
                if (success)
                {
                    await Json(ctx, new JsonObject { ["success"] = true, ["message"] = message, ["filename"] = fileName });
                }
                else
                {
                    await Json(ctx, Result(false, message), StatusCodes.Status500InternalServerError);
                }
            }
            catch (Exception ex)
            {
                await Json(ctx, Result(false, $"Upload failed: {ex.Message}"), StatusCodes.Status500InternalServerError);
            }
            finally
            {
                if (tempPath is not null && File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
        });

        app.MapDelete("/api/storage/images/{filename}", (HttpContext ctx) =>
        {
            if (manager.DisableMassStorage)
            {
                return Disabled(ctx);
            }

            var filename = ctx.Request.RouteValues["filename"]?.ToString();
            if (string.IsNullOrWhiteSpace(filename))
            {
                return Json(ctx, Result(false, "Filename not provided"), StatusCodes.Status400BadRequest);
            }

            if (manager.MassStorage is not { } storage)
            {
                return Unavailable(ctx);
            }

            var result = storage.DeleteImage(filename);
            return result.Success
                ? Json(ctx, Result(result))
                : Json(ctx, Result(result), StatusCodes.Status500InternalServerError);
        });
    }

    /// <summary>
    /// Streams the multipart "file" field straight to a hidden temporary file in the images directory,
    /// so multi-GB images are never buffered in memory or in a RAM-backed /tmp.
    /// </summary>
    private static async Task<(string TempPath, string FileName)?> ReceiveUploadAsync(HttpContext ctx, string imagesDirectory)
    {
        if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var mediaType) ||
            !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrEmpty(boundary))
        {
            return null;
        }

        var reader = new MultipartReader(boundary, ctx.Request.Body) { BodyLengthLimit = null };
        while (await reader.ReadNextSectionAsync(ctx.RequestAborted) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                !disposition.DispositionType.Equals("form-data") ||
                HeaderUtilities.RemoveQuotes(disposition.Name).Value != "file")
            {
                continue;
            }

            var fileName = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value;
            if (string.IsNullOrEmpty(fileName))
            {
                continue;
            }

            var dir = imagesDirectory;
            Directory.CreateDirectory(dir);
            var tempPath = Path.Combine(dir, $".upload-{Guid.NewGuid():N}.tmp");
            await using (var output = File.Create(tempPath))
            {
                await section.Body.CopyToAsync(output, ctx.RequestAborted);
            }

            return (tempPath, fileName);
        }

        return null;
    }
}
