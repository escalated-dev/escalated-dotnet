using System.Text;
using System.Text.Json;
using Escalated.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Escalated.Authorization;

/// <summary>
/// Answers 404 for the routes of an access feature whose switch is off (ADR
/// 2026-10-29-configurable-access-features), as if they did not exist, the way a disabled
/// widget's routes answer. Registered globally; it looks only at Escalated's own routes.
/// </summary>
public sealed class EnsureAccessFeaturesFilter : IAsyncResourceFilter
{
    /// <summary>Each feature's route templates, as <see cref="RoutePermissions"/> reads them.</summary>
    internal static readonly Dictionary<string, string[]> Routes = new()
    {
        [AccessFeatures.RolesPermissionsKey] = new[] { "/P/admin/roles", "/P/admin/roles/**", "/P/admin/users/*/roles" },
        [AccessFeatures.TwoFactorKey] = new[] { "/P/admin/settings/two-factor", "/P/admin/settings/two-factor/**", "/P/two-factor/**" },
        [AccessFeatures.SsoKey] = new[] { "/P/admin/settings/sso", "/P/admin/settings/sso/**", "/P/sso/**" },
    };

    private readonly AccessFeatures _features;
    private readonly IOptions<EscalatedOptions> _options;

    public EnsureAccessFeaturesFilter(AccessFeatures features, IOptions<EscalatedOptions> options)
    {
        _features = features;
        _options = options;
    }

    internal static string? FeatureOf(string template)
    {
        foreach (var (feature, patterns) in Routes)
        {
            if (patterns.Any(pattern => RoutePermissions.Regex(pattern).IsMatch(template)))
            {
                return feature;
            }
        }

        return null;
    }

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var template = RoutePermissions.Template(context.ActionDescriptor, _options.Value.RoutePrefix);
        var feature = template is null ? null : FeatureOf(template);
        if (feature is not null && !_features.Enabled(feature))
        {
            context.Result = new NotFoundObjectResult(new { message = "Not Found" });
            return;
        }

        await next();
    }
}

/// <summary>
/// Requires each staff route's permission while roles &amp; permissions is on (ADR
/// 2026-10-29-configurable-access-features), Laravel's <c>EnforceRoutePermissions</c>. It runs
/// after the host's authorization middleware has applied the admin and agent policies, so both
/// must pass. A staff route missing from <see cref="RoutePermissions"/> is refused (fail closed);
/// lacking a permission answers 403. Status, bulk and reply routes decide part of what they need
/// from the request body, which is buffered and rewound for the action; a body that cannot be read is
/// refused there with 400.
/// </summary>
public sealed class EnforceRoutePermissionsFilter : IAsyncResourceFilter
{
    private readonly AccessControl _access;
    private readonly IOptions<EscalatedOptions> _options;

    public EnforceRoutePermissionsFilter(AccessControl access, IOptions<EscalatedOptions> options)
    {
        _access = access;
        _options = options;
    }

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var template = RoutePermissions.Template(context.ActionDescriptor, _options.Value.RoutePrefix);
        var token = context.HttpContext.Items.ContainsKey("EscalatedApiToken");
        var enforce = token ? _access.TokenPermissionsEnforced : _access.Enforced;
        if (!enforce || !RoutePermissions.IsStaffAction(context.ActionDescriptor, template))
        {
            await next();
            return;
        }

        var request = context.HttpContext.Request;
        var mapped = template is null ? null : RoutePermissions.Mapped(request.Method, template);
        if (template is null || mapped is null)
        {
            Forbid(context);
            return;
        }

        var input = RoutePermissions.DecidedByBody(template, mapped)
            ? await InputAsync(request)
            : new List<KeyValuePair<string, string?>>();
        if (input is null)
        {
            // What the action would read from it is unknown, so what it needs is too.
            context.Result = new BadRequestObjectResult(new { message = "The request body could not be read." });
            return;
        }

        var required = RoutePermissions.Required(request.Method, template, input);
        var userId = EscalatedUser.ResolveId(context.HttpContext.User, _options.Value);
        var granted = await _access.TokenPermissionsAsync(userId, context.HttpContext.RequestAborted);
        if (required is null || granted is null || !required.All(granted.Contains))
        {
            Forbid(context);
            return;
        }

        await next();
    }

    private static void Forbid(ResourceExecutingContext context)
    {
        context.Result = new ObjectResult(new { message = "This action is unauthorized." }) { StatusCode = 403 };
    }

    /// <summary>
    /// Every submitted name and value (a JSON object's, or form fields), leaving the body readable for
    /// the action: a repeated name comes back each time, an array as its items, and <c>key[]</c> as
    /// <c>key</c>, as <see cref="Ui.UiInput"/> reads them. Null when there is a body this cannot read.
    /// </summary>
    private static async Task<List<KeyValuePair<string, string?>>?> InputAsync(HttpRequest request)
    {
        var values = new List<KeyValuePair<string, string?>>();
        if (request.HasFormContentType)
        {
            try
            {
                foreach (var (key, items) in await request.ReadFormAsync())
                {
                    var bracket = key.IndexOf('[');
                    var name = bracket > 0 ? key[..bracket] : key;
                    values.AddRange(items.Select(item => KeyValuePair.Create(name, item)));
                }
            }
            catch (InvalidDataException)
            {
                return null;
            }

            return values;
        }

        request.EnableBuffering();
        try
        {
            if (request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
            {
                // Only an empty one is sure to say nothing: the host may have formatters of its own.
                return await request.Body.ReadAsync(new byte[1]) == 0 ? values : null;
            }

            using var reader = new StreamReader(request.Body, BodyEncoding(request), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var text = (await reader.ReadToEndAsync()).TrimStart('\uFEFF');
            if (text.Length == 0) return values;

            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    var items = property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() > 0
                        ? property.Value.EnumerateArray().Select(Scalar)
                        : new[] { Scalar(property.Value) };
                    values.AddRange(items.Select(item => KeyValuePair.Create(property.Name, item)));
                }
            }

            return values;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Not JSON, or in an unknown charset, or with text that is no valid Unicode.
            return null;
        }
        finally
        {
            request.Body.Position = 0;
        }
    }

    /// <summary>The body's charset, UTF-8 when it names none, as MVC's formatters read it.</summary>
    private static Encoding BodyEncoding(HttpRequest request)
    {
        var charset = MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ? type.Charset.Value?.Trim('"') : null;
        return string.IsNullOrEmpty(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset);
    }

    private static string? Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null => null,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => value.GetRawText(),
    };
}
