using System.Text.RegularExpressions;
using Kvm.Infrastructure;
using Kvm.Native;
using Microsoft.Extensions.Logging;

namespace Kvm.Usb;

public sealed record GadgetDevices(string Keyboard, string? Mouse, string? MouseAbsolute, string? Ethernet, string EthernetIfname);

public sealed record EcmStatus(bool Exists, bool Up, string? Operstate, string? Ip, int? DnsmasqPid, bool Enabled);

/// <summary>USB composite gadget control, abstracted so the KVM manager can be tested without configfs.</summary>
public interface IUsbGadget
{
    bool EcmEnabled { get; }
    string EthernetIfname { get; }
    int? DnsmasqPid { get; }
    string GadgetPath { get; }

    GadgetDevices Setup(bool enableMassStorage, string? storageFile, bool enableEcm, bool enableMouse);
    void EnableEcmInterface();
    void DisableEcmInterface();
    void CleanupAllGadgets();
    EcmStatus EcmActualStatus();
}

/// <summary>configfs-based HID keyboard + mouse + mass storage + ECM gadget (port of composite.cr).</summary>
public sealed partial class UsbCompositeGadget(SystemPaths paths) : IUsbGadget
{
    private static readonly ILogger Log = KvmLog.For("HIDComposite");

    public const string VendorId = "0x16c0";
    public const string ProductId = "0x048a";
    public const string Manufacturer = "Gadget";
    public const string Product = "KVM KVM Composite";
    public const string Serial = "fedcba9876543212";
    public const string EthernetIp = "192.168.7.1/24";
    public const string DhcpRange = "192.168.7.2,192.168.7.10,12h";

    public static readonly byte[] KeyboardReportDescriptor =
    [
        0x05, 0x01, 0x09, 0x06, 0xA1, 0x01, 0x05, 0x07, 0x19, 0xE0, 0x29, 0xE7,
        0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x08, 0x81, 0x02, 0x95, 0x01,
        0x75, 0x08, 0x81, 0x03, 0x95, 0x05, 0x75, 0x01, 0x05, 0x08, 0x19, 0x01,
        0x29, 0x05, 0x91, 0x02, 0x95, 0x01, 0x75, 0x03, 0x91, 0x03, 0x95, 0x06,
        0x75, 0x08, 0x15, 0x00, 0x25, 0x65, 0x05, 0x07, 0x19, 0x00, 0x29, 0x65,
        0x81, 0x00, 0xC0,
    ];

    public static readonly byte[] MouseReportDescriptor =
    [
        0x05, 0x01, 0x09, 0x02, 0xa1, 0x01, 0x09, 0x01, 0xa1, 0x00,
        0x05, 0x09, 0x19, 0x01, 0x29, 0x03, 0x15, 0x00, 0x25, 0x01, 0x95, 0x03, 0x75, 0x01, 0x81, 0x02,
        0x95, 0x01, 0x75, 0x05, 0x81, 0x03,
        0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x15, 0x81, 0x25, 0x7f, 0x75, 0x08, 0x95, 0x02, 0x81, 0x06,
        0x09, 0x38, 0x15, 0x81, 0x25, 0x7f, 0x75, 0x08, 0x95, 0x01, 0x81, 0x06,
        0xc0, 0xc0,
    ];

    public static readonly byte[] MouseAbsoluteReportDescriptor =
    [
        0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x09, 0x01, 0xA1, 0x00,
        0x05, 0x09, 0x19, 0x01, 0x29, 0x03, 0x15, 0x00, 0x25, 0x01, 0x95, 0x03, 0x75, 0x01, 0x81, 0x02,
        0x95, 0x01, 0x75, 0x05, 0x81, 0x03,
        0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x16, 0x00, 0x00, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x81, 0x02,
        0xC0, 0xC0,
    ];

    private readonly Lock _ecmLock = new();
    private bool _ecmEnabled;
    private int? _dnsmasqPid;

    public UsbCompositeGadget() : this(SystemPaths.Default)
    {
    }

    public bool EcmEnabled => _ecmEnabled;

    public string EthernetIfname => "usb0";

    public int? DnsmasqPid => _dnsmasqPid;

    public string GadgetPath => paths.GadgetPath;

    [GeneratedRegex(@"inet ([0-9.]+)/")]
    private static partial Regex InetRegex();

