using Chronoline.SharedKernel;
using Microsoft.AspNetCore.DataProtection;

namespace Chronoline.Host.Security;

/// <summary>
/// Encrypts secrets at rest using ASP.NET Core Data Protection.
/// Encrypted payloads are prefixed with "dp:" so any legacy plaintext rows
/// created before encryption was enabled can still be read gracefully.
/// </summary>
public sealed class DataProtectionSecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    private const string Prefix = "dp:";
    private readonly IDataProtector _protector = provider.CreateProtector("Chronoline.DestinationSecrets.v1");

    public string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return plaintext;

        if (plaintext.StartsWith(Prefix, StringComparison.Ordinal))
            return plaintext;

        return Prefix + _protector.Protect(plaintext);
    }

    public string Unprotect(string protectedValue)
    {
        if (string.IsNullOrEmpty(protectedValue))
            return protectedValue;

        return protectedValue.StartsWith(Prefix, StringComparison.Ordinal)
            ? _protector.Unprotect(protectedValue[Prefix.Length..])
            : protectedValue;
    }
}
