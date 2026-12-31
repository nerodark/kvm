using System.Collections.Frozen;
using Microsoft.AspNetCore.StaticFiles;

namespace Kvm.Web;

/// <summary>Web assets and templates embedded in the binary (replaces BakedFileSystem).</summary>
public static class EmbeddedAssets
{
    private static readonly Lazy<FrozenDictionary<string, byte[]>> Resources = new(Load);
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    private static FrozenDictionary<string, byte[]> Load()
    {
        var assembly = typeof(EmbeddedAssets).Assembly;
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            var normalized = name.Replace('\\', '/');
            if (!normalized.StartsWith("assets/", StringComparison.Ordinal) && !normalized.StartsWith("templates/", StringComparison.Ordinal))
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(name);
            if (stream is null)
            {
                continue;
            }

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            result[normalized] = ms.ToArray();
        }

        return result.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public static IEnumerable<string> Names => Resources.Value.Keys;

    /// <summary>Looks up a static asset by request path (e.g. "/style.css" → "assets/style.css").</summary>
    public static bool TryGetAsset(string requestPath, out byte[] content, out string contentType)
    {
        content = [];
        contentType = "application/octet-stream";
        if (string.IsNullOrEmpty(requestPath) || requestPath == "/" || requestPath.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (!Resources.Value.TryGetValue("assets" + requestPath, out var found))
        {
            return false;
        }

        content = found;
        if (ContentTypes.TryGetContentType(requestPath, out var type))
        {
            contentType = type;
        }

        if (contentType.StartsWith("text/", StringComparison.Ordinal) || contentType is "application/javascript" or "text/javascript" or "application/json")
        {
            contentType += "; charset=utf-8";
        }

        return true;
    }

    public static byte[] Template(string name) =>
        Resources.Value.TryGetValue($"templates/{name}", out var content)
            ? content
            : throw new FileNotFoundException($"Embedded template not found: {name}");
}
