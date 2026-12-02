using System.Net;
using System.Numerics;
using System.Text;
using System.Web;
using BTCPayServer.Plugins.Stablecoins.Intents;
using BTCPayServer.Plugins.Stablecoins.Swap;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Stablecoins.Tests;

public class IntentsDepositServiceTests
{
    const string BtcAddress = "bc1qxy2kgdygjrsqtzq2n0yrf2493p83kkfjhx0wlh";
    static readonly SwapSourceChain Usdc = SwapSourceChain.Find("USDC")!;

    /// <summary>1Click: BTC at 60,000 USD, every quote gets a new deposit address, status is whatever the test sets.</summary>
    class FakeOneClick(long? amountOutOverride = null) : HttpMessageHandler
    {
        public List<JObject> Quotes { get; } = new();
        public string Status { get; set; } = "PENDING_DEPOSIT";
        public string? Authorization { get; private set; }
        public decimal? MinimumUsd { get; set; }
        public int StatusCalls;
        /// <summary>The deposit address every quote gives, instead of a new valid one each time.</summary>
        public string? DepositAddress { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorization = request.Headers.Authorization?.ToString();
            var path = request.RequestUri!.AbsolutePath;
            string json;
            if (path == "/v0/tokens")
                json = """
                [{"assetId":"nep141:btc.omft.near","decimals":8,"blockchain":"btc","symbol":"BTC","price":60000},
                 {"assetId":"nep141:pol-usdc","decimals":6,"blockchain":"pol","symbol":"USDC"},
                 {"assetId":"nep141:pol-usdce","decimals":6,"blockchain":"pol","symbol":"USDC.e"},
                 {"assetId":"nep141:bsc-usdc","decimals":18,"blockchain":"bsc","symbol":"USDC"},
                 {"assetId":"nep141:eth-usdc-a","decimals":6,"blockchain":"eth","symbol":"USDC"},
                 {"assetId":"nep141:eth-usdc-b","decimals":6,"blockchain":"eth","symbol":"USDC"}]
                """;
            else if (path == "/v0/quote" && MinimumUsd is { } min)
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(new JObject { ["message"] = $"Temporary swap limits: minimum swap amount is ${min:#,0}" }.ToString())
                };
            else if (path == "/v0/quote")
            {
                var body = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Quotes.Add(body);
                var sats = long.Parse(body["amount"]!.ToString());
                var dec = body["originAsset"]!.ToString().Contains("bsc") ? 18 : 6;
                var amountIn = new BigInteger(sats) * 600 * BigInteger.Pow(10, dec) / 1_000_000 * 1005 / 1000;
                json = new JObject
                {
                    ["correlationId"] = "c1",
                    ["signature"] = "sig",
                    ["quote"] = new JObject
                    {
                        ["depositAddress"] = DepositAddress ?? Deposit(Quotes.Count),
                        ["amountIn"] = amountIn.ToString(),
                        ["amountOut"] = (amountOutOverride ?? sats).ToString(),
                        ["deadline"] = body["deadline"],
                        ["timeEstimate"] = 120
                    }
                }.ToString();
            }
            else if (path == "/v0/status" && ++StatusCalls > 0)
                json = new JObject { ["status"] = Status, ["swapDetails"] = new JObject { ["depositedAmount"] = "10000000" } }.ToString();
            else
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"not found"}""") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>The EVM deposit address of the fake's n-th quote.</summary>
    static string Deposit(int n) => $"0x{n:x40}";

    static (IntentsDepositService Service, FakeOneClick Fake) Create(FakeOneClick? fake = null) => Create(fake, new List<List<PersistedQuote>>());

    static (IntentsDepositService Service, FakeOneClick Fake) Create(FakeOneClick? fake, List<List<PersistedQuote>> saved)
    {
        fake ??= new FakeOneClick();
        var service = new IntentsDepositService(new OneClickClient(new HttpClient(fake)), null!, NullLogger<IntentsDepositService>.Instance)
        {
            BaseUrl = new Uri("https://oneclick.example.com"),
            WriteQuotes = (_, _, quotes) => { saved.Add(quotes); return Task.CompletedTask; }
        };
        return (service, fake);
    }

    static SwapToBtcPaymentMethodConfig Config() => new()
    {
        IntentsApiKey = "jwt",
        RefundEvm = "0x2527D02599Ba641c19FEa793cD0F167589a0f10D"
    };

    static readonly BTCPayServer.Payments.PaymentMethodId Pmi = new("LIFI_POLYGON");

    static IntentsStatus Get(IntentsDepositService service, string invoiceId, string network, decimal btcDue) =>
        service.Get(Usdc, Config(), "store", Pmi, invoiceId, network, BtcAddress, btcDue, DateTimeOffset.UtcNow.AddHours(1));

    static async Task<IntentsStatus> Settle(IntentsDepositService service, string invoiceId = "inv1", decimal btcDue = 0.001m, string network = "pol")
    {
        Get(service, invoiceId, network, btcDue);
        await service.Pending(invoiceId, Usdc, network);
        return Get(service, invoiceId, network, btcDue);
    }

    [Fact]
    public void OffersOnlyNetworksWithARefundAddress()
    {
        var networks = IntentsDepositService.Networks(Usdc, Config()).Select(n => n.Code).ToList();
        Assert.Contains("pol", networks);
        Assert.DoesNotContain("sol", networks);
        Assert.Empty(IntentsDepositService.Networks(SwapSourceChain.Find("USDT")!, new SwapToBtcPaymentMethodConfig { RefundTron = "" }));
    }

    [Fact]
    public async Task QuotesTheBtcDueToTheInvoiceAddress()
    {
        var (service, fake) = Create();
        var status = await Settle(service);

        Assert.Equal(IntentsState.Ready, status.State);
        Assert.Equal(Deposit(1), status.Payment!.Address);
        Assert.Equal(60.3m, status.Payment.Amount);
        var quote = fake.Quotes.Single();
        Assert.Equal("EXACT_OUTPUT", quote["swapType"]!.ToString());
        Assert.Equal("nep141:pol-usdc", quote["originAsset"]!.ToString());
        Assert.Equal("nep141:btc.omft.near", quote["destinationAsset"]!.ToString());
        Assert.Equal("100000", quote["amount"]!.ToString());
        Assert.Equal(BtcAddress, quote["recipient"]!.ToString());
        Assert.Equal(Config().RefundEvm, quote["refundTo"]!.ToString());
        Assert.Equal("Bearer jwt", fake.Authorization);
    }

    [Fact]
    public async Task HidesTheOptionOnInvoicesBelowTheNetworksTemporaryMinimum()
    {
        Assert.Equal(1000m, IntentsDepositService.ParseMinimumUsd("NEAR Intents returned HTTP 400: Temporary swap limits: minimum swap amount is $1,000"));
        Assert.Null(IntentsDepositService.ParseMinimumUsd("NEAR Intents returned HTTP 401"));

        var (service, fake) = Create(new FakeOneClick { MinimumUsd = 100m });
        Assert.False(service.BelowMinimum("pol", 0.001m));
        var status = await Settle(service, "inv9");
        Assert.Equal(IntentsState.Failed, status.State);
        Assert.Contains("larger orders", status.Error);
        // 0.001 BTC is $60 at the token list's price: below $100 on Polygon, not elsewhere.
        Assert.True(service.BelowMinimum("pol", 0.001m));
        Assert.False(service.BelowMinimum("pol", 0.002m));
        Assert.False(service.BelowMinimum("eth", 0.001m));
    }

    [Theory]
    [InlineData("0xdeposit1", "https://explorer.near-intents.org/transactions/0xdeposit1")]
    [InlineData(" 4Nd1mBQtrMJVYVfKf2PJy9NZUZdTAsp7D4xWLs4gDB4T ", "https://explorer.near-intents.org/transactions/4Nd1mBQtrMJVYVfKf2PJy9NZUZdTAsp7D4xWLs4gDB4T")]
    [InlineData("a/b?c", "https://explorer.near-intents.org/transactions/a%2Fb%3Fc")]
    public void LinksEachDepositToNearIntentsTracker(string depositAddress, string expected) =>
        Assert.Equal(expected, IntentsDepositService.TrackerUrl(depositAddress));

    [Fact]
    public void TheLoggedDeadlineIsWhenNearIntentsRefundsNotWhenTheAddressGoesInactive()
    {
        var requested = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        // 1Click answers with a deadline days later (when the address goes inactive), but refunds at the one asked for.
        Assert.Equal(requested, IntentsDepositService.RefundDeadline(requested, requested.AddDays(3)));
        Assert.Equal(requested, IntentsDepositService.RefundDeadline(requested, null));
        Assert.Equal(requested.AddMinutes(-5), IntentsDepositService.RefundDeadline(requested, requested.AddMinutes(-5)));
    }

    [Fact]
    public void RefusesNetworksItCannotRefundTo() =>
        Assert.Equal(IntentsState.Failed, Get(Create().Service, "inv2", "sol", 0.001m).State);

    [Fact]
    public async Task RefusesAQuoteThatPaysLessThanDue()
    {
        var (service, _) = Create(new FakeOneClick(amountOutOverride: 99_000));
        Assert.Equal(IntentsState.Failed, (await Settle(service, "inv3")).State);
    }

    [Fact]
    public async Task AmbiguousTokensAreNotOffered()
    {
        var (service, fake) = Create();
        Assert.Equal(IntentsState.Failed, (await Settle(service, "inv4", network: "eth")).State);
        Assert.Empty(fake.Quotes);
    }

    [Fact]
    public async Task FollowsTheDepositAndKeepsItWhenTheCustomerSwitches()
    {
        var (service, fake) = Create();
        service.Now = () => DateTimeOffset.UtcNow;
        await Settle(service, "inv5");
        // Opening another token checkout of the same invoice gets its own deposit and leaves this one alone.
        await Settle(service, "inv5", network: "bsc");
        fake.Status = "PROCESSING";
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        var status = await Settle(service, "inv5");
        Assert.Equal(IntentsState.Received, status.State);
        Assert.Equal(Deposit(1), status.Payment!.Address);
    }

    [Fact]
    public async Task KeepsFollowingEarlierQuotesWithoutAnyoneOnTheCheckout()
    {
        var (service, fake) = Create();
        service.Now = () => DateTimeOffset.UtcNow;
        await Settle(service, "inv7");
        // A partial payment changes what is due: a new quote, and the first one is still followed.
        var second = await Settle(service, "inv7", btcDue: 0.0005m);
        Assert.Equal(Deposit(2), second.Payment!.Address);
        fake.Status = "SUCCESS";
        var statusCalls = fake.StatusCalls;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal(statusCalls + 2, fake.StatusCalls);
        // Settled quotes are not asked again.
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(2);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal(statusCalls + 2, fake.StatusCalls);
    }

    [Fact]
    public async Task EighteenDecimalTokensRoundUp()
    {
        var (service, _) = Create();
        var status = await Settle(service, "inv6", network: "bsc");
        Assert.Equal(18, status.Payment!.Decimals);
        Assert.Equal(60.3m, status.Payment.Amount);
        Assert.Equal(new BigInteger(1), BigInteger.Parse("1"));
        Assert.Equal(0.00000001m, IntentsDepositService.ToDecimal(BigInteger.One, 18));
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t")]
    [InlineData("0x00000000000000000000000000000000000000zz")]
    public async Task NeverShowsADepositAddressOfAnotherNetwork(string address)
    {
        var saved = new List<List<PersistedQuote>>();
        var (service, fake) = Create(new FakeOneClick { DepositAddress = address }, saved);
        var status = await Settle(service, "inv10");
        Assert.Equal(IntentsState.Failed, status.State);
        Assert.Null(status.Payment);
        Assert.Empty(saved);
    }

    [Fact]
    public async Task ShowsANewDepositOnlyOnceItIsSavedAndSavesThatSameOneAgain()
    {
        var fake = new FakeOneClick();
        var saved = new List<List<PersistedQuote>>();
        var failing = true;
        var service = new IntentsDepositService(new OneClickClient(new HttpClient(fake)), null!, NullLogger<IntentsDepositService>.Instance)
        {
            BaseUrl = new Uri("https://oneclick.example.com"),
            WriteQuotes = (_, _, quotes) =>
            {
                if (failing)
                    throw new InvalidOperationException("database unavailable");
                saved.Add(quotes);
                return Task.CompletedTask;
            }
        };
        var now = DateTimeOffset.UtcNow;
        service.Now = () => now;

        // The quote was made, but could not be saved: its address is not shown.
        var status = await Settle(service, "inv11");
        Assert.Equal(IntentsState.Preparing, status.State);
        Assert.Null(status.Payment);
        Assert.Single(fake.Quotes);

        // Once saving works again, that same quote is saved and shown; no other is asked for.
        failing = false;
        now = now.AddSeconds(10);
        status = await Settle(service, "inv11");
        Assert.Equal(IntentsState.Ready, status.State);
        Assert.Equal(Deposit(1), status.Payment!.Address);
        Assert.Single(fake.Quotes);
        Assert.Equal(Deposit(1), saved.Last().Single().Address);
    }

    [Fact]
    public async Task TheCheckoutShowsTheSavedDepositInsteadOfMakingAnother()
    {
        var saved = new List<List<PersistedQuote>>();
        var (first, _) = Create(null, saved);
        Assert.Equal(Deposit(1), (await Settle(first, "inv12")).Payment!.Address);

        // After a restart that did not pick the invoice up (or 12 idle hours), the checkout restores it from the invoice first.
        var (second, fake) = Create();
        second.RestoreInvoice("inv12", "store", SwapSourceChain.Find(Pmi)!, Config(), saved.Last());
        var status = await Settle(second, "inv12");
        Assert.Equal(IntentsState.Ready, status.State);
        Assert.Equal(Deposit(1), status.Payment!.Address);
        Assert.Empty(fake.Quotes);
    }

    [Fact]
    public async Task NoNewDepositWhileTheSavedOnesCannotBeRead()
    {
        var (service, fake) = Create();
        var unreadable = new List<PersistedQuote>
        {
            new() { Option = "USDC", Network = "pol", Address = Deposit(7), AmountUnits = "not a number", Decimals = 6, TargetSats = 100_000 }
        };
        Assert.ThrowsAny<Exception>(() => service.RestoreInvoice("inv13", "store", SwapSourceChain.Find(Pmi)!, Config(), unreadable));
        var status = await Settle(service, "inv13");
        Assert.Equal(IntentsState.Preparing, status.State);
        Assert.Empty(fake.Quotes);
    }

    [Fact]
    public async Task ResumingReportsFailureSoItIsTriedAgain()
    {
        // The invoice list cannot be read (here: no database at all): the tracker must try again, not give up.
        var (service, _) = Create();
        Assert.False(await service.Restore(null!, CancellationToken.None));
    }

    [Fact]
    public async Task UsesOnlyTheKeyFromTheStoreSettingNotOneInThePaymentMethodConfig()
    {
        var secrets = new SwapSecrets(null!, new SecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        secrets.Set("store", new SwapToBtcPaymentMethodConfig());
        var fake = new FakeOneClick();
        var service = new IntentsDepositService(new OneClickClient(new HttpClient(fake)), null!, NullLogger<IntentsDepositService>.Instance, secrets)
        {
            BaseUrl = new Uri("https://oneclick.example.com"),
            WriteQuotes = (_, _, _) => Task.CompletedTask
        };
        // Config() carries a key, as a payment method config sent through BTCPay's API could: it is not used.
        await Settle(service, "inv14");
        Assert.Null(fake.Authorization);
    }

    [Fact]
    public async Task NoNewDepositWhenTheCheckoutCannotReadTheInvoicesRecord()
    {
        var (service, fake) = Create();
        service.HoldBack("inv15");
        var status = await Settle(service, "inv15");
        Assert.Equal(IntentsState.Preparing, status.State);
        Assert.Empty(fake.Quotes);
    }
}
