using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Escalated.Authorization;

/// <summary>
/// Who an admin may make an API token for. A token acts as its owner, so the owner must be staff
/// and, while roles &amp; permissions is on, hold no permission the signed-in admin lacks.
/// </summary>
internal static class ApiTokenOwner
{
    /// <summary>Why the signed-in admin may not make a token for <paramref name="ownerId"/>, or null when they may.</summary>
    public static async Task<string?> RefusalAsync(HttpContext http, int ownerId, CancellationToken ct)
    {
        var services = http.RequestServices;
        var owner = ownerId.ToString(CultureInfo.InvariantCulture);
        var access = services.GetRequiredService<TicketAccess>();
        var principal = await access.PrincipalAsync(owner);
        // The question a request with the token is asked, so a token that is made also works.
        if (!await access.IsAdminAsync(principal) && !await access.IsAgentAsync(principal))
        {
            return "API tokens can only be given to staff.";
        }

        var control = services.GetRequiredService<AccessControl>();
        if (!control.Enforced)
        {
            return null;
        }

        var held = await control.PermissionsOfAsync(access.UserId(http.User), ct);
        return (await control.PermissionsOfAsync(owner, ct)).IsSubsetOf(held) ? null : "This user has permissions you do not have.";
    }
}
