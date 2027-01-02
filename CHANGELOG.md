# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.2.22] - 2027-01-01

### Security

- Two-factor and roles and permissions guard every admin and agent page and endpoint, whatever
  `RoutePrefix` is set, and the pages of a switched-off access feature answer 404 with any prefix.
  Without a `RoutePrefix` of your own nothing changes.
- While two-factor is on, staff download ticket attachments only after they have passed it, as with
  the other staff routes. Attachments on tickets they requested themselves stay open to them.
  Once two-factor is passed, the browser goes on to the download.
- A ticket or chat is no longer assigned to somebody who has left the staff, by automations,
  workflows, escalation rules, macros, automatic assignment, chat routing or by hand. Rules and
  macros log a warning and go on with their other steps. With your own authorization policies this is checked
  only when `TicketAccessUserResolver` is set.

### Fixed

- With roles and permissions on, the pages of a ticket controller of your own need the permissions of
  Escalated's ticket pages, whether an attribute or a convention gives it its route, and also with an
  empty `RoutePrefix`. They could answer 403 to everybody.
- With a `RoutePrefix` of your own, the two-factor setup page sends its forms to addresses that exist,
  also when your own convention moves those pages.
- A wrong code while setting up two-factor returns to the setup page, with the error, also when the
  browser sends no `Referer`. It went to the challenge page, which sent the user on to the inbox.
- Over the limit, the newsletter unsubscribe page answers 429 with a `Retry-After` header.
- An automation or escalation rule with a stored value that cannot be read (hours that are no
  number, say) no longer stops the ones after it. It is logged and passed over.
- An escalation rule that names a deleted department goes on with its other steps, and a change that
  could not be saved no longer makes the rules after it fail.
- A step of an automation or escalation rule that times out counts as a failure of that one. It stopped
  the ones after it.
- An automation that cannot be finished, or has a step that fails, leaves no changes behind. The notes
  it had already added were kept, and added again on every run.
- A chat transfer that is refused changes nothing on the ticket. It could reset the time of the last update.
- An agent who hands a chat to another department is no longer answered with 404 when they cannot see the
  ticket there.
- A chat transferred to a department stays transferred and waits in the queue when looking for an agent
  there fails. The request was answered with an error although the transfer was done.
- Assigning several tickets at once to somebody who has left the staff says how many were not assigned.
- With a `RoutePrefix` of your own, the two-factor redirects and the challenge form use the pages' real
  address (`/support/...`). They led to 404.
- When the best match by skill cannot take a ticket, automatic assignment takes the next best match
  instead of leaving skills out of account.
- Automations read the condition "Hours since assigned", which was ignored, so that the automation
  acted on every open ticket. "Exactly" a number of hours now means that hour, not "more than".

## [0.2.21] - 2026-12-30

### Security

- The customer ticket API (`support/tickets`: list, show, create, reply, close, reopen) returns
  only what a customer may read. Internal notes, the assignee, staff ids, SLA targets, metadata
  and other people's linked tickets are gone; `activities` and `tags` are now always empty
  lists. The remaining fields keep their names. Filters on staff-only state are ignored there.
- With roles and permissions on, the permission for a status change, a bulk action or an internal
  reply is asked for in whatever form the request body has. The bulk actions `close`, `resolve` and
  `change_priority` now need `ticket.edit`, and the first two also `ticket.close`. On these routes a
  body that cannot be read is answered with 400.
- Two-factor also covers plugin endpoints, newsletters and the live hub.
- A newsletter can be edited only while it is a draft or scheduled, and editing a scheduled one
  needs the `newsletters.send` permission.
- An API token can only be given to staff. With roles and permissions on, its owner may not hold
  a permission that the person creating it lacks.
- A SAML sign-in finishes only in the browser that started it, at the new `sso/complete` route.
  IdP-initiated sign-in, where allowed, works as before. If your own code starts the sign-in, call
  `SsoService.SamlLoginUrlAsync` with the `HttpResponse`: it also sets the cookie that the browser
  needs to finish. The overload with the `HttpRequest` returns only the URL.
- Newsletter webhooks find the delivery by its Message-ID only, no longer by the recipient's
  address. For bounces and complaints to be recorded, the mail must be sent with the Message-ID
  `<n-{newsletter id}-{tracking token}@your-domain>`. Postmark replaces the Message-ID: there,
  also send `n-{newsletter id}-{tracking token}` as the metadata field `escalated_message_id`.
  For SES, turn on "include original headers" for the notifications.
- Click links in newsletters are signed. Links mailed before this version still work when the
  newsletter contains the address; other addresses get a "no longer available" page.
- With roles and permissions on, a macro runs only when the user holds the permission for every
  step. The JSON macro routes no longer run another person's private macro.
- Assignees and followers who are no longer staff get no more ticket mail. If your own
  authorization policies decide who is staff, set `TicketAccessUserResolver` for this check.

### Fixed

- Data retention deletes attachment files with their rows, unless another attachment uses the
  same file, and clears the logged text of the emails of a deleted ticket. If you have your own
  `IAttachmentStorage`, implement `DeleteAsync`; until then its files stay where they are.
  Also set `PathComparison` there: without it, a file is kept while another attachment's path
  differs from it only in upper and lower case.
- Run the new `AttachmentFileIndex` migration (SQLite and PostgreSQL; there is none for SQL Server).
  It makes the search for attachments that share a file faster.
- A scheduled newsletter that is sent by hand at the moment it falls due goes out once.
- A scheduled newsletter that cannot be prepared no longer holds up the others.
- A paused newsletter is no longer mailed, and two dispatch runs at the same moment no longer send
  the same delivery twice. Pausing works at once, and a sent mail stays sent when saving that fails.
- A new newsletter that is sent at once is saved together with its deliveries, so a dispatch run in
  between can no longer mark it as sent.
- Deleting a draft newsletter is refused when its sending has started in the meantime.
- Only one agent gets a waiting chat when two accept it at the same moment.

## [0.2.20] - 2026-12-30

### Changed

- **Dependencies:** MailKit 5.2.1 and Microsoft.IdentityModel.JsonWebTokens 8.26.0.

## [0.2.19] - 2026-12-29

### Security

- The chat widget keeps only known-safe HTML elements and attributes in replies and knowledge base articles. The bundle is built from `@escalated-dev/escalated` 0.12.16.
- Turning two-factor off needs an authenticator or recovery code. It shares the
  challenge's limit of 5 attempts a minute. An unfinished setup is still removed without
  a code, and `TwoFactorService.ResetAsync` still resets an enrolment after a lost device.
- A recovery code can be used only once, also by two sign-ins at the same moment.

### Fixed

- Use the host database for `dotnet ef database update`. Earlier versions could report
  success after migrating a temporary SQLite file. Check the configured database and
  run the update again if its tables are missing. Package maintainers can set
  `EscalatedScaffoldMigrations=true` when generating provider migrations.
- End chats that wait 10 minutes without an agent, as the other backends do. The ticket
  stays open, the visitor gets the new-ticket email that was held back during the chat,
  and later replies are emailed. Before, an unanswered chat was only ended after 30 idle
  minutes, its ticket was resolved, and nobody was emailed.
- Staff API `POST /tickets/{reference}/macro` now answers `Macro "<name>" applied.` as staff
  API contract v1 says. An unknown macro, or one that is neither shared nor yours, is 404
  instead of 422. A missing or non-integer `macro_id` is still 422.
- Save attachments from SES mail, both the message read from S3 and inline `content`.
  Only the text and HTML bodies were read before, so attachments were dropped. They are
  stored with the same limits as other inline attachments.
- The getting started guide no longer says `dotnet ef database update` adopts a database
  created with `EnsureCreated()`. Only `MigrateEscalatedDatabaseAsync()` does; run it once
  before using the command line on such a database.

### Changed

- The README and getting started guide build the package from its GitHub release tag and
  map `Escalated` to that local folder in `nuget.config`, because it is not on NuGet yet.

### Removed

- The public type `Escalated.Data.EscalatedDbContextFactory` is no longer in the package.
  It was a design-time factory for the package's own migration scaffolding, and shipping it
  made `dotnet ef` ignore the host's database (see the fix above). Code that called it should
  resolve `EscalatedDbContext` from the host's services, or add its own
  `IDesignTimeDbContextFactory<EscalatedDbContext>`.

### Upgrading

- Update the published UI assets together with this version. Older ones do not ask for the
  code that turning two-factor off now needs.

## [0.2.18] - 2026-12-19

### Added

