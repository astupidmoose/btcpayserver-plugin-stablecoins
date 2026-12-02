using System.Net.Http;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Stablecoins.Controllers;
using BTCPayServer.Plugins.Stablecoins.Swap;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Stablecoins.Tests;

/// <summary>Regressions for the findings of the December 2026 code audit.</summary>
public class AuditFixTests
{
    static SecretProtector Protector() => new(new EphemeralDataProtectionProvider());

    // ---- Server-only API keys: encrypted at rest, write-only on the settings page ------------------------------------

    [Fact]
    public void SavesTheServerOnlyKeysEncryptedAndNeverInPlainText()
    {
        var protector = Protector();
        var config = new SwapToBtcPaymentMethodConfig();
        UISwapStoreController.ApplyKeys(config, null, new SwapSettingsViewModel { IntentsApiKey = " jwt-1 ", PegasusSecret = "secret-1" }, protector);

        Assert.Null(config.IntentsApiKey);
        Assert.Null(config.PegasusSecret);
        Assert.NotNull(config.ProtectedIntentsApiKey);
        Assert.DoesNotContain("jwt-1", config.ProtectedIntentsApiKey);
        Assert.DoesNotContain("secret-1", config.ProtectedPegasusSecret);
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(config);
        Assert.DoesNotContain("jwt-1", json);
        Assert.DoesNotContain("secret-1", json);

        var keys = SwapSecrets.Read(config, protector);
        Assert.Equal("jwt-1", keys.IntentsApiKey);
        Assert.Equal("secret-1", keys.PegasusSecret);
    }

    [Fact]
    public void AnEmptyKeyFieldKeepsTheSavedKeyAndRemoveDeletesIt()
    {
        var protector = Protector();
        var saved = new SwapToBtcPaymentMethodConfig();
        UISwapStoreController.ApplyKeys(saved, null, new SwapSettingsViewModel { IntentsApiKey = "jwt-1", PegasusSecret = "secret-1" }, protector);

        // The page sends the fields back empty (it never shows a saved key): both are kept.
        var kept = new SwapToBtcPaymentMethodConfig();
        UISwapStoreController.ApplyKeys(kept, saved, new SwapSettingsViewModel(), protector);
        Assert.Equal("jwt-1", SwapSecrets.Read(kept, protector).IntentsApiKey);
        Assert.Equal("secret-1", SwapSecrets.Read(kept, protector).PegasusSecret);

        // A new value replaces it; the Remove box deletes it.
        var changed = new SwapToBtcPaymentMethodConfig();
        UISwapStoreController.ApplyKeys(changed, saved, new SwapSettingsViewModel { IntentsApiKey = "jwt-2", RemovePegasusSecret = true }, protector);
        Assert.Equal("jwt-2", SwapSecrets.Read(changed, protector).IntentsApiKey);
        Assert.Null(SwapSecrets.Read(changed, protector).PegasusSecret);
        Assert.Null(changed.ProtectedPegasusSecret);
    }

    [Fact]
    public void KeysSavedInPlainTextByEarlierVersionsAreEncrypted()
    {
        var protector = Protector();
        var legacy = new SwapToBtcPaymentMethodConfig { IntentsApiKey = "jwt-old", PegasusPublicKey = "pub", PegasusSecret = "secret-old" };
        // Still readable before the migration runs.
        Assert.Equal("jwt-old", SwapSecrets.Read(legacy, protector).IntentsApiKey);

        Assert.True(KeyEncryptionMigration.Encrypt(legacy, protector));
        Assert.Null(legacy.IntentsApiKey);
        Assert.Null(legacy.PegasusSecret);
        Assert.Equal("jwt-old", SwapSecrets.Read(legacy, protector).IntentsApiKey);
        Assert.Equal("secret-old", SwapSecrets.Read(legacy, protector).PegasusSecret);
        Assert.Equal("pub", SwapSecrets.Read(legacy, protector).PegasusPublicKey);
        Assert.False(KeyEncryptionMigration.Encrypt(legacy, protector));

        // Saving the page encrypts a plain key left from before too.
        var config = new SwapToBtcPaymentMethodConfig();
        UISwapStoreController.ApplyKeys(config, new SwapToBtcPaymentMethodConfig { IntentsApiKey = "jwt-old" }, new SwapSettingsViewModel(), protector);
        Assert.Null(config.IntentsApiKey);
        Assert.Equal("jwt-old", SwapSecrets.Read(config, protector).IntentsApiKey);
    }

    [Fact]
    public void AKeyEncryptedWithAnotherKeyRingReadsAsMissing()
    {
        var config = new SwapToBtcPaymentMethodConfig();
        UISwapStoreController.ApplyKeys(config, null, new SwapSettingsViewModel { IntentsApiKey = "jwt-1" }, Protector());
        // A database restored on another server: the store has to enter the key again.
        Assert.Null(SwapSecrets.Read(config, Protector()).IntentsApiKey);
    }

