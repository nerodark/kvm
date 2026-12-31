using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Kvm.Infrastructure;
using Kvm;
using Microsoft.Extensions.Logging;

namespace Kvm.Rdp;

public sealed record RdpServerOptions
{
    public string Bind { get; init; } = "0.0.0.0";
    public int Port { get; init; } = 3389;
    public string? User { get; init; }
    public string? Password { get; init; }
    public string CertificatePath { get; init; } = "kvm-rdp.pfx";
}

/// <summary>Accepts RDP clients (e.g. mstsc) and serves the KVM video, keyboard and mouse over RDP.</summary>
public sealed class RdpServer(KvmManager manager, RdpServerOptions options, RdpFrameHub? frames = null) : IDisposable
{
    private static readonly ILogger Log = KvmLog.For("rdp");

    private readonly CancellationTokenSource _cts = new();
    private readonly RdpFrameHub _frames = frames ?? new RdpFrameHub(manager);
    private TcpListener? _listener;
    private X509Certificate2? _certificate;

    public int Port => (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? options.Port;

    /// <summary>Starts listening; logs and returns false if the port cannot be bound.</summary>
    public bool Start()
    {
        try
        {
            _certificate = LoadOrCreateCertificate(options.CertificatePath);
            var address = options.Bind is "0.0.0.0" or "*" ? IPAddress.Any
                : IPAddress.TryParse(options.Bind, out var parsed) ? parsed
                : Dns.GetHostAddresses(options.Bind)[0];
            _listener = new TcpListener(address, options.Port);
            _listener.Start();
        }
        catch (Exception ex)
        {
            Log.LogError("RDP server could not start on {Bind}:{Port}: {Message}", options.Bind, options.Port, ex.Message);
            return false;
        }

        Log.LogInformation("🖧 RDP server listening on {Bind}:{Port} ({Security}, certificate SHA-1 {Thumbprint})", options.Bind, Port,
            options.User is not null ? "TLS + NLA" : "TLS, no authentication", _certificate.Thumbprint);
        _ = Task.Run(AcceptLoopAsync);
        return true;
    }

    private async Task AcceptLoopAsync()
    {
        var listener = _listener!;
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (SocketException ex) when (!_cts.IsCancellationRequested)
            {
                // e.g. the client reset the connection before it was accepted: keep serving the others.
                Log.LogDebug("RDP accept error: {Message}", ex.Message);
                await Task.Delay(100);
                continue;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
            {
                break;
            }

            Log.LogInformation("RDP connection from {Peer}", client.Client.RemoteEndPoint);
            var session = new RdpSession(client, manager, _frames, _certificate!, options.User, options.Password);
            _ = Task.Run(() => session.RunAsync(_cts.Token));
        }
    }

    /// <summary>Loads the TLS certificate, creating a self-signed one on first use (kept so clients can trust it).</summary>
    public static X509Certificate2 LoadOrCreateCertificate(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                return X509CertificateLoader.LoadPkcs12FromFile(path, null);
            }
            catch (CryptographicException ex)
            {
                Log.LogWarning("RDP certificate {Path} cannot be read ({Message}): using a temporary one", path, ex.Message);
                return CreateCertificate(null);
            }
        }

        return CreateCertificate(path);
    }

    private static X509Certificate2 CreateCertificate(string? path)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={Environment.MachineName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        var pfx = generated.Export(X509ContentType.Pkcs12);
        if (path is not null)
        {
            try
            {
                var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                {
                    fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // it holds the private key
                }

                using var file = new FileStream(path, fileOptions);
                file.Write(pfx);
                Log.LogInformation("Created self-signed RDP certificate {Path}", path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.LogWarning("RDP certificate could not be saved ({Message}): clients will be warned about a new one after each restart", ex.Message);
            }
        }

        // Re-import so the private key is usable by the platform TLS stack (ephemeral keys are not on Windows).
        return X509CertificateLoader.LoadPkcs12(pfx, null);
    }

    public void Stop()
    {
        _cts.Cancel();
        _listener?.Stop();
    }

    public void Dispose()
    {
        Stop();
        _frames.Dispose();
        _certificate?.Dispose();
        _cts.Dispose();
    }
}
