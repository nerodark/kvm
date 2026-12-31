using Kvm.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Kvm.Usb;

public sealed record MassStorageStatus(bool Exists, bool Attached, string? File, bool? Ro, bool Configured, string? SelectedImage);

/// <summary>Disk image library and selection (port of mass_storage_manager.cr).</summary>
public sealed class MassStorageManager(string imagesDirectory, string gadgetPath)
{
    private static readonly ILogger Log = KvmLog.For("MassStorageManager");
    private readonly Lock _lock = new();
    private string? _selectedImage;

    public string ImagesDirectory => imagesDirectory;

    public string? SelectedImage
    {
        get
        {
            lock (_lock)
            {
                return _selectedImage;
            }
        }
    }

    /// <summary>Lists image files, skipping hidden ones (Crystal's glob did too; uploads are staged as dotfiles).</summary>
    public List<string> AvailableImages() =>
        Directory.Exists(imagesDirectory)
            ? Directory.GetFiles(imagesDirectory)
                .Where(f => !Path.GetFileName(f).StartsWith('.'))
                .Order(StringComparer.Ordinal)
                .ToList()
            : [];

    /// <summary>Rejects names that would escape the images directory.</summary>
    public static bool IsSafeFileName(string filename) =>
        !string.IsNullOrWhiteSpace(filename) &&
        filename != "." && filename != ".." &&
        filename.IndexOfAny(['/', '\\', '\0']) < 0;

    public OpResult DeleteImage(string filename)
    {
        if (!IsSafeFileName(filename))
        {
            return OpResult.Fail("Image not found");
        }

        var fullPath = Path.Combine(imagesDirectory, filename);
        Log.LogInformation("Attempting to delete image: {Path}", fullPath);
        if (!File.Exists(fullPath))
        {
            return OpResult.Fail("Image not found");
        }

        if (SelectedImage is { } selected && Path.GetFileName(selected) == filename)
        {
            return OpResult.Fail("Cannot delete selected image");
        }

        try
        {
            File.Delete(fullPath);
            Log.LogInformation("Successfully deleted image: {Path}", fullPath);
            return OpResult.Ok("Image deleted successfully");
        }
        catch (Exception ex)
        {
            Log.LogError("Failed to delete image {Path}: {Message}", fullPath, ex.Message);
            return OpResult.Fail($"Failed to delete image: {ex.Message}");
        }
    }

    /// <summary>Selects an image to expose (null detaches). Returns (success, message-or-null, selected).</summary>
    public (bool Success, string? Message, string? Selected) SelectImage(string? imagePath)
    {
        Log.LogInformation("select_image called with: {Path}", imagePath ?? "nil");
        if (imagePath is not null && !File.Exists(imagePath))
        {
            return (false, "Image does not exist", null);
        }

        lock (_lock)
        {
            _selectedImage = imagePath;
        }

        Log.LogInformation("{Message}", imagePath is not null ? $"Selected disk image: {imagePath}" : "Detached disk image");
        return (true, null, imagePath);
    }

    /// <summary>Reads the LUN configuration from configfs rather than relying on internal state.</summary>
    public MassStorageStatus ActualStatus()
    {
        var b = Path.Combine(gadgetPath, "functions", "mass_storage.0");
        var exists = Directory.Exists(b);
        string? file = null;
        bool? ro = null;
        var attached = false;
        if (exists)
        {
            var fileFile = Path.Combine(b, "lun.0", "file");
            var roFile = Path.Combine(b, "lun.0", "ro");
            if (File.Exists(fileFile))
            {
                file = File.ReadAllText(fileFile).Trim();
                attached = file.Length > 0;
            }

            if (File.Exists(roFile))
            {
                ro = File.ReadAllText(roFile).Trim() == "1";
            }
        }

        var selected = SelectedImage;
        return new MassStorageStatus(exists, attached, file, ro, selected is not null, selected);
    }

    public void Cleanup()
    {
        lock (_lock)
        {
            _selectedImage = null;
        }
    }
}
