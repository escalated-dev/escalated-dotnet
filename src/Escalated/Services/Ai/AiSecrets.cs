using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Escalated.Services.Ai;

/// <summary>
/// Seals AI connection keys and logged prompts with ASP.NET Data Protection, as
/// import credentials are. A value sealed under another key ring opens as null.
/// </summary>
public sealed class AiSecrets
{
    private readonly IDataProtector _protector;

    public AiSecrets(IDataProtectionProvider provider) =>
        _protector = provider.CreateProtector("Escalated.AiAssist");

    public string? Seal(string? value) => string.IsNullOrEmpty(value) ? null : _protector.Protect(value);

    public string? Open(string? sealedValue)
    {
        if (string.IsNullOrEmpty(sealedValue)) return null;
        try
        {
            return _protector.Unprotect(sealedValue);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
