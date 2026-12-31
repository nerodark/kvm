using System.Reflection;
using System.Runtime.InteropServices;

namespace Kvm.Native;

/// <summary>
/// Resolves the short native library names used in <c>[LibraryImport]</c> declarations to the
/// versioned sonames shipped by Linux distributions (and DLL names on Windows for development).
/// Libraries are loaded lazily, so a missing one only fails when its feature is actually used.
/// </summary>
internal static class NativeLibraries
{
    private static readonly Dictionary<string, string[]> Candidates = new(StringComparer.Ordinal)
    {
        ["libc"] = ["libc.so.6", "libc"],
        ["asound"] = ["libasound.so.2", "libasound.so", "asound"],
        ["opus"] = ["libopus.so.0", "libopus.so", "opus", "libopus-0"],
        ["turbojpeg"] = ["libturbojpeg.so.0", "libturbojpeg.so", "turbojpeg"],
    };

    private static int _registered;

    public static void Register()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 1)
        {
            return;
        }

        NativeLibrary.SetDllImportResolver(typeof(NativeLibraries).Assembly, Resolve);
    }

    private static nint Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!Candidates.TryGetValue(libraryName, out var names))
        {
            return 0;
        }

        foreach (var name in names)
        {
            if (NativeLibrary.TryLoad(name, assembly, searchPath, out var handle))
            {
                return handle;
            }
        }

        return 0;
    }
}
