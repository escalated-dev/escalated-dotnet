using System.Security.Claims;

namespace Escalated.Configuration;

public class EscalatedOptions
{
    public string Visibility { get; set; } = "all";
    public TicketAccountOptions Accounts { get; set; } = new();
    public bool TargetedSlas { get; set; }
    /// <summary>Rehydrates current host claims for token owners, assignment and notification recipients.</summary>
    public Func<string, Task<ClaimsPrincipal?>>? TicketAccessUserResolver { get; set; }

    public const string SectionName = "Escalated";
    private string _ticketReferencePrefix = "ESC";

    /// <summary>
    /// Route prefix for all Escalated endpoints (default: "support").
    /// </summary>
    public string RoutePrefix { get; set; } = "support";

    /// <summary>
    /// Ticket reference prefix (default: "ESC").
    /// </summary>
    public string TicketReferencePrefix
    {
        get => _ticketReferencePrefix;
        set
        {
            ArgumentNullException.ThrowIfNull(value);

            if (value.Contains('-'))
            {
                throw new ArgumentException("Ticket reference prefix cannot contain hyphens.", nameof(value));
            }

            _ticketReferencePrefix = value;
        }
    }

    /// <summary>
    /// Default ticket priority for new tickets.
    /// </summary>
    public string DefaultPriority { get; set; } = "medium";

    /// <summary>
    /// Whether customers can close their own tickets.
    /// </summary>
    public bool AllowCustomerClose { get; set; } = true;

    /// <summary>
    /// Number of days after resolution before auto-close (0 = disabled).
    /// </summary>
    public int AutoCloseResolvedAfterDays { get; set; } = 7;

    /// <summary>
    /// SLA configuration.
    /// </summary>
    public SlaOptions Sla { get; set; } = new();

    /// <summary>Verified guest access: email codes and expiring guest grants.</summary>
    public GuestAccessOptions GuestAccess { get; set; } = new();

    /// <summary>
    /// Attachment configuration.
    /// </summary>
    public AttachmentOptions Attachments { get; set; } = new();

    /// <summary>
    /// Knowledge base configuration.
    /// </summary>
    public KnowledgeBaseOptions KnowledgeBase { get; set; } = new();

    /// <summary>
    /// Whether to enable SignalR hubs for real-time updates.
    /// </summary>
    public bool EnableRealTime { get; set; }

    /// <summary>
    /// Master switch for newsletter routes and dispatch. Defaults off.
    /// </summary>
    public bool EnableNewsletters { get; set; }

    /// <summary>
    /// The Inertia UI: the shared Vue pages (<c>@escalated-dev/escalated</c>) served
    /// by this package. Off by default, so an API-only host is unchanged.
    /// See <c>docs/inertia-ui.md</c>.
    /// </summary>
    public UiOptions Ui { get; set; } = new();

    /// <summary>
    /// Plugins: native plugins registered in the container, and SDK plugins run by
    /// the plugin runtime (off by default). See <c>docs/plugins.md</c>.
    /// </summary>
    public PluginOptions Plugins { get; set; } = new();

    /// <summary>
    /// Newsletter broadcast and tracking configuration.
    /// </summary>
    public NewsletterOptions Newsletters { get; set; } = new();

    /// <summary>
    /// Per-client-IP rate limits on the public guest endpoints
    /// (see <see cref="GuestRateLimitOptions"/>).
    /// </summary>
    public GuestRateLimitOptions GuestRateLimit { get; set; } = new();

    /// <summary>
    /// Embedding the widget on other sites (see <see cref="WidgetOptions"/>).
    /// </summary>
    public WidgetOptions Widget { get; set; } = new();

    /// <summary>
    /// CSAT configuration.
    /// </summary>
    public CsatOptions Csat { get; set; } = new();

    /// <summary>
    /// Outbound + inbound email config.
    /// </summary>
    public EmailOptions Email { get; set; } = new();

    /// <summary>
    /// Host-defined custom ticket action buttons for the agent ticket screen.
    /// </summary>
    public List<TicketActionConfig> TicketActions { get; set; } = new();

    /// <summary>
    /// Host-app models a ticket can be <em>about</em> (see <see cref="TicketSubjectsOptions"/>).
    /// </summary>
    public TicketSubjectsOptions TicketSubjects { get; set; } = new();