    public EcmStatus EcmActualStatus()
    {
        var netPath = Path.Combine(paths.NetRoot, EthernetIfname);
        var exists = Directory.Exists(netPath) || File.Exists(netPath);
        string? operstate = null;
        string? ip = null;
        var up = false;
        if (exists)
        {
            try
            {
                operstate = File.ReadAllText(Path.Combine(netPath, "operstate")).Trim();
                up = operstate == "up";
            }
            catch
            {
                // ignore
            }

            var output = Shell.Run("ip", "-4", "addr", "show", "dev", EthernetIfname);
            var match = InetRegex().Match(output.Output);
            if (output.Success && match.Success)
            {
                ip = match.Groups[1].Value;
            }
        }

        return new EcmStatus(exists, up, operstate, ip, _dnsmasqPid, _ecmEnabled);
    }

    /// <summary>Loads libcomposite if it is not listed in /proc/modules. Returns false when modprobe fails.</summary>
    public static bool EnsureLibcompositeLoaded(SystemPaths paths, ILogger log, bool verbose)
    {
        if (IsModuleLoaded(paths, "libcomposite"))
        {
            Write(log, verbose, "libcomposite kernel module is already loaded.");
            return true;
        }

        Write(log, verbose, "libcomposite kernel module not loaded. Attempting to load...");
        var result = Shell.Run("modprobe", "libcomposite");
        if (result.Success)
        {
            Write(log, verbose, "libcomposite module loaded successfully.");
            return true;
        }

        log.LogWarning("Failed to load libcomposite: {Output}", result.Output.Trim());
        return false;

        static void Write(ILogger log, bool verbose, string message)
        {
            if (verbose)
            {
                log.LogInformation("{Message}", message);
            }
            else
            {
                log.LogDebug("{Message}", message);
            }
        }
    }

    private static bool IsModuleLoaded(SystemPaths paths, string module)
    {
        try
        {
            return File.Exists(paths.ProcModules) &&
                   File.ReadLines(paths.ProcModules).Any(line => line.StartsWith(module + " ", StringComparison.Ordinal));
        }
        catch
        {
            return false;
        }
    }

    private static void WriteAttr(string path, string value) => File.WriteAllText(path, value);

    private static List<string> ListUdcs(SystemPaths paths) =>
        Directory.Exists(paths.UdcRoot)
            ? Directory.GetFileSystemEntries(paths.UdcRoot).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToList()
            : [];

    private static void EnsureSymlink(string target, string link)
    {
        if (!File.Exists(link) && !Directory.Exists(link) && new FileInfo(link).LinkTarget is null)
        {
            File.CreateSymbolicLink(link, target);
        }
    }

