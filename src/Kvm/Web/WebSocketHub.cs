using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Kvm.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Kvm.Web;

/// <summary>A connected WebSocket with serialized sends (broadcasts and replies may race).</summary>
public sealed class WsClient(WebSocket socket)
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public WebSocket Socket => socket;

    public async Task SendAsync(string text, CancellationToken cancellationToken = default)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public Task SendAsync(JsonNode node, CancellationToken cancellationToken = default) => SendAsync(node.ToJsonString(), cancellationToken);
}

/// <summary>Tracks connected clients and broadcasts notifications (port of websocket_manager.cr).</summary>
public sealed class WebSocketHub
{
    private static readonly ILogger Log = KvmLog.For("websocket_manager");
    private readonly Lock _lock = new();
    private readonly List<WsClient> _clients = [];

    public int ClientCount
    {
        get
        {
            lock (_lock)
            {
                return _clients.Count;
            }
        }
    }

    public void Register(WsClient client)
    {
        lock (_lock)
        {
            _clients.Add(client);
        }

        Log.LogDebug("WebSocket registered. Total connections: {Count}", ClientCount);
    }

    public void Unregister(WsClient client)
    {
        lock (_lock)
        {
            _clients.Remove(client);
        }

        Log.LogDebug("WebSocket unregistered. Total connections: {Count}", ClientCount);
    }

    public async Task BroadcastAsync(string message)
    {
        WsClient[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _clients];
        }

        foreach (var client in snapshot)
        {
            try
            {
                await client.SendAsync(message);
            }
            catch (Exception ex)
            {
                Log.LogWarning("Failed to send message to WebSocket client: {Message}", ex.Message);
                Unregister(client);
            }
        }
    }

    public static JsonObject DeviceStatusMessage(bool available, string device, string? message = null) => new()
    {
        ["type"] = "device_status",
        ["video"] = new JsonObject
        {
            ["available"] = available,
            ["device"] = device,
            ["message"] = message ?? (available ? "Video device connected" : "Video device disconnected"),
        },
    };

    public Task SendDeviceStatusAsync(bool available, string device, string? message = null)
        => BroadcastAsync(DeviceStatusMessage(available, device, message).ToJsonString());

    public Task SendWarningAsync(string message)
        => BroadcastAsync(new JsonObject { ["type"] = "warning", ["message"] = message }.ToJsonString());

    public Task SendInfoAsync(string message)
        => BroadcastAsync(new JsonObject { ["type"] = "info", ["message"] = message }.ToJsonString());
}