    /// <summary>
    /// Host-app authentication callbacks for the general JSON API
    /// (<c>/api/v1/auth/*</c>) consumed by the Flutter app. Escalated owns no
    /// credentials, so it ships no password-hashing dependency.
    /// </summary>
    public ApiAuthOptions ApiAuth { get; set; } = new();

    /// <summary>
    /// Resolves the host user id Escalated acts as from the principal your
    /// authentication signed in. Unset, Escalated reads the <c>NameIdentifier</c>
    /// claim, then <c>sub</c>, then <c>id</c> (see
    /// <see cref="Authorization.EscalatedUser.DefaultResolveId"/>). Set it when your
    /// user id lives in another claim.
    /// </summary>
    public Func<ClaimsPrincipal, string?>? UserIdResolver { get; set; }

    /// <summary>
    /// The install-level access switches (ADR 2026-10-29-configurable-access-features):
    /// roles &amp; permissions, two-factor and SSO, all off by default. See
    /// <see cref="Authorization.AccessFeatures"/> and <c>docs/access-control.md</c>.
    /// </summary>
    public Authorization.AccessOptions Access { get; set; } = new();

    /// <summary><c>Escalated:TwoFactor</c>: used while <c>Access.TwoFactor</c> is on.</summary>
    public TwoFactorOptions TwoFactor { get; set; } = new();

    /// <summary><c>Escalated:Sso</c>: the install-level rules around single sign-on, used while <c>Access.Sso</c> is on.</summary>
    public SsoOptions Sso { get; set; } = new();

    /// <summary>
    /// <c>Escalated:Routes</c>: extra authorization on route groups (see
    /// <see cref="EscalatedRouteOptions"/>).
    /// </summary>
    public EscalatedRouteOptions Routes { get; set; } = new();

    /// <summary>
    /// <c>Escalated:Mcp</c>: the MCP server agents connect AI assistants to (see
    /// <see cref="McpOptions"/> and <c>docs/mcp.md</c>). Off by default.
    /// </summary>
    public McpOptions Mcp { get; set; } = new();

    /// <summary>
    /// <c>Escalated:Ai</c>: AI assist (docs/ai-assist.md). Off by default. Each value is
    /// the fallback for the matching <c>ai_*</c> admin setting until an admin saves it.
    /// </summary>
    public AiOptions Ai { get; set; } = new();
}

/// <summary>
/// The MCP server (<c>POST {prefix}/api/v1/mcp</c>, configuration section <c>Escalated:Mcp</c>).
/// The three switches are the fallback until an admin saves Admin &gt; Settings &gt; MCP server,
/// whose values live in the settings table (<c>mcp_enabled</c>,
/// <c>mcp_allow_customer_replies</c>, <c>mcp_allow_ticket_updates</c>).
/// </summary>
public class McpOptions
{
    /// <summary>Whether the endpoint and the agent's connect page answer. Default false.</summary>
    public bool Enabled { get; set; }

    /// <summary>Whether the <c>reply_to_customer</c> tool is offered. Default false.</summary>
    public bool AllowCustomerReplies { get; set; }

    /// <summary>Whether the <c>update_ticket</c> tool is offered. Default true.</summary>
    public bool AllowTicketUpdates { get; set; } = true;

    /// <summary>
    /// Browser origins, besides this app's own, that may call the endpoint
    /// (<c>https://tools.example.com</c>). Desktop and command-line clients send no
    /// <c>Origin</c> and are not affected.
    /// </summary>
    public List<string> AllowedOrigins { get; set; } = new();

    /// <summary>Requests per minute per token on the endpoint. Default 60.</summary>
    public int RequestsPerMinute { get; set; } = 60;
}

/// <summary>
/// AI assist fallbacks (configuration section <c>Escalated:Ai</c>). The admin page
/// stores its own values in the settings table; these apply only until it does.
/// </summary>
public class AiOptions
{
    /// <summary>Default off; null reads <c>ESCALATED_AI_ENABLED</c>.</summary>
    public bool? Enabled { get; set; }

    public int? DefaultConnectionId { get; set; }
    public bool FeatureSuggestReply { get; set; } = true;
    public bool FeatureSummarize { get; set; } = true;
    public bool FeatureRewrite { get; set; } = true;

