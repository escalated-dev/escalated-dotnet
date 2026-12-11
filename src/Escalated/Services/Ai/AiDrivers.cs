using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Escalated.Configuration;
using Escalated.Models;
using Microsoft.Extensions.Options;

namespace Escalated.Services.Ai;

/// <summary>What a provider answered: the text, and token use when it reports it.</summary>
public sealed record AiResult(string Text, int? InputTokens = null, int? OutputTokens = null, string? Model = null);

/// <summary>A provider failure, with a message safe to show an agent or admin (the key is scrubbed).</summary>
public sealed class AiProviderException : Exception
{
    public AiProviderException(string message, int? status = null) : base(message) => Status = status;

    public int? Status { get; }
}

/// <summary>One kind of provider API. A connection's <c>driver</c> picks one.</summary>
public interface IAiDriver
{
    /// <param name="apiKey">The connection's key, opened; null or empty for none.</param>
    Task<AiResult> CompleteAsync(AiConnection connection, string? apiKey, string system, string user, int maxTokens, double temperature, CancellationToken ct = default);

    Task<List<string>> ModelsAsync(AiConnection connection, string? apiKey, CancellationToken ct = default);
}

/// <summary>The drivers by name.</summary>
public sealed class AiDrivers
{
    public const string OpenAiCompatible = "openai_compatible";
    public const string Anthropic = "anthropic";

    public static readonly string[] Names = { OpenAiCompatible, Anthropic };

    private readonly IHttpClientFactory _http;
    private readonly AiTemperatureMemory _temperature;
    private readonly IOptions<EscalatedOptions> _options;

    public AiDrivers(IHttpClientFactory http, AiTemperatureMemory temperature, IOptions<EscalatedOptions> options)
    {
        _http = http;
        _temperature = temperature;
        _options = options;
    }

    public IAiDriver For(AiConnection connection) => connection.Driver switch
    {
        Anthropic => new AnthropicDriver(_http, _temperature, _options.Value.Ai),
        OpenAiCompatible => new OpenAiCompatibleDriver(_http, _temperature, _options.Value.Ai),
        _ => throw new AiProviderException($"Unknown AI driver \"{connection.Driver}\"."),
    };
}

/// <summary>
/// Remembers, for a day, which driver, base URL and model refused a temperature, so
/// later requests leave it out instead of failing once first.
/// </summary>
public sealed class AiTemperatureMemory
{
    private readonly ConcurrentDictionary<string, DateTime> _refused = new();

    public bool Refuses(AiConnection connection) =>
        _refused.TryGetValue(Key(connection), out var until) && until > DateTime.UtcNow;

    public void Remember(AiConnection connection) => _refused[Key(connection)] = DateTime.UtcNow.AddDays(1);

    private static string Key(AiConnection connection) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{connection.Driver}|{connection.BaseUrl}|{connection.Model}")));
}

/// <summary>
/// The shared HTTP side of the drivers: JSON in and out, the configured timeout, a
/// 10 second connect timeout and no redirects (the named client's handler), and
/// error messages with the key scrubbed. Private and local addresses are allowed so
/// a self-hosted model (Ollama, LM Studio) works; only admins add connections.
/// </summary>
public abstract class HttpAiDriver : IAiDriver
{
    /// <summary>The named <see cref="HttpClient"/> every driver uses.</summary>
    public const string HttpClientName = "EscalatedAi";

    private readonly IHttpClientFactory _http;
    private readonly AiTemperatureMemory _temperature;

    protected HttpAiDriver(IHttpClientFactory http, AiTemperatureMemory temperature, AiOptions options)
    {
        _http = http;
        _temperature = temperature;
        Options = options;
    }

    protected AiOptions Options { get; }

    public abstract Task<AiResult> CompleteAsync(AiConnection connection, string? apiKey, string system, string user, int maxTokens, double temperature, CancellationToken ct = default);

    public abstract Task<List<string>> ModelsAsync(AiConnection connection, string? apiKey, CancellationToken ct = default);

    protected abstract Dictionary<string, string> Headers(AiConnection connection, string? apiKey);

    protected sealed record Answer(int Status, string Body)
    {
        public bool Successful => Status is >= 200 and < 300;

