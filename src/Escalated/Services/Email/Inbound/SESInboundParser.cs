using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using System.Text.Json;

namespace Escalated.Services.Email.Inbound;

/// <summary>
/// Parses AWS SES inbound mail delivered via SNS HTTP subscription.
/// SES receipt rules publish to an SNS topic; host apps subscribe
/// via HTTP and SNS POSTs the envelope to the unified webhook at
/// <c>/support/webhook/email/inbound?adapter=ses</c>.
///
/// <para>Handles two SNS envelope types:</para>
/// <list type="bullet">
///   <item><description><c>SubscriptionConfirmation</c> — one-time
///     on subscription setup. <see cref="ParseAsync"/> throws
///     <see cref="SESSubscriptionConfirmationException"/> carrying
///     the <c>SubscribeURL</c> that the host must GET out-of-band
///     to activate the subscription, but only when the SNS signature
///     verifies and the URL is on <c>sns.{region}.amazonaws.com</c>;
///     otherwise it throws <see cref="InvalidOperationException"/>.</description></item>
///   <item><description><c>Notification</c> — the actual inbound
///     delivery. The inner <c>Message</c> is a JSON-encoded SES
///     notification with <c>mail.commonHeaders</c> (from/to/subject)
///     and a base64-encoded raw MIME <c>content</c> field (when the
///     receipt rule action is <c>SNS</c> with <c>BASE64</c>
///     encoding).</description></item>
/// </list>
///
/// <para>Body extraction is best-effort: single-part text/plain +
/// text/html, plus multipart/alternative bodies are decoded from
/// the raw MIME content when supplied. Missing content leaves the
/// body empty — the router still resolves via threading metadata
/// pulled from <c>commonHeaders</c> + <c>headers</c>.</para>
///
/// <para>Attachments in the raw MIME (the <c>content</c> field or the
/// message read from S3) are returned inline, and the inbound service stores
/// them with the same limits as any other inline attachment.</para>
/// </summary>
public class SESInboundParser : IInboundEmailParser
{
    private readonly SnsSignatureVerifier? _signatures;

    /// <param name="signatures">
    /// Checks the SNS signature. The SES receipt verdicts (SPF, DKIM, DMARC) are
    /// trusted only in a message whose signature it accepts; without it they are
    /// never trusted. <c>AddEscalated()</c> registers one.
    /// </param>
    public SESInboundParser(SnsSignatureVerifier? signatures = null)
    {
        _signatures = signatures;
    }

    protected virtual Task<HttpResponseMessage> SendStorageRequestAsync(HttpRequestMessage request, CancellationToken ct)
        => SesStorage.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