    /// <summary>Added to every prompt: tone, company facts, sign-off rules.</summary>
    public string Instructions { get; set; } = string.Empty;

    public bool IncludeInternalNotes { get; set; }
    public bool IncludeCustomerEmail { get; set; }

    /// <summary>Up to 3 matching published articles in the suggest-reply context.</summary>
    public bool KnowledgeBase { get; set; } = true;

    public int MaxOutputTokens { get; set; } = 800;
    public double Temperature { get; set; } = 0.3;

    /// <summary>Per agent.</summary>
    public int RequestsPerMinute { get; set; } = 10;

    /// <summary>Store prompt and response text (sealed) in the usage log. Off keeps metadata only.</summary>
    public bool LogContent { get; set; }

    /// <summary>Seconds to wait for the provider. Null reads <c>ESCALATED_AI_TIMEOUT</c>, else 60.</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>Ticket context sent to the provider, in characters (at least 2000); oldest messages go first.</summary>
    public int MaxContextCharacters { get; set; } = 24000;

    /// <summary>The help desk's name, for the prompt ("an agent at ...") and OpenRouter's X-Title.</summary>
    public string? AppName { get; set; }

    /// <summary>The help desk's public URL, sent to OpenRouter as HTTP-Referer.</summary>
    public string? AppUrl { get; set; }

    /// <summary>The timeout in force: <see cref="TimeoutSeconds"/>, then <c>ESCALATED_AI_TIMEOUT</c>, then 60; at least 1.</summary>
    public int EffectiveTimeoutSeconds =>
        Math.Max(1, TimeoutSeconds
            ?? (int.TryParse(Environment.GetEnvironmentVariable("ESCALATED_AI_TIMEOUT"), out var seconds) ? seconds : 60));
}

/// <summary>
/// Extra authorization on Escalated's route groups (configuration section <c>Escalated:Routes</c>).
/// </summary>
public class EscalatedRouteOptions
{
    /// <summary>
    /// Authorization policies every customer portal route (<c>{prefix}</c>, <c>{prefix}/create</c>,
    /// <c>{prefix}/{reference}/*</c>, the JSON <c>support/tickets*</c> API) and every knowledge base
    /// page (<c>support/kb*</c>) must also pass, on top of the <c>escalated-customer</c> policy
    /// (escalated-laravel's <c>escalated.routes.customer_middleware</c>). Default empty: nothing
    /// changes. With a policy listed, the knowledge base is no longer public either: an anonymous
    /// visitor is challenged and a signed-in user who fails the policy gets 403. Name a staff policy
    /// (for example <c>escalated-agent</c>) to keep people you never gave Escalated access out of the
    /// portal; see "Staff-only installs" in <c>docs/getting-started.md</c>.
    /// </summary>
    public List<string> CustomerPolicies { get; set; } = new();
}

/// <summary>
/// The install-level SSO rules (ADR 2026-10-29-configurable-access-features). The provider and its
/// fields are chosen in Admin &gt; Settings &gt; SSO. Each unset value falls back to its
/// <c>ESCALATED_SSO_*</c> environment variable. Escalated owns no users or sessions, so the host
/// supplies how a user is found, created and signed in (defaults described on each).
/// </summary>
public class SsoOptions
{
    /// <summary>SAML SP entity ID. Default: the SP metadata URL.</summary>
    public string? SpEntityId { get; set; }

    /// <summary>Accept IdP-initiated (unsolicited) SAML responses. Default false.</summary>
    public bool? AllowIdpInitiated { get; set; }

    /// <summary>The <c>aud</c> a JWT must carry. Default: the install's base URL.</summary>
    public string? JwtAudience { get; set; }

    /// <summary>Allowed clock drift in seconds, at most 300. Default 120.</summary>
    public int? ClockSkew { get; set; }

    /// <summary>Create a host user for an unknown email (needs <see cref="CreateUser"/>). Default false.</summary>
    public bool? CreateUsers { get; set; }

    /// <summary>Replace the user's Escalated roles from the role attribute (roles and permissions on). Default false.</summary>
    public bool? SyncRoles { get; set; }

