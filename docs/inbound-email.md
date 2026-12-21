# Inbound email

## Inbound email

Point your Postmark, Mailgun, or AWS SES (via SNS HTTP subscription) inbound webhook at:

```
POST /support/webhook/email/inbound?adapter=postmark
POST /support/webhook/email/inbound?adapter=mailgun
POST /support/webhook/email/inbound?adapter=ses
```

The adapter can be selected via the query parameter or the `X-Escalated-Adapter` header. Your provider must attach the shared secret as an `X-Escalated-Inbound-Secret` header.

The service resolves inbound messages to existing tickets. With `InboundSecret` set (the endpoint requires it), only the signed `Reply-To` address (`reply+{id}.{hmac8}@domain`) that outbound notifications carry identifies a ticket. Without a secret, the canonical `Message-ID` headers and subject-reference tags are used instead.

A matched message becomes a reply only when its `From` address (case-insensitive) is the ticket's requester: the guest email, the contact's email, or the requester user's email as returned by your `IUserDirectory`. The reply is posted as that requester and, by default, reopens a resolved or closed ticket (`reopen_on_requester_reply`). Staff identity is never taken from the `From` header. Anything else with real content (no match, or a sender who is not the requester) creates a new ticket; SNS subscription confirmations and empty body+subject messages are skipped.

Staff can also answer by email through a Reply-To signed for each of them, off by default. See [agent reply by email](agent-email-replies.md), which also covers cutting quoted history off requester replies.

See the [inbound email docs](https://docs.escalated.dev/inbound-email) for provider setup, the response shape, and a ready-to-paste curl test recipe.

## SES mail stored in S3

Set `ESCALATED_SES_TOPIC_ARN` to the expected SNS topic ARN. Stored mail requires a valid SNS signature for that topic.

For an SES receipt rule that stores raw MIME in S3, send its notifications to the
configured SNS topic. Restrict who can publish to that topic. Grant the reader
`s3:GetObject` only on the mail prefix. Use a dedicated bucket with no unrelated
files. The reader expects raw MIME and cannot decrypt SES client-side encryption.

Set `ESCALATED_SES_S3_BUCKET` to that exact bucket and `ESCALATED_SES_S3_REGION`
to its region. Use `ESCALATED_SES_S3_KEY`, `ESCALATED_SES_S3_SECRET` and optionally
`ESCALATED_SES_S3_SESSION_TOKEN`, or the standard `AWS_ACCESS_KEY_ID`,
`AWS_SECRET_ACCESS_KEY` and `AWS_SESSION_TOKEN`. Keep credentials outside source control.

Inline content takes precedence. With no bucket or a different bucket, the
adapter makes no S3 request and retains its previous behavior. For the configured
bucket, a failed, incomplete, empty or oversized read (over 40 MiB) returns HTTP
500 so SNS can retry before a ticket is created.

Attachments in the stored message (and in inline `content`) are saved like any other
inline attachment: at most `Attachments.MaxPerReply` files, none over
`Attachments.MaxSizeKb`, and no blocked extensions.
