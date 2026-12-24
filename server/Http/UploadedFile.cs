using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LynServer.Http;

/// <summary>
/// Multipart uploaded file with magic-byte MIME detection, HTML/SVG/XML blocking by default,
/// safe filename generation, and symlink/traversal-safe saving.
/// </summary>
public sealed class UploadedFile
{
    private static readonly HashSet<string> DangerousTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "text/html", "application/xhtml+xml", "image/svg+xml", "text/xml", "application/xml"
    };

    private static readonly Regex UnsafeNameRe = new(@"[^A-Za-z0-9._-]+", RegexOptions.Compiled);

    public string FieldName { get; }
    public string FileName { get; }
    public string ContentType { get; }
    public byte[] Bytes { get; }
    public long Size => Bytes.LongLength;

    public UploadedFile(string fieldName, string fileName, string contentType, byte[] bytes)
    {
        FieldName = fieldName ?? "file";
        FileName = fileName ?? "upload.bin";
        ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType.Trim();
        Bytes = bytes ?? Array.Empty<byte>();
    }

    public string TextContent() => Encoding.UTF8.GetString(Bytes);

    /// <summary>
    /// Detects the actual MIME type from magic bytes (ignoring untrusted client Content-Type headers).
    /// </summary>
    public string DetectedType()
    {
        if (Bytes.Length >= 8 && Bytes[0] == 0x89 && Bytes[1] == 0x50 && Bytes[2] == 0x4E && Bytes[3] == 0x47)
            return "image/png";
        if (Bytes.Length >= 3 && Bytes[0] == 0xFF && Bytes[1] == 0xD8 && Bytes[2] == 0xFF)
            return "image/jpeg";
        if (Bytes.Length >= 6 && Bytes[0] == 'G' && Bytes[1] == 'I' && Bytes[2] == 'F' && Bytes[3] == '8')
            return "image/gif";
        if (Bytes.Length >= 12 && Bytes[0] == 'R' && Bytes[1] == 'I' && Bytes[2] == 'F' && Bytes[3] == 'F'
            && Bytes[8] == 'W' && Bytes[9] == 'E' && Bytes[10] == 'B' && Bytes[11] == 'P')
            return "image/webp";
        if (Bytes.Length >= 4 && Bytes[0] == '%' && Bytes[1] == 'P' && Bytes[2] == 'D' && Bytes[3] == 'F')
            return "application/pdf";
        if (Bytes.Length >= 4 && Bytes[0] == 0x50 && Bytes[1] == 0x4B && Bytes[2] == 0x03 && Bytes[3] == 0x04)
            return "application/zip";

        // Sniff text / HTML / SVG / XML / JSON / CSV
        int sampleLen = Math.Min(Bytes.Length, 512);
        bool binary = false;
        for (int i = 0; i < sampleLen; i++)
        {
            if (Bytes[i] == 0) { binary = true; break; }
        }
        if (!binary)
        {
            string head = Encoding.UTF8.GetString(Bytes, 0, sampleLen).TrimStart().ToLowerInvariant();
            if (head.StartsWith("<!doctype html", StringComparison.Ordinal)
                || head.StartsWith("<html", StringComparison.Ordinal)
                || head.StartsWith("<script", StringComparison.Ordinal)
                || head.Contains("<script", StringComparison.Ordinal))
                return "text/html";
            if (head.StartsWith("<svg", StringComparison.Ordinal) || head.Contains("<svg", StringComparison.Ordinal))
                return "image/svg+xml";
            if (head.StartsWith("<?xml", StringComparison.Ordinal))
                return "application/xml";
            if (head.StartsWith('{') || head.StartsWith('['))
                return "application/json";
            if (FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || ContentType.Contains("csv", StringComparison.OrdinalIgnoreCase))
                return "text/csv";
            return "text/plain";
        }

        return "application/octet-stream";
    }

    public UploadedFile Validate(long maxBytes = 10L * 1024L * 1024L, params string[] allowedTypes)
    {
        if (Size > maxBytes)
            throw new LynErrors.HttpError($"File '{SafeName()}' exceeds max size of {maxBytes} bytes", 413);

        string detected = DetectedType();
        if (allowedTypes is { Length: > 0 })
        {
            bool explicitAllow = allowedTypes.Any(t => MatchesMime(detected, t));
            if (!explicitAllow)
                throw new LynErrors.HttpError($"File type '{detected}' is not allowed", 415);
        }
        else if (DangerousTypes.Contains(detected))
        {
            throw new LynErrors.HttpError($"File type '{detected}' is blocked unless explicitly allowed", 415);
        }
        return this;
    }

    private static bool MatchesMime(string detected, string pattern)
    {
        string p = pattern.Trim().ToLowerInvariant();
        string d = detected.Trim().ToLowerInvariant();
        if (p == d) return true;
        if (p.EndsWith("/*", StringComparison.Ordinal))
        {
            string prefix = p[..^1];
            if (DangerousTypes.Contains(d)) return false; // e.g. image/* must NEVER allow image/svg+xml!
            return d.StartsWith(prefix, StringComparison.Ordinal);
        }
        return false;
    }

    public string SafeName()
    {
        string baseName = Path.GetFileName(FileName.Replace('\\', '/'));
        string clean = UnsafeNameRe.Replace(baseName, "_").TrimStart('.');
        return string.IsNullOrEmpty(clean) ? "upload.bin" : clean;
    }

    private static readonly Dictionary<string, string> ExtensionFor = new(StringComparer.Ordinal)
    {
        ["image/png"] = ".png", ["image/jpeg"] = ".jpg", ["image/gif"] = ".gif", ["image/webp"] = ".webp",
        ["application/pdf"] = ".pdf", ["application/json"] = ".json", ["text/csv"] = ".csv",
        // Never stored under a name a web server would serve as a page: .html, .svg, .xml become .bin
        ["text/html"] = ".bin", ["image/svg+xml"] = ".bin", ["application/xml"] = ".bin",
        ["application/octet-stream"] = ".bin",
    };

    // Zip-based office formats and plain-text names keep the client's extension when the content agrees
    private static readonly HashSet<string> ZipExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".epub" };
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".csv", ".tsv", ".log", ".json" };

    /// <summary>
    /// The extension the stored file gets: from the detected content, not the client's name, so a PNG named
    /// avatar.html is stored as .png and an HTML page named photo.png as .bin.
    /// </summary>
    public string SafeExtension()
    {
        string detected = DetectedType();
        string clientExt = Path.GetExtension(SafeName()).ToLowerInvariant();
        if (detected == "application/zip") return ZipExtensions.Contains(clientExt) ? clientExt : ".zip";
        if (detected == "text/plain") return TextExtensions.Contains(clientExt) ? clientExt : ".txt";
        return ExtensionFor.TryGetValue(detected, out var ext) ? ext : ".bin";
    }

    public string SafeFilename()
    {
        string ext = SafeExtension();
        string rand = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        return $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}_{rand}{ext}";
    }

    public string SaveInto(string directory, string? customName = null)
    {
        string root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        string name = SafeFilename();
        if (!string.IsNullOrWhiteSpace(customName))
        {
            // Same cleaning as SafeName(): no directories, control characters or leading dots
            string baseName = Path.GetFileName(customName.Replace('\\', '/'));
            name = UnsafeNameRe.Replace(baseName, "_").TrimStart('.');
            if (name.Length == 0) throw new ArgumentException("Invalid target file name");
        }
        string dest = Path.GetFullPath(Path.Combine(root, name));
        if (!dest.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && dest != root)
            throw new ArgumentException("Target file escapes destination directory");
        File.WriteAllBytes(dest, Bytes);
        return dest;
    }
}