    /// <summary>Where a successful sign-in goes. Default <c>{prefix}/agent</c>.</summary>
    public string? RedirectTo { get; set; }

    /// <summary>This install's base URL for the SP endpoints. Default: the request's.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// The host user id for an email, matched case-insensitively. Default: with ASP.NET Core
    /// Identity registered, <c>UserManager.FindByEmailAsync</c>; otherwise the
    /// <see cref="Services.IUserDirectory"/> entry whose email matches.
    /// </summary>
    public Func<string, CancellationToken, Task<string?>>? FindUserByEmail { get; set; }

    /// <summary>
    /// Creates a host user (email, name) with an unusable password and returns its id. Default: with
    /// ASP.NET Core Identity registered, <c>UserManager.CreateAsync</c> with the email as user name and
    /// no password; otherwise never create.
    /// </summary>
    public Func<string, string, CancellationToken, Task<string?>>? CreateUser { get; set; }

    /// <summary>
    /// Signs the user in on the host. Default: with <c>SignInManager</c> registered (ASP.NET Core
    /// Identity), <c>SignInManager.SignInAsync</c>; otherwise <c>HttpContext.SignInAsync</c> on the
    /// default sign-in scheme (for example cookie authentication) with a <c>NameIdentifier</c> claim.
    /// </summary>
    public Func<Microsoft.AspNetCore.Http.HttpContext, string, Task>? SignIn { get; set; }
}

public class TwoFactorOptions
{
    /// <summary>
    /// Whether every staff user must enrol. Unset: <c>ESCALATED_TWO_FACTOR_REQUIRED</c>, else false.
    /// The <c>two_factor_required</c> setting wins when an admin has saved it.
    /// </summary>
    public bool? Required { get; set; }

    /// <summary>The issuer an authenticator app shows.</summary>
    public string Issuer { get; set; } = "Escalated";
}

/// <summary>
/// Host-app authentication callbacks. Each returns the JSON payload to send
/// (e.g. token + user) on success, or <c>null</c> for an auth failure (401).
/// An unconfigured (null) callback makes its endpoint respond <c>501</c>.
/// </summary>
public class ApiAuthOptions
{
    /// <summary>Authenticate a login request (email/password etc.).</summary>
    public Func<Dictionary<string, object?>, Task<Dictionary<string, object?>?>>? Authenticate { get; set; }

    /// <summary>Register a new account.</summary>
    public Func<Dictionary<string, object?>, Task<Dictionary<string, object?>?>>? Register { get; set; }

    /// <summary>Validate a token and return the associated user.</summary>
    public Func<string, Task<Dictionary<string, object?>?>>? Validate { get; set; }

    /// <summary>Exchange/refresh a token.</summary>
    public Func<string, Task<Dictionary<string, object?>?>>? Refresh { get; set; }

    /// <summary>Update the authenticated user's profile.</summary>
    public Func<string, Dictionary<string, object?>, Task<Dictionary<string, object?>?>>? UpdateProfile { get; set; }

    /// <summary>Invalidate a token (best-effort).</summary>
    public Func<string, Task>? Logout { get; set; }
}

/// <summary>
/// Allowlist of morph types (CLR type names or host aliases) the agent API may attach.
/// Leave <see cref="Types"/> empty to disable API attach; programmatic attach still works
/// when the list is empty.
/// </summary>
public class TicketSubjectsOptions
{
    public List<string> Types { get; set; } = new();
}

/// <summary>
/// A host-defined custom ticket action. Bound from the
/// <c>Escalated:TicketActions</c> configuration section.
/// </summary>
public class TicketActionConfig
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;

    /// <summary>Button style: "primary" | "secondary" | "danger".</summary>
    public string Variant { get; set; } = "secondary";

    /// <summary>Whether the action appears for the ticket at all.</summary>
    public bool Visible { get; set; } = true;

    /// <summary>Whether the button is clickable (vs. shown but disabled).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Optional confirmation prompt shown before the action fires.</summary>
    public string? Confirmation { get; set; }

    /// <summary>Arbitrary metadata passed through to the UI and the event.</summary>
    public Dictionary<string, object>? Metadata { get; set; }
}

