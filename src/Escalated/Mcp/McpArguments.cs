using System.Globalization;
using System.Text.Json;

namespace Escalated.Mcp;

/// <summary>
/// A tool call's <c>arguments</c> object, read with the checks escalated-laravel's validation rules
/// make (<c>required</c>, <c>string</c>, <c>boolean</c>, <c>integer</c>, <c>min</c>/<c>max</c>,
/// <c>in</c>) and the same messages. Every read records its failures in <see cref="Errors"/>.
/// </summary>
public sealed class McpArguments
{
    private readonly Dictionary<string, JsonElement> _values;

    public McpArguments(Dictionary<string, JsonElement> values)
    {
        _values = values;
    }

    public static McpArguments Empty { get; } = new(new Dictionary<string, JsonElement>());

    public List<string> Errors { get; } = new();

    /// <summary>Whether the argument is present and not null.</summary>
    public bool Has(string name) => _values.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null;

    /// <summary>The argument's raw text, without checks: for deciding permissions before validation.</summary>
    public string? Raw(string name) =>
        _values.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Whether the argument is truthy, without checks: for deciding permissions before validation.</summary>
    public bool RawTrue(string name) =>
        _values.TryGetValue(name, out var value) && (value.ValueKind == JsonValueKind.True
            || (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number == 1)
            || (value.ValueKind == JsonValueKind.String && value.GetString() is "1" or "true"));

    public string? String(string name, bool required = false, int max = 0, int min = 0)
    {
        if (!Has(name))
        {
            if (required)
            {
                Errors.Add($"The {Label(name)} field is required.");
            }

            return null;
        }

        var value = _values[name];
        if (value.ValueKind != JsonValueKind.String)
        {
            Errors.Add($"The {Label(name)} field must be a string.");
            return null;
        }

        var text = value.GetString() ?? string.Empty;
        if (required && text.Trim().Length == 0)
        {
            Errors.Add($"The {Label(name)} field is required.");
            return null;
        }

        if (max > 0 && text.Length > max)
        {
            Errors.Add($"The {Label(name)} field must not be greater than {max} characters.");
            return null;
        }

        if (min > 0 && text.Length < min)
        {
            Errors.Add($"The {Label(name)} field must be at least {min} characters.");
            return null;
        }

        return text;
    }

    public string? In(string name, IReadOnlyCollection<string> allowed)
    {
        var value = String(name);
        if (value is not null && !allowed.Contains(value))
        {
            Errors.Add($"The selected {Label(name)} is invalid.");
            return null;
        }

        return value;
    }

    public bool? Bool(string name)
    {
        if (!Has(name))
        {
            return null;
        }

        var value = _values[name];
        switch (value.ValueKind)
        {
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number when value.TryGetInt32(out var number) && number is 0 or 1:
                return number == 1;
            case JsonValueKind.String when value.GetString() is "0" or "1" or "true" or "false":
                return value.GetString() is "1" or "true";
            default:
                Errors.Add($"The {Label(name)} field must be true or false.");
                return null;
        }
    }

    public int? Int(string name, int min, int max)
    {
        if (!Has(name))
        {
            return null;
        }

        var value = _values[name];
        int number;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed))
        {
            number = parsed;
        }
        else if (value.ValueKind == JsonValueKind.String
                 && int.TryParse(value.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var fromText))
        {
            number = fromText;
        }
        else
        {
            Errors.Add($"The {Label(name)} field must be an integer.");
            return null;
        }

        if (number < min)
        {
            Errors.Add($"The {Label(name)} field must be at least {min}.");
            return null;
        }

        if (number > max)
        {
            Errors.Add($"The {Label(name)} field must not be greater than {max}.");
            return null;
        }

        return number;
    }

    private static string Label(string name) => name.Replace('_', ' ');
}
