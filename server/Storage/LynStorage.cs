using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LynServer.Auth;

namespace LynServer.Storage;

/// <summary>
/// Zero-dependency Storage: symlink-safe LocalDisk with HMAC signed temporary URLs + pure-C# AWS SigV4 S3Disk (S3 / R2 / MinIO).
/// </summary>
public static class LynStorage
{
    public interface IDisk
    {
        string Put(string key, byte[] content);
        string Put(string key, string content) => Put(key, Encoding.UTF8.GetBytes(content));
        byte[]? Get(string key);
        bool Exists(string key);
        bool Delete(string key);
    }

    private static readonly ConcurrentDictionary<string, IDisk> Disks = new(StringComparer.Ordinal);

    public static IDisk Register(string name, IDisk disk)
    {
        Disks[name] = disk;
        return disk;
    }

    public static IDisk Disk(string name = "local") =>
        Disks.TryGetValue(name, out var d) ? d : throw new InvalidOperationException($"Storage disk '{name}' not registered");

    public static void Reset() => Disks.Clear();

    public sealed class LocalDisk : IDisk
    {
        private readonly string _root;
        private readonly string _publicPrefix;

        public LocalDisk(string root, string publicPrefix = "/uploads")
        {
            _root = Path.GetFullPath(root);
            _publicPrefix = (publicPrefix ?? "/uploads").TrimEnd('/');
            Directory.CreateDirectory(_root);
        }

        private string SafePath(string key)
        {
            string clean = (key ?? "").Replace('\\', '/').TrimStart('/');
            foreach (string seg in clean.Split('/'))
                if (seg == "..") throw new ArgumentException("Path traversal not allowed");

            string full = Path.GetFullPath(Path.Combine(_root, clean.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && full != _root)
                throw new ArgumentException("Path escapes storage root");

            if (full != _root && (File.Exists(full) || Directory.Exists(full)))
            {
                var attr = File.GetAttributes(full);
                if ((attr & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("Path is a symbolic link");
            }

            string? parent = Path.GetDirectoryName(full);
            while (!string.IsNullOrEmpty(parent) && parent.Length >= _root.Length)
            {
                if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("Parent directory is a symbolic link");
                if (parent == _root) break;
                parent = Path.GetDirectoryName(parent);
            }
            return full;
        }

        public string Put(string key, string content) => Put(key, Encoding.UTF8.GetBytes(content));

        public string Put(string key, byte[] content)
        {
            string p = SafePath(key);
            string? dir = Path.GetDirectoryName(p);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(p, content);
            return key;
        }

        public byte[]? Get(string key)
        {
            string p = SafePath(key);
            return File.Exists(p) ? File.ReadAllBytes(p) : null;
        }

        public bool Exists(string key) => File.Exists(SafePath(key));

        public bool Delete(string key)
        {
            string p = SafePath(key);
            if (!File.Exists(p)) return false;
            File.Delete(p);
            return true;
        }

        public List<string> List(string prefix = "")
        {
            string baseDir = SafePath(prefix);
            if (!Directory.Exists(baseDir)) return new List<string>();
            return Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(_root, p).Replace('\\', '/'))
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
        }

        public string Url(string key) => $"{_publicPrefix}/{key.TrimStart('/')}";

        public string TemporaryUrl(string key, int ttlSeconds = 300)
        {
            long exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Math.Max(1, ttlSeconds);
            string cleanKey = key.TrimStart('/');
            string sig = LynAuth.HmacHex(UrlSigningMessage(cleanKey, exp), LynAuth.Secret());
            return $"{Url(cleanKey)}?exp={exp}&sig={sig}";
        }

        public bool VerifyTemporaryUrl(string key, long exp, string sig)
        {
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp) return false;
            string cleanKey = key.TrimStart('/');
            return LynAuth.SecureCompare(sig, LynAuth.HmacHex(UrlSigningMessage(cleanKey, exp), LynAuth.Secret()));
        }

        // Domain-separated: a storage-URL signature can't be mistaken for (or made from) any other HMAC under the app secret
        internal static string UrlSigningMessage(string key, long exp) => $"lyn-storage-url\n{key}\n{exp}";
    }

    /// <summary>Pure-C# AWS Signature V4 S3 / Cloudflare R2 / MinIO client using built-in HttpClient + HMACSHA256.</summary>
    public sealed class S3Disk : IDisk
    {
        private static readonly HttpClient Http = LynServer.Util.OutboundHttp.Create(TimeSpan.FromSeconds(30));

        public string Bucket { get; }
        public string Region { get; }
        public string Endpoint { get; }
        private readonly string _accessKey;
        private readonly string _secretKey;

        public S3Disk(string bucket, string region, string? endpoint, string accessKey, string secretKey)
        {
            Bucket = bucket;
            Region = string.IsNullOrWhiteSpace(region) ? "us-east-1" : region;
            Endpoint = string.IsNullOrWhiteSpace(endpoint) ? $"https://s3.{Region}.amazonaws.com" : endpoint.TrimEnd('/');
            _accessKey = accessKey;
            _secretKey = secretKey;
        }