/// <summary>
/// Email threading config. <see cref="Domain"/> is the right-hand side
/// of RFC 5322 Message-IDs and signed Reply-To addresses.
/// <see cref="InboundSecret"/> is the HMAC key used to sign Reply-To
/// addresses so inbound provider webhooks can verify ticket identity
/// without trusting the mail client's threading headers. An empty
/// <see cref="InboundSecret"/> disables Reply-To signing — basic
/// threading still works via Message-ID + In-Reply-To.
/// </summary>
public class EmailOptions
{
    public string Domain { get; set; } = "localhost";
    public string InboundSecret { get; set; } = string.Empty;

    /// <summary>The address notification emails come from (default: <c>support@{Domain}</c>).</summary>
    public string? FromAddress { get; set; }

    /// <summary>The display name notification emails come from.</summary>
    public string FromName { get; set; } = "Support";

    /// <summary>
    /// The SMTP server notification emails are sent through. Until
    /// <see cref="SmtpOptions.Host"/> is set no email is sent, and that is logged once.
    /// </summary>
    public SmtpOptions Smtp { get; set; } = new();

    /// <summary>
    /// Agent reply by email (configuration section <c>Escalated:Email:AgentReplies</c>).
    /// Off by default. Each value can also be changed on the admin Settings page; a
    /// saved setting wins over this. See docs/agent-email-replies.md.
    /// </summary>
    public AgentReplyOptions AgentReplies { get; set; } = new();

    /// <summary>
    /// What an emailed reply does to a resolved or closed ticket
    /// (<c>Escalated:Email:ReopenOnReply</c>), for requester and agent replies.
    /// </summary>
    public ReopenOnReplyOptions ReopenOnReply { get; set; } = new();

    /// <summary>
    /// Cut quoted history ("On ... wrote:", Outlook's From/Sent block, the
    /// "Reply above this line" marker) from a requester's emailed reply before it
    /// is saved. Default false. An agent's emailed reply is always cut.
    /// </summary>
    public bool StripQuotedRequesterReplies { get; set; }
}

/// <summary>
/// Agent reply by email: while <see cref="Enabled"/> (and with
/// <see cref="EmailOptions.InboundSecret"/> set), a staff member's notifications
/// carry a Reply-To bound to them, and their reply from their own mailbox posts on
/// the ticket and is emailed to the customer.
/// </summary>
public class AgentReplyOptions
{
    /// <summary>Default false: agent notifications keep the ticket's Reply-To.</summary>
    public bool Enabled { get; set; }

    /// <summary>DMARC must pass, or SPF and DKIM must both pass aligned with the From domain. Default true.</summary>
    public bool RequireAuthentication { get; set; } = true;

    /// <summary>Sender domains allowed to reply, e.g. <c>example.com</c>. Empty: any domain.</summary>
    public List<string> AllowedDomains { get; set; } = new();

    /// <summary>Email the staff member (at their stored address) when their reply is rejected, at most three times an hour. Default true.</summary>
    public bool NotifyOnRejection { get; set; } = true;

    /// <summary>
    /// Postmark and Mailgun report sender checks only through an
    /// Authentication-Results header, which the sender can also write. Such a
    /// header counts only when its authserv-id (the name your own receiving
    /// server writes, e.g. <c>mx.example.com</c>) is listed here. Empty: those
    /// replies fail sender authentication (<c>authentication_not_configured</c>).
    /// SES verdicts do not need this.
    /// </summary>
    public List<string> TrustedAuthservIds { get; set; } = new();
}

/// <summary>
/// Each value is <c>always</c> (reopen a resolved or closed ticket),
/// <c>resolved_only</c> (reopen a resolved ticket, leave a closed one closed) or
/// <c>never</c>. An unknown value falls back to the default.
/// </summary>
public class ReopenOnReplyOptions
{
    /// <summary>Default <c>always</c>, as before.</summary>
    public string Requester { get; set; } = "always";

    /// <summary>Default <c>never</c>.</summary>
    public string Agent { get; set; } = "never";
}

/// <summary>SMTP settings for <c>SmtpMailTransport</c> (configuration section <c>Escalated:Email:Smtp</c>).</summary>
public class SmtpOptions
{
    /// <summary>The SMTP server. Empty (the default) leaves notification emails off.</summary>
    public string? Host { get; set; }

    public int Port { get; set; } = 587;

