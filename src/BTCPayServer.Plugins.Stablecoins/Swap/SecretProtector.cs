#nullable enable
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace BTCPayServer.Plugins.Stablecoins.Swap;

/// <summary>
/// Encrypts the store's server-only API keys (NEAR Intents, Pegasus Swap secret) with BTCPay's data-protection key ring
/// before they are saved, so the database alone never reveals them. Plain text exists only in memory.
/// </summary>
public class SecretProtector(IDataProtectionProvider provider)
{
    // Changing the purpose makes every saved key unreadable; bump the version only with a migration.
    const string Purpose = "BTCPayServer.Plugins.Stablecoins.ApiKeys.v1";
    readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public string Protect(string plainText) => _protector.Protect(plainText);

    public string? Unprotect(string? protectedText)
    {
        if (string.IsNullOrEmpty(protectedText))
            return null;
        try
        {
            return _protector.Unprotect(protectedText);
        }
        catch (CryptographicException)
        {
            // The key ring changed (e.g. a restored database on a new server): the store must enter its key again.
            return null;
        }
    }
}
