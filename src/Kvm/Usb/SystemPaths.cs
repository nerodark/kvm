namespace Kvm.Usb;

/// <summary>Filesystem locations used for hardware access; overridable for tests.</summary>
public sealed record SystemPaths
{
    public string GadgetRoot { get; init; } = "/sys/kernel/config/usb_gadget";
    public string UdcRoot { get; init; } = "/sys/class/udc";
    public string DevRoot { get; init; } = "/dev";
    public string NetRoot { get; init; } = "/sys/class/net";
    public string PlatformDevicesRoot { get; init; } = "/sys/bus/platform/devices";
    public string ProcModules { get; init; } = "/proc/modules";

    public static SystemPaths Default { get; } = new();

    public const string GadgetName = "kvm_composite";

    public string GadgetPath => Path.Combine(GadgetRoot, GadgetName);
}
