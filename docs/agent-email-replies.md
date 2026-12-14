# Agent reply by email

Staff can answer a ticket notification from their own mailbox. The reply
posts on the ticket as them, and the customer is emailed as for a reply
typed in the app. Off by default.

## Turning it on

```json
{
  "Escalated": {
    "Email": {
      "Domain": "support.example.com",
      "InboundSecret": "a-long-random-value",
      "AgentReplies": { "Enabled": true }
    }
  }
}
```

`Domain` is the domain your inbound provider receives mail for. The inbound
secret signs the reply addresses, so without it no agent address is issued
and the switches are left off the Settings page with a note saying why.

Every option can be set in configuration or on **Admin > Settings**; a value
saved there wins over configuration. Once the page has been saved, changing
the configuration has no effect until the setting is changed back on the page.

| Setting key | Configuration key (`Escalated:Email:`) | Default |
|---|---|---|
| `agent_replies_enabled` | `AgentReplies:Enabled` | `false` |
| `agent_replies_require_authentication` | `AgentReplies:RequireAuthentication` | `true` |
| `agent_replies_allowed_domains` | `AgentReplies:AllowedDomains` | empty (any domain) |
| `agent_replies_notify_on_rejection` | `AgentReplies:NotifyOnRejection` | `true` |
| `agent_replies_trusted_authserv_ids` | `AgentReplies:TrustedAuthservIds` | empty (no header trusted) |
| `reopen_on_requester_reply` | `ReopenOnReply:Requester` | `always` |
| `reopen_on_agent_reply` | `ReopenOnReply:Agent` | `never` |
| `strip_quoted_requester_replies` | `StripQuotedRequesterReplies` | `false` |

The reopen values are `always` (resolved or closed), `resolved_only` and
`never`. An unknown value falls back to the default.

## What changes in outgoing mail

While the option is on, every ticket notification sent to a staff member
(someone who passes the agent or admin policy) who is not the ticket's
requester carries a Reply-To bound to that person:

```
reply+{ticketId}.a{userId}.{mac}@{Domain}
mac = first 16 hex characters of HMAC-SHA256("{ticketId}|{userId}|agent", InboundSecret)
```

Customers, and staff who are the requester, keep the ticket's Reply-To
(`reply+{ticketId}.{hmac8}@{Domain}`), unchanged. With the option off, every
notification keeps exactly the Reply-To it had before.

Notifications also start with a marker line, `##- Reply above this line -##`,
and staff copies add: "Reply to this email to answer the customer, or start
with #note for an internal note." The marker is added only while agent
replies or requester stripping are on. Both lines are English: the
notification emails are not translated yet.

User ids are written into the address as they are, so they must match
`[A-Za-z0-9-]{1,64}`; a user whose id does not keeps the ticket's Reply-To.
With GUID ids the local part is about 70 characters, over the 64 that RFC
5321 allows. Many servers accept longer local parts, but this has not been
checked against each provider: send a test reply through your inbound
provider and your agents' mail clients before relying on it.

## What happens to an incoming reply

A message whose recipient, `To`, `Delivered-To` or `X-Original-To` has the
agent address shape is handled here and never opens a ticket. An automatic
reply (`Auto-Submitted` other than `no`, `Precedence: bulk`, `junk` or
`auto_reply`, `X-Autoreply`, `X-Autorespond`) is ignored first, with status
`ignored` and no notice. Then, in order:

| Check | Rejection reason | Notice |
|---|---|---|
| The address MAC verifies | `invalid_address` | no |
| The user it names exists in your `IUserDirectory` | `unknown_user` | no |
| The ticket it names exists | `ticket_not_found` | yes |
| `From` equals the user's stored email (case-insensitive) | `sender_mismatch` | yes |
| The user passes the agent or admin policy and may reply on the ticket (department visibility and account scoping apply; with roles and permissions on, `reply.create`, or `reply.create_internal` for a note) | `no_access` | yes |
| The `From` domain is in the allowed domains, when the list is set | `domain_not_allowed` | yes |
| Sender authentication passes, when required | `not_authenticated`, or `authentication_not_configured` for header results with no trusted authserv-id set | yes |
| Text is left after the quoted history is cut | `empty_body` | yes |

Identity comes from the signed address. `From` and sender authentication only
confirm it.

A rejected message is kept in the inbound email table with status `rejected`.
The InboundDeliveryKey migration keeps a unique hash of the sender and Message-ID
on the first completed delivery. Each retry still gets its own audit row, with
the saved outcome and IDs. The original write and key commit together. A failed
transaction can retry, and messages without IDs are processed independently.
Keep the original audit row for as long as retries must be recognized.
There is no column for the reason, so it is returned as `reason` in the
webhook response and logged as a warning with the inbound email id. The
notice goes to the address stored on the user's account, never to the `From`
address, at most three per person per hour, and only while notices are on. It
is marked `Auto-Submitted: auto-generated` and has no Reply-To, so answering
it cannot post anything.

