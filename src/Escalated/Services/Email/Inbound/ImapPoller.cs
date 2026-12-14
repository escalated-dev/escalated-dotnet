using System.Security.Cryptography;
using System.Text;
using Escalated.Data;
using Escalated.Models;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace Escalated.Services.Email.Inbound;

/// <summary>Poll one mailbox from a host scheduler. No automatic network activity.</summary>
public sealed class ImapPoller(IServiceScopeFactory scopes, ILogger<ImapPoller> logger)
{
    private const int MaxBytes = 10 * 1024 * 1024;

    public async Task<(int Completed, int LeftUnread)> PollAsync(string host, string username, string password,
        string mailbox = "INBOX", int port = 993, int batchSize = 25, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrEmpty(password);
        ArgumentException.ThrowIfNullOrWhiteSpace(mailbox);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (batchSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(batchSize));

        using var client = new ImapClient { Timeout = 30000 };
        await client.ConnectAsync(host, port, SecureSocketOptions.SslOnConnect, ct);
        await client.AuthenticateAsync(username, password, ct);
        var folder = await client.GetFolderAsync(mailbox, ct);
        if (await folder.OpenAsync(FolderAccess.ReadWrite, ct) != FolderAccess.ReadWrite || folder.UidValidity == 0)
            throw new InvalidOperationException("Expected a writable IMAP folder with UIDVALIDITY.");
        var uids = await folder.SearchAsync(SearchQuery.NotSeen.And(SearchQuery.SmallerThan(MaxBytes + 1)), ct);
        int completed = 0, failed = 0;
        foreach (var uid in uids.Take(batchSize))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // GetStream uses BODY.PEEK. A partial fetch also bounds allocations.
                using var stream = await folder.GetStreamAsync(uid, 0, MaxBytes + 1, ct);
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                var key = Identity(host, port, username, mailbox, folder.UidValidity, uid.Id);
                await DeliverAsync(buffer.ToArray(), key, token =>
                    folder.AddFlagsAsync(uid, MessageFlags.Seen, true, token), ct);
                completed++;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                failed++;
                logger.LogWarning("Left IMAP UID {Uid} unread ({ErrorType})", uid.Id, error.GetType().Name);
                if (!client.IsConnected) throw;
            }
        }
        await folder.CloseAsync(false, ct);
        await client.DisconnectAsync(true, ct);
        return (completed, failed);
    }

    public static string Identity(string host, int port, string username, string mailbox, uint validity, uint uid)
    {
        var source = FormattableString.Invariant($"{host.ToLowerInvariant()}\0{port}\0{username}\0{mailbox}\0{validity}\0{uid}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        return $"<imap-{Convert.ToHexString(hash)}@escalated.local>";
    }

    /// <summary>Process one raw delivery and acknowledge it only after a durable result.</summary>
    public async Task DeliverAsync(byte[] raw, string fallbackId, Func<CancellationToken, Task> markSeen,
        CancellationToken ct = default)
    {
        if (raw.Length > MaxBytes) throw new InvalidDataException("IMAP message too large.");
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackId);
        using var input = new MemoryStream(raw, writable: false);
        using var mail = await MimeMessage.LoadAsync(input, ct);
        var message = await ParseAsync(mail, fallbackId, ct);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EscalatedDbContext>();
        var inbound = scope.ServiceProvider.GetRequiredService<InboundEmailService>();
        var audit = new InboundEmail
        {
            Adapter = "imap",
            FromEmail = message.FromEmail,
            FromName = message.FromName,
            ToEmail = message.ToEmail,
            Subject = message.Subject,
            MessageId = message.MessageId,
            InReplyTo = message.InReplyTo,
            BodyText = message.BodyText,
            BodyHtml = message.BodyHtml,
        };
        db.InboundEmails.Add(audit);
        await db.SaveChangesAsync(ct);
        try
        {
            await inbound.ProcessAsync(message, audit, ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            var failed = await db.InboundEmails.FindAsync([audit.Id], ct);
            if (failed?.Status == "pending")
            {
                failed.Status = "failed";
                failed.ProcessedAt = DateTime.UtcNow;
                failed.DeliveryKey = null;
                await db.SaveChangesAsync(ct);
            }
            throw;
        }
        await markSeen(ct);
    }

    private static async Task<InboundMessage> ParseAsync(MimeMessage mail, string fallbackId, CancellationToken ct)
    {
        var senders = mail.From.Mailboxes.ToList();
        if (senders.Count != 1 || string.IsNullOrWhiteSpace(senders[0].Address))
            throw new InvalidDataException("Expected one sender.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in mail.Headers)
        {
            if (!headers.TryAdd(header.Field, header.Value)
                && header.Field.ToLowerInvariant() is "to" or "delivered-to" or "x-original-to")
                headers[header.Field] += ", " + header.Value;
        }
        var attachments = new List<InboundAttachment>();
        int remaining = MaxBytes, count = 0;
        foreach (var part in mail.BodyParts)
        {
            if (++count > 100) throw new InvalidDataException("Too many MIME parts.");
            if (!part.IsAttachment) continue;
            if (part is not MimePart file || file.Content is null)
                throw new InvalidDataException("Unsupported attachment.");
            using var content = new MemoryStream();
            await file.Content.DecodeToAsync(content, ct);
            remaining -= checked((int)content.Length);
            if (remaining < 0) throw new InvalidDataException("Attachments too large.");
            attachments.Add(new InboundAttachment
            {
                Name = file.FileName ?? "attachment",
                ContentType = file.ContentType.MimeType,
                Content = content.ToArray(),
                SizeBytes = content.Length,
            });
        }
        var id = headers.GetValueOrDefault("Message-ID")?.Trim();
        return new InboundMessage
        {
            FromEmail = senders[0].Address,
            FromName = senders[0].Name,
            ToEmail = mail.To.Mailboxes.FirstOrDefault()?.Address ?? string.Empty,
            Subject = mail.Subject ?? string.Empty,
            BodyText = mail.TextBody,
            BodyHtml = mail.HtmlBody,
            MessageId = string.IsNullOrEmpty(id) ? fallbackId : id,
            InReplyTo = headers.GetValueOrDefault("In-Reply-To"),
            References = headers.GetValueOrDefault("References"),
            Headers = headers,
            Attachments = attachments,
            Authentication = SenderAuthentication.FromOrderedHeaders(mail.Headers.Select(h => (h.Field, h.Value))),
        };
    }
}