    private async Task<byte[]?> StoredMessageAsync(JsonElement notification, JsonElement receipt, JsonElement envelope,
        bool verified, CancellationToken ct)
    {
        var bucket = Environment.GetEnvironmentVariable("ESCALATED_SES_S3_BUCKET");
        if (string.IsNullOrEmpty(bucket) || !string.IsNullOrEmpty(TryGetString(notification, "content"))
            || receipt.ValueKind != JsonValueKind.Object || !receipt.TryGetProperty("action", out var action)
            || TryGetString(action, "type") != "S3" || TryGetString(action, "bucketName") != bucket)
        {
            return null;
        }
        var topic = Environment.GetEnvironmentVariable("ESCALATED_SES_TOPIC_ARN");
        if (!verified || string.IsNullOrEmpty(topic) || TryGetString(envelope, "TopicArn") != topic)
        {
            throw new InvalidOperationException("SES storage requires a verified notification from the configured topic.");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = SesStorage.Request(bucket, TryGetString(action, "objectKey"));
        using var response = await SendStorageRequestAsync(request, timeout.Token);
        return await SesStorage.ReadAsync(response, timeout.Token);
    }

    public string Name => "ses";

    public async Task<InboundMessage> ParseAsync(object rawPayload, CancellationToken ct = default)
    {
        var root = rawPayload switch
        {
            JsonElement el => el,
            _ => JsonSerializer.SerializeToElement(rawPayload),
        };

        var snsType = TryGetString(root, "Type") ?? string.Empty;
        switch (snsType)
        {
            case "SubscriptionConfirmation":
                // Passed on for the host to visit only when Amazon signed it and the
                // URL is an SNS one: otherwise whoever posted it picks the URL.
                var subscribeUrl = TryGetString(root, "SubscribeURL") ?? string.Empty;
                if (!SnsSignatureVerifier.IsValidSnsUrl(subscribeUrl))
                {
                    throw new InvalidOperationException("SNS subscription confirmation refused: SubscribeURL is not an Amazon SNS URL.");
                }

                if (_signatures is null || !await _signatures.VerifyAsync(root, ct))
                {
                    throw new InvalidOperationException("SNS subscription confirmation refused: the SNS signature could not be verified.");
                }

                throw new SESSubscriptionConfirmationException(
                    topicArn: TryGetString(root, "TopicArn") ?? string.Empty,
                    subscribeUrl: subscribeUrl,
                    token: TryGetString(root, "Token") ?? string.Empty);

            case "Notification":
                break;

            default:
                throw new InvalidOperationException(
                    $"Unsupported SNS envelope type: \"{snsType}\"");
        }

        var messageJson = TryGetString(root, "Message")
            ?? throw new InvalidOperationException("SES notification has no Message body");

        JsonElement notification;
        try
        {
            using var doc = JsonDocument.Parse(messageJson);
            notification = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                "SES notification Message is not valid JSON", ex);
        }

        var mail = notification.TryGetProperty("mail", out var mailEl) && mailEl.ValueKind == JsonValueKind.Object
            ? mailEl
            : default;

        var common = mail.ValueKind == JsonValueKind.Object
            && mail.TryGetProperty("commonHeaders", out var commonEl)
            && commonEl.ValueKind == JsonValueKind.Object
                ? commonEl
                : default;

        var (fromEmail, fromName) = ParseFirstAddressList(common, "from");
        var (toEmail, _) = ParseFirstAddressList(common, "to");

        var subject = common.ValueKind == JsonValueKind.Object
            ? TryGetString(common, "subject") ?? string.Empty
            : string.Empty;
        var messageId = common.ValueKind == JsonValueKind.Object ? TryGetString(common, "messageId") : null;
        var inReplyTo = common.ValueKind == JsonValueKind.Object ? TryGetString(common, "inReplyTo") : null;
        var references = common.ValueKind == JsonValueKind.Object ? TryGetString(common, "references") : null;

        var headers = ExtractHeaders(mail);
        // Fallbacks when commonHeaders is missing the threading fields.
        messageId ??= headers.GetValueOrDefault("Message-ID");
        inReplyTo ??= headers.GetValueOrDefault("In-Reply-To");
        references ??= headers.GetValueOrDefault("References");

        var verified = _signatures is not null && await _signatures.VerifyAsync(root, ct);
        var receipt = notification.TryGetProperty("receipt", out var receiptEl) ? receiptEl : default;
        var stored = await StoredMessageAsync(notification, receipt, root, verified, ct);
        var raw = RawMessage(notification, stored);
        var (bodyText, bodyHtml) = ExtractBody(raw);
        var attachments = raw is null ? new List<InboundAttachment>() : ExtractAttachments(raw);

        // The receipt verdicts are trusted only when Amazon's signature on the SNS
        // message checks out: anyone holding the webhook secret could otherwise
        // write "dmarcVerdict": "PASS" for any sender. An Authentication-Results
        // header inside the message is never read.
        SenderAuthenticationResult? authentication = null;
        if (verified)
        {
            authentication = SenderAuthentication.FromSesReceipt(
                receipt,
                mail.ValueKind == JsonValueKind.Object ? TryGetString(mail, "source") : null,
                HeaderValues(mail, "DKIM-Signature")) ?? new SenderAuthenticationResult { Source = SenderAuthentication.SourceSes };
        }

        return new InboundMessage
        {
            FromEmail = fromEmail,
            FromName = fromName,
            ToEmail = toEmail,
            Subject = subject,
            BodyText = bodyText,
            BodyHtml = bodyHtml,
            MessageId = messageId,
            InReplyTo = inReplyTo,
            References = references,
            Headers = headers,
            Attachments = attachments,
            Authentication = authentication,
        };
    }