        public JsonNode? Json()
        {
            try
            {
                return JsonNode.Parse(Body);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    protected async Task<Answer> SendAsync(AiConnection connection, string? apiKey, HttpMethod method, string url, object? body, CancellationToken ct)
    {
        var timeout = Options.EffectiveTimeoutSeconds;
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        foreach (var (name, value) in Headers(connection, apiKey))
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(timeout));
        try
        {
            using var response = await _http.CreateClient(HttpClientName).SendAsync(request, timer.Token);
            return new Answer((int)response.StatusCode, await response.Content.ReadAsStringAsync(timer.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AiProviderException($"The provider did not answer within {timeout} seconds.");
        }
        catch (HttpRequestException e)
        {
            var message = e.InnerException is TimeoutException || e.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                ? $"The provider did not answer within {timeout} seconds."
                : "Could not connect to the provider: " + e.Message;
            throw new AiProviderException(Clean(apiKey, message));
        }
    }

    protected AiProviderException Failure(string? apiKey, Answer answer) => new(ErrorMessage(apiKey, answer), answer.Status);

    protected static string ErrorMessage(string? apiKey, Answer answer)
    {
        var json = answer.Json();
        var first = json is JsonArray { Count: > 0 } list && list[0] is JsonObject item ? item : json;
        if (first is JsonObject)
        {
            var candidates = new[]
            {
                Path(first, "error", "message"),
                Path(first, "error"),
                Path(first, "message"),
                Path(first, "detail"),
                Path(first, "detail", "0", "msg"),
            };
            foreach (var candidate in candidates)
            {
                if (StringOf(candidate) is { } text && text.Trim().Length > 0)
                {
                    return Clean(apiKey, $"The provider answered {answer.Status}: {text.Trim()}");
                }
            }
        }

        return answer.Status switch
        {
            401 or 403 => $"The provider refused the API key ({answer.Status}).",
            404 => "The provider answered 404. Check the base URL and the model name.",
            429 => "The provider is rate limiting this key (429). Try again shortly.",
            _ => $"The provider answered {answer.Status}.",
        };
    }

    /// <summary>The key replaced, whitespace collapsed, cut to 300 characters.</summary>
    protected static string Clean(string? apiKey, string message)
    {
        if (!string.IsNullOrEmpty(apiKey)) message = message.Replace(apiKey, "[api key]", StringComparison.Ordinal);
        message = Regex.Replace(message, @"\s+", " ");
        return AiText.Limit(message, 300, "...");
    }

    protected bool TemperatureUnsupported(AiConnection connection) => _temperature.Refuses(connection);

    protected void RememberTemperatureUnsupported(AiConnection connection) => _temperature.Remember(connection);

    protected static bool RefusesTemperature(Answer answer) =>
        answer.Status == 400 && answer.Body.Contains("temperature", StringComparison.OrdinalIgnoreCase);

    /// <summary>Model ids from a list of <c>{id}</c> objects: unique, sorted naturally, ignoring case.</summary>
    protected static List<string> ModelIds(JsonNode? data)
    {
        if (data is not JsonArray list) return new List<string>();
        var ids = list.Select(model => model is JsonObject item ? StringOf(item["id"]) : null)
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        ids.Sort(NaturalComparer.Instance);
        return ids;
    }

    protected static string Host(AiConnection connection) =>
        Uri.TryCreate(connection.BaseUrl, UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : string.Empty;

    protected static JsonNode? Path(JsonNode? node, params string[] keys)
    {
        foreach (var key in keys)
        {
            node = node switch
            {
                JsonObject obj => obj[key],
                JsonArray array when int.TryParse(key, out var index) && index >= 0 && index < array.Count => array[index],
                _ => null,
            };
            if (node is null) return null;
        }

        return node;
    }

    protected static string? StringOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    protected static int? IntOf(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var number)) return number;
        if (value.TryGetValue<long>(out var big)) return (int)big;
        if (value.TryGetValue<double>(out var real)) return (int)real;
        return value.TryGetValue<string>(out var text) && int.TryParse(text, out var parsed) ? parsed : null;
    }

    private sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            x ??= string.Empty;
            y ??= string.Empty;
            int i = 0, j = 0;
            while (i < x.Length && j < y.Length)
            {
                if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
                {
                    var si = i;
                    var sj = j;
                    while (i < x.Length && char.IsDigit(x[i])) i++;
                    while (j < y.Length && char.IsDigit(y[j])) j++;
                    var a = x[si..i].TrimStart('0');
                    var b = y[sj..j].TrimStart('0');
                    var byLength = a.Length.CompareTo(b.Length);
                    if (byLength != 0) return byLength;
                    var byDigits = string.CompareOrdinal(a, b);
                    if (byDigits != 0) return byDigits;
                    continue;
                }

                var byChar = char.ToLowerInvariant(x[i]).CompareTo(char.ToLowerInvariant(y[j]));
                if (byChar != 0) return byChar;
                i++;
                j++;
            }

            return (x.Length - i).CompareTo(y.Length - j);
        }
    }
}

/// <summary>
/// Any server that speaks the OpenAI chat completions API: OpenAI, Azure OpenAI,
/// OpenRouter, Groq, Mistral, Ollama, LM Studio, vLLM.
/// </summary>
public sealed class OpenAiCompatibleDriver : HttpAiDriver
{
    public OpenAiCompatibleDriver(IHttpClientFactory http, AiTemperatureMemory temperature, AiOptions options)
        : base(http, temperature, options)
    {
    }

