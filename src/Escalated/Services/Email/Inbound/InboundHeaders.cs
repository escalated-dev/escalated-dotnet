namespace Escalated.Services.Email.Inbound;

/// <summary>Helpers the parsers share for building <see cref="InboundMessage.Headers"/>.</summary>
internal static class InboundHeaders
{
    private static readonly HashSet<string> RecipientHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "To", "Delivered-To", "X-Original-To",
    };

    /// <summary>
    /// Sets a header, the last value winning as before, except that repeated
    /// recipient headers (To, Delivered-To, X-Original-To) are joined with
    /// ", " so <see cref="InboundMessage.RecipientAddresses"/> sees each of them.
    /// </summary>
    public static void Add(IDictionary<string, string> headers, string name, string value)
    {
        if (RecipientHeaders.Contains(name)
            && headers.TryGetValue(name, out var existing)
            && !string.IsNullOrEmpty(existing)
            && !string.IsNullOrEmpty(value))
        {
            headers[name] = existing + ", " + value;
            return;
        }

        headers[name] = value;
    }
}