    private static string? TryGetString(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var prop))
        {
            return null;
        }
        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    /// <summary>
    /// SES's <c>commonHeaders.from</c> / <c>.to</c> are arrays of
    /// RFC 5322 strings (e.g. <c>["Alice &lt;alice@example.com&gt;"]</c>).
    /// Returns the first entry's email + optional display name.
    /// </summary>
    private static (string Email, string? Name) ParseFirstAddressList(JsonElement common, string name)
    {
        if (common.ValueKind != JsonValueKind.Object
            || !common.TryGetProperty(name, out var arr)
            || arr.ValueKind != JsonValueKind.Array)
        {
            return (string.Empty, null);
        }
        foreach (var entry in arr.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String) continue;
            var raw = entry.GetString();
            if (string.IsNullOrWhiteSpace(raw)) continue;

            try
            {
                var address = new MailAddress(raw);
                return (address.Address, string.IsNullOrEmpty(address.DisplayName) ? null : address.DisplayName);
            }
            catch (FormatException)
            {
                // Not parseable as RFC 5322 — return the raw string
                // so downstream callers have something to work with.
                return (raw.Trim(), null);
            }
        }
        return (string.Empty, null);
    }

    /// <summary>
    /// Flatten the <c>mail.headers</c> array into a case-sensitive
    /// Dictionary. SES presents each entry as
    /// <c>{"name": "...", "value": "..."}</c>.
    /// </summary>
    private static Dictionary<string, string> ExtractHeaders(JsonElement mail)
    {
        var map = new Dictionary<string, string>();
        if (mail.ValueKind != JsonValueKind.Object
            || !mail.TryGetProperty("headers", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
        {
            return map;
        }
        foreach (var entry in arr.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var name = TryGetString(entry, "name");
            var value = TryGetString(entry, "value");
            if (!string.IsNullOrEmpty(name) && value is not null)
            {
                InboundHeaders.Add(map, name, value);
            }
        }
        return map;
    }

    /// <summary>Every value of one header in <c>mail.headers</c>, in order.</summary>
    private static List<string> HeaderValues(JsonElement mail, string headerName)
    {
        var values = new List<string>();
        if (mail.ValueKind != JsonValueKind.Object
            || !mail.TryGetProperty("headers", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
        {
            return values;
        }
        foreach (var entry in arr.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (string.Equals(TryGetString(entry, "name"), headerName, StringComparison.OrdinalIgnoreCase))
            {
                values.Add(TryGetString(entry, "value") ?? string.Empty);
            }
        }
        return values;
    }

    /// <summary>
    /// The raw MIME message: the object read from S3, or the base64
    /// <c>content</c> field (populated when the SES receipt rule is
    /// configured with action.type=SNS + encoding=BASE64). <c>null</c>
    /// when neither is there or the field is not valid base64.
    /// </summary>
    private static byte[]? RawMessage(JsonElement notification, byte[]? stored)
    {
        if (stored is not null) return stored;

        var contentB64 = TryGetString(notification, "content");
        if (string.IsNullOrEmpty(contentB64)) return null;

        try
        {
            return Convert.FromBase64String(contentB64);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The attachments in the raw MIME message, read as the IMAP poller reads
    /// them (at most <see cref="MaxMimeParts"/> parts). The inbound service then
    /// applies the same limits as to any other inline attachment
    /// (<c>Attachments.MaxPerReply</c>, <c>Attachments.MaxSizeKb</c> and the
    /// blocked extensions). A message MimeKit cannot read yields none; its body
    /// still comes from <see cref="ExtractBody"/>.
    /// </summary>
    private static List<InboundAttachment> ExtractAttachments(byte[] raw)
    {
        var attachments = new List<InboundAttachment>();
        try
        {
            using var input = new MemoryStream(raw, writable: false);
            using var mail = MimeKit.MimeMessage.Load(input);
            var count = 0;
            foreach (var part in mail.BodyParts)
            {
                if (++count > MaxMimeParts) break;
                if (!part.IsAttachment || part is not MimeKit.MimePart file || file.Content is null) continue;

                using var content = new MemoryStream();
                file.Content.DecodeTo(content);
                attachments.Add(new InboundAttachment
                {
                    Name = file.FileName ?? "attachment",
                    ContentType = file.ContentType.MimeType,
                    Content = content.ToArray(),
                    SizeBytes = content.Length,
                });
            }
        }
        catch (Exception ex) when (ex is FormatException or MimeKit.ParseException or InvalidOperationException)
        {
            return new List<InboundAttachment>();
        }

        return attachments;
    }

    private const int MaxMimeParts = 100;

    /// <summary>
    /// Extract text/plain + text/html bodies from the raw MIME message.
    /// Returns <c>(null, null)</c> when there is none or the MIME parse fails.
    /// </summary>
    private static (string? Text, string? Html) ExtractBody(byte[]? raw)
    {
        if (raw is null)
        {
            return (null, null);
        }

        try
        {
            var mime = new MimeMessageParser(raw);
            return mime.ExtractBodies();
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>
    /// Minimal RFC 822 / 2045 multipart decoder for SES message
    /// bodies. Only recognises what we need: <c>text/plain</c>,
    /// <c>text/html</c>, and <c>multipart/*</c> with quoted-printable
    /// transfer encoding. Unknown content-types are treated as
    /// text/plain.
    /// </summary>
    private sealed class MimeMessageParser
    {
        private readonly byte[] _raw;

        public MimeMessageParser(byte[] raw) { _raw = raw; }

        public (string? Text, string? Html) ExtractBodies()
        {
            var (headers, bodyStart) = ReadHeaderBlock(_raw, 0);
            var contentTypeHeader = headers.GetValueOrDefault("content-type", "text/plain");
            var transferEnc = headers.GetValueOrDefault("content-transfer-encoding", "7bit");

            var ct = new ContentType(contentTypeHeader);
            if (!ct.MediaType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
            {
                var body = DecodeBody(_raw, bodyStart, _raw.Length, transferEnc);
                return ct.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
                    ? (null, body)
                    : (body, null);
            }

            var boundary = ct.Boundary;
            if (string.IsNullOrEmpty(boundary))
            {
                return (null, null);
            }

            string? text = null, html = null;
            foreach (var (partStart, partEnd) in SplitMultipartBody(_raw, bodyStart, _raw.Length, boundary))
            {
                var (partHeaders, partBodyStart) = ReadHeaderBlock(_raw, partStart);
                var partCt = partHeaders.GetValueOrDefault("content-type", "text/plain");
                var partEnc = partHeaders.GetValueOrDefault("content-transfer-encoding", "7bit");
                var partBody = DecodeBody(_raw, partBodyStart, partEnd, partEnc);

                var media = new ContentType(partCt).MediaType;
                if (media.Equals("text/plain", StringComparison.OrdinalIgnoreCase) && text is null)
                {
                    text = partBody;
                }
                else if (media.Equals("text/html", StringComparison.OrdinalIgnoreCase) && html is null)
                {
                    html = partBody;
                }
            }
            return (text, html);
        }

        private static (Dictionary<string, string> Headers, int BodyStart) ReadHeaderBlock(byte[] raw, int start)
        {
            // Headers end at the first blank line (\r\n\r\n or \n\n).
            var bodyStart = IndexOf(raw, start, raw.Length, new byte[] { (byte)'\r', (byte)'\n', (byte)'\r', (byte)'\n' });
            int skip = 4;
            if (bodyStart == -1)
            {
                bodyStart = IndexOf(raw, start, raw.Length, new byte[] { (byte)'\n', (byte)'\n' });
                skip = 2;
            }
            if (bodyStart == -1)
            {
                return (new Dictionary<string, string>(), raw.Length);
            }
            var headerBlock = Encoding.UTF8.GetString(raw, start, bodyStart - start);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in headerBlock.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var name = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                headers[name] = value;
            }
            return (headers, bodyStart + skip);
        }

        private static IEnumerable<(int Start, int End)> SplitMultipartBody(byte[] raw, int start, int end, string boundary)
        {
            var delimiter = Encoding.UTF8.GetBytes("--" + boundary);
            int cursor = start;
            int? partStart = null;
            while (cursor < end)
            {
                var next = IndexOf(raw, cursor, end, delimiter);
                if (next == -1) break;

                if (partStart.HasValue)
                {
                    // The line break that preceded the delimiter is not
                    // part of the body content.
                    int partEnd = next;
                    while (partEnd > partStart.Value && (raw[partEnd - 1] == '\r' || raw[partEnd - 1] == '\n'))
                    {
                        partEnd--;
                    }
                    yield return (partStart.Value, partEnd);
                }

                cursor = next + delimiter.Length;
                // Closing delimiter is "--boundary--".
                if (cursor + 2 <= end && raw[cursor] == '-' && raw[cursor + 1] == '-')
                {
                    yield break;
                }
                // Skip the CRLF after the delimiter.
                while (cursor < end && (raw[cursor] == '\r' || raw[cursor] == '\n'))
                {
                    cursor++;
                }
                partStart = cursor;
            }
        }

        private static string DecodeBody(byte[] raw, int start, int end, string transferEnc)
        {
            var length = Math.Max(0, end - start);
            if (length == 0) return string.Empty;
            var bytes = new byte[length];
            Buffer.BlockCopy(raw, start, bytes, 0, length);
            if (transferEnc.Equals("quoted-printable", StringComparison.OrdinalIgnoreCase))
            {
                return DecodeQuotedPrintable(Encoding.UTF8.GetString(bytes));
            }
            if (transferEnc.Equals("base64", StringComparison.OrdinalIgnoreCase))
            {
                try { return Encoding.UTF8.GetString(Convert.FromBase64String(Encoding.UTF8.GetString(bytes))); }
                catch { return Encoding.UTF8.GetString(bytes); }
            }
            return Encoding.UTF8.GetString(bytes);
        }

        private static string DecodeQuotedPrintable(string input)
        {
            var sb = new StringBuilder(input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                if (input[i] == '=' && i + 2 < input.Length)
                {
                    if (input[i + 1] == '\r' && input[i + 2] == '\n') { i += 2; continue; }
                    if (input[i + 1] == '\n') { i += 1; continue; }
                    if (TryParseHex(input[i + 1], input[i + 2], out var b))
                    {
                        sb.Append((char)b);
                        i += 2;
                        continue;
                    }
                }
                sb.Append(input[i]);
            }
            return sb.ToString();
        }

        private static bool TryParseHex(char a, char b, out byte value)
        {
            value = 0;
            var hex = $"{a}{b}";
            return byte.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out value);
        }

        private static int IndexOf(byte[] haystack, int start, int end, byte[] needle)
        {
            for (int i = start; i + needle.Length <= end; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j]) { match = false; break; }
                }
                if (match) return i;
            }
            return -1;
        }
    }
}

/// <summary>
/// Thrown by <see cref="SESInboundParser.ParseAsync"/> when the
/// webhook receives an SNS subscription-confirmation envelope. The
/// host app must fetch <see cref="SubscribeUrl"/> out-of-band to
/// activate the subscription.
/// </summary>
public class SESSubscriptionConfirmationException : Exception
{
    public string TopicArn { get; }
    public string SubscribeUrl { get; }
    public string Token { get; }

    public SESSubscriptionConfirmationException(string topicArn, string subscribeUrl, string token)
        : base($"SES subscription confirmation for topic {topicArn}; GET {subscribeUrl} to confirm.")
    {
        TopicArn = topicArn;
        SubscribeUrl = subscribeUrl;
        Token = token;
    }
}