    [Fact]
    public void TheApiRefusesServerOnlyKeysInAPaymentMethodConfig()
    {
        Assert.Empty(SwapToBtcPaymentMethodHandler.KeysInConfig(new SwapToBtcPaymentMethodConfig { Integrator = "x" }));
        Assert.Equal(["IntentsApiKey"], SwapToBtcPaymentMethodHandler.KeysInConfig(new SwapToBtcPaymentMethodConfig { IntentsApiKey = "jwt" }).Select(e => e.Field));
        Assert.Equal(["IntentsApiKey"], SwapToBtcPaymentMethodHandler.KeysInConfig(new SwapToBtcPaymentMethodConfig { ProtectedIntentsApiKey = "x" }).Select(e => e.Field));
        Assert.Equal(["PegasusSecret"], SwapToBtcPaymentMethodHandler.KeysInConfig(new SwapToBtcPaymentMethodConfig { ProtectedPegasusSecret = "x" }).Select(e => e.Field));
    }

    // ---- Refund address checks ----------------------------------------------------------------------------------------

    [Theory]
    // Tether's well-known USDT contract address on Tron: a valid Base58Check address.
    [InlineData("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", true)]
    // One character changed: same format, wrong checksum.
    [InlineData("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6u", false)]
    [InlineData("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj7t", false)]
    // A 34-character base58 string starting with T that is no Tron address at all.
    [InlineData("T1111111111111111111111111111111111", false)]
    [InlineData("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6", false)]
    public void TronAddressesMustMatchTheirChecksum(string address, bool valid) => Assert.Equal(valid, AddressChecks.IsTronAddress(address));

    [Theory]
    // The wrapped SOL mint and the system program: 32-byte public keys.
    [InlineData("So11111111111111111111111111111111111111112", true)]
    [InlineData("11111111111111111111111111111111", true)]
    [InlineData("7xKXtg2CW87d97TXJSDpbD5jBkheTqA83TZRuJosgAsU", true)]
    // Base58 of the right length that decodes to 30 or 28 bytes.
    [InlineData("Dep1osit11111111111111111111111111111111", false)]
    [InlineData("Exch1111111111111111111111111111111111", false)]
    [InlineData("0OIl1111111111111111111111111111111", false)]
    public void SolanaAddressesMustBe32Bytes(string address, bool valid) => Assert.Equal(valid, AddressChecks.IsSolanaAddress(address));

    // ---- Anonymous checkout endpoints ---------------------------------------------------------------------------------

    [Fact]
    public void AWalletPaymentCanOnlyComeFromAChainTheStoreAccepts()
    {
        var polygon = SwapSourceChain.Find("POLYGON")!;
        var basechain = SwapSourceChain.Find("BASE")!;
        var ethereum = SwapSourceChain.Find("ETHEREUM")!;
        var store = new BTCPayServer.Data.StoreData { Id = "s" };
        store.SetPaymentMethodConfig(polygon.PaymentMethodId, new JObject { ["integrator"] = "x" });
        store.SetPaymentMethodConfig(basechain.PaymentMethodId, new JObject { ["integrator"] = "x" });
        var blob = store.GetStoreBlob();
        blob.SetExcluded(basechain.PaymentMethodId, true);

        Assert.True(SwapToBtcCheckoutModelExtension.Accepts(store, blob, polygon, polygon));
        // Switched off (excluded) or never set up: refused.
        Assert.False(SwapToBtcCheckoutModelExtension.Accepts(store, blob, polygon, basechain));
        Assert.False(SwapToBtcCheckoutModelExtension.Accepts(store, blob, polygon, ethereum));
        blob.SetExcluded(basechain.PaymentMethodId, false);
        Assert.True(SwapToBtcCheckoutModelExtension.Accepts(store, blob, polygon, basechain));
    }

    [Fact]
    public void TransactionReportsAreTakenOnlyWhileTheInvoiceCanStillBePaid()
    {
        var now = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        static InvoiceEntity Invoice(InvoiceStatus status, DateTimeOffset expiry) => new() { Status = status, ExpirationTime = expiry };

        Assert.True(UISwapCheckoutController.TakesReports(Invoice(InvoiceStatus.New, now.AddMinutes(10)), now));
        Assert.True(UISwapCheckoutController.TakesReports(Invoice(InvoiceStatus.Processing, now.AddDays(-3)), now));
        // A swap signed just before expiry can land after it.
        Assert.True(UISwapCheckoutController.TakesReports(Invoice(InvoiceStatus.Expired, now.AddMinutes(-30)), now));
        Assert.True(UISwapCheckoutController.TakesReports(Invoice(InvoiceStatus.Settled, now.AddMinutes(-30)), now));
        // Old invoices: refused, so their ids cannot fill the checker's queue.
        Assert.False(UISwapCheckoutController.TakesReports(Invoice(InvoiceStatus.Expired, now.AddHours(-3)), now));
        Assert.False(UISwapCheckoutController.TakesReports(Invoice(InvoiceStatus.Settled, now.AddDays(-2)), now));
        Assert.False(UISwapCheckoutController.TakesReports(Invoice(InvoiceStatus.Invalid, now.AddDays(-2)), now));
    }

    // ---- API clients --------------------------------------------------------------------------------------------------

    [Fact]
    public void ApiClientsHaveABoundedWaitAndRenewTheirConnections()
    {
        var services = new ServiceCollection();
        StablecoinsPlugin.AddApiClient(services, "test-api");
        using var provider = services.BuildServiceProvider();

        Assert.Equal(TimeSpan.FromSeconds(30), provider.GetRequiredService<IHttpClientFactory>().CreateClient("test-api").Timeout);
        HttpMessageHandler handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("test-api");
        while (handler is DelegatingHandler delegating)
            handler = delegating.InnerHandler!;
        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.Equal(TimeSpan.FromMinutes(5), sockets.PooledConnectionLifetime);
    }
}
