using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kvm.Infrastructure;
using Kvm;
using Microsoft.Extensions.Logging;

namespace Kvm.Web;

/// <summary>
/// Real-time keyboard/mouse input over WebSocket (port of the <c>ws "/ws/input"</c> handler).
/// Messages are JSON objects with a "type" of mouse_move, mouse_click, mouse_press, mouse_release,
/// mouse_wheel, mouse_absolute, key_press, key_usage, key_combination, text or ping.
/// </summary>
public static class InputSocketHandler
{
    private static readonly ILogger Log = KvmLog.For("input");

    public static async Task RunAsync(WebSocket socket, KvmManager manager, CancellationToken cancellationToken)
    {
        var client = new WsClient(socket);
        var wsManager = manager.WebSockets;
        Log.LogDebug("WebSocket client connected");
        wsManager.Register(client);
        try
        {
            if (manager.DisableMouse)
            {
                await client.SendAsync(new JsonObject { ["type"] = "warning", ["message"] = "Mouse input is disabled" }, cancellationToken);
            }

            await client.SendAsync(new JsonObject { ["type"] = "status", ["data"] = manager.Status() }, cancellationToken);
            var present = manager.VideoDevicePresent();
            await client.SendAsync(
                WebSocketHub.DeviceStatusMessage(present, manager.VideoDevice, present ? "Video device connected" : "No video device available"),
                cancellationToken);

            var buffer = new byte[16 * 1024];
            using var message = new MemoryStream();
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    break;
                }

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                    foreach (var reply in HandleMessage(text, manager))
                    {
                        await client.SendAsync(reply, cancellationToken);
                    }
                }

                message.SetLength(0);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // Client went away.
        }
        finally
        {
            Log.LogDebug("WebSocket client disconnected");
            wsManager.Unregister(client);
            try
            {
                var result = manager.ReleaseAllKeys();
                Log.LogInformation("Cleanup on disconnect: {Message}", result.Message);
            }
            catch (Exception ex)
            {
                Log.LogError("Failed to cleanup stuck keys on disconnect: {Message}", ex.Message);
            }
        }
    }

    private static JsonObject Error(string message) => new() { ["type"] = "error", ["message"] = message };

    private static IEnumerable<JsonObject> ResultReplies(OpResult result) => result.Success ? [] : [Error(result.Message)];

    /// <summary>Processes one message and returns the replies to send back (protocol identical to the Crystal server).</summary>
    public static IReadOnlyList<JsonObject> HandleMessage(string message, KvmManager manager)
    {
        Log.LogDebug("Received WebSocket message: {Message}", message);
        try
        {
            using var doc = JsonDocument.Parse(message);
            var data = doc.RootElement;
            if (data.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("Expected a JSON object");
            }

            var eventType = GetString(data, "type");
            var mouseEvent = eventType is "mouse_move" or "mouse_click" or "mouse_press" or "mouse_release" or "mouse_wheel" or "mouse_absolute";
            if (mouseEvent && manager.DisableMouse)
            {
                return [Error("Mouse input is disabled")];
            }

            switch (eventType)
            {
                case "mouse_move":
                {
                    var x = GetInt(data, "x") ?? 0;
                    var y = GetInt(data, "y") ?? 0;
                    var buttons = GetOptionalButtons(data);
                    var result = buttons.Count == 0 ? manager.SendMouseMove(x, y) : manager.SendMouseMoveWithButtons(x, y, buttons);
                    return [.. ResultReplies(result)];
                }

                case "mouse_click":
                {
                    if (GetString(data, "button") is not { } button)
                    {
                        return [];
                    }

                    var result = manager.SendMouseClick(button);
                    return [new JsonObject { ["type"] = "mouse_click_result", ["success"] = result.Success, ["button"] = button }];
                }

                case "mouse_press":
                    return GetString(data, "button") is { } press ? [.. ResultReplies(manager.SendMousePress(press))] : [];

                case "mouse_release":
                    return GetString(data, "button") is { } release ? [.. ResultReplies(manager.SendMouseRelease(release))] : [];

                case "mouse_wheel":
                {
                    var delta = GetInt(data, "delta") ?? 0;
                    return delta != 0 ? [.. ResultReplies(manager.SendMouseWheel(delta))] : [];
                }

                case "key_press":
                    return GetString(data, "key") is { } key ? [.. ResultReplies(manager.SendKeys([key]))] : [];

                case "key_usage":
                {
                    var usage = GetInt(data, "usage");
                    if (usage is >= 0 and <= 0xff)
                    {
                        var modifiers = GetStringArray(data, "modifiers") ?? [];
                        return [.. ResultReplies(manager.SendKeyUsage((byte)usage.Value, modifiers))];
                    }

                    return [Error("Invalid HID keyboard usage")];
                }

                case "key_combination":
                {
                    var modifiers = GetStringArray(data, "modifiers") ?? [];
                    var keys = GetStringArray(data, "keys") ?? [];
                    return keys.Count > 0 ? [.. ResultReplies(manager.SendKeys(keys, modifiers))] : [];
                }

                case "text":
                {
                    var text = GetString(data, "text");
                    if (!string.IsNullOrEmpty(text))
                    {
                        return [.. ResultReplies(manager.SendText(text))];
                    }

                    Log.LogWarning("No text provided in WebSocket text event");
                    return [Error("No text provided")];
                }

                case "ping":
                    return [new JsonObject { ["type"] = "pong" }];

                case "mouse_absolute":
                {
                    var x = GetInt(data, "x") ?? 0;
                    var y = GetInt(data, "y") ?? 0;
                    return [.. ResultReplies(manager.SendMouseAbsoluteMove(x, y, GetOptionalButtons(data)))];
                }

                default:
                    return [Error($"Unknown event type: {eventType}")];
            }
        }
        catch (Exception ex)
        {
            Log.LogError("WebSocket message parse error: {Message}", ex.Message);
            return [Error("Invalid message format")];
        }
    }

    // The helpers below mimic Crystal's JSON::Any accessors: a missing key yields null, while a
    // present value of the wrong type (including JSON null) raises, producing "Invalid message format".

    private static string? GetString(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : throw new FormatException($"{name} is not a string")
            : null;

    private static int? GetInt(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i) ? i : throw new FormatException($"{name} is not an integer")
            : null;

    private static List<string>? GetStringArray(JsonElement data, string name)
    {
        if (!data.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException($"{name} is not an array");
        }

        return value.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! : throw new FormatException($"{name} contains a non-string"))
            .ToList();
    }

    /// <summary>"buttons" is optional and ignored when it is not an array.</summary>
    private static List<string> GetOptionalButtons(JsonElement data) =>
        data.TryGetProperty("buttons", out var value) && value.ValueKind == JsonValueKind.Array
            ? GetStringArray(data, "buttons") ?? []
            : [];
}