- Read inbound SES messages from a configured S3 bucket. Failed reads return HTTP 500 so SNS can retry. See [setup](https://github.com/escalated-dev/escalated-dotnet/blob/v0.2.18/docs/inbound-email.md#ses-mail-stored-in-s3).

### Fixed

- Update MailKit to 5.1.1.
- Send ticket follow-up emails after the chat session ends. Active chat messages stay in the chat.

### Upgrading

- This patch adds no database migrations.
- Use `@escalated-dev/escalated` 0.12.14 or later for shared pages.
- SES receipt verdicts and subscription confirmations require verified SNS signatures. When disabling a host user, remove access in the host policies or user resolver. MCP rechecks staff access, and its tokens cannot download attachments. Mentions respect ticket access, and internal notes stay out of follower and requester mail.
- .NET keeps its host notification settings. The `notify_agents_by_email` and `notify_requesters_by_email` switches apply to ports exposing them. The workflow `send_notification` email-delivery change applies to Laravel.
- S3 retrieval stays off unless you configure a bucket. Allow the reader to access only the mail prefix.
- AI assist (`ai_enabled`), the MCP server (`mcp_enabled`) and agent replies by email (`agent_replies_enabled`) remain off by default. Each has its own admin setting.

## [0.2.17] - 2026-12-14

### Added

- Connect a browser extension through agent consent, a single-use PKCE code and a revocable token.
- Check staff API requests, mail retries, MCP and admin pages against the shared compatibility suite in CI.

### Fixed

- Keep the opening message visible in MCP ticket conversations with more than 100 replies and notes.
- Reserve staff reply addresses even when email replies are disabled. A rejected reply cannot open a new customer ticket.
- Apply host staff permissions to REST and MCP actions when built-in roles are off.
- Prevent duplicate tickets and replies when an inbound provider retries the same delivery.
- Limit AI provider responses to 8 MiB.

### Upgrading

- Apply the `InboundDeliveryKey` and `ExtensionConsent` EF migrations for your provider (SQLite, PostgreSQL or SQL Server).
- Use `@escalated-dev/escalated` 0.12.14 or later for the shared admin and agent pages.
- To receive mail over IMAP, call `ImapPoller.PollAsync` from a scheduled job.
- AI assist (`ai_enabled`), the MCP server (`mcp_enabled`) and agent replies by email (`agent_replies_enabled`) remain off by default. Enable each separately in admin settings.
- SES receipt verdicts and subscription confirmations require verified SNS signatures. When disabling a host user, remove access in the host policies or user resolver. MCP rechecks staff access, and its tokens cannot download attachments. Mentions respect ticket access, and internal notes stay out of follower and requester mail.
- .NET keeps its host notification settings. The `notify_agents_by_email` and `notify_requesters_by_email` switches apply to ports exposing them. The workflow `send_notification` email-delivery change applies to Laravel.

## [0.2.16] - 2026-12-12

AI assist (`ai_enabled`), the MCP server (`mcp_enabled`) and agent replies by email (`agent_replies_enabled`) are off by default. Enable each separately in the admin settings.

The shared agent and admin pages require `@escalated-dev/escalated` 0.12.14 or later. Apply the `AiAssist` and `McpServer` migrations for the database provider in use (SQLite, PostgreSQL or SQL Server).

SES receipt verdicts and subscription confirmations require verified SNS signatures. When disabling a host user, remove access in the host policies or user resolver. MCP rechecks staff access, and its tokens cannot download attachments. Mentions respect ticket access, and internal notes stay out of follower and requester mail.

.NET keeps its host notification settings. The `notify_agents_by_email` and `notify_requesters_by_email` switches apply to ports exposing them. The workflow `send_notification` email-delivery change applies to Laravel.

### Added
- **Agent reply by email** (off by default). With `Escalated:Email:AgentReplies:Enabled` (or `agent_replies_enabled` on the admin Settings page) and an inbound secret set, ticket notifications to staff carry a Reply-To signed for the recipient, `reply+{ticket}.a{user}.{mac}@{Domain}`. A reply to it posts on the ticket as that person, or as an internal note when its first line is `#note`. The From address, ticket access, allowed domains and sender authentication are checked first; sender authentication fails closed (SES verdicts, or an `Authentication-Results` header from a trusted authserv-id). A rejected reply never opens a ticket, the webhook response gives the `reason`, and the person is told why at their stored address, at most three times an hour. See docs/agent-email-replies.md.
- **Reopen on emailed replies** is now a setting for requesters (`reopen_on_requester_reply`, default `always`, as before) and staff (`reopen_on_agent_reply`, default `never`), with `resolved_only` in between.
- **Quoted history** can be cut off requester replies (`strip_quoted_requester_replies`, default off). Notifications carry a `##- Reply above this line -##` marker only while one of these options is on.
- Postmark, Mailgun and SES messages now carry their headers (Mailgun's `message-headers` included), and `EmailMessage.Headers` lets a transport send extra headers.
- **MCP server for AI assistants (off by default).** Agents can connect Claude Code, Claude Desktop, Cursor, VS Code and other MCP clients to `POST support/api/v1/mcp` (stateless Streamable HTTP, protocol 2025-06-18 and 2025-03-26) and work tickets as themselves through seven tools: `list_tickets`, `get_ticket`, `search_knowledge_base`, `list_canned_responses`, `add_internal_note`, `reply_to_customer` (only once an admin allows it) and `update_ticket`. Every tool runs in the agent's ticket access scope and checks their permissions while roles and permissions is on. Admins turn it on at Admin > Settings > MCP server (`mcp_enabled`, `mcp_allow_customer_replies`, `mcp_allow_ticket_updates` in the settings table, `Escalated:Mcp` as the fallback); agents make tokens on the new `Escalated/Agent/ConnectAiAssistant` page (`support/agent/ai-assistants`). Until it is on the endpoint and pages answer 404. See docs/mcp.md.
- **AI assist for agents**, off by default (docs/ai-assist.md). Agents can draft a reply, summarize a ticket and rewrite composer text with an AI provider an admin connects under Admin, Settings, AI assist (`Escalated/Admin/Settings/AiAssist`): any OpenAI-compatible server (OpenAI, Azure OpenAI, OpenRouter, Gemini, Mistral, Groq, Ollama, LM Studio and others) or Anthropic. Nothing is sent to a customer by AI assist; the agent edits and sends. New routes `POST support/agent/tickets/{reference}/ai/suggest-reply`, `.../ai/summarize` and `POST support/agent/ai/rewrite` answer 404 while it is off, and `Escalated/Agent/TicketShow` gets an `ai` prop (null while off). Settings use escalated-laravel's `ai_*` keys in the settings table, with `Escalated:Ai` (`ESCALATED_AI_ENABLED`, `ESCALATED_AI_TIMEOUT`) as the fallback. API keys and logged prompts are sealed with ASP.NET Data Protection; keys never reach the browser and a saved key is never sent to another server unless typed again. Provider calls go through the named `HttpClient` `EscalatedAi` (no redirects, 10 second connect timeout).
- Migration `AiAssist` for SQLite, PostgreSQL and SQL Server: new tables `escalated_ai_connections` and `escalated_ai_requests` (no foreign keys). Additive only.

### Fixed
- **Internal notes are no longer emailed to people who can't see them.** An @-mention in an internal note now notifies only agents and admins (under the `escalated-agent` / `escalated-admin` policies) who can see the ticket. Before, under the default visibility (`all`), any user directory match was notified, so a requester or other non-staff user named in a note got the note's text by email, a `Mention` row and an in-app notification. Hosts that replaced the staff policies with claim-based ones should set `EscalatedOptions.TicketAccessUserResolver` so Escalated can check a mentioned user's claims; without it those users are not notified. Public replies are unchanged (they never process mentions).

### Security
- **AI assist's data fence catches spaced closing tags.** Ticket and draft text quoted to the model had `<ticket>` and `<draft>` tags rewritten so it could not close its block, but `< /ticket>` (a space after the bracket) slipped through. Space on either side of the slash is now covered.
- **SES sender verdicts are checked against Amazon's signature.** `SESInboundParser` now reads the SES receipt verdicts (SPF, DKIM, DMARC) only from an SNS notification whose signature verifies (`SnsSignatureVerifier`, registered by `AddEscalated()`; the signing certificate is fetched only from `https://sns.{region}.amazonaws.com`, with no redirects). Before, whatever posted to the inbound webhook with the inbound secret (a relay in front of SNS, say) could write passing verdicts for any sender, and `RequireAuthentication` on agent email replies then rested on the secret alone. An unsigned SES notification is still processed as before; only its verdicts are ignored.
- **SNS subscription confirmations are passed on only once verified.** `SESInboundParser` throws `SESSubscriptionConfirmationException` (whose `SubscribeUrl` the host visits) only when the SNS signature verifies and `SubscribeURL` is an `https://sns.{region}.amazonaws.com` URL; anything else is an `InvalidOperationException`, so whoever posts to the webhook cannot choose a URL for the host to fetch. A parser built by hand without an `SnsSignatureVerifier` no longer passes confirmations on; the one `AddEscalated()` wires up does.
- **Dependencies:** System.Security.Cryptography.Xml 10.0.16, which brings Microsoft.Bcl.Cryptography 10.0.16 for advisory GHSA-jhxf-6qff-p2jg (CVE-2026-128145, high). 10.0.15 failed the NuGet audit. No host changes needed.

### Upgrading
- **Run the new `McpServer` migration** (SQLite, PostgreSQL and SQL Server each have one). It adds the nullable `escalated_api_tokens.Kind` column; existing tokens keep `null` and work as before.
- Tokens made on the connect page (`Kind = "mcp"`) work only on the MCP endpoint: `ApiTokenAuthMiddleware` answers 403 for them elsewhere.
- `ApiTokenAuthMiddleware` and `EscalatedRateLimitMiddleware` now do nothing when an earlier copy already ran for the request, and the rate limiter keys API token requests by the token hash instead of the token row id (same limit, one bucket per token).
- Replies and notes can carry `Metadata`: `TicketService.AddReplyAsync` has an overload that takes it and sets it before the events fire.
- `Escalated/Admin/Settings` gains a `setting_pages` prop and staff get `escalated.mcp_connect_url` while MCP is on. Older frontends ignore both.

## [0.2.15] - 2026-11-25

### Added
- **Switch off the widget and guest routes.** `Escalated:Widget:Enabled` (`ESCALATED_WIDGET_ENABLED`) and `Escalated:GuestAccess:RoutesEnabled` (`ESCALATED_GUEST_ROUTES`), both default `true`, leave every `support/widget*` route, or every `support/guest*` and `support/api/v1/mobile/guest*` route, out of the route table when `false`. The `widget_enabled` and `guest_tickets_enabled` settings still switch them at runtime while they are on. No change unless configured.
- **Guard the customer portal and knowledge base** with `Escalated:Routes:CustomerPolicies`: authorization policies the customer routes and the knowledge base pages must pass on top of `escalated-customer` (default empty, no change). With a policy listed the knowledge base is no longer public. See "Staff-only installs" in docs/getting-started.md.
- **Scheduler heartbeat.** Each SLA check records `scheduler_sla_check_at` in the settings table. When it is missing or older than 15 minutes the admin Settings, Reports and Reports dashboard pages get `scheduler: {healthy: false, last_run_at, message, commands}`, `GET support/admin/settings/scheduler` returns the same object, the new `escalated-scheduler` health check reports Degraded and a warning is logged. The README now lists the recurring jobs (already run as hosted services by `AddEscalated()`).
- **Setup check.** Missing `IUserDirectory`, and nobody holding the admin or agent role under the default policies, are logged at startup and reported by the new `escalated-setup` health check.

### Changed
- A request that passes a staff policy but has no user id Escalated can read (a host policy replaced the default and the id lives in another claim) now fails with `EscalatedUserNotResolvedException`, which names the claims read and `UserIdResolver`, instead of acting as nobody.
- `GET support/admin/settings` no longer returns the internal heartbeat row.

## [0.2.14] - 2026-11-07

### Changed
- **Dependencies:** EF Core 9.0.22 (all providers), ASP.NET Core test packages 8.0.33, Microsoft.Extensions.Localization 10.0.14, System.Security.Cryptography.Xml 10.0.14 and Duende.IdentityModel 8.1.0. Duende 8 dropped its `Base64Url` helper, so the OAuth PKCE challenge now uses `Base64UrlEncoder` from Microsoft.IdentityModel.Tokens (same unpadded base64url output). No host changes needed.

## [0.2.13] - 2026-11-05

### Fixed
- **The publish workflow's test step passes again (no runtime changes).** The v0.2.12 publish run failed because `DefaultRouteTableTests.RouteTableIsUnchangedWithoutEmbedConfiguration` compared each endpoint's metadata types with a snapshot taken from a Debug build, and the compiler adds `DebuggerStepThroughAttribute` to async action methods only in Debug. The snapshot now leaves out compiler-generated attributes (`System.Diagnostics.*`, `System.Runtime.CompilerServices.*`), so the test passes on Release builds too; routes, names, actions, order, policies, filters and every other metadata type are still compared (#262). Test-only change: the package's code is the same as 0.2.12.

## [0.2.12] - 2026-11-05

### Upgrading
- **Optional: embed the admin in your own admin panel (off by default; no change unless configured).** With no `Escalated:Ui:Embed` configuration every route, policy, filter, page, shared prop, header and root view is unchanged (a test compares the whole endpoint table with a snapshot taken before this change). See docs/embedding-admin.md.
- **Live chat goes only to agents who are online.** Chat routing (widget chat start and department transfers) and the widget's chat availability now read the agent's own status (`AgentProfile.ChatStatus`), as escalated-laravel does: a routing rule's agent gets the chat only while `online`, otherwise it waits in the queue; availability needs an online agent with chat capacity. Away and offline agents, and agents with no profile, are skipped. Agents must set themselves Online to receive chats.
- **Run the new `AgentPanelData` migration** (SQLite, PostgreSQL and SQL Server each have one; `MigrateEscalatedDatabaseAsync()` or `dotnet ef database update`; ADR 2026-11-05-agent-panel-data). It adds `escalated_tickets.LastCustomerActivityAt`, `escalated_agent_profiles.ChatStatus` (default `offline`) and the `escalated_ticket_reads`, `escalated_customer_presence` and `escalated_notifications` tables. Existing tickets get no customer activity, so none turn unread on upgrade.
- **Agents get in-app notifications** (`Escalated:Ui:AgentNotifications`, on by default). Assigning a ticket to yourself creates none (it already sent no email), and the in-app `ticket_reply` notification is only for customer-side replies: another agent's reply still emails as before, but does not go into the feed.
- **`inbox` gains `unread`** (three more count queries, cached with the rest) and the agent ticket rows gain `is_unread`, `requester_online` and `requester_last_seen_at`. Older frontends ignore them.
- `EscalatedEventDispatcher` now also hands events to `AgentPanelEventDispatcher` (registered by `AddEscalated`).

### Added
- **Embedding the admin in your own admin panel** (optional; ADR 2026-11-05-embeddable-admin; `docs/embedding-admin.md`). `EscalatedOptions.EmbedAdmin(prefix:, policies:, layout:, rootView:, mode:, replaceAdminGate:, frameAncestors:, filters:)`, or `Escalated:Ui:Embed` (`Enabled`, `Mode`, `Prefix`, `Policies`, `Filters`, `ReplaceAdminGate`, `Layout`, `RootView`, `FrameAncestors`) and `ESCALATED_EMBED`, `ESCALATED_EMBED_MODE`, `ESCALATED_EMBED_PREFIX`, `ESCALATED_EMBED_FRAME_ANCESTORS`:
  - every action under `/support/admin` (admin screens and the admin JSON endpoints that share their URLs, plugin admin and plugin pages, API tokens, import, reports, settings) moves under the host's prefix with the same handler, plus the host's authorization policies and MVC filters; the `escalated-admin` policy stays unless `ReplaceAdminGate`; two-factor, route permissions and feature switches keep applying; the standalone URLs answer 404; the `route()` names, redirects, form URLs and plugin menu URLs follow; agent, customer, guest, knowledge base, widget, `/support/api`, SSO, two-factor enrolment and challenge, and newsletter routes do not move;
  - `escalated.embed` (`enabled`, `mode`, `layout`, `route`, `base_url`, `allowed_origins`) and `escalated.navigation` (the admin menu, filtered by the admin policy, served routes, feature switches and route permissions, with plugin admin items) on every Escalated page; `EscalatedAdminNavigation` / `HttpContext.EscalatedAdminNavigationAsync()` for Razor layouts;
  - `RootView`: a Razor view (`EscalatedEmbedRootViewModel`) renders embedded admin pages for server-rendered hosts;
  - iframe mode sends `Content-Security-Policy: frame-ancestors 'self' <origins>` and drops `X-Frame-Options` on embedded responses only, after all other middleware, and sends Escalated's own cookies on them as `SameSite=None; Secure` over HTTPS.
- **The agent panel's data** (ADR 2026-11-05-agent-panel-data, after escalated-laravel; `docs/agent-panel.md`):
  - agent status: `PUT`/`POST /support/agent/status` (`escalated.agent.status`), stored on the agent profile's `ChatStatus`; shared `escalated.agent_status` and `escalated.agent_statuses`;
  - knowledge-base search for agents: `GET /support/agent/kb/search` (`escalated.agent.kb.search`, `kb.view`), published articles, title matches first;
  - unread tickets: `escalated_ticket_reads` (under the ticket visibility filter), `escalated.agent.tickets.read` / `.unread`, bulk `mark_read` / `mark_unread`, `is_unread` on list rows (one query per page) and the ticket page, `inbox.unread` `{mine, unassigned, all}`, `TicketListFilters.UnreadFor`;
  - customer presence: the customer portal, the guest page and the widget record when the customer was last seen (throttled to 30 seconds); agent pages only show `requester_online` (within `Escalated:Ui:PresenceOnlineWindowSeconds`, default 120) and `requester_last_seen_at`;
  - notifications: `escalated.agent.notifications.index` / `.read` / `.read-all`, shared `escalated.notifications.unread_count`, types `ticket_assigned`, `ticket_reply`, `mention`, `sla_warning`, `sla_breached`, `chat_transferred`; notifications about tickets the agent can no longer see are redacted; with real time on, `notification.created` to the agent's SignalR group (`EscalatedHub.JoinNotifications()`).
- The seven new route names are in `UiRoutes` and mapped in `RoutePermissions`.

### Not sent
- Notification titles are English: this package sends no translated strings of its own for them.

## [0.2.11] - 2026-11-04

### Upgrading
- **The agent ticket pages send the agent panel's optional `inbox` and `queue` props** (shared frontend `docs/agent-panel.md`, as escalated-laravel sends them). Each agent list and ticket page request runs a few extra count queries (3 counts, 5 built-in views, 4 stats and one per saved view, up to 50 views), kept per agent and queue in this process for `Escalated:Ui:AgentInboxCacheSeconds` (default 10; 0 turns the cache off), so counts can lag a change by that long. Older frontends ignore the props.
- **A queue row's `latest_reply` is now the ticket's latest public reply.** It used to be the latest reply of any kind, so an internal note's body, time and author showed in the agent and admin lists and the agent dashboard; `last_reply_at` and `last_reply_author` follow it. Internal notes are never used.
- **The page props follow the frontend's current page manifest** (`tests/Escalated.Tests/Fixtures/escalated-pages.json`, refreshed to `@escalated-dev/escalated` 0.12.7): `Admin/SlaPolicies/Form` and `Admin/Departments/Form` (create and edit) send `schedules` (`[{id, name}]`, by name) for the business-hours schedule picker, as escalated-laravel #257; `Agent/TicketShow` sends `agents`, the agents and admins who can see the ticket (`[{id, name}]`, as escalated-laravel's `AssignableAgents`; colleagues' email addresses are not sent to the agent panel). `Admin/Settings/TwoFactor` already sent `required`. The picker's choice is now saved (see below).
- `sort_by=updated_at` now sorts newest first unless `sort_dir=asc`; it used to fall back to the creation date.
- **SLA policies and departments have a `business_schedule_id`** (nullable, foreign key to `escalated_business_schedules`, `ON DELETE SET NULL`), as escalated-laravel #256. Run the new `BusinessScheduleReferences` migration (`MigrateEscalatedDatabaseAsync()` or `dotnet ef database update`); SQLite, PostgreSQL and SQL Server each have one. **Business-hours SLA deadlines now count a business schedule when there is one:** for a `business_hours_only` policy the schedule is the policy's, else the ticket department's, else the default schedule (`is_default`, lowest id), else `Escalated:Sla:BusinessHours` exactly as before. An install with no business schedules sees no change; an install with a default schedule now counts SLA business hours (and its holidays) in it instead of the configured hours. Policies that are not business-hours-only still count calendar time.

### Added
- **`inbox` on `Escalated/Agent/TicketIndex` and `Escalated/Agent/TicketShow`**: `{ counts: { mine, unassigned, all }, views: [{ id, name, count, filters }], stats: { open, urgent, sla_at_risk, resolved_today } }`. Every number is a count through the ticket list's own filters (`TicketListQuery`, `TicketService.CountAsync`) and the ticket visibility filter, so it is what the agent sees by opening that list.
  - `counts` and view counts are of unresolved, unsnoozed tickets (not resolved or closed, not snoozed), unless a view's filters name a status.
  - `views` are the built-in views `urgent` (`priority=urgent&open=1`), `sla_at_risk` (`sla_at_risk=1`), `waiting_on_me` (assigned to the agent, `status=waiting_on_agent`), `waiting_on_customer` (assigned to the agent, `status=waiting_on_customer`) and `recently_updated` (`open=1&updated_within_hours=24&sort_by=updated_at`), then the agent's own and shared saved views, by position.
  - `stats` are for the current queue: the queue's filters plus `status=open` (a snoozed ticket keeps its status here, so it counts, as the list that tile opens shows it); `priority=urgent` (unresolved); `sla_at_risk=1`; `status=resolved&resolved_today=1`.
- **`queue` on both pages:** `{ key, title }`, with `key` `mine` (`assigned_to=<agent>`, or `assigned=me` / `assigned_to=me`), `unassigned` (`unassigned=1`), `all`, or `view:<id>` for a view picked with `view=<id>` or by sending exactly its filters. An unknown view id, or another agent's private view, selects nothing. The ticket page gets the queue last opened in the list (kept in an `escalated_agent_queue` cookie that only names a queue, since the pages need no session), or `all`.
- New ticket list filters: `sla_at_risk=1` (unresolved, with an SLA breached or a first response still unsent or resolution due within 60 minutes), `resolved_today=1` (resolved since the start of today, UTC), `open=1` (not resolved, closed or snoozed) and `updated_within_hours=<1..8760>`, on the agent and admin lists (`TicketListFilters.Open`, `SlaAtRisk`, `ResolvedSince`, `UpdatedSince`). A malformed value goes back with `errors`.
- **`requester_tickets` on the agent ticket page's `ticket`:** the requester's five most recent other tickets (`id`, `reference`, `subject`, `status`, `created_at`, `updated_at`), newest first, matched as `requester_ticket_count` is (the requester, or a guest's email) and through the ticket visibility filter. The agent panel's customer panel lists them as previous conversations. `related_tickets` is unchanged and still means linked tickets.
- **Agents can snooze and unsnooze from the agent panel:** `POST {prefix}/agent/tickets/{reference}/snooze` (`snoozed_until`, required, a date after now; otherwise it goes back with `errors`) and `POST {prefix}/agent/tickets/{reference}/unsnooze`, as escalated-laravel #289. They behave as the admin panel's snooze routes (the same `TicketSnoozeService`, activity and flash) and need `ticket.edit` when roles and permissions are on. A ticket outside the agent's visibility is a 404. The admin snooze routes now also answer a missing `snoozed_until` with "The snoozed until field is required."

- **The SLA policy and department forms save the schedule picker** (`business_schedule_id` on `POST`/`PUT {prefix}/admin/sla-policies` and `{prefix}/admin/departments`): blank is none, anything else must be an existing schedule (otherwise it goes back with `errors.business_schedule_id`), and it only changes when sent, as escalated-laravel's `StoreSlaPolicyRequest` / `StoreDepartmentRequest`. The edit pages' `policy` and `department` carry `business_schedule_id`. The JSON admin API refuses an unknown schedule on create with a 422. Deleting a schedule clears it from policies and departments.
- `SlaService.ScheduleForAsync(policy, ticket)`: the schedule a business-hours policy counts against (escalated-laravel's `scheduleFor`).

### Fixed
- `BusinessHoursCalculator`: a schedule with no open day counts calendar time instead of pushing the deadline a year out; an unknown time zone counts in UTC instead of throwing; a day with `enabled: false`, a missing start or end, or an equal start and end is closed; `24:00` is the next midnight instead of throwing.

### Not yet ported
- escalated-laravel #256's calculator also counts overnight windows (an end before the start), daylight-saving days in real seconds, and reselects a ticket's policy (and schedule) when its department changes. This package's calculator treats an overnight window as closed, and nothing here reselects a policy on a department change.

### Not sent
- `is_unread` and `requester_online`: Escalated tracks no per-agent read state or customer presence, so the list rows carry neither.
- Queue and view names are English: they are not in the package's translations yet.

### Changed
- The bundled widget is now `@escalated-dev/escalated` 0.12.8. The widget's source did not change in 0.12.8; the bundle is rebuilt with Vue 3.5.44, so it behaves as before.

## [0.2.10] - 2026-10-30

### Upgrading
- A host on ASP.NET Core Identity that set none of the SSO hooks used to find
  users through `IUserDirectory` and sign them in on the default sign-in
  scheme with a bare `NameIdentifier` claim; it now uses Identity's user
  store and `SignInManager`. Set the hooks to keep the old behaviour.

### Added
- **SSO works out of the box on ASP.NET Core Identity.** When the host
  registered `UserManager<TUser>` (and `SignInManager<TUser>`), `Escalated:Sso`
  now finds users with `FindByEmailAsync`, creates them with
  `UserManager.CreateAsync` and no password (only with `Sso.CreateUsers` on),
  and signs them in with `SignInManager.SignInAsync`, so no hooks are needed.
  `Sso.FindUserByEmail`, `Sso.CreateUser` and `Sso.SignIn` still win when set.
  Hosts without Identity behave as before. See
  [docs/access-control.md](docs/access-control.md#single-sign-on).

## [0.2.9] - 2026-10-30

### Upgrading
- **An Inertia visit to an Escalated UI route that ends in 403, 404, 419, 429, 500 or 503 now gets the shared `Escalated/Error` page** (props `status` and a generic `message`, as Rails and Laravel send them) instead of the host's or the action's error body, which the Inertia client could only show in a modal. A middleware added at the front of the pipeline (an `IStartupFilter`, so hosts change nothing) does it while `Escalated:Ui:Enabled` is on, so it also covers refusals from the host's authorization middleware and exceptions nothing else handled (logged, then answered with the 500 page). It looks only at Escalated's own UI controllers: the JSON API, widget, inbound email, SSO, plugin HTTP and newsletter tracking/webhook controllers, the host's own routes, unmatched URLs, full page loads, JSON clients (no `X-Inertia`), redirects and responses that are already Inertia pages are untouched. The action's or exception's own text never reaches the page. In the Development environment a 500 is left to the developer exception page.

## [0.2.8] - 2026-10-30

### Upgrading
- **Single sign-on is an install-level switch,** `Escalated:Access:Sso` /
  `ESCALATED_SSO`, default off. The new migration `SsoMessageIds` (all three
  providers) adds `escalated_sso_message_ids`. To turn it on: run the
  migrations, give the IdP the endpoints from Admin > Settings > SSO, make sure
  a SAML install has the IdP certificate, wire `Escalated:Sso` (how users are
  found, created and signed in, if the defaults do not fit), decide on
  `Sso.CreateUsers` and `Sso.SyncRoles`, then set `ESCALATED_SSO=true`.
- **Two-factor authentication is an install-level switch,**
  `Escalated:Access:TwoFactor` / `ESCALATED_TWO_FACTOR`, default off. The new
  migration `TwoFactor` (all three providers) adds `escalated_two_factors`; run
  `MigrateEscalatedDatabaseAsync()` or `dotnet ef database update`, then set
  the switch. Set `ESCALATED_TWO_FACTOR_REQUIRED=true` (or the setting) only
  after telling staff. The old admin-only JSON endpoints
  `POST support/admin/two-factor/setup` and `.../verify`, which stored nothing,
  are removed; enrolment is now the `Admin/Settings/TwoFactor` page.
  `TwoFactorService` was rewritten (Otp.NET, Data Protection) and its earlier
  stateless methods are gone. Enrolments are encrypted with the host's Data
  Protection key ring, which must be stable and shared across instances.
- **Roles and permissions is now an install-level switch,**
  `Escalated:Access:RolesPermissions` / `ESCALATED_ROLES_PERMISSIONS`, default
  off (ADR 2026-10-29-configurable-access-features). Off, the roles screens
  (`{prefix}/admin/roles*`) answer 404 and the admin/agent policies are the
  only authority; `escalated.permissions` is `['*']` for staff. The newsletter
  screens no longer check `newsletters.manage` / `newsletters.send` while it
  is off, so any admin may use them; installs that relied on those
  permissions to restrict admins must turn the switch on. To turn it on, seed
  (`PermissionSeeder`, also run at startup while on), give every staff user a
  role (at least one `admin`, `PermissionSeeder.AssignRoleAsync`), then set
  the switch. See `docs/access-control.md`.
- `ApiTokenAuthMiddleware` now signs a token request in as the token's owner
  when the host's authentication has not identified anyone, so the
  admin/agent policies apply to the owner.
- **New migration `PluginSystem`** (all three providers) widens
  `escalated_plugins.Slug` to 255 characters and adds `escalated_plugin_store`
  (`jsonb` data on PostgreSQL). Run `MigrateEscalatedDatabaseAsync()` or
  `dotnet ef database update`. Existing `escalated_plugins` rows are kept.
- Every page now shares `escalated.plugins` (`{}` until a plugin is active),
  from a second registered `IEscalatedUiSharedProps`
  (`Escalated.Plugins.PluginSharedProps`). Each page render reads the active
  plugins (one query on `escalated_plugins`).
- `EscalatedEventDispatcher` gains an optional `PluginEventDispatcher`
  parameter (last, defaulted); hosts constructing it by hand need no change.
- SDK plugins are off by default (`Escalated:Plugins:Runtime:Enabled`). With
  them on, install `@escalated-dev/plugin-runtime` and the plugins with npm in
  the content root (or set `WorkingDirectory`); Node 20+ must be on the path or
  named in `Command`.

### Added
- **Admin > Users roles picker.** While roles & permissions is on, the users
  screen sends `roles` (`{id, name, slug}`, by name) and each user's role slugs,
  and `PUT C:/Program Files/Git/support/admin/users/{userId}/roles` (`{role_ids: [...]}`, needs `role.manage`) replaces a user's
  roles, as escalated-laravel's `escalated.admin.users.roles`. 404 while the
  switch is off.
- Single sign-on while `ESCALATED_SSO` is on: SAML 2 (signed assertions with
  Issuer, Audience, Destination, Recipient, validity, InResponseTo and replay
  checks), OAuth 2 / OIDC (state + PKCE) and JWT (pinned algorithm, exp, aud,
  single-use jti), with host hooks to find, create and sign in users and
  optional role mapping. Admin > Settings > SSO is served.
- Two-factor authentication is enforced while `ESCALATED_TWO_FACTOR` is on:
  TOTP enrolment for every staff user (`Admin/Settings/TwoFactor`), a
  challenge after the host's login on every admin and agent page
  (`Auth/TwoFactorChallenge`, codes single-use, recovery codes, throttled),
  and an optional "required" mode (`two_factor_required`). Admin > Settings
  accepts a post with only `two_factor_required`, as escalated-laravel #275.
- Roles and permissions are enforced while `ESCALATED_ROLES_PERMISSIONS` is
  on: every admin, agent and staff API route also needs its permission
  (`Escalated.Authorization.RoutePermissions`, escalated-laravel's map; an
  unmapped staff route is refused), status changes to resolved/closed/reopened
  need `ticket.close`, bulk actions check each action, and API tokens are
  checked against their owner. Every page shares
  `escalated.features.roles_permissions`, `two_factor` and `sso`.
- Native plugins get cron schedules and widget badges, the same as SDK plugins:
  a native plugin lists five-field (UTC) schedules in
  `PluginManifest.CronSchedules` and implements `IPluginCron`, and
  `PluginCronBackgroundService` calls `RunCronAsync` for each due schedule of
  an active plugin every minute, as no user, within 30 s (now also without the
  plugin runtime). A native widget with `HasBadge = true` on a plugin that
  implements `IPluginWidgetBadges` carries `BadgeAsync`'s answer in
  `escalated.plugins.dashboardWidgets[].badge`, asked as the viewer within
  5 s (`null` when it fails, times out or answers anything but a number or a
  string). Both interfaces are optional; existing native plugins are
  unchanged.
- SDK plugin cron schedules run: with the runtime enabled,
  `PluginCronBackgroundService` sends the due five-field (UTC) schedules of
  active SDK plugins to the runtime as `cron` every minute, as no user. SDK
  plugin widgets with a `badge` function carry its answer in
  `escalated.plugins.dashboardWidgets[].badge`, asked as the viewer within 5 s
  (`null` when it fails).
- SDK plugin calls run concurrently and keep their own users: with a plugin
  runtime that stamps `host_call_id` on its `ctx` calls (after 0.2.0) the
  bridge no longer serves one call at a time, and answers each `ctx` call for
  the plugin and signed-in user of the call it names. With an older runtime it
  keeps calling one at a time, as before.
- Plugins, per the shared plugin contract (escalated-developer-context
  `domain-model/plugin-contract.md`), with escalated-nestjs as the reference.
  See `docs/plugins.md`.
  - Native plugins: `IEscalatedPlugin` / `EscalatedPlugin`, registered with
    `services.AddEscalatedPlugin<T>()`, listed as `registered`. Two plugins with
    one slug fail the host at startup.
  - SDK plugins through `@escalated-dev/plugin-runtime`: JSON-RPC 2.0 over
    stdio, started on first use, handshake and HTTP contract 1, `activate` /
    `deactivate`, `plugins: [active names]` on actions and filters, `ctx.*`
    served while the host waits and scoped to the plugin being served, the
    contract's timeouts, restart with backoff capped at 5 minutes; actions
    dropped, filters unchanged and endpoints 503 while it is down. Listed as
    `composer` (npm), so uninstall is refused.
  - Admin > Plugins (`Escalated/Admin/Plugins/Index`, `can_upload: false`) with
    `escalated.admin.plugins.index/activate/deactivate/destroy`: 303 and a
    flash (404 for JSON on an unknown slug), lifecycle in the contract's order
    with `plugin.activated`, `plugin.deactivated` and `plugin.uninstalling`,
    idempotent, store rows kept on uninstall. No upload route.
  - Plugin pages (`Escalated/Plugin/Page`, props from the plugin's
    `GET /{component}`), endpoints at `{prefix}/api/plugins/{slug}{path}`
    (admin, capability, page-script header for unsafe methods) and webhooks at
    `{prefix}/webhooks/plugins/{slug}{path}` (no auth), with `:param` paths,
    credentials stripped, the `httpResponse()` envelope and generic 500s.
  - The canonical events delivered to active plugins in the background with the
    contract's payloads (never legacy names); filters by priority
    (`PluginRegistry.ApplyFilterAsync`); `ctx.emit`, which cannot impersonate
    host events.
  - The full `ctx`: config, store (operators evaluated in .NET, field names
    validated), tickets and replies through `TicketService` with allow-listed
    keys and a 500-row cap, contacts, tags, departments, agents, broadcast, log,
    emit and currentUser; writes act as the signed-in user or nobody.
  - `escalated.plugins` on every page: `menuItems`, `pageComponents` and
    `dashboardWidgets` of active plugins, filtered by capability.
- `Escalated/Admin/Plugins/Index` and `Escalated/Plugin/Page` are rendered, so
  both are off the page-name parity "not rendered yet" list.

## [0.2.7] - 2026-10-28

### Upgrading
- Every guest route (widget, guest pages, mobile guest API) now also counts
  against `GuestRateLimit:RequestsPerMinute` (60 per IP per minute), including
  `GET support/widget/tickets/{reference}` and the guest page and its files,
  which had no limit. A host-registered `IGuestRateLimiter` is now also asked for
  the new `GuestThrottleScope.Request` scope.
- `POST support/widget/chat/start` now answers exactly as escalated-laravel:
  **201** (was 200) with `{ id, session_id, expires_at, ticket_reference,
  status, agent_name }`, where `id` and `session_id` are both the chat token,
  plus the widget's `agent`. `ticketId`, `visitorName` and `createdAt` are no
  longer returned; use `ticket_reference` to name the ticket. Clients that
  checked for exactly 200 should accept any 2xx.
- **New migration `ChatVisitorTokenExpiry`** (all three providers) adds a
  nullable `VisitorTokenExpiresAt` to `escalated_chat_sessions`. Run
  `MigrateEscalatedDatabaseAsync()` or `dotnet ef database update`. Chats
  already in progress keep working: the next widget request with their token
  gives it a full lifetime.
- Widget chat tokens now expire `Escalated:GuestAccess:TtlMinutes` after the
  chat starts (default 1440, clamped to 5 minutes .. 7 days), as in
  escalated-laravel. After that every `support/widget/chat/{token}/...` route
  answers 404, the SignalR `chat_token` handshake is refused, and the visitor
  starts a new chat.

### Added
- The mobile guest API under `support/api/v1/mobile/guest`, per the canonical
  contract (escalated-developer-context `domain-model/mobile-guest-api.md`):
  `POST verification`, `POST lookup`, `POST tickets`, `GET tickets/{token}`,
  `POST tickets/{token}/replies`, plus `GET tickets/{token}/attachments/{id}` for
  reply files. Same codes, grants and guest budgets as the widget and the guest
  pages; see `docs/guest-access.md`.
- `Escalated:GuestRateLimit:RequestsPerMinute` (default 60): one per-IP budget
  every guest route shares, on top of each route's own.

### Changed
- `POST support/widget/chat/start` also returns `expires_at`. Only the token's
  SHA-256 is stored, as before.

## [0.2.6] - 2026-10-22

### Added
- Live chat transfer (escalated-laravel `ChatController::transfer`): `POST support/admin/chat/{session}/transfer` (Laravel's path, following `Escalated:RoutePrefix` like End Chat), named `escalated.admin.chat.transfer` so the shared `Agent/TicketShow` transfer menu reaches it from the agent's signed-in session, and `POST support/agent/chat/{sessionId}/transfer` on the agent chat API. Both are behind the agent policy. The body is `{agent_id, department_id}` (either or both); the shared `ChatActionBar`'s `{type: "agent"|"department", id}` is accepted too. With an agent, the session and ticket are reassigned to them. With only a department, the ticket moves there and the chat goes back to the queue (unassigned, waiting), then chat routing runs again for the new department. A missing or non-integer target, an unknown department, an ended chat, or (under restricted visibility) an agent who cannot see the ticket in its new department is a 422; an unknown session is a 404. New `ChatSessionService.TransferAsync`, `ChatSessionTransferredEvent` and `ChatTransferRefusedException`.
- `chat.transferred` is sent to outbound webhooks and runs workflows; `WorkflowEngine.TriggerEvents` now offers it (the webhook form already listed it). The webhook `chat` payload adds `from_agent_id`, `to_agent_id` and `to_department_id`, as in Laravel.
- `POST support/admin/chat/{session}/end`, named `escalated.admin.chat.end` for the shared pages, so the agent ticket page's End Chat button works: it posts `{}` as JSON with the chat session id from the agent's signed-in session (any staff member, as `support/agent/chat/{sessionId}/end`). It answers `200 {message: "Chat ended."}`, `422 {message: "Chat is already ended."}` for a chat that has already ended, as escalated-laravel does, and `404` for an unknown session. Unlike the other routes it follows `Escalated:RoutePrefix`. `POST support/agent/chat/{sessionId}/end` is unchanged (still `400` when already ended).

## [0.2.5] - 2026-10-22

### Upgrading
- With `Escalated:Ui:Enabled` on, `GET`/`POST support/admin/automations`, `support/admin/business-hours`, `support/admin/skills` (and `skills/create`, `skills/{id}/edit`, `PUT`/`DELETE skills/{id}`) and `GET support/admin/capacity` answer Inertia visits and browser navigations with the pages; API clients are unchanged. Nothing changes with the UI off.

### Added
- The admin operations pages, as escalated-laravel's controllers serve them (UI on, admin only): `Escalated/Admin/Automations/Index` and `Form` (`support/admin/automations`, `/create`, `/{id}/edit`; a name and at least one condition and action; new ones go last), `Escalated/Admin/BusinessHours/Index` and `Form` (`support/admin/business-hours`; IANA timezones, holidays saved with the schedule, one default), `Escalated/Admin/Skills/Index` and `Form` (routing tags, departments, and staff with a 1-5 proficiency; unique names), `Escalated/Admin/Capacity/Index` (`support/admin/capacity`, `PUT .../capacity/{id}` with `max_concurrent` 1-999) and `Escalated/Admin/AuditLog/Index` (`support/admin/audit-log`, 50 a page, filtered by user, action, resource type and dates; `workflow.created` shows and filters as `created`).
- `PageNameParityTests` lists the shipped pages not rendered yet, so the list is always the remaining work (82 of 91 rendered).
- `Escalated/Admin/Reports/AgentDetail` (UI on, admin only) at `GET support/admin/reports/agent/{id}/detail` (`days`, default 30): one agent's tickets, resolutions, first response and resolution averages, CSAT, response-time percentiles, replies and resolutions per day, workload and CSAT breakdown, each against the period of the same length before it. It sends the props the component declares (`agent`, `total_tickets`, ...), as escalated-rails does; escalated-laravel's own `agent_id`/`metrics`/`percentiles` are not read by the component (83 of 91 rendered).

## [0.2.4] - 2026-10-22

### Upgrading
- Saving a webhook from the admin form with the secret field left blank (or missing) now keeps the stored signing secret, because the form no longer receives it; it used to clear it. Send `clear_secret: true` to remove it. Any other value replaces it, and create is unchanged.
- The webhook JSON API (`GET`/`POST support/admin/webhooks`) and the webhook pages no longer return `secret`; read `has_secret` instead. `POST support/admin/webhooks` still accepts `url`, `secret`, `description`, `events` and `active`.
- API responses that serialize `Ticket` no longer include `guestToken`; the widget still hands a guest its legacy token explicitly when `GuestAccess:LegacyTokens` is on.
- `AddEscalated()` registers `RetentionPurgeBackgroundService`, which runs the data retention purge once a day. Every period defaults to `never`, so until an admin sets one it only removes expired guest verification codes. Note that it permanently deletes tickets soft-deleted (`DeletedAt`) more than 30 days ago, as Laravel's command does. Remove the hosted service from the container to opt out.
- Apply the `ImportJobUser` migration (all three providers): a nullable `UserId` on `escalated_import_jobs`.
- The JSON import API no longer returns a job's `Credentials`.
- Import adapters that offer attachments must send each file's bytes as `content`; a stored path from the source is refused.
- Nothing changes until you set `Escalated:Ui:Enabled` to `true`. Then the page routes that share a path with the JSON API (`GET support/agent/tickets`, `GET support/admin/tickets`, `POST support/agent/tickets/bulk`, `GET`/`POST support/admin/settings`, the `support/admin/departments`, `support/admin/tags` and `support/admin/workflows` routes) answer Inertia visits and browser navigations (`Accept: text/html`) with the page; API clients that send `Accept: application/json` (or no `Accept`) still get JSON. `AddEscalated()` now calls `AddDataProtection()`, which the flash cookie uses.
- **New migration `AdminPageColumns`** (all three providers): `escalated_escalation_rules` gains `TriggerType` (default `time_based`) and `Order` (default 0), and `escalated_ticket_statuses` gains `Category` (default `open`) and `Description`. Run `MigrateEscalatedDatabaseAsync()` or `dotnet ef database update`.
- The SLA policy, escalation rule, canned response, macro, webhook, users, roles and API token list routes, and their `POST`, `PUT`, `PATCH` and `DELETE` routes the JSON API also answers, now answer Inertia visits and browser navigations with the page; API clients are unchanged.
- **New migration `CustomFieldsAndObjects`** (all three providers): `escalated_custom_fields` gains `Context` (default `ticket`), `Placeholder` and `Description`, field and custom object names may be 255 characters, and `escalated_custom_field_values` gets a unique index on (`CustomFieldId`, `EntityType`, `EntityId`); the migration first deletes all but the newest of any duplicate values. Existing `TicketId` values are kept, and new ticket values set it too.
- With the UI on, `GET` and `POST support/admin/custom-fields` answer Inertia visits and browser navigations with the page; API clients are unchanged, except that the JSON create now makes a unique slug instead of failing on a duplicate.
- A client that read the newsletter screens' nested camelCase props (`fromName`) should read snake_case (`from_name`).

### Added
- The admin Import wizard, as escalated-laravel's Admin\ImportController, on its paths and props (UI on): `Escalated/Admin/Import/Index` (`GET support/admin/import`, page requests; the JSON API keeps the rest), `Connect` (`GET support/admin/import/{platform}/connect`, with `POST .../test-connection` answering `{success[, error]}`, 422 when the source throws), `Mapping` (`GET .../mapping`), `Review` (`POST .../review`, which writes nothing), `start` (`POST .../start`) and `Progress` (`GET support/admin/import/progress/{job}`, polled through `GET .../status/{job}`, with `POST support/admin/import/{pause,resume,cancel}/{job}`). Admin only.
  - `IImportAdapter` gains `DisplayName`, `CredentialFields`, `DefaultFieldMappings` and `AvailableSourceFieldsAsync`, each with a default, so existing adapters still compile. Escalated ships no adapter: register yours (a Zendesk or Freshdesk one) as `IImportAdapter`.
  - `ImportService` now runs as Laravel's does: under `ImportContext` (an `AsyncLocal`, so only the run is in import mode), each entity type resumed from its saved cursor and counters, progress and an error log saved per batch, and a stop between batches when the job is paused or cancelled; a completed job drops its credentials. It imports contacts (host users found through `IUserDirectory`, others as Escalated contacts on guest tickets), agents, tags, departments, tickets (description, requester, assignee, department, tags and source timestamps) and replies (author and timestamps). Unknown statuses and priorities fall back to open and medium.
  - Credentials are sealed with ASP.NET Data Protection: between test-connection and start in an HttpOnly cookie scoped to the import paths, then on the job. Started and resumed imports run in the background (`IImportDispatcher`; register your own to use a queue, and call `ImportService.RunAsync(jobId)` from it).
  - Import mode holds back SLA policy attachment, breach and warning checks, escalation rules and automations.
  - Custom fields: a `custom_fields` record (`name`, `type`, `options`) is found by slug or created, as Laravel's `persistCustomField`; the type must be one the custom field admin accepts and a select needs options. A ticket record's `custom_fields` object (`{key: value}`) becomes the ticket's values: the wizard's ticket field mapping decides each key (`"custom_fields.<slug>"` lands on that field, `""` skips it), else the key is a custom field source id from the same import, else a slug. Each value is checked as a ticket update checks it; one that fails is left out and logged under `custom_field_values` with the ticket's source id, and the ticket is kept. Fields a record does not carry are not required.
  - Attachments: an `attachments` record (`parent_type` `ticket` or `reply`, default `reply`; `parent_source_id`, `filename`, `mime_type`, `content` as bytes or base64) is held to the page-upload rules (`Attachments.MaxSizeKb`, the blocked file types, the base name only) and written through `IAttachmentStorage`. Unlike Laravel, a source `path` is never trusted: a record without `content` fails.
  - Satisfaction ratings: a `satisfaction_ratings` record (`ticket_source_id`, `rating` or `score`, `comment`, `created_at`) is written on its imported ticket as a 1-5 integer, one per ticket, comment up to 2,000 characters, with no rater and none of a live rating's rules or effects.
- **Inertia UI** behind `Escalated:Ui:Enabled` (default `false`; escalated-laravel defaults it to `true`). See [docs/inertia-ui.md](docs/inertia-ui.md). The Inertia protocol: an HTML first visit through a host-replaceable root view (`IEscalatedUiRootView`; the default writes `Ui:HeadHtml`, the page object for Inertia 1/2 and 3, and a `window.route()` helper with escalated-laravel's route names), JSON page objects for `X-Inertia` visits, the asset version check (`Ui:Version`, `409` with `X-Inertia-Location`), partial reloads, `303` after form posts, and flash messages and validation errors carried in a data-protected cookie. Shared props as escalated-laravel shares them: `auth.user`, `flash`, `errors` and `escalated` (`prefix`, `is_agent`, `is_admin`, `permissions`, `features`, the knowledge base and guest ticket switches, `agent_type`); add your own with `IEscalatedUiSharedProps`. Page props are snake_case, as the pages read them; the JSON API keeps its casing.
- Agent pages: `Escalated/Agent/Dashboard` (`GET support/agent`), `TicketIndex` (`GET support/agent/tickets`) and `TicketShow` (`GET support/agent/tickets/{reference}`), with the form posts `reply`, `note` (with file attachments), `assign`, `status`, `priority`, `tags`, `department`, `macro`, `follow`, custom actions, and bulk actions.
- Customer pages: `Escalated/Customer/Index` (`GET support`), `Create` (`GET support/create`, `POST support`) and `Show` (`GET support/{reference}`), with `reply`, `close`, `reopen` and `rate` posts. Customers see only tickets they opened, only public replies, and staff by display name only (escalated-laravel `CustomerTicketPayload`).
- Admin pages: `Escalated/Admin/Settings` (`GET`/`POST support/admin/settings`; `supported_settings` lists only the settings this backend reads from the settings table: `guest_tickets_enabled`, `show_powered_by`, `knowledge_base_public`, `widget_enabled`, `widget_color`, `widget_position`, `widget_greeting`, `widget_allowed_origins`), `Departments/Index` and `Form` (create, edit, update, delete; a deleted department's tickets keep going with none), `Tags/Index` (create, update, delete), and `Workflows/Index` and `Form`, served by the workflow admin routes themselves: a page request gets the page and a page form post a 303 with a flash, or back to the form with its errors.
- Admin ticket pages: `Escalated/Admin/Tickets/Index` (`GET support/admin/tickets`, with `agents` and `savedViews`) and `Admin/Tickets/Show` (`GET support/admin/tickets/{reference}`, with `agents` and `is_snoozed`), with the agent pages' form posts and bulk actions under `support/admin/tickets`, plus `snooze` and `unsnooze`. Both ticket areas also answer `replies/{reply}/pin` (pin or unpin an internal note) and `presence` (the other staff viewing the ticket), which the shared ticket page calls.
- Admin configuration pages: `Escalated/Admin/SlaPolicies/Index` and `Form`, `EscalationRules/Index` and `Form`, `CannedResponses/Index`, `Macros/Index`, `Statuses/Index` and `Form`, and `Webhooks/Index`, `Form` and `DeliveryLog`, with escalated-laravel's routes and props, create/update/delete form posts for each, and webhook delivery retry (`POST support/admin/webhooks/deliveries/{id}/retry`). Escalation rules now run in their `Order`.
- People pages: `Escalated/Admin/Users/Index` (served by the users admin routes for page requests, with the role toggle answering a 303 and a flash), `Roles/Index` and `Form` (create, update, delete; system roles cannot be deleted), and `ApiTokens/Index` (create, flashing the plain token once as `plain_text_token`, and revoke). `api_enabled` reports whether the host's pipeline includes `ApiTokenAuthMiddleware`, which now takes an optional `ApiTokenAuthState`.
- Knowledge base pages: `Escalated/Admin/KnowledgeBase/Articles/Index` and `Form` and `Categories/Index` (`support/admin/kb-articles`, `support/admin/kb-categories`, with create, update and delete), and the public `Customer/KnowledgeBase/Index` and `Article` (`GET support/kb`, `GET support/kb/{slug}`, `POST support/kb/{slug}/feedback`), which follow `Escalated:KnowledgeBase` and the `knowledge_base_public` setting.
- Guest pages: `Escalated/Guest/Create` (`GET support/guest/create`, `POST support/guest` with a verified `ticket` code, redirecting to the private link) and `Guest/Show` (`GET support/guest/{token}`, with `reply` and `rate` posts) on the verified guest flow. The ticket's files are served to the grant holder at `support/guest/{token}/attachments/{id}`; internal notes stay hidden.
- `Escalated/Admin/Workflows/Logs`, served by the workflow logs routes (`GET support/admin/workflows/logs`, `.../{id}/logs`) for page requests.
- Report pages: `Escalated/Admin/Reports` and `Reports/Dashboard`, `AgentMetrics`, `SlaReport`, `CsatReport`, `ResponseTimes`, `ResolutionTimes`, `AgentRanking`, `SlaTrends`, `Cohorts` and `Comparison` under `support/admin/reports`, with escalated-laravel's routes and figures. `GET support/admin/reports`, `/sla` and `/csat` still answer API clients with JSON.
- Custom field and custom object pages, with escalated-laravel's routes and props: `Escalated/Admin/CustomFields/Index` and `Form` (`support/admin/custom-fields`: create, edit, update, delete, and `POST custom-fields/reorder` with `positions: [{id, position}]`) and `Escalated/Admin/CustomObjects/Index`, `Form` and `Records` (`support/admin/custom-objects`: create, edit, update, delete with its records, and `GET`/`POST custom-objects/{id}/records`, `PUT`/`DELETE custom-objects/{id}/records/{record}`). Fields take a `context` (`ticket`, `user`, `organization`), `placeholder` and `description`, and the types `text`, `textarea`, `select`, `multi_select`, `checkbox`, `date` and `number`; a select needs at least one option, and slugs come from the name (`order_number`, then `order_number_2`). Record `data` is checked against the object's `fields_schema` (required keys, numbers, dates, select options, no unknown keys; errors keyed `data.<name>`).
- Ticket custom field values through a `custom_fields` object keyed by field slug, on the customer create page (`POST support`), the customer JSON API (`POST support/tickets`) and a new ticket update route on the agent and admin areas (`PUT support/agent/tickets/{reference}`, `PUT support/admin/tickets/{reference}`, escalated-laravel's `tickets.update`; it saves only `custom_fields`). Only active `ticket` fields count. On create every required field must be filled; on update only the keys sent are checked, an empty optional value clears it, and omitting `custom_fields` changes nothing. Errors are keyed `custom_fields.<slug>` (back to the form, or 422 from the JSON API), and a failed create writes no ticket. `Customer/Create` gets the field definitions as `custom_fields`; `Customer/Show`, `Agent/TicketShow`, `Admin/Tickets/Show` and the JSON ticket detail (`GET support/tickets/{id}`, `support/agent/tickets/{id}`, `support/admin/tickets/{id}`) get `custom_fields` with each field's decoded `value` (`multi_select` an array, `checkbox` a boolean, `number` a number). Guest and widget ticket creation do not take custom fields yet.
- The admin Settings sub-pages, with escalated-laravel's routes, props, validation and flash messages (UI on, admin only): `Escalated/Admin/Settings/CsatSettings` (`support/admin/settings/csat`), `DataRetention` (`support/admin/settings/data-retention`, with `purgePreview`), `EmailSettings` (`support/admin/settings/email`: `email_addresses` normalised to `email`, `display_name`, `department_id`, `dkim_status`, and `default_reply_address`; stored only, as in Laravel), `PublicTickets` (`support/admin/settings/public-tickets`, saving the guest policy keys the widget reads over `POST` or `PUT`) and a read-only `DatabaseConnection` (`support/admin/settings/database`, `POST .../database/test`): the connection is the host's `EscalatedDbContext` registration, so it is shown pinned and a switch is refused. All values live in the settings table; the route names are in `UiRoutes`.
- Data retention, as Laravel's `escalated:purge-expired`: `DataRetentionService.PurgeExpiredAsync(dryRun, force)` soft-deletes closed tickets past `retention_closed_tickets` (`force` deletes them with their replies, attachments, links, followers, ratings and the rest; inbound emails and merged tickets are unlinked), deletes tickets soft-deleted over 30 days ago, attachment rows and audit logs past their periods, and expired guest verification codes. `RetentionPurgeBackgroundService` runs it daily.
- The saved-view API (`support/admin/saved-views`) also accepts `filters` as a JSON object and `is_shared`, which is what the shared views dialogs send; a string `filters` and `isShared` still work.
- `TicketListFilters.TagIds` and `TicketListFilters.FollowedBy`.
- Pages not served yet (each still a JSON endpoint or missing; all names under `Escalated/`): Admin/AuditLog/Index, Admin/Automations/Form, Admin/Automations/Index, Admin/BusinessHours/Form, Admin/BusinessHours/Index, Admin/Capacity/Index, Admin/Plugins/Index, Admin/Reports/AgentDetail, Admin/Settings/Sandbox, Admin/Settings/SsoSettings, Admin/Settings/TwoFactor, Admin/Skills/Form, Admin/Skills/Index, Admin/Workflows/Builder, Auth/TwoFactorChallenge, Error, Plugin/Page.

### Security
- **Stored secrets are no longer sent to admin pages or API clients** (escalated-laravel #258). The webhook edit page received the webhook's signing secret, and the webhook JSON API (`GET support/admin/webhooks`, and the `POST` response) returned it with every webhook. `Webhook.Secret` is now `[JsonIgnore]` and pages and the API see `has_secret` instead. Admin and agent ticket JSON returned a guest ticket's legacy `GuestToken`, which opens the ticket; it is now `[JsonIgnore]`. `ApiToken.TokenHash` is `[JsonIgnore]` too, though no response sent it. The import pages are built from Laravel's explicit field list (`id, platform, status, progress, field_mappings, error_log` (the last 50), `started_at, completed_at, created_at`); they never carried the credentials, which stay sealed and are read server-side by the run.

### Changed
- The bundled widget is now `@escalated-dev/escalated` 0.12.4. The widget's source did not change in 0.12.4; the bundle is rebuilt with the frontend's newer build tools, so it behaves as before.
- The newsletter screens render through the Inertia renderer. With the UI off they still answer `{component, props}` JSON, but nested props are now snake_case (`from_name`, `summary_total`, `target_list`), which is what their pages read; they rendered with blank fields before. With the UI on, an Inertia form post answers `303` instead of `{redirect}` JSON.

## [0.2.3] - 2026-10-21

### Upgrading
- **Guest tickets and widget chats now need a verified email.** `POST support/widget/tickets` and `POST support/widget/chat/start` need `verification_id` and `verification_code` from `POST verification`, answering 422 without them. Ticket creation answers 201 with `guest_access_token` and `expires_at` instead of `id` and `guestToken`. The bundled widget already sends the code step. Codes are emailed through `IEscalatedMailTransport`, so configure `Escalated:Email:Smtp` (or your own transport); without one, no code can arrive. Set `Escalated:GuestAccess:Secret` (or `Email:InboundSecret`) to the same value on every instance.
- **Permanent guest tokens stop authorizing** the widget's ticket routes and the hub. Set `Escalated:GuestAccess:LegacyTokens` to `true` to accept them during a transition; creation then also returns `guestToken`. Guests with older tickets can verify their email and look the ticket up by reference for a new link.
- **New migration `VerifiedGuestAccess`** (all three providers) adds `escalated_guest_verifications` and the ticket columns `GuestAccessHash` and `GuestAccessExpiresAt`.
- Nothing is emailed until `Escalated:Email:Smtp:Host` is set, so existing installs send nothing new; the first notification logs that emails are off. Agents and followers are emailed through your `IUserDirectory` addresses.
- A host that registered its own `IEscalatedNotificationSender` now has it called for every notifying event, not only mentions. Register `NullNotificationSender` to keep notifications off.
- **New migration `WorkflowDelayedActions`** (all three providers) adds `escalated_delayed_actions`. Run `MigrateEscalatedDatabaseAsync()` or `dotnet ef database update`.
- Event names need no migration. Stored webhook subscriptions and Workflows that use a legacy name (`ticket.tagged`, `ticket.untagged`, `tag.added`, `tag.removed`, `internal_note.added`, `internal_note.created`, `ticket.replied`, `chat.session_started`, `chat.session_ended`) are read as the canonical name and keep firing. The payload's `event` field and the `X-Escalated-Event` header carry the canonical name, so a receiver that switches on the old name should accept the new one. Creating a webhook stores canonical names.

### Added
- **Verified guest access** (escalated-laravel `docs/guest-access.md`; see [docs/guest-access.md](docs/guest-access.md)). `POST verification` and `POST lookup` on `support/widget` and the new `support/guest` prefix. Guests prove their mailbox with an emailed eight-digit code: it is bound to the email and the purpose (`ticket`, `chat`, `lookup`), lasts 10 minutes, allows 5 guesses and is spent once. Code delivery per mailbox is budgeted (3 per client IP and 10 overall per hour, 429 with `Retry-After`). Only HMAC digests of the email and code are stored (`Escalated:GuestAccess:Secret`, falling back to `Email:InboundSecret`).
- Guest tickets get an expiring access grant (`guest_access_token`, `expires_at`; `GuestAccess:TtlMinutes`, default 1440). Only its SHA-256 is stored, and a new grant revokes the previous one. `GET support/widget/tickets/{reference}`, its `reply` and `rate` take it as `Authorization: Bearer`. The SignalR hub accepts it as `guest_token`.
- Widget `/config` answers `guest_verification_required: true` and `status_lookup_enabled: true`, so the widget's Status tab is back.
- The `widget_enabled` setting (default on) switches every widget route off (403, `/config` answers `{enabled: false}`). The `guest_tickets_enabled` setting (default on) refuses guest tickets and lookups and is reported in `/config`.
- `POST support/widget/chat/start` is throttled per IP. `verification` and `lookup` have their own per-IP limit (`GuestRateLimit:VerificationsPerMinute`, default 10).
- **Workflow admin** (`support/admin/workflows`, admin policy): list, options, show, create, update, delete, toggle, reorder and logs, taking the shared builder's body (escalated-developer-context `domain-model/workflow-admin-contract.md`). Validation failures answer 422 with `{message, errors}`. See [docs/workflows.md](docs/workflows.md).
- Workflow actions `set_type`, `send_webhook` (SSRF-guarded, no redirects) and `delay`. A delay holds the remaining actions in the new `escalated_delayed_actions` table; `WorkflowDelayedActionBackgroundService` runs them when due, after checking the conditions again, and cancels them if the ticket was resolved or closed.
- Workflow conditions on `tags` (by name, as a list) and `hours_since_created` / `hours_since_updated`. Workflows stored as a flat condition list or as `{match, rules}` are evaluated.
- **Notification emails out of the box.** The default `IEscalatedNotificationSender` is now `EmailNotificationSender` (was the no-op `NullNotificationSender`), and `NotificationEventDispatcher` calls the registered sender on ticket created, public reply, assignment, status change, escalation, resolution and SLA breach. It never called it before, so a host sender only ever heard about mentions. Recipients follow the Laravel reference's listeners, and nobody is emailed about their own action. Emails are threaded on the ticket's anchor `Message-ID`, carry the signed `Reply-To` when `Email.InboundSecret` is set, and go through `IEscalatedMailTransport`; the default `SmtpMailTransport` uses the new `Email.Smtp` settings plus `Email.FromAddress` / `Email.FromName`. See [docs/notification-emails.md](docs/notification-emails.md).
- `IEscalatedNotificationSender` gains overloads of `SendAssignmentNotificationAsync` and `SendStatusChangeNotificationAsync` that take the causer, with default implementations that call the existing methods.
- Live chat events reach webhooks and Workflows: `chat.started`, `chat.assigned` (an agent accepts, or routing assigns one when the chat starts), `chat.message` (new `ChatMessageEvent`) and `chat.ended`. Payloads carry `chat.session_id`, `ticket_id`, `status`, `agent_id` and `department_id`, never the visitor's token or email.
- Workflows can be triggered by `ticket.resolved`, `ticket.closed`, `ticket.unassigned`, `ticket.escalated`, `ticket.tag_removed`, `note.created` and the chat events. These were raised but never reached Workflows.
- `EventNames`: the canonical names, the legacy names, and `EventNames.Canonicalize`.

### Changed
- `WorkflowEngine.ActionTypes` lists what the executor runs. `send_notification` is no longer offered (nothing sent it); `insert_canned_reply` is now listed.
- `add_tag` / `remove_tag` find the tag by name, which is what the builder sends (slug and id still work). `add_note` fills in `{{field}}` placeholders.
- Tag events are dispatched after the tag is saved, so a Workflow's `tags` condition sees it.
- **Webhook and trigger names follow the shared event vocabulary** (escalated-developer-context ADR 2026-10-21). Internal notes are sent as `note.created` (was `internal_note.added`), tags as `ticket.tag_added` / `ticket.tag_removed` (were `ticket.tagged` / `ticket.untagged`), and the tag trigger is `ticket.tag_added` (was `ticket.tagged`).
- `WorkflowEngine.TriggerEvents` no longer offers `reply.agent_reply`, which nothing ever raised; a Workflow saved with it never ran.

## [0.2.2] - 2026-10-21

### Changed
- The bundled widget is now `@escalated-dev/escalated` 0.12.3. It keeps its script settings when `embed.js` is placed in the page `<head>`, and Enter no longer picks a stale mention suggestion.

### Upgrading
- **Migrations now create the whole schema.** The package ships one baseline migration per provider (SQLite, PostgreSQL, SQL Server) and picks the set for the provider in use. Call `await app.Services.MigrateEscalatedDatabaseAsync()` at startup, or run `dotnet ef database update --context EscalatedDbContext`. The old README step `dotnet ef migrations add` is no longer needed.
- A database created with `EnsureCreated()` (as the demo host did) is adopted by `MigrateEscalatedDatabaseAsync()`: the baseline is recorded as applied and only later migrations run. Tables added to the model after that database was created are not back-filled; compare against the baseline if you skipped versions.
- Hosts that keep Escalated's migrations in their own assembly (`MigrationsAssembly("MyApp")`) are unaffected.
- Inbound email attachments are now stored. Configure `Attachments.LocalRoot` or register your own `IAttachmentStorage`.

### Fixed
- An empty database got no Escalated tables: the bundled migrations only added deltas on top of tables nothing created. `Migrate()` on an empty SQLite database failed in the first migration.
- Inbound email attachments were dropped. Inline attachments are now stored through `IAttachmentStorage` (default: local files under `Attachments.LocalRoot`), provider-hosted ones are downloaded, files over `MaxSizeKb` or with executable extensions are skipped, and at most `MaxPerReply` are kept. Ticket and reply screens now load them (`EscalatedDbContext.LoadAttachmentsAsync`).
- Webhook and attachment-download URLs could reach internal hosts: only literal private IPs were refused. The HTTP handler now resolves the host itself, refuses the connection if any resolved address is loopback, private, link-local or cloud-metadata, connects to the address it checked, never follows redirects and ignores the system proxy.
- The SignalR hub accepted joins without Escalated's services registered, and in the default visibility mode. Every join is now authorized: staff rooms need a staff user, a ticket room needs access to the ticket or its guest token, and a chat room needs access or that chat's visitor token.
- Creating a role whose name slugs onto an existing role ("Escalated Admin", or "A/B" next to "A B") returned 500. Slugs are now suffixed until free, and a duplicate name answers 422.

## [0.2.1] - 2026-10-19

### Changed
- The bundled widget is now `@escalated-dev/escalated` 0.12.2. It hides its Check Status tab when `/config` returns `status_lookup_enabled: false`.

### Security
- Widget chat routes are keyed by an unguessable visitor token instead of the numeric chat session id. Before, anyone could post into or end another visitor's chat by counting ids. `POST /support/widget/chat/start` now returns a random 256-bit token as `id` (only its SHA-256 is stored), and `/chat/{id}/messages` and `/chat/{id}/end` answer 404 for numeric ids. Apply the `ChatSessionVisitorToken` migration; chats started before it cannot be reached from the widget.

### Fixed
- Preserve trailing spaces in account visibility, filters, and routing under SQL Server padded string comparisons.

### Added

- Widget API matches the shared `@escalated-dev/escalated` widget: `GET /support/widget/articles?q=` and `/articles/{slug}`, `GET /chat/{id}/messages`, `POST /chat/{id}/typing` and `/chat/{id}/rate`, `department_id` on ticket create, chat start and availability (active departments only), and `status_lookup_enabled: false` in `/config`. `kb/search` and `departmentId` keep working; knowledge base search now ignores case. See [embedding the widget](docs/embedding-the-widget.md#what-the-shared-widget-calls).
- Embed the widget on other sites. List them in `Escalated:Widget:AllowedOrigins`, `ESCALATED_WIDGET_ALLOWED_ORIGINS` or the `widget_allowed_origins` admin setting (validated on save); listed origins get CORS (preflight included, and on 4xx/429 answers) on every `/support/widget/*` route and always act as guests. Nothing changes until an origin is listed. Adds `GET /support/widget/config` (with `accepts_metadata`), sanitised `metadata` on widget tickets and chats, and `GET /support/widget/embed.js` serving the `@escalated-dev/escalated` 0.12.1 bundle. See [embedding the widget](docs/embedding-the-widget.md).
- Opt-in department/account ticket visibility across MVC, bearer APIs, reports, bulk actions, widget, related records and live delivery, with admin bypass and host resolver hooks.
- Nullable indexed ticket account identity, account/type routing conditions, and optional department/type SLA selection. Department changes preserve the existing SLA clock.
- Additive schema migration and SQLite/PostgreSQL access-path and migration regressions. See [configuration and upgrade notes](docs/ticket-access-and-routing.md).

## [0.2.0] - 2026-10-08

### Upgrading

- **Register an `IUserDirectory` that returns user emails if registered users
  reply by email.** An inbound message becomes a reply only when `From` is the
  ticket's requester: the guest email, the contact's email, or the requester
  user's email from your `IUserDirectory.FindAsync`. Without that, replies to
  tickets raised by registered users open a new ticket.
- **Agents reply in the app.** Mail from anyone other than the requester, an
  agent's address included, opens a new ticket for the sender and leaves the
  matched ticket alone.
- **Set `Escalated:Email:InboundSecret`.** With it set, only the signed
  `Reply-To` address links mail to a ticket; `In-Reply-To` / `References` and
  subject references no longer do.
- **Accepted email replies reopen resolved and closed tickets.**
- **Guest endpoints are rate-limited per client IP** (5 tickets and 10 replies
  a minute). Behind a proxy, configure trusted proxies and call
  `app.UseForwardedHeaders()`, or every guest shares one limit. A multi-instance
  host registers a shared `IGuestRateLimiter`. Configure under
  `Escalated:GuestRateLimit` (`Enabled`, `TicketsPerMinute`, `RepliesPerMinute`).

### Added
- **Per-IP rate limit on guest ticket creation and replies.**
  `POST /support/widget/tickets` allows 5 tickets and
  `POST /support/widget/tickets/{token}/reply` 10 replies per client IP per
  minute, counted separately; beyond that the response is `429` with
  `Retry-After`. The reply limit runs before the guest token is looked up, so
  wrong-token requests count. The counter store is `IGuestRateLimiter`,
  registered with `TryAddSingleton` so a host can replace it (#169).

### Security
- **Inbound email accepted replies from any sender.** A message that matched a
  ticket by subject reference, `In-Reply-To` / `References`, or reply address was
  posted on that ticket whoever sent it. With `InboundSecret` set, only the signed
  `Reply-To` address now links mail to a ticket, and a matched message becomes a
  reply only when `From` is the ticket's requester (guest, contact, or requester
  user email, case-insensitive), posted as that requester. Other senders get a
  new ticket, and only an accepted reply reopens a resolved or closed ticket.

### Fixed
- The README's configuration example put the inbound secret under
  `Escalated:Mail`, which nothing reads. It is `Escalated:Email:InboundSecret`
  (with `Escalated:Email:Domain`).

## [0.1.3] - 2026-09-13

### Security
- **Any admin could change or delete another admin's saved view.**
  `AdminSavedViewController` listed only the signed-in admin's own and shared
  views, but `PUT` and `DELETE /support/admin/saved-views/{id}` acted on whatever
  id they were given. Both now answer 403 unless the view has no owner or belongs
  to the caller, as the Laravel reference does. A shared view can be used by
  everyone but changed only by its owner.

### Fixed
- **Replies, notes and ticket details answered 500 after saving.** Controllers
  return EF entities, and both ends of most relationships were serialized, so
  every loaded graph was a cycle: a reply's `Ticket` holds the reply in its
  `Replies`, a ticket's `Department` holds the ticket in its `Tickets`.
  System.Text.Json threw `JsonException: A possible object cycle was detected`,
  so the customer, agent and admin reply and note endpoints, the three ticket
  show endpoints, and ticket actions that record an activity (changing priority,
  for one) failed once the change was already saved. Roles with permissions,
  business hours with holidays, skills with agents, side conversations with
  replies, knowledge base articles and categories, and newsletter list members
  load graphs of the same shape.
  - The back-reference of each two-way relationship is no longer serialized.
    The collections and references the shared frontend reads (`replies`,
    `activities`, `attachments`, `department`, `tags`, `deliveries`, `holidays`,
    `category`, `children`, `members`) are unchanged.

- **Failed webhook deliveries were never retried.** A failed delivery scheduled
  its retry fire-and-forget on the dispatcher that sent it, whose
  `EscalatedDbContext` belonged to the request's scope (or the per-event scope
  `WebhookEventDispatcher` opens). When the two-minute backoff ended that context
  was disposed, the retry threw `ObjectDisposedException`, and nothing observed
  the task, so no second or third attempt was sent, recorded or logged.
  - Each retry now opens its own scope, reads the webhook again and skips one
    deactivated or deleted during the backoff, and logs a failure instead of
    losing it. Retries still don't hold up the request, and a retry still
    waiting when the host stops is not sent.
- **An Escalated admin was refused every newsletter action.**
  `NewsletterPermissionService` gave every newsletter permission to a role with
  the slug `admin`, but the admin role the admin users page grants, and the
  default admin policy requires, is `escalated-admin`. Nothing in the package
  creates an `admin` role, so behind the default policies nobody could open
  `/admin/newsletters` without a `newsletters.manage` permission attached by
  hand. The `escalated-admin` role now holds `newsletters.manage` and
  `newsletters.send`, and `NewsletterPermissionSeeder` attaches both to it.

### Changed
- These navigation properties are `[JsonIgnore]`: `Reply.Ticket`,
  `TicketActivity.Ticket`, `SideConversation.Ticket`,
  `SideConversationReply.SideConversation`, `SatisfactionRating.Ticket`,
  `ChatSession.Ticket`, `TicketLink.ParentTicket` and `ChildTicket`,
  `Department.Tickets`, `SlaPolicy.Tickets`, `Tag.Tickets`, `Permission.Roles`,
  `RoleUser.Role`, `AgentSkill.Skill`, `SkillRoutingTag.Skill`,
  `SkillRoutingDepartment.Skill`, `Holiday.Schedule`, `ArticleCategory.Parent`
  and `Articles`, `CustomField.Values`, `CustomObjectRecord.Object`,
  `ImportSourceMap.ImportJob`, `NewsletterListMember.List` and
  `WebhookDelivery.Webhook`. A response could only ever have carried them as
  `null` or empty; loaded, they threw.
- `WebhookDispatcher` takes an `IServiceScopeFactory` and a `TimeProvider`, and
  optionally an `IHostApplicationLifetime`. `AddEscalated` registers
  `TimeProvider.System` unless the host has registered one.
- A role with the slug `admin` no longer passes the newsletter permission check
  by its slug. Like any other role, it holds the permissions attached to it.

## [0.1.2] - 2026-09-13

### Security
- **No endpoint was authorized, and the acting user came from the request.**
  Every admin, agent and customer endpoint answered anonymous requests. Endpoints
  that needed the caller took their id from a `requesterId`, `agentId`, `userId`
  or `currentUserId` query parameter, or a `RequesterId`, `AuthorId`, `CauserId`,
  `CreatedBy` or `MergedByUserId` body field, so changing one read another
  customer's ticket, replied or acted as someone else, or read another agent's
  mentions. Attachments downloaded for anyone who guessed an id.
  - Controllers now require the `escalated-admin`, `escalated-agent` or
    `escalated-customer` authorization policy, or are explicitly public (widget,
    guest, inbound email, newsletter tracking and ESP webhooks, API auth).
  - By default the staff policies check the `escalated-admin` and
    `escalated-agent` roles the admin users page manages; hosts can replace any
    policy by name. See "Authorization" in the README.
  - The acting user is the signed-in user, resolved from `NameIdentifier`, `sub`
    or `id`, or through the new `EscalatedOptions.UserIdResolver`.
  - A customer can download only attachments on their own tickets.
- An admin missing a newsletter permission now gets 403 instead of a 500.

### Changed
- **Hosts must configure authentication** (`AddAuthentication`,
  `UseAuthentication`, `UseAuthorization`) and grant roles or replace the
  policies. Without that, Escalated's endpoints are closed.
- Request records no longer carry the acting user: `ReplyRequest.AuthorId`,
  `CauserId` on the ticket action requests, `MergeRequest.MergedByUserId`,
  `CustomerReplyRequest.RequesterId`, `CreateTicketRequest.RequesterId`,
  `CreateSavedViewRequest.UserId`, `CustomActionRequest.UserId`, the chat
  requests' `AgentId`, `CreateSideConversationRequest.CreatedBy`,
  `SideConversationReplyRequest.AuthorId` and `CreateArticleRequest.AuthorId`
  are gone, as are the identity query parameters. JSON clients that still send
  them are unaffected; the values are ignored.
- `AttachmentController` takes an `IAuthorizationService`.
- `NullEventDispatcher` no longer disables Workflows when registered; host
  dispatchers only add listeners. `AgentTicketController` takes
  `EscalatedEventDispatcher` instead of `IEscalatedEventDispatcher`.

### Fixed
- **A host that added the package's controllers served no requests at all.**
  The six newsletter controllers are `[ApiController]`s with no routes, and MVC
  refuses to build its endpoint table when any `[ApiController]` action is not
  attribute routed. It checks on the first request and throws for every
  endpoint, so `GET /support/admin/tickets` failed with `InvalidOperationException`
  on the demo host, newsletters enabled or not.
  - The newsletter controllers now carry the reference routes
    (`/admin/newsletters*`, `/escalated/n/*`, `/escalated/webhooks/newsletter/*`),
    and still return 404 while `EnableNewsletters` is off.
  - `MapEscalated` no longer maps conventional newsletter routes, which could
    never reach attribute-routed actions.
- **Any response containing a ticket failed to serialize.** `Ticket.Subjects`
  and `Ticket.SubjectsPayload` both became `subjects` under MVC's camelCase
  naming, which System.Text.Json rejects for the whole type. The raw links are no
  longer serialized; `subjects` carries the resolved payload the README documents.
- **Outbound webhooks never fired.** Nothing called `WebhookDispatcher`, so a
  webhook an admin configured received no deliveries. Domain events are now
  delivered to every active webhook subscribed to the event's name (or `*`), with
  a `WebhookDelivery` recorded per attempt. The README lists the event names.
- **Registering your own `IEscalatedEventDispatcher` switched Workflows off.**
  The Workflow bridge was the one registered dispatcher, added with `TryAdd`, so a
  host that followed the README to listen for events replaced it without any
  error. Escalated's services now dispatch through `EscalatedEventDispatcher`,
  which runs webhooks, then Workflows, then every dispatcher the host registered,
  in whichever order it was registered relative to `AddEscalated`.

## [0.1.1] - 2026-09-13

### Fixed
- **Both `AddEscalated` overloads left services unregistered.** They kept
  separate lists that had drifted apart, and nothing fails at startup when a
  registration is missing -- a controller is only built when a request reaches
  it.
  - Following the README (`AddEscalated(configuration, configureDb)`), inbound
    email returned 500s, `WebhookDispatcher` could not be resolved, and
    `MentionService` was never registered, so @-mentions in internal notes were
    dropped silently.
  - The parameterless `AddEscalated()` could not build nine controllers,
    including the admin and agent ticket controllers and every newsletter
    controller, and registered none of the background services, so automations,
    SLA monitoring and escalations never ran.

  Both now register the same services, and calling both no longer registers
  every background service twice.

### Changed
- EF Core 9.0.20 in every project, together, and the ASP.NET Core test
  packages to their latest patches.

## [0.1.0] - 2026-09-12

### Fixed
- **`CREATE TABLE escalated_agent_skill` failed on PostgreSQL.** The check
  constraint on `Proficiency` spelled the column unquoted, and PostgreSQL folds
  an unquoted identifier to lower case — so it asked for a column named
  `proficiency`, which does not exist, and refused the statement. The package
  could not create its own schema on one of the two providers it ships a driver
  for. SQLite compares identifiers case insensitively and never noticed.

### Changed
- **The test suite runs on a real database.** It ran on the EF Core InMemory
  provider, which is not a database: no SQL, no types, no constraints. SQLite is
  now the default — real SQL, real types, real constraints, and still nothing to
  install — and `ESCALATED_TEST_DATABASE=postgres` runs the same 384 tests
  against a PostgreSQL server, each with a schema of its own.

  An unrecognised value throws rather than falling back, because a CI leg that
  quietly ran SQLite would report green having tested nothing the matrix exists
  for. `DatabaseProviderTests` is the one test that notices — including that the
  provider is relational at all.

  Two test bugs surfaced immediately, both things InMemory cannot enforce: the
  webhook dispatcher tests wrote a delivery row referencing a webhook that was
  never saved, and a mention test inserted two mentions for one agent on one
  reply, which the unique index forbids.

### Added
- **Configurable database connection, documented and guarded.**
  `EscalatedDbContext` has always had its own connection string, so Escalated's
  tables go wherever `ConnectionStrings:Escalated` points — including a database
  the host application otherwise never touches, and a provider it does not use.
  The README's only example pointed it at the host's own database, and nothing
  stopped the separation from quietly rotting.

  The README now covers it, and tests fail the build if an entity maps to a
  host-owned table, declares a foreign key to one, or any raw SQL in the package
  names one. On a separate database such a read does not throw; it returns
  nothing, which reads as users who do not exist.

  Host user data continues to arrive through `IUserDirectory`, which the host
  implements against its own `DbContext`. `Ticket.RequesterId`,
  `Ticket.AssignedTo` and `Reply.AuthorId` are plain unconstrained columns with
  no foreign key, so no query joins the two — no database can join across two
  connections.
- `AddEscalated()` DI extension method for single-call service registration (#15)
- Consume central translation catalog from the `Escalated.Locale` NuGet
  package. `AddEscalated()` now registers a chained `IStringLocalizer`
  that resolves plugin-local overrides under
  `Resources/Overrides/` first and falls back to the central catalog.

### Fixed
- Include `url` in attachment JSON serialization (#9)
- Include computed ticket fields in ticket JSON serialization (#10)
- Include chat, context panel, and activity fields in ticket serialization (#11)
- Include missing workflow and workflow log computed fields in serialization (#12)

### Internal
- Minimal ASP.NET Core host project under `docker/host-app/` for dev/demo (#13)
- Upgrade `/demo` to click-to-login picker with seeded agents (#16)
- Complete README translations across supported locales (#8)

## [1.0.0] — initial release

ASP.NET Core 8 port of `escalated` reaching feature parity with the Laravel reference: tickets, workflow engine, chat, KB, reports, SLA tracking, and Inertia-driven Vue frontend served through the shared `@escalated-dev/escalated` package. Ships as the `Escalated` NuGet package.
