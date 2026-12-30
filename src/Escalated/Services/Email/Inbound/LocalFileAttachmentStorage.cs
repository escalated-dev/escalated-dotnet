using System.Globalization;

namespace Escalated.Services.Email.Inbound;

/// <summary>
/// Reference <see cref="IAttachmentStorage"/> for hosts without cloud
/// storage — writes to the local filesystem under a configured root.
/// Files are prefixed with a UTC timestamp (including ticks) to avoid
/// collisions between uploads with the same original filename.
///
/// <para>Host apps with durable storage needs should implement
/// <see cref="IAttachmentStorage"/> themselves and inject their
/// S3/Azure/GCS adapter into <see cref="AttachmentDownloader"/>
/// instead of using this class.</para>
/// </summary>
public class LocalFileAttachmentStorage : IAttachmentStorage
{
    public string Name => "local";

    public string Root { get; }

    /// <summary>Unknown on macOS, where it depends on the volume.</summary>
    public StringComparison? PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : OperatingSystem.IsLinux() ? StringComparison.Ordinal : null;

    public LocalFileAttachmentStorage(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("Local file storage root is required.", nameof(root));
        }
        Directory.CreateDirectory(root);
        Root = root;
    }

    public async Task<string> PutAsync(string filename, Stream content, string contentType, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var prefix = now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
            + "-" + now.Ticks.ToString(CultureInfo.InvariantCulture);
        var storedName = $"{prefix}-{filename}";
        var fullPath = Path.Combine(Root, storedName);

        try
        {
            await using var file = File.Create(fullPath);
            await content.CopyToAsync(file, ct);
        }
        catch
        {
            // Best-effort cleanup on partial write.
            try { File.Delete(fullPath); } catch { /* ignore */ }
            throw;
        }
        return fullPath;
    }

    /// <summary>Deletes a stored file. Only inside <see cref="Root"/>; any other path is left alone.</summary>
    public Task<bool> DeleteAsync(string path, CancellationToken ct = default)
    {
        var root = Path.GetFullPath(Root);
        // A drive's root, or /, ends with the separator already.
        if (!Path.EndsInDirectorySeparator(root)) root += Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(root, comparison)) return Task.FromResult(false);

        try
        {
            // Does nothing when the file is gone. No File.Exists: it also says no when it may not look.
            File.Delete(full);
        }
        catch (DirectoryNotFoundException) when (Directory.Exists(Root))
        {
            // Its folder is gone, and the file with it.
        }

        return Task.FromResult(true);
    }
}
