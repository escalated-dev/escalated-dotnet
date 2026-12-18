using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Escalated.Services.Email.Inbound;

internal static class SesStorage
{
    private const int Limit = 40 * 1024 * 1024;
    internal static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });

    private static string? Setting(string suffix, string fallback)
    {
        var value = Environment.GetEnvironmentVariable("ESCALATED_SES_S3_" + suffix);
        return string.IsNullOrEmpty(value) ? Environment.GetEnvironmentVariable(fallback) : value;
    }

    private static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();
    private static string Hash(string value) => Hex(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static byte[] Mac(byte[] key, string value) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value));

    internal static HttpRequestMessage Request(string bucket, string? key)
    {
        var region = Setting("REGION", "ESCALATED_SES_REGION") ?? "us-east-1";
        var id = Setting("KEY", "AWS_ACCESS_KEY_ID");
        var secret = Setting("SECRET", "AWS_SECRET_ACCESS_KEY");
        var token = Setting("SESSION_TOKEN", "AWS_SESSION_TOKEN");
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(key)
            || !Regex.IsMatch(region, @"\A[a-z0-9-]+\z") || !Regex.IsMatch(bucket, @"\A[a-z0-9][a-z0-9.-]*[a-z0-9]\z")
            || key.Split('/').Any(part => part is "." or ".."))
        {
            throw new InvalidOperationException("Invalid SES S3 configuration or key.");
        }

        var dotted = bucket.Contains('.');
        var host = (dotted ? "" : bucket + ".") + $"s3.{region}.amazonaws.com";
        var path = (dotted ? $"/{bucket}/" : "/") + string.Join("/", key.Split('/').Select(Uri.EscapeDataString));
        var timestamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var parts = new[] { timestamp[..8], region, "s3", "aws4_request" };
        var scope = string.Join("/", parts);
        var empty = Hash("");
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = host,
            ["x-amz-content-sha256"] = empty,
            ["x-amz-date"] = timestamp
        };
        if (!string.IsNullOrEmpty(token))
        {
            headers["x-amz-security-token"] = token;
        }
        var names = string.Join(";", headers.Keys);
        var lines = string.Concat(headers.Select(h => $"{h.Key}:{h.Value}\n"));
        var canonical = $"GET\n{path}\n\n{lines}\n{names}\n{empty}";
        var signingKey = parts.Aggregate(Encoding.UTF8.GetBytes("AWS4" + secret), Mac);
        var signature = Hex(Mac(signingKey, $"AWS4-HMAC-SHA256\n{timestamp}\n{scope}\n{Hash(canonical)}"));
        var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}{path}");
        foreach (var header in headers)
        {
            request.Headers.Add(header.Key, header.Value);
        }
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "AWS4-HMAC-SHA256", $"Credential={id}/{scope},SignedHeaders={names},Signature={signature}");
        return request;
    }

    internal static async Task<byte[]> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var length = response.Content.Headers.ContentLength;
        if (response.StatusCode != System.Net.HttpStatusCode.OK || length is > Limit or 0)
        {
            throw new InvalidOperationException("Unexpected SES S3 response.");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var data = new MemoryStream();
        var buffer = new byte[65536];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (data.Length + count > Limit)
            {
                throw new InvalidOperationException("Stored SES message exceeds 40 MiB.");
            }
            data.Write(buffer, 0, count);
        }
        if (data.Length == 0 || (length.HasValue && length != data.Length))
        {
            throw new InvalidOperationException("Empty or incomplete SES message.");
        }
        return data.ToArray();
    }
}
