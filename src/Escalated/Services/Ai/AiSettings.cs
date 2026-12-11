using System.Globalization;
using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Data;
using Escalated.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Escalated.Services.Ai;

/// <summary>
/// AI assist settings (docs/ai-assist.md). Each <c>ai_*</c> admin setting lives in
/// the settings table; until an admin saves one, <c>Escalated:Ai</c> is the
/// fallback. Same keys and defaults as escalated-laravel's <c>AiSettings</c>.
/// </summary>
public sealed class AiSettings
{
    public static readonly string[] Features = { "suggest_reply", "summarize", "rewrite" };

    public static readonly string[] BoolKeys =
    {
        "ai_enabled", "ai_feature_suggest_reply", "ai_feature_summarize", "ai_feature_rewrite",
        "ai_include_internal_notes", "ai_include_customer_email", "ai_knowledge_base", "ai_log_content",
    };

    /// <summary>Every key, in the order the admin page lists them.</summary>
    public static readonly string[] Keys =
    {
        "ai_enabled", "ai_default_connection_id", "ai_feature_suggest_reply", "ai_feature_summarize",
        "ai_feature_rewrite", "ai_instructions", "ai_include_internal_notes", "ai_include_customer_email",
        "ai_knowledge_base", "ai_max_output_tokens", "ai_temperature", "ai_requests_per_minute", "ai_log_content",
    };

    private readonly SettingsService _settings;
    private readonly EscalatedDbContext _db;
    private readonly AiOptions _options;
    private Dictionary<string, string?>? _stored;

    public AiSettings(SettingsService settings, EscalatedDbContext db, IOptions<EscalatedOptions> options)
    {
        _settings = settings;
        _db = db;
        _options = options.Value.Ai;
    }

    public AiOptions Options => _options;

    public async Task<bool> BoolAsync(string key, CancellationToken ct = default)
    {
        var stored = await StoredAsync(key, ct);
        return stored is null ? (bool)Fallback(key)! : AccessFeatures.Truthy(stored);
    }

    public async Task<int> IntAsync(string key, CancellationToken ct = default)
    {
        var stored = await StoredAsync(key, ct);
        if (stored is null) return (int)Fallback(key)!;
        return double.TryParse(stored, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? (int)value : 0;
    }

    public async Task<double> DoubleAsync(string key, CancellationToken ct = default)
    {
        var stored = await StoredAsync(key, ct);
        if (stored is null) return (double)Fallback(key)!;
        return double.TryParse(stored, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    public async Task<string> StringAsync(string key, CancellationToken ct = default) =>
        await StoredAsync(key, ct) ?? (string)Fallback(key)!;

    public async Task<int?> DefaultConnectionIdAsync(CancellationToken ct = default)
    {
        var stored = await StoredAsync("ai_default_connection_id", ct);
        if (stored is null) return _options.DefaultConnectionId;
        return int.TryParse(stored, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    /// <summary>Every setting, typed, keyed as the admin page reads them.</summary>
    public async Task<Dictionary<string, object?>> AllAsync(CancellationToken ct = default)
    {
        var values = new Dictionary<string, object?>();
        foreach (var key in Keys)
        {
            values[key] = key switch
            {
                "ai_default_connection_id" => await DefaultConnectionIdAsync(ct),
                "ai_instructions" => await StringAsync(key, ct),
                "ai_max_output_tokens" or "ai_requests_per_minute" => await IntAsync(key, ct),
                "ai_temperature" => await DoubleAsync(key, ct),
                _ => await BoolAsync(key, ct),
            };
        }

        return values;
    }

    /// <summary>Saves the given keys: booleans as 1/0, null as an empty string, the rest as text.</summary>
    public async Task SaveAsync(IReadOnlyDictionary<string, object?> values, CancellationToken ct = default)
    {
        foreach (var (key, value) in values)
        {
            if (!Keys.Contains(key)) continue;
            var text = value switch
            {
                bool flag => flag ? "1" : "0",
                null => string.Empty,
                double number => number.ToString(CultureInfo.InvariantCulture),
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString(),
            };
            await _settings.SetAsync(key, text, ct);
        }

        _stored = null;
    }

    public Task<bool> EnabledAsync(CancellationToken ct = default) => BoolAsync("ai_enabled", ct);

    public async Task<bool> FeatureEnabledAsync(string feature, CancellationToken ct = default) =>
        Features.Contains(feature) && await EnabledAsync(ct) && await BoolAsync("ai_feature_" + feature, ct);

    /// <summary>
    /// The connection every feature uses: the admin's default when it is active,
    /// otherwise (no default chosen) the oldest active connection. A default that
    /// was switched off is not replaced by another connection.
    /// </summary>
    public async Task<AiConnection?> ConnectionAsync(CancellationToken ct = default)
    {
        var id = await DefaultConnectionIdAsync(ct);
        var active = _db.AiConnections.AsNoTracking().Where(c => c.IsActive);
        return id is not null
            ? await active.FirstOrDefaultAsync(c => c.Id == id, ct)
            : await active.OrderBy(c => c.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// The ticket page's <c>ai</c> prop: null unless AI assist is on and has a
    /// connection to use, so the page shows no AI controls otherwise.
    /// </summary>
    public async Task<Dictionary<string, object?>?> PagePropAsync(CancellationToken ct = default)
    {
        if (!await EnabledAsync(ct) || await ConnectionAsync(ct) is null) return null;

        var features = new Dictionary<string, object?>();
        foreach (var feature in Features)
        {
            features[feature] = await BoolAsync("ai_feature_" + feature, ct);
        }

        return new Dictionary<string, object?> { ["enabled"] = true, ["features"] = features };
    }

    private async Task<string?> StoredAsync(string key, CancellationToken ct)
    {
        if (_stored is null)
        {
            var rows = await _db.Settings.AsNoTracking().Where(s => s.Key.StartsWith("ai_")).ToListAsync(ct);
            _stored = rows.ToDictionary(s => s.Key, s => s.Value);
        }

        return _stored.TryGetValue(key, out var value) ? value : null;
    }

    private object? Fallback(string key) => key switch
    {
        "ai_enabled" => _options.Enabled ?? AccessFeatures.Truthy(Environment.GetEnvironmentVariable("ESCALATED_AI_ENABLED")),
        "ai_feature_suggest_reply" => _options.FeatureSuggestReply,
        "ai_feature_summarize" => _options.FeatureSummarize,
        "ai_feature_rewrite" => _options.FeatureRewrite,
        "ai_instructions" => _options.Instructions ?? string.Empty,
        "ai_include_internal_notes" => _options.IncludeInternalNotes,
        "ai_include_customer_email" => _options.IncludeCustomerEmail,
        "ai_knowledge_base" => _options.KnowledgeBase,
        "ai_max_output_tokens" => _options.MaxOutputTokens,
        "ai_temperature" => _options.Temperature,
        "ai_requests_per_minute" => _options.RequestsPerMinute,
        "ai_log_content" => _options.LogContent,
        _ => throw new ArgumentException($"Unknown AI setting [{key}].", nameof(key)),
    };
}