    public override async Task<AiResult> CompleteAsync(AiConnection connection, string? apiKey, string system, string user, int maxTokens, double temperature, CancellationToken ct = default)
    {
        var url = Url(connection, "chat/completions");
        var tokensParameter = Host(connection) == "api.openai.com" ? "max_completion_tokens" : "max_tokens";
        var withTemperature = !TemperatureUnsupported(connection);
        var swappedTokens = false;
        Answer? answer = null;

        // At most one retry for each parameter a model may refuse.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var body = new Dictionary<string, object?>
            {
                ["model"] = connection.Model,
                ["messages"] = new object[]
                {
                    new Dictionary<string, string> { ["role"] = "system", ["content"] = system },
                    new Dictionary<string, string> { ["role"] = "user", ["content"] = user },
                },
                [tokensParameter] = maxTokens,
            };
            if (withTemperature) body["temperature"] = temperature;

            answer = await SendAsync(connection, apiKey, HttpMethod.Post, url, body, ct);
            if (answer.Successful) return Result(apiKey, answer.Json());

            if (withTemperature && RefusesTemperature(answer))
            {
                withTemperature = false;
                RememberTemperatureUnsupported(connection);
                continue;
            }

            if (!swappedTokens && answer.Status == 400 && answer.Body.Contains("max_completion_tokens", StringComparison.Ordinal))
            {
                tokensParameter = tokensParameter == "max_tokens" ? "max_completion_tokens" : "max_tokens";
                swappedTokens = true;
                continue;
            }

            throw Failure(apiKey, answer);
        }

        throw Failure(apiKey, answer!);
    }

    public override async Task<List<string>> ModelsAsync(AiConnection connection, string? apiKey, CancellationToken ct = default)
    {
        var answer = await SendAsync(connection, apiKey, HttpMethod.Get, Url(connection, "models"), null, ct);
        if (!answer.Successful) throw Failure(apiKey, answer);
        var json = answer.Json();
        return ModelIds(Path(json, "data") ?? Path(json, "models"));
    }

    protected override Dictionary<string, string> Headers(AiConnection connection, string? apiKey)
    {
        var headers = new Dictionary<string, string>();
        var host = Host(connection);
        if (!string.IsNullOrEmpty(apiKey))
        {
            headers["Authorization"] = "Bearer " + apiKey;
            // Azure OpenAI authenticates with api-key instead.
            if (host.Contains(".openai.azure.com", StringComparison.Ordinal)) headers["api-key"] = apiKey;
        }

        // OpenRouter attributes requests to the app that sends them.
        if (host == "openrouter.ai")
        {
            if (!string.IsNullOrWhiteSpace(Options.AppUrl)) headers["HTTP-Referer"] = Options.AppUrl!;
            headers["X-Title"] = string.IsNullOrWhiteSpace(Options.AppName) ? "Escalated" : Options.AppName!;
        }

        return headers;
    }