    /// <summary>Leave empty for a server that needs no authentication.</summary>
    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary>Use TLS (STARTTLS on 587). On by default.</summary>
    public bool EnableSsl { get; set; } = true;

    public int TimeoutSeconds { get; set; } = 30;
}

/// <summary>
/// The Inertia UI (configuration section <c>Escalated:Ui</c>). escalated-laravel
/// defaults <c>ui.enabled</c> to true; this package defaults it to false because it
/// shipped as a JSON API first, and turning pages on changes what browsers get
/// on routes the API already answers.
/// </summary>
public class UiOptions
{
    /// <summary>Serve the Inertia pages. Default false.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The asset version. When an Inertia request carries another one, it gets
    /// <c>409</c> with <c>X-Inertia-Location</c> and the browser reloads the page.
    /// Set it to your frontend build's hash. Null: no version check.
    /// </summary>
    public string? Version { get; set; }

    /// <summary>The <c>&lt;title&gt;</c> of the default root view.</summary>
    public string Title { get; set; } = "Support";

    /// <summary>
    /// How long the agent panel's <c>inbox</c> counts are kept per agent and queue,
    /// in this process, in seconds. Default 10; 0 recomputes them on every request.
    /// </summary>
    public int AgentInboxCacheSeconds { get; set; } = 10;

    /// <summary>
    /// The agents' in-app notifications feed and bell (ADR 2026-11-05-agent-panel-data).
    /// Off: nothing is stored, the feed routes answer 404 and the shared unread count is
    /// left out. Default true.
    /// </summary>
    public bool AgentNotifications { get; set; } = true;

    /// <summary>
    /// Agent pages show a customer as online when the customer portal or the widget saw
    /// them within this many seconds. Default 120.
    /// </summary>
    public int PresenceOnlineWindowSeconds { get; set; } = 120;

    /// <summary>
    /// Markup the default root view puts in <c>&lt;head&gt;</c>: your Vite or
    /// bundler tags for the app that calls <c>createInertiaApp</c> with the
    /// Escalated pages. Trusted configuration, written as is.
    /// </summary>
    public string? HeadHtml { get; set; }

    /// <summary>Markup the default root view puts at the end of <c>&lt;body&gt;</c>. Written as is.</summary>
    public string? BodyHtml { get; set; }

    /// <summary>The id of the element the app mounts on (Inertia's default is <c>app</c>).</summary>
    public string RootElementId { get; set; } = "app";

    /// <summary>
    /// Install the bundled <c>window.route(name, params)</c> helper that the shared
    /// pages call (Laravel hosts get it from Ziggy). Default true. A host that
    /// ships its own helper sets this to false.
    /// </summary>
    public bool RouteHelper { get; set; } = true;

    /// <summary>
    /// Embed the admin in your own admin panel (optional, off by default; ADR
    /// 2026-11-05-embeddable-admin). See docs/embedding-admin.md.
    /// </summary>
    public EmbedOptions Embed { get; set; } = new();
}

/// <summary>Plugins (configuration section <c>Escalated:Plugins</c>).</summary>
public class PluginOptions
{
    /// <summary>The SDK bridge: <c>@escalated-dev/plugin-runtime</c> run as a subprocess.</summary>
    public PluginRuntimeOptions Runtime { get; set; } = new();
}

/// <summary>
/// How the SDK plugin runtime is started (configuration section
/// <c>Escalated:Plugins:Runtime</c>). Off by default; the host starts and serves
/// requests without it, and without Node installed.
/// </summary>
public class PluginRuntimeOptions
{
    /// <summary>Run SDK plugins through the runtime. Default false.</summary>
    public bool Enabled { get; set; }

    /// <summary>The program to start. Default <c>node</c>.</summary>
    public string Command { get; set; } = "node";

    /// <summary>The default <see cref="Arguments"/>: the runtime's entry point under <c>node_modules</c>.</summary>
    public const string DefaultEntryPoint = "node_modules/@escalated-dev/plugin-runtime/build/bin/escalated-plugins.js";

    /// <summary>Its arguments. Null (the default) runs <see cref="DefaultEntryPoint"/>.</summary>
    public List<string>? Arguments { get; set; }