        public Dictionary<string, string> SignHeaders(string method, string key, byte[] payload, DateTimeOffset? now = null)
        {
            var dt = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
            string amzDate = dt.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            string dateStamp = dt.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string payloadHash = Sha256Hex(payload);

            var uri = new Uri(ObjectUrl(key));
            string host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
            string canonicalUri = uri.AbsolutePath;
            string canonicalHeaders = $"host:{host}\nx-amz-content-sha256:{payloadHash}\nx-amz-date:{amzDate}\n";
            const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";
            string canonicalReq = $"{method}\n{canonicalUri}\n\n{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";
            string scope = $"{dateStamp}/{Region}/s3/aws4_request";
            string stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Sha256Hex(Encoding.UTF8.GetBytes(canonicalReq))}";

            byte[] kDate = HmacBytes(Encoding.UTF8.GetBytes("AWS4" + _secretKey), dateStamp);
            byte[] kRegion = HmacBytes(kDate, Region);
            byte[] kService = HmacBytes(kRegion, "s3");
            byte[] kSigning = HmacBytes(kService, "aws4_request");
            string sig = Convert.ToHexString(HmacBytes(kSigning, stringToSign)).ToLowerInvariant();

            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["x-amz-date"] = amzDate,
                ["x-amz-content-sha256"] = payloadHash,
                ["Authorization"] = $"AWS4-HMAC-SHA256 Credential={_accessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={sig}"
            };
        }

        /// <summary>
        /// A presigned GET URL (SigV4 query signing) that downloads the object without credentials until it expires
        /// (1 second to 7 days), from a private bucket too.
        /// </summary>
        public string TemporaryUrl(string key, int ttlSeconds = 900, DateTimeOffset? now = null) =>
            Presign("GET", ObjectUrl(key), ttlSeconds, now);

        internal string Presign(string method, string objectUrl, int ttlSeconds, DateTimeOffset? now = null)
        {
            if (ttlSeconds < 1 || ttlSeconds > 604800) throw new ArgumentOutOfRangeException(nameof(ttlSeconds), "1 second to 7 days");
            var dt = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
            string amzDate = dt.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            string dateStamp = dt.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string scope = $"{dateStamp}/{Region}/s3/aws4_request";
            var uri = new Uri(objectUrl);
            string host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
            // Already sorted by name, as the canonical request needs them
            var query = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["X-Amz-Algorithm"] = "AWS4-HMAC-SHA256",
                ["X-Amz-Credential"] = $"{_accessKey}/{scope}",
                ["X-Amz-Date"] = amzDate,
                ["X-Amz-Expires"] = ttlSeconds.ToString(CultureInfo.InvariantCulture),
                ["X-Amz-SignedHeaders"] = "host",
            };
            string canonicalQuery = string.Join("&", query.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
            string canonicalReq = $"{method}\n{uri.AbsolutePath}\n{canonicalQuery}\nhost:{host}\n\nhost\nUNSIGNED-PAYLOAD";
            string stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Sha256Hex(Encoding.UTF8.GetBytes(canonicalReq))}";
            byte[] kDate = HmacBytes(Encoding.UTF8.GetBytes("AWS4" + _secretKey), dateStamp);
            byte[] kSigning = HmacBytes(HmacBytes(HmacBytes(kDate, Region), "s3"), "aws4_request");
            string sig = Convert.ToHexString(HmacBytes(kSigning, stringToSign)).ToLowerInvariant();
            return $"{uri.GetLeftPart(UriPartial.Path)}?{canonicalQuery}&X-Amz-Signature={sig}";
        }

        public string Put(string key, string content) => Put(key, Encoding.UTF8.GetBytes(content));

        public string Put(string key, byte[] content)
        {
            using var res = Send(HttpMethod.Put, key, content);
            res.EnsureSuccessStatusCode();
            return key;
        }

        public byte[]? Get(string key)
        {
            using var res = Send(HttpMethod.Get, key, Array.Empty<byte>());
            if ((int)res.StatusCode == 404) return null;
            res.EnsureSuccessStatusCode();
            return res.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        }

        public bool Exists(string key)
        {
            using var res = Send(HttpMethod.Head, key, Array.Empty<byte>());
            return res.IsSuccessStatusCode;
        }

        public bool Delete(string key)
        {
            using var res = Send(HttpMethod.Delete, key, Array.Empty<byte>());
            return res.IsSuccessStatusCode;
        }

        private HttpResponseMessage Send(HttpMethod method, string key, byte[] payload)
        {
            string url = ObjectUrl(key);
            using var req = new HttpRequestMessage(method, url);
            foreach (var kv in SignHeaders(method.Method, key, payload))
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            if (payload.Length > 0) req.Content = new ByteArrayContent(payload);
            return Http.Send(req);
        }

        /// <summary>
        /// The object's URL. Keys are checked first: an empty, "." or ".." segment, a backslash or a control
        /// character would let the request leave this bucket (".." is resolved by the URL, "../tenant-b/x" is
        /// another bucket), so it is refused.
        /// </summary>
        public string ObjectUrl(string key)
        {
            string clean = CheckKey(key);
            return $"{Endpoint}/{Bucket}/{Uri.EscapeDataString(clean).Replace("%2F", "/")}";
        }

        public static string CheckKey(string key)
        {
            string clean = (key ?? "").TrimStart('/');
            if (clean.Length == 0 || clean.Length > 1024) throw new ArgumentException("Invalid storage key");
            foreach (char c in clean)
                if (c < 0x20 || c == 0x7f || c == '\\') throw new ArgumentException("Invalid storage key");
            foreach (string seg in clean.Split('/'))
                if (seg is "" or "." or "..") throw new ArgumentException("Invalid storage key");
            return clean;
        }

        private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        private static byte[] HmacBytes(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
    }
}
