#nullable enable
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Stablecoins.Swap;

/// <summary>
/// Version 0.13.5 saves the NEAR Intents API key and the Pegasus Swap secret encrypted. On startup this encrypts the
/// plain-text keys that earlier versions saved, so they no longer sit readable in the database.
/// </summary>
public class KeyEncryptionMigration(StoreRepository storeRepository, SecretProtector protector, ILogger<KeyEncryptionMigration> logger) : IStartupTask
{
    public async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        foreach (var store in await storeRepository.GetStores())
        {
            var setting = await storeRepository.GetSettingAsync<SwapToBtcPaymentMethodConfig>(store.Id, Controllers.UISwapStoreController.StoreSettingName);
            if (setting is null || !Encrypt(setting, protector))
                continue;
            await storeRepository.UpdateSetting(store.Id, Controllers.UISwapStoreController.StoreSettingName, setting);
            logger.LogInformation("Encrypted the saved swap API keys of store {StoreId}", store.Id);
        }
    }

    /// <summary>Moves the plain-text keys of <paramref name="setting"/> to their encrypted fields. False when there were none.</summary>
    public static bool Encrypt(SwapToBtcPaymentMethodConfig setting, SecretProtector protector)
    {
        var changed = false;
        if (setting.IntentsApiKey is { } intents)
        {
            // An encrypted key saved later wins over a leftover plain one.
            if (!string.IsNullOrWhiteSpace(intents) && setting.ProtectedIntentsApiKey is null)
                setting.ProtectedIntentsApiKey = protector.Protect(intents.Trim());
            setting.IntentsApiKey = null;
            changed = true;
        }
        if (setting.PegasusSecret is { } pegasus)
        {
            if (!string.IsNullOrWhiteSpace(pegasus) && setting.ProtectedPegasusSecret is null)
                setting.ProtectedPegasusSecret = protector.Protect(pegasus.Trim());
            setting.PegasusSecret = null;
            changed = true;
        }
        return changed;
    }
}
