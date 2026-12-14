# Browser extensions

Apply the ExtensionConsent migration for the configured database provider. Use the shared frontend 0.12.14 or later and enable the Inertia UI. The host must map staff to numeric API token owners. Register IUserDirectory to populate the user's name and email. Set TicketAccessUserResolver when the authorization policies require host claims.

`GET /support/api/v1/meta` advertises the consent page. The web prefix follows RoutePrefix. Route anonymous discovery and `POST /support/api/v1/auth/exchange` outside any host bearer-token requirement. The `POST /support/api/v1/auth/revoke` handler checks the presented token itself. Keep host session authentication and agent authorization on the web routes. Return the signed-in agent to the validated local return_to path from /login.

Check the displayed extension ID before approving. The Inertia forms send the XSRF-TOKEN cookie in the X-XSRF-TOKEN header. A code lasts 60 seconds. Exchange it once with the S256 verifier and original callback. A second attempt revokes the issued token. Tokens carry the agent ability. Agents can review and revoke their connections at `/support/agent/browser-extensions`.

The exchange limit is ten requests per IP per minute. Configure trusted proxies and use a shared IGuestRateLimiter for multiple replicas. Store separate counters for ExtensionExchange and ExtensionApi.