    private static AiResult Result(string? apiKey, JsonNode? json)
    {
        var message = Path(json, "choices", "0", "message");
        var content = Path(message, "content");
        var text = content switch
        {
            JsonArray parts => string.Concat(parts.Select(part => part is JsonObject obj ? StringOf(obj["text"]) ?? string.Empty : StringOf(part) ?? string.Empty)),
            _ => StringOf(content) ?? string.Empty,
        };
        text = text.Trim();

        if (text.Length == 0)
        {
            var refusal = StringOf(Path(message, "refusal"));
            throw new AiProviderException(
                !string.IsNullOrEmpty(refusal) ? Clean(apiKey, "The model declined: " + refusal)
                : StringOf(Path(json, "choices", "0", "finish_reason")) == "length" ? AiText.TokenLimit
                : AiText.EmptyAnswer);
        }

        return new AiResult(text, IntOf(Path(json, "usage", "prompt_tokens")), IntOf(Path(json, "usage", "completion_tokens")), StringOf(Path(json, "model")));
    }

    private static string Url(AiConnection connection, string path) => connection.BaseUrl.TrimEnd('/') + "/" + path;
}

/// <summary>The Anthropic Messages API.</summary>
public sealed class AnthropicDriver : HttpAiDriver
{
    public const string Version = "2023-06-01";
    public const string DefaultBaseUrl = "https://api.anthropic.com";

    public AnthropicDriver(IHttpClientFactory http, AiTemperatureMemory temperature, AiOptions options)
        : base(http, temperature, options)
    {
    }

    public override async Task<AiResult> CompleteAsync(AiConnection connection, string? apiKey, string system, string user, int maxTokens, double temperature, CancellationToken ct = default)
    {
        var url = Url(connection, "messages");
        var withTemperature = !TemperatureUnsupported(connection);
        Answer? answer = null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var body = new Dictionary<string, object?>
            {
                ["model"] = connection.Model,
                ["max_tokens"] = maxTokens,
                ["system"] = system,
                ["messages"] = new object[] { new Dictionary<string, string> { ["role"] = "user", ["content"] = user } },
            };
            if (withTemperature) body["temperature"] = temperature;

            answer = await SendAsync(connection, apiKey, HttpMethod.Post, url, body, ct);
            if (answer.Successful) return Result(answer.Json());

            if (withTemperature && RefusesTemperature(answer))
            {
                withTemperature = false;
                RememberTemperatureUnsupported(connection);
                continue;
            }

            throw Failure(apiKey, answer);
        }

        throw Failure(apiKey, answer!);
    }

    public override async Task<List<string>> ModelsAsync(AiConnection connection, string? apiKey, CancellationToken ct = default)
    {
        var answer = await SendAsync(connection, apiKey, HttpMethod.Get, Url(connection, "models") + "?limit=1000", null, ct);
        if (!answer.Successful) throw Failure(apiKey, answer);
        return ModelIds(Path(answer.Json(), "data"));
    }

    protected override Dictionary<string, string> Headers(AiConnection connection, string? apiKey)
    {
        var headers = new Dictionary<string, string> { ["anthropic-version"] = Version };
        if (!string.IsNullOrEmpty(apiKey)) headers["x-api-key"] = apiKey;
        return headers;
    }

    private static AiResult Result(JsonNode? json)
    {
        // Thinking blocks and any other non-text blocks are skipped.
        var blocks = Path(json, "content") as JsonArray;
        var text = string.Concat((blocks ?? new JsonArray())
            .Where(block => block is JsonObject obj && StringOf(obj["type"]) == "text")
            .Select(block => StringOf(block!["text"]) ?? string.Empty)).Trim();

        if (text.Length == 0)
        {
            var stop = StringOf(Path(json, "stop_reason"));
            throw new AiProviderException(stop == "refusal" ? "The model declined to answer this request."
                : stop == "max_tokens" ? AiText.TokenLimit
                : AiText.EmptyAnswer);
        }

        return new AiResult(text, IntOf(Path(json, "usage", "input_tokens")), IntOf(Path(json, "usage", "output_tokens")), StringOf(Path(json, "model")));
    }

    private static string Url(AiConnection connection, string path)
    {
        var baseUrl = (string.IsNullOrEmpty(connection.BaseUrl) ? DefaultBaseUrl : connection.BaseUrl).TrimEnd('/');
        return (baseUrl.EndsWith("/v1", StringComparison.Ordinal) ? baseUrl : baseUrl + "/v1") + "/" + path;
    }
}