    /// <summary>The directory it runs in. Default the host's content root.</summary>
    public string? WorkingDirectory { get; set; }
}

public class SlaOptions
{
    public bool Enabled { get; set; } = true;
    public bool BusinessHoursOnly { get; set; }
    public BusinessHoursConfig BusinessHours { get; set; } = new();
}

public class BusinessHoursConfig
{
    public string Start { get; set; } = "09:00";
    public string End { get; set; } = "17:00";
    public string Timezone { get; set; } = "UTC";
    public int[] Days { get; set; } = { 1, 2, 3, 4, 5 };
}

public class AttachmentOptions
{
    public int MaxSizeKb { get; set; } = 10240; // 10 MB
    public int MaxPerReply { get; set; } = 5;
    public string Disk { get; set; } = "local";

    /// <summary>
    /// Directory the default <c>LocalFileAttachmentStorage</c> writes inbound email
    /// attachments to. Relative paths resolve against the content root. Register
    /// your own <c>IAttachmentStorage</c> to store them elsewhere (S3, Azure Blob).
    /// </summary>
    public string LocalRoot { get; set; } = Path.Combine("storage", "escalated", "attachments");
}

public class KnowledgeBaseOptions
{
    public bool Enabled { get; set; } = true;
    public bool AllowFeedback { get; set; } = true;
}

public class CsatOptions
{
    public bool Enabled { get; set; } = true;
    public bool SendOnResolved { get; set; } = true;
}

/// <summary>
/// Per-client-IP rate limits on the unauthenticated guest endpoints
/// (<c>POST {prefix}/widget/tickets</c> and <c>POST {prefix}/widget/tickets/{token}/reply</c>).
/// Every accepted guest ticket or reply writes rows and sends mail, so an
/// uncapped endpoint lets anyone flood the helpdesk and the mail provider.
/// A request over the limit gets <c>429</c> with <c>Retry-After</c>.
///
/// <para>The client IP is <c>HttpContext.Connection.RemoteIpAddress</c>. Behind a
/// reverse proxy or load balancer, configure <c>ForwardedHeadersOptions</c> with
/// your trusted proxies and call <c>app.UseForwardedHeaders()</c> before
/// <c>MapControllers()</c>, or every guest shares the proxy's address and one
/// busy guest locks out all of them.</para>
///
/// <para>Counters live in the registered <see cref="Services.IGuestRateLimiter"/>.
/// The default keeps them in memory, per process; a multi-instance deployment
/// should register a shared implementation (e.g. Redis-backed) before
/// <c>AddEscalated()</c>.</para>
/// </summary>
public class GuestRateLimitOptions
{
    /// <summary>Default true. Set false only when the host already throttles upstream.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Guest ticket submissions per IP per minute. Default 5.</summary>
    public int TicketsPerMinute { get; set; } = 5;

    /// <summary>Guest replies per IP per minute. Default 10.</summary>
    public int RepliesPerMinute { get; set; } = 10;

    /// <summary>Verification-code requests and lookups per IP per minute. Default 10.</summary>
    public int VerificationsPerMinute { get; set; } = 10;

    /// <summary>
    /// Requests per IP per minute across every guest route (widget, guest pages and
    /// the mobile guest API), counted on top of the route's own budget. Default 60.
    /// </summary>
    public int RequestsPerMinute { get; set; } = 60;
}

/// <summary>
/// Verified guest access (see <c>docs/guest-access.md</c>): guests prove they own
/// a mailbox with an emailed code, and get an expiring, hashed access grant.
/// </summary>
public class GuestAccessOptions
{
    /// <summary>
    /// Key for the HMAC digests of guest emails and codes. Falls back to
    /// <see cref="EmailOptions.InboundSecret"/>; without either a random key per
    /// process is used (logged), which breaks verification across instances.
    /// </summary>
    public string? Secret { get; set; }

    /// <summary>Lifetime of a guest access grant in minutes. Default 1440 (24 h), clamped to 5 minutes..7 days.</summary>
    public int TtlMinutes { get; set; } = 1440;

    /// <summary>
    /// Transition setting: let the permanent guest tokens issued before verified
    /// access still read and reply to their ticket. Default false.
    /// </summary>
    public bool LegacyTokens { get; set; }