The hourly count is kept in memory, per process. Several instances each count
on their own; to share one count, register your own `IAgentReplyNoticeLimiter`
before `AddEscalated()`.

An accepted reply is posted with `TicketService.AddReplyAsync`, so
`ReplyCreatedEvent` fires and the requester is emailed as usual. Attachments
are stored on the reply with the usual limits. The ticket's status then
follows `reopen_on_agent_reply` (default `never`).

### Internal notes

If the first non-empty line of the reply is `#note` (on its own, any case),
that line is removed and the rest is saved as an internal note. Notes email
no customer and never reopen the ticket.

### An agent writing to the ticket's address

A staff member who replies to the ticket's own Reply-To (for example a copy
they received before the option was on) gets the behaviour from before: the
message opens a new ticket. Only the agent address posts.

## Sender authentication

The rule: DMARC passes for the `From` domain, or SPF and DKIM both pass for
domains aligned with it. "Aligned" is taken as the `From` domain itself or a
subdomain of it (DMARC's relaxed mode without the public suffix list).

Which results count:

- **SES receipt verdicts** count when Amazon's signature on the SNS
  notification checks out (`SnsSignatureVerifier`: signature versions 1 and
  2, the certificate fetched only from `https://sns.{region}.amazonaws.com`,
  no redirects). In a notification without a valid signature they are not
  read, so the reply is rejected as `authentication_not_configured`. Forward
  the SNS body unchanged if a relay adds the inbound secret header.
- **An `Authentication-Results` header** (Postmark, Mailgun) counts only
  when its authserv-id, the name at the start of the header, is listed in the
  trusted authserv-ids. Only the first such header on the message is read.
  With the list empty no header counts: while authentication is required,
  those replies are rejected as `authentication_not_configured` and the agent
  is told an administrator has to finish the setup.

This fails closed on purpose. A provider that does not add an
`Authentication-Results` header of its own passes on the headers that came
with the message, so the first one can be one the sender wrote, saying
`dmarc=pass`.

| Adapter | Source |
|---|---|
| SES | The receipt verdicts in the SNS notification (`receipt.spfVerdict`, `dkimVerdict`, `dmarcVerdict`). The SPF domain is the envelope sender (`mail.source`); a DKIM domain is known only when the message has exactly one `DKIM-Signature`, so in practice SES replies pass on DMARC. |
| Postmark | The first `Authentication-Results` in the payload's `Headers` list. |
| Mailgun | The first `Authentication-Results` in `message-headers`. |

`AddEscalated()` registers the Postmark and Mailgun parsers. For SES, add
`services.AddScoped<IInboundEmailParser, SESInboundParser>()`; it gets the
`SnsSignatureVerifier` that `AddEscalated()` registers.

### Setting up sender checks

- **SES:** works as it is, using the verdicts in the receipt. If a
  notification arrives with no SPF, DKIM or DMARC verdict at all, the reply
  is rejected as `authentication_not_configured`.
- **Postmark and Mailgun:** they may not add an `Authentication-Results`
  header that can be trusted. Postmark's documented inbound payload has
  `Received-SPF` and SpamAssassin headers but no `Authentication-Results`;
  Mailgun documents `X-Mailgun-Spf` and `X-Mailgun-Dkim-Check-Result` only
  when spam marking is on, and Escalated does not read those. Either put a
  receiving mail server of your own in front that writes
  `Authentication-Results` and list its authserv-id, or keep authentication
  required and take agent replies through SES. Turning
  `RequireAuthentication` off leaves the signed address and the `From` check
  as the only protection.

## Quoted history

An agent's emailed reply is always cut at the quoted message. A requester's
is cut when `strip_quoted_requester_replies` is on; new tickets are never cut,
so a forwarded message keeps its history.

The cut is made at the first of:

1. the marker line (any line between `##-` and `-##`, so every language works);
2. `-----Original Message-----`;
3. `On <date>, <name> wrote:`, also wrapped over two or three lines or quoted with `>`;
4. Outlook's `From:` line followed within four lines by `Sent:` or `Date:`, with the `____` rule above it.

Items 2 to 4 are also recognised in German, French, Spanish, Dutch and
Italian. HTML-only replies are cut at Gmail's `gmail_quote`, Apple Mail's
`blockquote type="cite"`, Outlook's `divRplyFwdMsg` / `appendonsend` or
border-top header block, or text matching the lines above; markup above the
cut is kept. If nothing is left above the cut, a requester's reply is kept
whole and an agent's is rejected (`empty_body`).

The HTML kept above the cut is stored as it arrives, as requester replies
already were.
