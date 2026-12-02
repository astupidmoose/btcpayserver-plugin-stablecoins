#nullable enable
using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Stablecoins.Controllers;
using BTCPayServer.Services.Stores;

namespace BTCPayServer.Plugins.Stablecoins.Swap;

/// <summary>
/// The store's API keys live only in the store setting, never in the payment method configs
/// (which BTCPay's API returns to anyone with store access). The server-only ones are saved encrypted
/// (<see cref="SecretProtector"/>). Cached here, decrypted, for the checkout.
/// </summary>
public class SwapSecrets(StoreRepository storeRepository, SecretProtector protector)
{
    public record Keys(string? LifiApiKey, string? IntentsApiKey, string? PegasusPublicKey = null, string? PegasusSecret = null);

    readonly ConcurrentDictionary<string, (Keys Keys, DateTimeOffset At)> _cache = new();
    static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    public async Task<Keys> GetAsync(string storeId)
    {
        if (_cache.TryGetValue(storeId, out var c) && DateTimeOffset.UtcNow - c.At < CacheFor)
            return c.Keys;
        var settings = await storeRepository.GetSettingAsync<SwapToBtcPaymentMethodConfig>(storeId, UISwapStoreController.StoreSettingName);
        var keys = Read(settings, protector);
        _cache[storeId] = (keys, DateTimeOffset.UtcNow);
        return keys;
    }

    /// <summary>For the checkout model, which BTCPay builds synchronously. Served from the cache after the first call.</summary>
    public Keys Get(string storeId) =>
        _cache.TryGetValue(storeId, out var c) && DateTimeOffset.UtcNow - c.At < CacheFor ? c.Keys : GetAsync(storeId).GetAwaiter().GetResult();

    public void Set(string storeId, SwapToBtcPaymentMethodConfig settings) =>
        _cache[storeId] = (Read(settings, protector), DateTimeOffset.UtcNow);

    /// <summary>
    /// The keys of a saved store setting: the encrypted ones decrypted, falling back to the plain text of settings
    /// saved before they were encrypted (until <see cref="KeyEncryptionMigration"/> has run).
    /// </summary>
    public static Keys Read(SwapToBtcPaymentMethodConfig? settings, SecretProtector protector) =>
        new(Clean(settings?.ApiKey),
            Clean(protector.Unprotect(settings?.ProtectedIntentsApiKey)) ?? Clean(settings?.IntentsApiKey),
            Clean(settings?.PegasusPublicKey),
            Clean(protector.Unprotect(settings?.ProtectedPegasusSecret)) ?? Clean(settings?.PegasusSecret));

    static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