    public GadgetDevices Setup(bool enableMassStorage, string? storageFile, bool enableEcm, bool enableMouse)
    {
        Log.LogDebug("setup_usb_composite_gadget called with enable_mass_storage={Ms}, storage_file={File}, enable_ecm={Ecm}", enableMassStorage, storageFile, enableEcm);
        var b = paths.GadgetPath;
        if (!Directory.Exists(paths.GadgetRoot))
        {
            throw new IOException("USB gadget configfs not available. Ensure:\n" +
                                  "  1. Running on hardware with USB OTG support\n" +
                                  "  2. configfs is mounted: mount -t configfs none /sys/kernel/config\n" +
                                  "  3. libcomposite module is loaded: modprobe libcomposite");
        }

        EnsureLibcompositeLoaded(paths, Log, verbose: false);
        CleanupAllGadgets();
        Thread.Sleep(200);

        Directory.CreateDirectory($"{b}/strings/0x409");
        Directory.CreateDirectory($"{b}/configs/c.1/strings/0x409");
        Directory.CreateDirectory($"{b}/functions/hid.keyboard");
        if (enableMouse)
        {
            Directory.CreateDirectory($"{b}/functions/hid.mouse");
            Directory.CreateDirectory($"{b}/functions/hid.mouse_absolute");
        }

        if (enableMassStorage && storageFile is not null)
        {
            Directory.CreateDirectory($"{b}/functions/mass_storage.0");
        }

        if (enableEcm)
        {
            Directory.CreateDirectory($"{b}/functions/ecm.usb0");
            WriteAttr($"{b}/functions/ecm.usb0/dev_addr", "02:00:00:00:00:01");
            WriteAttr($"{b}/functions/ecm.usb0/host_addr", "02:00:00:00:00:02");
        }

        WriteAttr($"{b}/idVendor", VendorId);
        WriteAttr($"{b}/idProduct", ProductId);
        WriteAttr($"{b}/bcdDevice", "0x0100");
        WriteAttr($"{b}/bcdUSB", "0x0200");
        WriteAttr($"{b}/strings/0x409/serialnumber", Serial);
        WriteAttr($"{b}/strings/0x409/manufacturer", Manufacturer);
        WriteAttr($"{b}/strings/0x409/product", Product);
        WriteAttr($"{b}/configs/c.1/strings/0x409/configuration", $"Config 1 : {Product}");
        WriteAttr($"{b}/configs/c.1/MaxPower", "250");

        WriteAttr($"{b}/functions/hid.keyboard/protocol", "1");
        WriteAttr($"{b}/functions/hid.keyboard/subclass", "1");
        WriteAttr($"{b}/functions/hid.keyboard/report_length", "8");
        File.WriteAllBytes($"{b}/functions/hid.keyboard/report_desc", KeyboardReportDescriptor);

        if (enableMouse)
        {
            WriteAttr($"{b}/functions/hid.mouse/protocol", "2");
            WriteAttr($"{b}/functions/hid.mouse/subclass", "1");
            WriteAttr($"{b}/functions/hid.mouse/report_length", "4");
            File.WriteAllBytes($"{b}/functions/hid.mouse/report_desc", MouseReportDescriptor);

            WriteAttr($"{b}/functions/hid.mouse_absolute/protocol", "2");
            WriteAttr($"{b}/functions/hid.mouse_absolute/subclass", "1");
            WriteAttr($"{b}/functions/hid.mouse_absolute/report_length", "5");
            File.WriteAllBytes($"{b}/functions/hid.mouse_absolute/report_desc", MouseAbsoluteReportDescriptor);
        }

        var massStorageEnabled = enableMassStorage && storageFile is not null && ConfigureMassStorage(b, storageFile);

        EnsureSymlink($"{b}/functions/hid.keyboard", $"{b}/configs/c.1/hid.keyboard");
        if (enableMouse)
        {
            EnsureSymlink($"{b}/functions/hid.mouse", $"{b}/configs/c.1/hid.mouse");
            EnsureSymlink($"{b}/functions/hid.mouse_absolute", $"{b}/configs/c.1/hid.mouse_absolute");
        }

        if (enableEcm)
        {
            EnsureSymlink($"{b}/functions/ecm.usb0", $"{b}/configs/c.1/ecm.usb0");
        }

        if (massStorageEnabled)
        {
            EnsureSymlink($"{b}/functions/mass_storage.0", $"{b}/configs/c.1/mass_storage.0");
            Log.LogDebug("Mass storage symlink created");
        }

        var udcs = ListUdcs(paths);
        if (udcs.Count == 0)
        {
            throw new IOException("No USB Device Controller (UDC) found. Ensure USB OTG hardware is available.");
        }

        Log.LogDebug("Available UDCs for composite: {Udcs}", string.Join(", ", udcs));
        var udcFile = $"{b}/UDC";
        WriteAttr(udcFile, udcs[0]);
        Thread.Sleep(100);
        Log.LogDebug("UDC file after write: '{Udc}'", SafeRead(udcFile));

        var (keyboard, mouse, mouseAbs) = WaitForHidDevices(enableMouse);

        _ecmEnabled = false;
        _dnsmasqPid = null;
        if (enableEcm)
        {
            EnableEcmInterface();
        }

        return new GadgetDevices(
            keyboard,
            enableMouse ? mouse : null,
            enableMouse ? mouseAbs : null,
            enableEcm ? "/dev/usb0" : null,
            EthernetIfname);
    }

    private (string Keyboard, string Mouse, string MouseAbsolute) WaitForHidDevices(bool enableMouse)
    {
        var expected = enableMouse ? 3 : 1;
        for (var attempt = 0; attempt <= 10; attempt++)
        {
            Log.LogDebug("Waiting for HID devices... (attempt {Attempt})", attempt + 1);
            Thread.Sleep(300);
            var hidg = Directory.Exists(paths.DevRoot)
                ? Directory.GetFileSystemEntries(paths.DevRoot, "hidg*").Order(StringComparer.Ordinal).ToList()
                : [];
            if (hidg.Count >= expected)
            {
                var keyboard = hidg[0];
                if (enableMouse && hidg.Count >= 3)
                {
                    Log.LogDebug("Found HID devices: keyboard={Keyboard}, mouse={Mouse}, mouse_absolute={Abs}", keyboard, hidg[1], hidg[2]);
                    return (keyboard, hidg[1], hidg[2]);
                }

                Log.LogDebug("Found HID device: keyboard={Keyboard}", keyboard);
                return (keyboard, string.Empty, string.Empty);
            }

            if (attempt == 10)
            {
                throw new IOException($"Not enough HID devices created. Expected {expected}, found {hidg.Count}. Available: [{string.Join(", ", hidg)}]");
            }
        }

        throw new IOException("Not enough HID devices created.");
    }

