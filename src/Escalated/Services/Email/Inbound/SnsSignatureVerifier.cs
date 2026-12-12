using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Escalated.Services.Email.Inbound;

/// <summary>
/// Checks the signature AWS puts on every SNS message (signature versions 1 and 2), so
/// <see cref="SESInboundParser"/> trusts the SES receipt verdicts only in a message that
/// really came from Amazon. The signing certificate is fetched only from
/// <c>https://sns.{region}.amazonaws.com</c> (or <c>.amazonaws.com.cn</c>), without
/// following redirects and within 10 seconds, and is cached by URL.
/// </summary>
public sealed partial class SnsSignatureVerifier
{
    /// <summary>The named <see cref="HttpClient"/> the certificate is fetched with.</summary>
    public const string HttpClientName = "EscalatedSnsCertificates";

    /// <summary>Loads the certificate at a URL that has already passed <see cref="IsValidCertificateUrl"/>.</summary>
    public delegate Task<X509Certificate2?> CertificateLoader(Uri url, CancellationToken ct);

    private static readonly string[] NotificationKeys = { "Message", "MessageId", "Subject", "Timestamp", "TopicArn", "Type" };

    private static readonly string[] ConfirmationKeys = { "Message", "MessageId", "SubscribeURL", "Timestamp", "Token", "TopicArn", "Type" };

    private readonly CertificateLoader _load;
    private readonly ILogger<SnsSignatureVerifier>? _logger;
    private readonly ConcurrentDictionary<string, X509Certificate2> _certificates = new(StringComparer.Ordinal);

    public SnsSignatureVerifier(IHttpClientFactory http, ILogger<SnsSignatureVerifier>? logger = null)
        : this(FetchWith(http), logger)
    {
    }

    /// <summary>For tests and hosts that load certificates their own way.</summary>
    public SnsSignatureVerifier(CertificateLoader load, ILogger<SnsSignatureVerifier>? logger = null)
    {
        _load = load;
        _logger = logger;
    }

    /// <summary>
    /// Whether <paramref name="url"/> is an SNS signing certificate URL: https on the
    /// default port, no user info, and a host of the form <c>sns.{region}.amazonaws.com</c>.
    /// </summary>
    public static bool IsValidCertificateUrl(string? url) => IsValidSnsUrl(url);

    /// <summary>
    /// Whether <paramref name="url"/> is on Amazon SNS: https on the default port, no user
    /// info, and a host of the form <c>sns.{region}.amazonaws.com</c> (or <c>.amazonaws.com.cn</c>).
    /// Used for the signing certificate and for a subscription's <c>SubscribeURL</c>.
    /// </summary>
    public static bool IsValidSnsUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort
        && string.IsNullOrEmpty(uri.UserInfo)
        && SnsHost().IsMatch(uri.Host);

    /// <summary>Whether the SNS envelope's signature is valid. Any problem answers false.</summary>
    public async Task<bool> VerifyAsync(JsonElement envelope, CancellationToken ct = default)
    {
        try
        {
            if (envelope.ValueKind != JsonValueKind.Object) return false;

            var version = String(envelope, "SignatureVersion");
            var algorithm = version switch
            {
                "1" => HashAlgorithmName.SHA1,
                "2" => HashAlgorithmName.SHA256,
                _ => (HashAlgorithmName?)null,
            };
            if (algorithm is null) return Reject("unsupported signature version");

            var certificateUrl = String(envelope, "SigningCertURL");
            if (!IsValidCertificateUrl(certificateUrl)) return Reject("signing certificate URL is not an Amazon SNS URL");

            var signatureText = String(envelope, "Signature");
            if (string.IsNullOrEmpty(signatureText)) return Reject("no signature");
            byte[] signature;
            try
            {
                signature = Convert.FromBase64String(signatureText);
            }
            catch (FormatException)
            {
                return Reject("signature is not base64");
            }

            var toSign = StringToSign(envelope);
            if (toSign is null) return Reject("unsupported message type");

            var certificate = await CertificateAsync(certificateUrl!, ct);
            using var key = certificate?.GetRSAPublicKey();
            if (key is null) return Reject("signing certificate could not be loaded");

            return key.VerifyData(Encoding.UTF8.GetBytes(toSign), signature, algorithm.Value, RSASignaturePadding.Pkcs1)
                || Reject("signature does not match");
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger?.LogWarning(e, "[SnsSignatureVerifier] SNS signature check failed");
            return false;
        }
    }

    /// <summary>The string AWS signs: each present key, then its value, one per line, in AWS's order.</summary>
    public static string? StringToSign(JsonElement envelope)
    {
        var keys = String(envelope, "Type") switch
        {
            "Notification" => NotificationKeys,
            "SubscriptionConfirmation" or "UnsubscribeConfirmation" => ConfirmationKeys,
            _ => null,
        };
        if (keys is null) return null;

        var builder = new StringBuilder();
        foreach (var key in keys)
        {
            var value = String(envelope, key);
            if (value is null) continue;
            builder.Append(key).Append('\n').Append(value).Append('\n');
        }

        return builder.ToString();
    }

    private async Task<X509Certificate2?> CertificateAsync(string url, CancellationToken ct)
    {
        if (_certificates.TryGetValue(url, out var cached)) return cached;

        var certificate = await _load(new Uri(url), ct);
        if (certificate is not null) _certificates[url] = certificate;
        return certificate;
    }

    private bool Reject(string reason)
    {
        _logger?.LogWarning("[SnsSignatureVerifier] Rejected an SNS message: {Reason}", reason);
        return false;
    }

    private static string? String(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static CertificateLoader FetchWith(IHttpClientFactory http) => async (url, ct) =>
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await http.CreateClient(HttpClientName).GetAsync(url, timeout.Token);
        if (!response.IsSuccessStatusCode) return null;

        var pem = await response.Content.ReadAsStringAsync(timeout.Token);
        return X509Certificate2.CreateFromPem(pem);
    };

    [GeneratedRegex(@"^sns\.[a-z0-9-]+\.amazonaws\.com(\.cn)?$", RegexOptions.IgnoreCase)]
    private static partial Regex SnsHost();
}