    /// <summary>Codes one client IP may request for one mailbox per hour. Default 3.</summary>
    public int ChallengesPerClientPerHour { get; set; } = 3;

    /// <summary>Codes one mailbox may be sent per hour, from all IPs. Default 10.</summary>
    public int ChallengesPerMailboxPerHour { get; set; } = 10;

    /// <summary>
    /// Register the guest routes at all: the guest pages and their verification and lookup
    /// (<c>support/guest*</c>) and the mobile guest API (<c>support/api/v1/mobile/guest*</c>).
    /// Unset: <c>ESCALATED_GUEST_ROUTES</c>, else true. False: none of those routes exist, whatever
    /// the <c>guest_tickets_enabled</c> setting says. True: the setting still switches them at
    /// runtime (404 while it is off), as before. escalated-laravel's <c>escalated.guest.routes_enabled</c>.
    /// </summary>
    public bool? RoutesEnabled { get; set; }

    /// <summary>Whether the guest routes are registered (see <see cref="RoutesEnabled"/>).</summary>
    public bool RoutesRegistered => RoutesEnabled ?? RouteSwitch.FromEnvironment("ESCALATED_GUEST_ROUTES");
}

/// <summary>
/// Embedding the widget on other sites. Nothing changes until an origin is
/// listed. See <c>docs/embedding-the-widget.md</c>.
/// </summary>
public class WidgetOptions
{
    /// <summary>
    /// Origins (<c>scheme://host[:port]</c>, or <c>https://*.example.com</c> for
    /// every subdomain) whose pages may call the widget endpoints. Combined with
    /// the comma-separated <c>ESCALATED_WIDGET_ALLOWED_ORIGINS</c> configuration
    /// value and the <c>widget_allowed_origins</c> admin setting. Invalid entries
    /// are ignored; a bare <c>*</c> is never accepted. Default empty.
    /// </summary>
    public List<string> AllowedOrigins { get; set; } = new();

    /// <summary>Seconds a browser may cache a preflight answer. Default 600.</summary>
    public int PreflightMaxAge { get; set; } = 600;

    /// <summary>
    /// Register the widget routes at all (<c>support/widget*</c>: the widget API, its live chat
    /// and <c>embed.js</c>). Unset: <c>ESCALATED_WIDGET_ENABLED</c>, else true. False: none of
    /// those routes exist. True: the <c>widget_enabled</c> setting still switches them at
    /// runtime, as before. escalated-laravel's <c>escalated.widget.enabled</c>.
    /// </summary>
    public bool? Enabled { get; set; }

    /// <summary>Whether the widget routes are registered (see <see cref="Enabled"/>).</summary>
    public bool RoutesRegistered => Enabled ?? RouteSwitch.FromEnvironment("ESCALATED_WIDGET_ENABLED");
}

/// <summary>Reads the on/off environment variables behind the route switches, which default to on.</summary>
public static class RouteSwitch
{
    /// <summary>False only when <paramref name="name"/> is set to 0, false, no or off.</summary>
    public static bool FromEnvironment(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        return value.Trim().ToLowerInvariant() is not ("0" or "false" or "no" or "off");
    }
}

public class NewsletterOptions
{
    public string? DefaultFrom { get; set; }
    public string? DefaultReplyTo { get; set; }
    public string DefaultTheme { get; set; } = "default";
    public int RateLimitPerMinute { get; set; } = 60;
    public int BatchSize { get; set; } = 50;
    public bool TrackingEnabled { get; set; } = true;
    public double AutoPauseBounceRate { get; set; } = 0.05;
    public int AutoPauseThreshold { get; set; } = 100;
    public int ClaimTimeoutMinutes { get; set; } = 10;
    public string BrandAccent { get; set; } = "#2563eb";
    public string? BrandLogoUrl { get; set; }
    public string? BrandPhysicalAddress { get; set; }
    public string BaseUrl { get; set; } = "http://localhost";
    public string? ThemesDir { get; set; }
}

public sealed class TicketAccountOptions
{
    public bool Enabled { get; set; }
    public bool ScopeAgents { get; set; }
    public Func<Escalated.Authorization.TicketAccountReference, CancellationToken, Task<Escalated.Authorization.TicketAccount?>>? Resolver { get; set; }
}