    private bool ConfigureMassStorage(string b, string storageFile)
    {
        Log.LogDebug("Configuring mass storage function (robust sequence)...");
        if (!File.Exists(storageFile))
        {
            Log.LogError("Storage file does not exist: {File}", storageFile);
            return false;
        }

        try
        {
            var roFile = $"{b}/functions/mass_storage.0/lun.0/ro";
            var fileFile = $"{b}/functions/mass_storage.0/lun.0/file";
            var udcFile = $"{b}/UDC";
            var writable = IsWritable(storageFile);
            Log.LogDebug("Disk image writable_by_process={Writable}", writable);

            TryWrite(udcFile, "\n", "UDC unbound before mass storage config");
            TryWrite(fileFile, "\n", "Cleared LUN file before config");
            if (File.Exists(roFile))
            {
                if (!writable)
                {
                    Log.LogWarning("Disk image is not writable by the process. Setting ro=1 (read-only).");
                }

                TryWrite(roFile, writable ? "0" : "1", writable ? "Set ro=0 before config (read-write)" : "Set ro=1 before config");
            }

            WriteAttr($"{b}/functions/mass_storage.0/stall", "1");
            WriteAttr($"{b}/functions/mass_storage.0/lun.0/cdrom", "0");
            WriteAttr($"{b}/functions/mass_storage.0/lun.0/removable", "1");
            WriteAttr(fileFile, storageFile);
            Log.LogDebug("Set new LUN file: {File}", storageFile);
            Thread.Sleep(200);

            if (File.Exists(udcFile))
            {
                var udcs = ListUdcs(paths);
                if (udcs.Count > 0)
                {
                    TryWrite(udcFile, udcs[0], $"UDC rebound after mass storage config: {udcs[0]}");
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.LogError("Failed to configure mass storage: {Message}", ex.Message);
            Log.LogError("   This may happen if the storage file is in use or inaccessible");
            Log.LogError("   Mass storage will be disabled for this session");
            RemoveConfigfsTree($"{b}/functions/mass_storage.0");
            return false;
        }
    }

    private static bool IsWritable(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            return Libc.Access(path, Libc.W_OK) == 0;
        }

        return !new FileInfo(path).IsReadOnly;
    }

    private static void TryWrite(string path, string value, string successMessage)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            WriteAttr(path, value);
            Log.LogDebug("{Message}", successMessage);
            Thread.Sleep(200);
        }
        catch (Exception ex)
        {
            Log.LogDebug("Could not write {Path}: {Message}", path, ex.Message);
        }
    }

    private static string SafeRead(string path)
    {
        try
        {
            return File.ReadAllText(path).Trim();
        }
        catch
        {
            return "ERROR";
        }
    }

    public void EnableEcmInterface()
    {
        lock (_ecmLock)
        {
            if (_ecmEnabled)
            {
                return;
            }

            var found = false;
            for (var i = 0; i < 10; i++)
            {
                if (Directory.Exists(Path.Combine(paths.NetRoot, EthernetIfname)))
                {
                    found = true;
                    break;
                }

                Thread.Sleep(300);
            }

            if (!found)
            {
                Log.LogError("usb0 interface did not appear after gadget activation");
                return;
            }

            Log.LogDebug("Bringing up {Interface} and assigning IP {Ip}", EthernetIfname, EthernetIp);
            Shell.Run("ip", "link", "set", EthernetIfname, "up");
            Shell.Run("ip", "addr", "add", EthernetIp, "dev", EthernetIfname);
            try
            {
                _dnsmasqPid = Shell.Spawn("dnsmasq",
                [
                    $"--interface={EthernetIfname}",
                    "--keep-in-foreground",
                    "--bind-interfaces",
                    "--except-interface=lo",
                    $"--dhcp-range={DhcpRange}",
                    "--dhcp-authoritative",
                    "--no-resolv",
                    $"--log-facility=/var/log/dnsmasq.{EthernetIfname}.log",
                ]);
                _ecmEnabled = true;
                Log.LogDebug("Started dnsmasq for {Interface} with pid {Pid}", EthernetIfname, _dnsmasqPid);
            }
            catch (Exception ex)
            {
                Log.LogError("Failed to start dnsmasq: {Message}", ex.Message);
            }
        }
    }

    public void DisableEcmInterface()
    {
        lock (_ecmLock)
        {
            if (!_ecmEnabled)
            {
                return;
            }

            Log.LogDebug("Tearing down {Interface} and killing dnsmasq if running...", EthernetIfname);
            Shell.Run("ip", "addr", "flush", "dev", EthernetIfname);
            Shell.Run("ip", "link", "set", EthernetIfname, "down");
            if (_dnsmasqPid is { } pid)
            {
                if (OperatingSystem.IsLinux() && Libc.Kill(pid, Libc.SIGTERM) != 0)
                {
                    Log.LogError("Failed to kill dnsmasq: errno {Errno}", Libc.LastErrno);
                }
                else
                {
                    Log.LogDebug("Killed dnsmasq (pid {Pid})", pid);
                }

                _dnsmasqPid = null;
            }

            _ecmEnabled = false;
        }
    }

    public void CleanupAllGadgets()
    {
        DisableEcmInterface();
        if (!Directory.Exists(paths.GadgetRoot))
        {
            return;
        }

        try
        {
            foreach (var gadget in Directory.GetDirectories(paths.GadgetRoot))
            {
                Log.LogDebug("Found existing gadget: {Gadget}", Path.GetFileName(gadget));
                CleanupExistingGadget(gadget);
            }
        }
        catch (Exception ex)
        {
            Log.LogDebug("Error during gadget cleanup: {Message}", ex.Message);
        }
    }

    private static void CleanupExistingGadget(string b)
    {
        Log.LogDebug("Cleaning up existing gadget at {Path}", b);

        var udcFile = Path.Combine(b, "UDC");
        if (File.Exists(udcFile))
        {
            try
            {
                WriteAttr(udcFile, "\n");
                Thread.Sleep(500);
            }
            catch (Exception ex)
            {
                Log.LogDebug("Failed to clear UDC: {Message}", ex.Message);
            }
        }

        var configsDir = Path.Combine(b, "configs");
        if (Directory.Exists(configsDir))
        {
            foreach (var config in Directory.GetDirectories(configsDir))
            {
                foreach (var entry in Directory.GetFileSystemEntries(config))
                {
                    var info = new FileInfo(entry);
                    if (info.LinkTarget is not null)
                    {
                        try
                        {
                            File.Delete(entry);
                            Log.LogDebug("Removed config symlink: {Entry}", entry);
                        }
                        catch (Exception ex)
                        {
                            Log.LogDebug("Failed to remove config symlink: {Message}", ex.Message);
                        }
                    }
                }
            }
        }

        var functionsDir = Path.Combine(b, "functions");
        if (Directory.Exists(functionsDir))
        {
            foreach (var func in Directory.GetDirectories(functionsDir))
            {
                if (Path.GetFileName(func) == "mass_storage.0")
                {
                    try
                    {
                        var fileFile = Path.Combine(func, "lun.0", "file");
                        if (File.Exists(fileFile))
                        {
                            WriteAttr(fileFile, "\n");
                            Log.LogDebug("Detached mass storage LUN file: {File}", fileFile);
                            Thread.Sleep(200);
                        }

                        var roFile = Path.Combine(func, "lun.0", "ro");
                        if (File.Exists(roFile))
                        {
                            WriteAttr(roFile, "1");
                            Log.LogDebug("Set mass storage LUN to read-only before removal: {File}", roFile);
                            Thread.Sleep(200);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.LogDebug("Failed to detach mass storage LUN: {Message}", ex.Message);
                    }
                }

                RemoveConfigfsTree(func);
            }
        }

        if (Directory.Exists(configsDir))
        {
            foreach (var config in Directory.GetDirectories(configsDir))
            {
                RemoveConfigfsTree(config);
            }
        }

        RemoveConfigfsTree(b);
        Thread.Sleep(200);
        Log.LogDebug("Gadget cleanup completed");
    }

    /// <summary>
    /// Removes a configfs directory tree: symlinks are unlinked and directories rmdir'ed bottom-up.
    /// Attribute files cannot (and need not) be deleted on configfs; kernel default groups refuse
    /// rmdir and disappear with their parent, so failures are logged and ignored.
    /// </summary>
    internal static void RemoveConfigfsTree(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            foreach (var entry in Directory.GetFileSystemEntries(path))
            {
                var info = new FileInfo(entry);
                if (info.LinkTarget is not null)
                {
                    TryIgnore(() => File.Delete(entry));
                }
                else if (Directory.Exists(entry))
                {
                    RemoveConfigfsTree(entry);
                }
            }

            Directory.Delete(path, recursive: false);
            Log.LogDebug("Removed directory: {Path}", path);
        }
        catch (Exception ex)
        {
            Log.LogDebug("Failed to remove {Path}: {Message}", path, ex.Message);
        }
    }

    private static void TryIgnore(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // best effort
        }
    }
}
