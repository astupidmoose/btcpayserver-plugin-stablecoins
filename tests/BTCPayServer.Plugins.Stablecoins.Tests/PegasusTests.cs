using System.Net;
using System.Text;
using System.Web;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Stablecoins.Pegasus;
using BTCPayServer.Plugins.Stablecoins.Swap;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Stablecoins.Tests;

public class PegasusTests
{
    const string BtcAddress = "bc1qxy2kgdygjrsqtzq2n0yrf2493p83kkfjhx0wlh";
    const string XmrAddress = "44AFFq5kSiGBoZ4NMDwYtN18obc8AemS33DBLWs3H7otXft3XjrpDtQGv7SqSsaBYBb98uNbr2VBBEt7f2wfn3RVGQBEP3A";
    static readonly SwapSourceChain Monero = SwapSourceChain.Find("MONERO")!;

    /// <summary>Pegasus Swap: 1 XMR = 0.004 BTC, every order gets a new deposit address, status is whatever the test sets.</summary>
    class FakePegasus : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<JObject> Created { get; } = new();
        public int Status { get; set; } = PegasusStatus.New;
        public string? MinimumError { get; set; }
        /// <summary>The first orders created pay this share of what the deposit is worth, to test asking again.</summary>
        public decimal PayoutShare { get; set; } = 1m;
        public int ShortOrders { get; set; } = 1;
        /// <summary>Every order pays this much BTC, whatever is deposited (the rate keeps worsening).</summary>
        public decimal? FixedPayout { get; set; }
        public bool SwapEstimateFields { get; set; }
        /// <summary>Estimates leave out the XMR side.</summary>
        public bool OmitEstimateXmr { get; set; }
        /// <summary>Created orders leave out where they pay.</summary>
        public bool OmitReceiveAddress { get; set; }
        /// <summary>Created orders leave out how much BTC they pay.</summary>
        public bool OmitReceiveAmount { get; set; }
        /// <summary>Order lookups leave out the status, or send this one that cannot be read.</summary>
        public bool OmitStatus { get; set; }
        public JToken? StatusOverride { get; set; }
        /// <summary>The largest XMR deposit estimates allow.</summary>
        public decimal MaxXmr { get; set; } = 500m;
        /// <summary>Created orders give a deposit address that is not a mainnet Monero address.</summary>
        public string? BadDepositAddress { get; set; }
        /// <summary>Valid mainnet Monero subaddresses, one per order made.</summary>
        static readonly string[] DepositAddresses =
        [
            "83vUqXTMJs8FRGghqS9kcPQDVL2hFwBDbFAMvYY3xNFZGDMDSqLzrxdDY5MooJjjccGdmQNaGK86e5yYQ4Booduw6zD3rxa",
            "82VWYh1bLPo2UGg9njeGB7ha8n3vTaQXffDHDZ9wCMe7VAUQwG2fVhfBPudpvZ7p67GVsKpBYGtR41SWjfyQsPnLQMWpjNr",
            "8AcycGx8EVTFjuYh6MwJVZL8AM7VTbWAdSramY2qn7NMMKcbqE59DeED37XwXzp1vobeWwaqqyFScVeupvPQKQ8Y2JQCurX",
            "85Leh2zdVS9LmsfKeX2eCF2vUipQE1sDBjmeK9mGt5SuL2PCRc2LnfK2Sx9PEViePcCEzC4rLoPBZ5ppCC1KJFw6AQm88k9",
            "85mC2FTdm7jJkbPfDJBDm6GyCySmnYv25bBsBfMuqPYEdF3UYW4aiVLTr6uxefb9X6G6hvQMER1YYgdefXg94yji2i9GSQX",
            "84T9DabgfX4Zv1C39LrXhiMMb67dnx2Fc9QHYkBxApT2SCVcMxkQi5bhD7Bg2kCmWngJWRRT9oufd7c4Ninvf73fPUXngbK",
            "87P3yYhLMRYBuS2SxStAUXciFvZPFMP98epZMd6kKtmgJPJC3Tp3abc3EYMVie16gd8ym9ZXS7ZuAHFidB1JcPEQPMbrCTn",
            "87nzikWFtm77MABeGT5Jq2cVSBgxiQPfYjNuMrCGCUjtaQVG5S9EDneKRVV8UX3FP3KcoUufAUAJGV6tuHRe5i6L1mf5eiB",
            "86qhsoyU4HKYRp9RJBgSiYEVZn5VC2K9CR51CnJVYcoReYqnkVo8HaH46TiTm1q4Rj1dByLHQys5z2Jg6gfFmHw236ciWAr",
            "85WgHKVVS3HELDHDQXSj4HNCKnZpD4pvdifSCH2VBF1XBsfD6EuyGacUcppjHJqg7BQeQyK5tsWsJDCidCMWajQe2SzyMRG",
            "86ie7JPr2JggnaNq2c6SFS3YdZekJUKzeb2SJPqnmTtcXMhR3tffnr6hJdvGjy62WqZnjHHtEfdtzbkX79thkbUGSaB1DbF",
            "8Amh4tc6ZRjXtgZesbZYzYCU42NLyiMs3fmqjsgpQLnsWzGCwsr1tJn8HEmjHr6HaBcuTmyp4eE8pGgE8HizBYTGBpA8mBU",
            "84qhgYkXHgCTtRyoLLffKsLAZwQEFMCDSb6Z6KmYPSba7XNQKBv5w2x8p8k8Ds38XRJ1s7ESiV3M27t9XDkkjAUKNoDoAJx",
            "8C3xmX6YsF4KHKfREe1pDK9jMHBnQkKdFg8UA7ugbQrpG6MUsyXbbwf8FmZuNhLDysGaGxZJvwoMiBjqFbxrjJNXPMfLtZD",
            "8A12XhSntz49KJeZKgDxy4SysDnYLT5kqTpAeQaJ5ELTaSKSRnksSZQhtqCLsbebAuXDYcAE6JtzkDmV43FhDf92ShFiz8Y",
            "84WHPfv8kp1VFicx22RgY684j1ANMgYvnbrym85A88jLMMEijuaJgijPzaad6vX94WH6mGkHVBVJn4wXhzJERSJ6UttxNNn",
            "8BmnuYHrC4JDZTu7FmokXe3DvCze3gyveAz2pGdCKXqk9fPAD4rXg4QfrEuLyVAcXH6LAEVLhf322Z5y7zockVKyAyPuueo",
            "859Jd9xHeeDdUXRzHfFJw7JUPsAFL9WzjFVU4fEAjyxWg7C2KfP2jnNEVQLHQZR8ZHbAAcPWRaJ93QuD2pgD7CRbMyB3791",
            "86yj3AGpMVSUVzqAUEm9JJXzULWKoEGfqJ3W5e6KNZrYT1nZfaBGRK5a4RpyCyie95amyHCcG5ArEJxcqBfaDQzmKBEWQvY",
            "84fGzmb66f8i5BAnDE9WEAMXRX2sdq9PEJFn53YJj1WcbsS4hz5E8JjMpVvZpjryPvSgoJFQioiLDaKzyyZEFZwU9XzEdtK",
        ];
        public static string DepositAddress(int n) => DepositAddresses[n - 1];
        /// <summary>Paid-out orders leave out how much BTC they paid.</summary>
        public bool OmitPayout { get; set; }
        /// <summary>Paid-out orders say they paid this much BTC instead of what the deposit is worth (a short payout).</summary>
        public decimal? PaidOut { get; set; }
        public const decimal BtcPerXmr = 0.004m;
        /// <summary>The public price list's XMR to BTC rate; null serves a list without it.</summary>
        public decimal? PriceListRate { get; set; }
        /// <summary>Created orders state this share of the XMR asked as their deposit.</summary>
        public decimal DepositReplyShare { get; set; } = 1m;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var path = request.RequestUri!.AbsolutePath;
            var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
            JToken json;
            if (path == "/api/cryptocurrencies.xml")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<rates><item><from>BTC</from><to>XMR</to><in>1</in><out>250</out></item>" +
                                                (PriceListRate is { } rate ? $"<item><from>XMR</from><to>BTC</to><in>1</in><out>{rate.ToString(System.Globalization.CultureInfo.InvariantCulture)}</out></item>" : "") +
                                                "</rates>", Encoding.UTF8, "application/xml")
                };
            if (path == "/api/private/get-coin-network")
                json = query["coin"] == "xmr"
                    ? JObject.Parse("""{"deposit":[{"subName":"XMR"}],"withdraws":[{"subName":"XMR"}]}""")
                    : JObject.Parse("""{"deposit":[{"subName":"BTC"},{"subName":"LIGHTNING"}],"withdraws":[{"subName":"BTC"},{"subName":"LIGHTNING"}]}""");
            else if (path == "/api/private/exchange-coin" && MinimumError is { } min)
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(new JObject { ["message"] = min }.ToString()) };
            else if (path == "/api/private/exchange-coin")
            {
                var btc = decimal.Parse(query["amount"]!, System.Globalization.CultureInfo.InvariantCulture);
                var xmr = btc / BtcPerXmr;
                json = new JObject
                {
                    ["pair"] = "XMR_BTC",
                    ["amount"] = OmitEstimateXmr ? null : SwapEstimateFields ? btc : xmr,
                    ["receive"] = SwapEstimateFields ? (OmitEstimateXmr ? null : xmr) : btc,
                    ["exchangeRate"] = BtcPerXmr,
                    ["minAmount"] = 0.05m,
                    ["maxAmount"] = MaxXmr
                };
            }
            else if (path == "/api/private/create-transaction")
            {
                var body = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Created.Add(body);
                var deposit = body["depositAmount"]!.Value<decimal>();
                json = Order(Created.Count, deposit, FixedPayout ?? deposit * BtcPerXmr * (Created.Count <= ShortOrders ? PayoutShare : 1m), body["receiveAddress"]!.ToString());
                if (OmitReceiveAddress)
                    ((JObject)json["pairs"]!["receive"]!).Remove("address");
                if (BadDepositAddress is { } bad)
                    json["pairs"]!["deposit"]!["address"] = bad;
                if (OmitReceiveAmount)
                    ((JObject)json["pairs"]!["receive"]!["coin"]!).Remove("value");
                if (DepositReplyShare != 1m)
                    json["pairs"]!["deposit"]!["coin"]!["value"] = deposit * DepositReplyShare;
            }
            else if (path == "/api/private/get-transaction")
            {
                var n = int.Parse(query["id"]!.TrimStart('O'));
                var body = Created[n - 1];
                var deposit = body["depositAmount"]!.Value<decimal>();
                json = Order(n, deposit, deposit * BtcPerXmr, body["receiveAddress"]!.ToString());
                json["status"] = Status;
                if (OmitStatus)
                    ((JObject)json).Remove("status");
                else if (StatusOverride is { } bad)
                    json["status"] = bad;
                if (Status != PegasusStatus.New)
                    json["txId"] = "xmrdeposittx";
                if (Status == PegasusStatus.Success && !OmitPayout)
                    json["receiveTransaction"] = new JObject { ["txId"] = "btcpayouttx", ["amount"] = PaidOut ?? deposit * BtcPerXmr };
            }
            else
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"Not found"}""") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.ToString(), Encoding.UTF8, "application/json") };
        }

        static JObject Order(int n, decimal deposit, decimal receive, string receiveAddress) => new()
        {
            ["type"] = new JObject { ["typeSwap"] = 1 },
            ["orderNumber"] = "O" + n,
            ["status"] = PegasusStatus.New,
            ["pairs"] = new JObject
            {
                ["deposit"] = new JObject { ["coin"] = new JObject { ["name"] = "xmr", ["value"] = deposit.ToString(System.Globalization.CultureInfo.InvariantCulture), ["network"] = "XMR" }, ["address"] = DepositAddress(n), ["memo"] = null },
                ["receive"] = new JObject { ["coin"] = new JObject { ["name"] = "btc", ["value"] = receive, ["network"] = "BTC" }, ["address"] = receiveAddress }
            }
        };
    }

    static SwapToBtcPaymentMethodConfig Config() => new()
    {
        PegasusPublicKey = "pub",
        PegasusSecret = "secret",
        RefundMonero = XmrAddress
    };

    class FakePending : IPendingPayments
    {
        public List<(string Order, decimal Btc)> Added { get; } = new();
        public List<string?> Retired { get; } = new();
        /// <summary>This many calls fail (the database did not answer) before they succeed.</summary>
        public int Failures { get; set; }
        public int Calls { get; private set; }
        /// <summary>Whether settled BTC covering the order is on the invoice.</summary>
        public bool Paid { get; set; }
        public List<string> RetiredPaid { get; } = new();
        /// <summary>Pending payments made to count again after the BTC that retired them was demoted.</summary>
        public List<string> Reinstated { get; } = new();
        public List<decimal?> PayoutsAsked { get; } = new();
        readonly Dictionary<string, bool> _counting = new();
        /// <summary>A pending payment recorded before this test started (e.g. before a restart) that still counts.</summary>
        public void Counting(string orderNumber) => _counting[orderNumber] = true;
        /// <summary>A new pending payment cannot be recorded (the database refuses it) while this is set.</summary>
        public bool CannotRecord { get; set; }
        /// <summary>The <c>first</c> flag of each call that recorded a new pending payment.</summary>
        public List<bool> AddedFirst { get; } = new();
        public Task<bool> Sync(string invoiceId, PaymentMethodId pmi, string orderNumber, decimal btc, DateTimeOffset orderCreated, decimal? payoutBtc, bool first)
        {
            Calls++;
            if (Failures > 0 && Failures-- > 0)
                return Task.FromResult(false);
            var exists = _counting.TryGetValue(orderNumber, out var counting);
            if (CannotRecord && !exists && !Paid)
                return Task.FromResult(false);
            PayoutsAsked.Add(payoutBtc);
            if (Paid)
            {
                if (counting)
                    RetiredPaid.Add(orderNumber);
                _counting[orderNumber] = false;
            }
            else if (!exists)
            {
                Added.Add((orderNumber, btc));
                AddedFirst.Add(first);
                _counting[orderNumber] = true;
            }
            else if (!counting)
            {
                Reinstated.Add(orderNumber);
                _counting[orderNumber] = true;
            }
            return Task.FromResult(true);
        }
        public Task RetireCovered(string invoiceId, PaymentMethodId pmi, string reason) => Task.CompletedTask;
        public List<(string Order, DateTimeOffset Until, bool First)> Holds { get; } = new();
        public List<string> LegacyChecks { get; } = new();
        public async Task<LegacyPending> SyncExisting(string invoiceId, PaymentMethodId pmi, string orderNumber, decimal btc, DateTimeOffset orderCreated, decimal? payoutBtc)
        {
            LegacyChecks.Add(orderNumber);
            if (!_counting.ContainsKey(orderNumber))
                return LegacyPending.None;
            return await Sync(invoiceId, pmi, orderNumber, btc, orderCreated, payoutBtc, first: true) ? LegacyPending.Found : LegacyPending.Failed;
        }
        /// <summary>What a hold that does not fail answers: the invoice is open, or no longer waiting for payment.</summary>
        public HoldResult HoldAnswer { get; set; } = HoldResult.Held;
        public Task<HoldResult> Hold(string invoiceId, string orderNumber, DateTimeOffset until, bool first)
        {
            Calls++;
            if (Failures > 0 && Failures-- > 0)
                return Task.FromResult(HoldResult.Failed);
            Holds.Add((orderNumber, until, first));
            return Task.FromResult(HoldAnswer);
        }
        public Task<bool> Retire(string invoiceId, PaymentMethodId pmi, string? orderNumber, string reason)
        {
            Calls++;
            if (Failures > 0 && Failures-- > 0)
                return Task.FromResult(false);
            Retired.Add(orderNumber);
            return Task.FromResult(true);
        }
    }

    /// <summary>The market price tests use unless they say otherwise: above the fake exchange's own rate, so its estimate decides.</summary>
    const decimal Market = 0.005m;

    static (PegasusSwapService Service, FakePegasus Fake) Create(FakePegasus? fake = null, IPendingPayments? pending = null, decimal? market = Market,
        bool realMarket = false)
    {
        fake ??= new FakePegasus();
        var service = new PegasusSwapService(new PegasusClient(new HttpClient(fake)), null!, NullLogger<PegasusSwapService>.Instance, null, pending)
        {
            BaseUrl = new Uri("https://pegasus.example.com"),
            Restored = true,
            // Saving on the invoice succeeds unless a test says otherwise.
            WriteSwaps = (_, _, _) => Task.CompletedTask,
            MarketRate = realMarket ? null : (_, _) => Task.FromResult(market)
        };
        return (service, fake);
    }

    [Fact]
    public async Task AsksAtLeastWhatTheBtcIsWorthAtTheMarketWhenPegasusPromisesMore()
    {
        // The exchange says 1 XMR buys 0.004 BTC, but the market says 0.0035: its order would be generous, and it may then
        // pay at its real rate. The customer is asked for enough XMR at the market price less the margin.
        var pending = new FakePending();
        var (service, fake) = Create(pending: pending, market: 0.0035m);
        var status = await Ready(service, Config(), 0.01m);

        var floor = PegasusSwapService.MinimumDeposit(0.01m, 0.0035m);
        Assert.Equal(2.945509m, floor);
        Assert.Equal(PegasusState.Ready, status.State);
        Assert.Equal(floor, status.Payment!.Amount);
        Assert.Equal(floor, Assert.Single(fake.Created)["depositAmount"]!.Value<decimal>());

        // Once the XMR is in, the BTC the order promised is recorded as a pending payment (it never settles the invoice).
        fake.Status = PegasusStatus.Confirmation;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal(("O1", status.Payment.PendingBtc), Assert.Single(pending.Added));
        Assert.Empty(pending.Holds);
    }

    [Fact]
    public async Task KeepsTheEstimateWhenItAlreadyAsksMoreThanTheMarketFloor()
    {
        var (service, fake) = Create(market: 0.005m);
        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal(2.5m, status.Payment!.Amount);
        Assert.True(PegasusSwapService.MinimumDeposit(0.01m, 0.005m) < 2.5m);
        Assert.Equal(2.5m, Assert.Single(fake.Created)["depositAmount"]!.Value<decimal>());
    }

    [Fact]
    public async Task MakesNoOrderWithoutAMarketPrice()
    {
        var (service, fake) = Create(market: null);
        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal(PegasusState.Failed, status.State);
        Assert.Null(status.Payment);
        Assert.Empty(fake.Created);

        (service, fake) = Create(market: 0m);
        Assert.Equal(PegasusState.Failed, (await Ready(service, Config(), 0.01m)).State);
        Assert.Empty(fake.Created);
    }

    [Fact]
    public async Task NeverShowsAnOrderThatAsksLessXmrThanTheMarketFloor()
    {
        // The exchange answers with a smaller deposit than was asked: the customer would send too little.
        var (service, fake) = Create(new FakePegasus { DepositReplyShare = 0.9m }, market: 0.0035m);
        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal(PegasusState.Failed, status.State);
        Assert.Null(status.Payment);
        Assert.Single(fake.Created);
    }

    [Fact]
    public async Task UsesPegasusSwapsPublicPriceListWhenTheInvoiceHasNoXmrRate()
    {
        // No market price is injected: the service reads the invoice (none here) and the exchange's public price list.
        var (service, fake) = Create(new FakePegasus { PriceListRate = 0.0035m }, realMarket: true);
        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal(PegasusSwapService.MinimumDeposit(0.01m, 0.0035m), status.Payment!.Amount);
        Assert.Contains(fake.Requests, r => r.RequestUri!.AbsolutePath == "/api/cryptocurrencies.xml");
        Assert.DoesNotContain(fake.Requests, r => r.RequestUri!.AbsolutePath == "/api/cryptocurrencies.xml" && r.Headers.Contains("x-api-public-key"));

        // A list without the pair, and no invoice rate: no order.
        (service, fake) = Create(new FakePegasus(), realMarket: true);
        Assert.Equal(PegasusState.Failed, (await Ready(service, Config(), 0.01m)).State);
        Assert.Empty(fake.Created);
    }

    [Fact]
    public void ReadsTheXmrRateFromThePriceList()
    {
        const string list = "<rates><item><from>BTC</from><to>XMR</to><in>1</in><out>250</out></item>" +
                            "<item><from>XMR</from><to>BTC</to><in>2</in><out>0.008</out></item></rates>";
        Assert.Equal(0.004m, PegasusClient.ParseRate(list, "xmr", "btc"));
        Assert.Equal(250m, PegasusClient.ParseRate(list, "btc", "xmr"));
        Assert.Null(PegasusClient.ParseRate(list, "xmr", "eth"));
        // Two answers for one pair, a zero, garbage, or a document type: no rate.
        Assert.Null(PegasusClient.ParseRate(list.Replace("</rates>", "<item><from>XMR</from><to>BTC</to><in>1</in><out>0.005</out></item></rates>"), "xmr", "btc"));
        Assert.Null(PegasusClient.ParseRate("<rates><item><from>XMR</from><to>BTC</to><in>0</in><out>1</out></item></rates>", "xmr", "btc"));
        Assert.Null(PegasusClient.ParseRate("<rates><item><from>XMR</from><to>BTC</to><in>1</in><out>abc</out></item></rates>", "xmr", "btc"));
        Assert.Null(PegasusClient.ParseRate("not xml", "xmr", "btc"));
        Assert.Null(PegasusClient.ParseRate("<!DOCTYPE rates [<!ENTITY x \"1\">]><rates><item><from>XMR</from><to>BTC</to><in>1</in><out>&x;</out></item></rates>", "xmr", "btc"));
    }

    async Task<PegasusSwapStatus> Ready(PegasusSwapService service, SwapToBtcPaymentMethodConfig config, decimal btcDue, string invoiceId = "inv1")
    {
        var status = service.Get(config, "store1", Monero.PaymentMethodId, invoiceId, BtcAddress, btcDue);
        await service.Pending(invoiceId);
        return status.State == PegasusState.Preparing ? service.Get(config, "store1", Monero.PaymentMethodId, invoiceId, BtcAddress, btcDue) : status;
    }

    /// <summary>An order saved by 0.13.3 or earlier with its pending payment recorded and counting, as found after the update.</summary>
    static (PegasusSwapService Service, FakePegasus Fake, FakePending Pending) Legacy(int status, string? payoutBtc = null, int hoursOld = 0)
    {
        var pending = new FakePending();
        pending.Counting("O1");
        var (service, fake) = Create(pending: pending);
        service.Restore("inv1", "store1", Monero.PaymentMethodId, Config(),
        [
            new PersistedPegasusSwap { OrderNumber = "O1", Address = FakePegasus.DepositAddress(1), Amount = "2.5", TargetSats = 1_000_000,
                ReceiveBtc = "0.01", DueSats = 1_000_000, Status = status, Created = DateTimeOffset.UtcNow.AddHours(-hoursOld),
                PendingAdded = true, PayoutBtc = payoutBtc }
        ]);
        fake.Created.Add(new JObject { ["depositAmount"] = 2.5m, ["receiveAddress"] = BtcAddress });
        fake.Status = status;
        return (service, fake, pending);
    }

    [Fact]
    public void KeepsOnlyAWaitingInvoiceOpenAndNeverShortensItsMonitoring()
    {
        var now = DateTimeOffset.UtcNow;
        BTCPayServer.Services.Invoices.InvoiceEntity Invoice(BTCPayServer.Client.Models.InvoiceStatus status, int expiresIn, int monitoredFor) => new()
        {
            Status = status,
            ExpirationTime = now.AddMinutes(expiresIn),
            MonitoringExpiration = now.AddMinutes(monitoredFor)
        };

        // Waiting, expiring in 10 minutes, monitored for 14 days: open for another hour, monitoring untouched.
        var invoice = Invoice(BTCPayServer.Client.Models.InvoiceStatus.New, 10, 14 * 24 * 60);
        Assert.True(PendingPayments.KeepOpen(invoice, now.AddHours(1)));
        Assert.Equal(now.AddHours(1), invoice.ExpirationTime);
        Assert.Equal(now.AddMinutes(14 * 24 * 60), invoice.MonitoringExpiration);

        // Monitoring that would end too soon moves to an hour after the hold.
        invoice = Invoice(BTCPayServer.Client.Models.InvoiceStatus.New, 10, 20);
        Assert.True(PendingPayments.KeepOpen(invoice, now.AddHours(1)));
        Assert.Equal(now.AddHours(2), invoice.MonitoringExpiration);

        // Already open longer: never shortened.
        invoice = Invoice(BTCPayServer.Client.Models.InvoiceStatus.New, 90, 14 * 24 * 60);
        Assert.False(PendingPayments.KeepOpen(invoice, now.AddHours(1)));
        Assert.Equal(now.AddMinutes(90), invoice.ExpirationTime);

        // Paid, settled, expired or invalid: left alone.
        foreach (var status in new[] { BTCPayServer.Client.Models.InvoiceStatus.Processing, BTCPayServer.Client.Models.InvoiceStatus.Settled,
                     BTCPayServer.Client.Models.InvoiceStatus.Expired, BTCPayServer.Client.Models.InvoiceStatus.Invalid })
        {
            invoice = Invoice(status, -5, 14 * 24 * 60);
            Assert.False(PendingPayments.KeepOpen(invoice, now.AddHours(1)));
            Assert.Equal(now.AddMinutes(-5), invoice.ExpirationTime);
        }
    }

    [Fact]
    public async Task AResumedOverdueOrderIsFollowedPastTwelveHoursWithoutTheCheckout()
    {
        var pending = new FakePending();
        var (service, fake) = Create(pending: pending);
        // Search terms save, so nothing but the order itself keeps the invoice followed.
        service.WriteSearchTerms = (_, _) => Task.CompletedTask;
        await Ready(service, Config(), 0.01m);
        var start = DateTimeOffset.UtcNow;
        // Overdue first (its retirement flag is set, though nothing was recorded), then the XMR comes late.
        fake.Status = PegasusStatus.Overdue;
        service.Now = () => start.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        fake.Status = PegasusStatus.Exchanging;
        // Nobody opens the checkout again: only the tracker follows it, every 20 minutes for 23 hours.
        for (var minutes = 2; minutes <= 23 * 60; minutes += 20)
        {
            var at = start.AddMinutes(minutes);
            service.Now = () => at;
            await service.FollowAll(CancellationToken.None);
        }
        // Recorded once, then kept in line well past the 12 hours after which idle invoices are forgotten.
        Assert.Equal("O1", Assert.Single(pending.Added).Order);
        Assert.Empty(pending.Holds);
        Assert.True(pending.PayoutsAsked.Count > 60);
        // A day after the order was made, without a payout: its pending payment stops counting.
        var retired = pending.Retired.Count;
        service.Now = () => start.AddHours(25);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal(retired + 1, pending.Retired.Count);
        Assert.Equal("O1", pending.Retired[^1]);
    }

    /// <summary>A pending payment an earlier version wrote, then crashed before saving that the order had one.</summary>
    static (PegasusSwapService Service, FakePegasus Fake, FakePending Pending) Unflagged(int status, string? payoutBtc)
    {
        var pending = new FakePending();
        pending.Counting("O1");
        var (service, fake) = Create(pending: pending);
        service.Restore("inv1", "store1", Monero.PaymentMethodId, Config(),
        [
            new PersistedPegasusSwap { OrderNumber = "O1", Address = FakePegasus.DepositAddress(1), Amount = "2.5", TargetSats = 1_000_000,
                ReceiveBtc = "0.01", DueSats = 1_000_000, Status = status, Created = DateTimeOffset.UtcNow.AddHours(-1),
                PendingAdded = false, PayoutBtc = payoutBtc }
        ]);
        fake.Created.Add(new JObject { ["depositAmount"] = 2.5m, ["receiveAddress"] = BtcAddress });
        fake.Status = status;
        return (service, fake, pending);
    }

    [Fact]
    public async Task AnEarlierVersionsUnflaggedPendingPaymentOfAPaidOutOrderIsRetiredOnceTheBtcSettles()
    {
        var (service, _, pending) = Unflagged(PegasusStatus.Success, "0.01");
        pending.Paid = true;
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.RetiredPaid));
        Assert.Empty(pending.Added);
    }

    [Fact]
    public async Task AnEarlierVersionsUnflaggedPendingPaymentOfASwappingOrderIsWatchedUntilTheBtcSettles()
    {
        var (service, fake, pending) = Unflagged(PegasusStatus.Exchanging, null);
        await service.FollowAll(CancellationToken.None);
        // A swapping order is synced directly, which finds the one already there instead of recording another.
        Assert.Empty(pending.LegacyChecks);
        Assert.Empty(pending.Added);
        Assert.Empty(pending.RetiredPaid);

        // Paid out and settled: retired by the watch, as any recorded pending payment.
        fake.Status = PegasusStatus.Success;
        pending.Paid = true;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(3);
        await service.FollowAll(CancellationToken.None);
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(5);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.RetiredPaid));
        Assert.Empty(pending.LegacyChecks);
        Assert.Empty(pending.Added);
    }

    [Fact]
    public async Task ASavedOrderWithoutAnEarlierPendingPaymentIsCheckedOnceAndNeverGetsOne()
    {
        List<PersistedPegasusSwap>? saved = null;
        var pending = new FakePending();
        var (service, fake) = Create(pending: pending);
        service.WriteSwaps = (_, _, swaps) =>
        {
            saved = swaps;
            return Task.CompletedTask;
        };
        service.Restore("inv1", "store1", Monero.PaymentMethodId, Config(),
        [
            new PersistedPegasusSwap { OrderNumber = "O1", Address = FakePegasus.DepositAddress(1), Amount = "2.5", TargetSats = 1_000_000,
                ReceiveBtc = "0.01", DueSats = 1_000_000, Status = PegasusStatus.Success, Created = DateTimeOffset.UtcNow.AddHours(-1), PayoutBtc = "0.01" }
        ]);
        fake.Created.Add(new JObject { ["depositAmount"] = 2.5m, ["receiveAddress"] = BtcAddress });
        fake.Status = PegasusStatus.Success;
        await service.FollowAll(CancellationToken.None);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.LegacyChecks));
        Assert.Empty(pending.Added);
        Assert.True(Assert.Single(saved!).PendingChecked);

        // Orders this version makes never need the check.
        var (fresh, freshFake) = Create(pending: pending);
        await Ready(fresh, Config(), 0.01m, "inv2");
        freshFake.Status = PegasusStatus.Success;
        fresh.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await fresh.FollowAll(CancellationToken.None);
        Assert.Single(pending.LegacyChecks);
    }

    [Fact]
    public void SignsTheEndpointNameWithTheSecret()
    {
        Assert.Equal("9cd7814d023bb144573c4ed52a8ab388ff898a614eaf4a9a5c14d7b3bb7f1b7a0fc39a02306624f9786200d2fb2a49f5fe91b0067de98d6e302ceba8b5710206",
            PegasusClient.Sign("get-transaction", "secret"));
    }

    [Fact]
    public void MoneroIsItsOwnPaymentMethod()
    {
        Assert.Equal("PEGASUS_MONERO", Monero.PaymentMethodId.ToString());
        Assert.Contains(Monero, SwapSourceChain.PaymentMethods);
        Assert.DoesNotContain(Monero, SwapSourceChain.ExchangeOptions);
        Assert.Equal(Monero, SwapSourceChain.Find(new PaymentMethodId("PEGASUS_MONERO")));
    }

    [Fact]
    public async Task ShowsTheDepositOfAFixedRateSwapToTheInvoiceAddress()
    {
        var (service, fake) = Create();
        var status = await Ready(service, Config(), 0.01m);

        Assert.Equal(PegasusState.Ready, status.State);
        Assert.Equal(FakePegasus.DepositAddress(1), status.Payment!.Address);
        Assert.Equal(2.5m, status.Payment.Amount);
        Assert.Equal("O1", status.Payment.OrderNumber);

        var created = Assert.Single(fake.Created);
        Assert.Equal("xmr", created["depositCoin"]!.ToString());
        Assert.Equal("XMR", created["depositNetwork"]!.ToString());
        Assert.Equal("btc", created["receiveCoin"]!.ToString());
        Assert.Equal("BTC", created["receiveNetwork"]!.ToString());
        Assert.Equal(BtcAddress, created["receiveAddress"]!.ToString());
        Assert.Equal(XmrAddress, created["refundAddress"]!.ToString());
        Assert.Equal(1, created["typeSwap"]!.Value<int>());
        Assert.Equal(2.5m, created["depositAmount"]!.Value<decimal>());

        // Every request is signed with the endpoint's name.
        var request = fake.Requests.Last();
        Assert.Equal("pub", request.Headers.GetValues("x-api-public-key").Single());
        Assert.Equal("create-transaction", request.Headers.GetValues("x-api-payload").Single());
        Assert.Equal(PegasusClient.Sign("create-transaction", "secret"), request.Headers.GetValues("x-api-signature").Single());

        // The same invoice and amount keep the same order.
        Assert.Equal("O1", service.Get(Config(), "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.01m).Payment!.OrderNumber);
        Assert.Single(fake.Created);
    }

    [Fact]
    public async Task ReadsTheXmrAmountWhicheverFieldCarriesIt()
    {
        var (service, _) = Create(new FakePegasus { SwapEstimateFields = true });
        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal(2.5m, status.Payment!.Amount);

        Assert.Equal(2.5m, PegasusSwapService.DepositFromEstimate(new PegasusEstimate(2.5m, 0.01m, null, null, null), 0.01m));
        Assert.Equal(2.5m, PegasusSwapService.DepositFromEstimate(new PegasusEstimate(0.01m, 2.5m, null, null, null), 0.01m));
        Assert.Null(PegasusSwapService.DepositFromEstimate(new PegasusEstimate(2.5m, 3m, null, null, null), 0.01m));
    }

    [Fact]
    public async Task AsksForMoreXmrWhenTheOrderWouldPayLessThanDue()
    {
        var (service, fake) = Create(new FakePegasus { PayoutShare = 0.99m });
        var status = await Ready(service, Config(), 0.01m);

        Assert.Equal(2, fake.Created.Count);
        Assert.Equal("O2", status.Payment!.OrderNumber);
        Assert.True(status.Payment.Amount > 2.5m * 1.01m);
    }

    [Fact]
    public async Task NeverShowsAnOrderThatStaysShort()
    {
        var (service, fake) = Create(new FakePegasus { FixedPayout = 0.0099m });
        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal(PegasusState.Failed, status.State);
        Assert.Equal(3, fake.Created.Count);
    }

    [Fact]
    public async Task FollowsTheOrderUntilItIsReceived()
    {
        var (service, fake) = Create();
        await Ready(service, Config(), 0.01m);

        fake.Status = PegasusStatus.Exchanging;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        var status = service.Get(Config(), "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.01m);
        Assert.Equal(PegasusState.Received, status.State);
        Assert.Contains(fake.Requests, r => r.RequestUri!.AbsolutePath == "/api/private/get-transaction" && r.RequestUri.Query.Contains("id=O1"));

        // Even if the amount due changes meanwhile (a partial payment landed), the swap on its way stays on screen.
        Assert.Equal("O1", service.Get(Config(), "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.005m).Payment!.OrderNumber);
    }

    [Fact]
    public async Task AReceivedDepositIsRecordedAsAPendingPaymentAsSoonAsTheExchangeHasTheXmr()
    {
        var pending = new FakePending();
        var (service, fake) = Create(pending: pending);
        var ready = await Ready(service, Config(), 0.01m);
        var start = DateTimeOffset.UtcNow;

        // Waiting for the XMR: nothing recorded.
        service.Now = () => start.AddSeconds(30);
        await service.FollowAll(CancellationToken.None);
        Assert.Empty(pending.Added);

        // The exchange has the XMR: the BTC the order promised is recorded at once (the invoice shows as Processing), and
        // logged once. It never settles the invoice: only the real BTC, with its confirmations, does.
        fake.Status = PegasusStatus.Confirmation;
        service.Now = () => start.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal(("O1", ready.Payment!.PendingBtc), Assert.Single(pending.Added));
        Assert.True(Assert.Single(pending.AddedFirst));
        Assert.Empty(pending.Holds);

        // Still swapping: kept in line with the BTC on the invoice, never recorded twice, never held.
        foreach (var (status, minutes) in new[] { (PegasusStatus.Exchanging, 3), (PegasusStatus.Sending, 40), (PegasusStatus.Sending, 90) })
        {
            fake.Status = status;
            service.Now = () => start.AddMinutes(minutes);
            await service.FollowAll(CancellationToken.None);
        }
        Assert.Single(pending.Added);
        Assert.Empty(pending.Holds);
        Assert.True(pending.PayoutsAsked.Count > 1);

        // Refunded: it stops counting.
        fake.Status = PegasusStatus.Refund;
        service.Now = () => start.AddMinutes(100);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Retired));
        Assert.Single(pending.Added);
    }

    [Fact]
    public async Task WhileThePendingPaymentCannotBeRecordedTheInvoiceIsKeptOpen()
    {
        var pending = new FakePending { CannotRecord = true };
        var (service, fake) = Create(pending: pending);
        await Ready(service, Config(), 0.01m);
        var start = DateTimeOffset.UtcNow;

        fake.Status = PegasusStatus.Confirmation;
        service.Now = () => start.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        // Kept open for an hour meanwhile, so the invoice does not expire while recording is retried.
        var (order, until, first) = Assert.Single(pending.Holds);
        Assert.Equal(("O1", start.AddMinutes(61), true), (order, until, first));
        Assert.Empty(pending.Added);

        // Still swapping a few minutes later: nothing more.
        fake.Status = PegasusStatus.Exchanging;
        service.Now = () => start.AddMinutes(3);
        await service.FollowAll(CancellationToken.None);
        Assert.Single(pending.Holds);

        // Half an hour before the hold runs out, it is renewed (without logging again).
        service.Now = () => start.AddMinutes(40);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal(2, pending.Holds.Count);
        Assert.Equal((start.AddMinutes(100), false), (pending.Holds[1].Until, pending.Holds[1].First));

        // Recording works again: the pending payment is recorded, and the hold is no longer renewed.
        pending.CannotRecord = false;
        service.Now = () => start.AddMinutes(45);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Added).Order);
        service.Now = () => start.AddMinutes(80);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal(2, pending.Holds.Count);
        Assert.Single(pending.Added);
    }

    [Fact]
    public async Task AHeldOrderThatIsRefundedIsNoLongerHeld()
    {
        var pending = new FakePending { CannotRecord = true };
        var (service, fake) = Create(pending: pending);
        await Ready(service, Config(), 0.01m);
        var start = DateTimeOffset.UtcNow;
        fake.Status = PegasusStatus.Exchanging;
        service.Now = () => start.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Single(pending.Holds);
        // Refunded: no more holding; the invoice expires when the last hold runs out.
        fake.Status = PegasusStatus.Refund;
        service.Now = () => start.AddMinutes(40);
        await service.FollowAll(CancellationToken.None);
        service.Now = () => start.AddMinutes(90);
        await service.FollowAll(CancellationToken.None);
        Assert.Single(pending.Holds);
        Assert.Empty(pending.Added);
    }

    [Fact]
    public async Task AShortPayoutRetiresThePendingPaymentOnceWhatWasPaidOutSettles()
    {
        // The exchange promised more BTC than it pays out, and says how much it paid. That amount, once settled, retires the
        // pending payment, which leaves the invoice short (BTCPay then waits for the rest) instead of settled.
        var pending = new FakePending();
        var (service, fake) = Create(new FakePegasus { PaidOut = 0.009m }, pending);
        var ready = await Ready(service, Config(), 0.01m);
        var start = DateTimeOffset.UtcNow;
        foreach (var (status, minutes) in new[] { (PegasusStatus.Confirmation, 1), (PegasusStatus.Exchanging, 2), (PegasusStatus.Sending, 3), (PegasusStatus.Success, 4) })
        {
            fake.Status = status;
            service.Now = () => start.AddMinutes(minutes);
            await service.FollowAll(CancellationToken.None);
        }
        Assert.Equal(("O1", ready.Payment!.PendingBtc), Assert.Single(pending.Added));
        Assert.True(ready.Payment.PendingBtc > 0.009m);
        Assert.Equal(0.009m, pending.PayoutsAsked[^1]);
        Assert.Empty(pending.RetiredPaid);

        // The 0.009 BTC settles.
        pending.Paid = true;
        service.Now = () => start.AddMinutes(30);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.RetiredPaid));
        Assert.Empty(pending.Holds);
    }

    [Fact]
    public async Task AnInvoiceNoLongerWaitingForPaymentIsNotHeld()
    {
        var pending = new FakePending { HoldAnswer = HoldResult.NotOpen, CannotRecord = true };
        var (service, fake) = Create(pending: pending);
        await Ready(service, Config(), 0.01m);
        fake.Status = PegasusStatus.Exchanging;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(50);
        await service.FollowAll(CancellationToken.None);
        // Asked once, then never again.
        Assert.Single(pending.Holds);
        Assert.Empty(pending.Added);
    }

    [Fact]
    public async Task TheHoldIsKeptAcrossARestart()
    {
        List<PersistedPegasusSwap>? saved = null;
        var pending = new FakePending { CannotRecord = true };
        var (service, fake) = Create(pending: pending);
        service.WriteSwaps = (_, _, swaps) =>
        {
            saved = swaps;
            return Task.CompletedTask;
        };
        await Ready(service, Config(), 0.01m);
        var start = DateTimeOffset.UtcNow;
        fake.Status = PegasusStatus.Exchanging;
        service.Now = () => start.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        var until = Assert.Single(pending.Holds).Until;
        Assert.Equal(until.ToUnixTimeSeconds(), Assert.Single(saved!).HeldUntil);

        // After a restart: not asked again until the hold is about to run out, and then without logging again.
        var restartedPending = new FakePending { CannotRecord = true };
        var (restarted, restartedFake) = Create(pending: restartedPending);
        restarted.Restore("inv1", "store1", Monero.PaymentMethodId, Config(), saved!);
        restartedFake.Created.Add(new JObject { ["depositAmount"] = 2.5m, ["receiveAddress"] = BtcAddress });
        restartedFake.Status = PegasusStatus.Exchanging;
        restarted.Now = () => start.AddMinutes(5);
        await restarted.FollowAll(CancellationToken.None);
        Assert.Empty(restartedPending.Holds);
        restarted.Now = () => start.AddMinutes(45);
        await restarted.FollowAll(CancellationToken.None);
        Assert.False(Assert.Single(restartedPending.Holds).First);
    }

    [Fact]
    public async Task ARecordedPendingPaymentIsNotRecordedAgainAfterARestart()
    {
        List<PersistedPegasusSwap>? saved = null;
        var pending = new FakePending();
        var (service, fake) = Create(pending: pending);
        service.WriteSwaps = (_, _, swaps) =>
        {
            saved = swaps;
            return Task.CompletedTask;
        };
        await Ready(service, Config(), 0.01m);
        var start = DateTimeOffset.UtcNow;
        fake.Status = PegasusStatus.Exchanging;
        service.Now = () => start.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Single(pending.Added);
        Assert.True(Assert.Single(saved!).PendingAdded);

        // After a restart the invoice still has it: it is kept in line (without logging again), not recorded a second time.
        var restartedPending = new FakePending();
        restartedPending.Counting("O1");
        var (restarted, restartedFake) = Create(pending: restartedPending);
        restarted.Restore("inv1", "store1", Monero.PaymentMethodId, Config(), saved!);
        restartedFake.Created.Add(new JObject { ["depositAmount"] = 2.5m, ["receiveAddress"] = BtcAddress });
        restartedFake.Status = PegasusStatus.Exchanging;
        restarted.Now = () => start.AddMinutes(5);
        await restarted.FollowAll(CancellationToken.None);
        Assert.Empty(restartedPending.Added);
        Assert.Empty(restartedPending.Holds);
        Assert.NotEmpty(restartedPending.PayoutsAsked);
    }

    [Fact]
    public async Task TheHoldNeverOutlastsTheOrdersFollowTime()
    {
        var pending = new FakePending { CannotRecord = true };
        var (service, fake) = Create(pending: pending);
        await Ready(service, Config(), 0.01m);
        var start = DateTimeOffset.UtcNow;
        fake.Status = PegasusStatus.Stuck;
        service.Now = () => start.AddHours(23.5);
        await service.FollowAll(CancellationToken.None);
        // Held only until the order's 24 hours are over (it was made just before start).
        Assert.True(Assert.Single(pending.Holds).Until <= start.AddHours(24));
        service.Now = () => start.AddHours(25);
        await service.FollowAll(CancellationToken.None);
        Assert.Single(pending.Holds);
    }

    [Fact]
    public async Task TheCheckoutReusesTheEstimateFromInvoiceCreation()
    {
        var (service, fake) = Create();
        Assert.Null(await service.Unavailable("store1", Config(), 0.01m, CancellationToken.None));
        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal(PegasusState.Ready, status.State);
        Assert.Single(fake.Requests, r => r.RequestUri!.AbsolutePath == "/api/private/exchange-coin");

        // Used once: a later order for the same amount asks again.
        Assert.Equal("O1", status.Payment!.OrderNumber);
        await Ready(service, Config(), 0.01m, "inv2");
        Assert.Equal(2, fake.Requests.Count(r => r.RequestUri!.AbsolutePath == "/api/private/exchange-coin"));
    }

    [Fact]
    public void ShowsXmrWithAllTwelveDecimals()
    {
        Assert.Equal("0.018727000000", MoneroCheckoutModelExtension.Xmr(0.018727m));
        Assert.Equal("0.000000000001", MoneroCheckoutModelExtension.Xmr(0.0000000000001m));
    }

    [Fact]
    public async Task AWaitingOrderStaysWhenOnlyTheBufferChanges()
    {
        var (service, fake) = Create();
        var first = await Ready(service, Config(), 0.01m);
        var changed = Config();
        changed.BufferPercent += 1m;
        var status = service.Get(changed, "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.01m);
        await service.Pending("inv1");
        Assert.Equal(first.Payment!.OrderNumber, status.Payment!.OrderNumber);
        Assert.Single(fake.Created);
    }

    [Fact]
    public async Task UnreadableSavedOrdersHoldBackOnlyTheirInvoice()
    {
        var (service, fake) = Create();
        Assert.ThrowsAny<Exception>(() => service.Restore("bad", "store1", Monero.PaymentMethodId, Config(),
            new[] { new PersistedPegasusSwap { OrderNumber = "OX", Address = "8x", Amount = "not a number" } }));
        Assert.Equal(PegasusState.Preparing, (await Ready(service, Config(), 0.01m, "bad")).State);
        Assert.Empty(fake.Created);
        Assert.Equal(PegasusState.Ready, (await Ready(service, Config(), 0.01m, "good")).State);
        Assert.Single(fake.Created);
    }

    [Fact]
    public async Task AnOrderWithAnUnknownStatusStaysOnScreen()
    {
        var (service, fake) = Create();
        await Ready(service, Config(), 0.01m);
        fake.Status = 99;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        // Never a second deposit address while the first may have been paid, even for another amount due, and never
        // "received" either: nothing holds the invoice for a status this code does not know.
        var shown = service.Get(Config(), "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.005m);
        Assert.Equal("O1", shown.Payment!.OrderNumber);
        Assert.Equal(PegasusState.Failed, shown.State);
        Assert.Contains("O1", shown.Error);
        await service.Pending("inv1");
        Assert.Single(fake.Created);
    }

    [Fact]
    public async Task AMissingOrUnreadableStatusKeepsTheLastOne()
    {
        var pending = new FakePending();
        var (service, fake) = Create(pending: pending);
        await Ready(service, Config(), 0.01m);
        fake.Status = PegasusStatus.Exchanging;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Single(pending.Added);
        foreach (var bad in new Action[] { () => fake.OmitStatus = true, () => { fake.OmitStatus = false; fake.StatusOverride = "soon"; } })
        {
            bad();
            service.Now = () => DateTimeOffset.UtcNow.AddMinutes(2);
            await service.FollowAll(CancellationToken.None);
            var status = service.Get(Config(), "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.005m);
            Assert.Equal("O1", status.Payment!.OrderNumber);
            Assert.Equal(PegasusStatus.Exchanging, status.Payment.Status);
            await service.Pending("inv1");
            Assert.Single(fake.Created);
            Assert.Empty(pending.Retired);
        }
        Assert.Null(PegasusClient.Transaction(JObject.Parse("{\"orderNumber\":\"O1\"}")).Status);
    }

    [Fact]
    public void OnlyBtcCoveringThePendingPaymentRetiresIt()
    {
        var since = DateTimeOffset.UtcNow;
        // Dust, or BTC from before the order, is not this order's payout.
        Assert.False(PendingPayments.Covers(new[] { (since.AddMinutes(1), 0.00001m), (since.AddMinutes(-1), 0.01m) }, since, 0.005m));
        Assert.True(PendingPayments.Covers(new[] { (since.AddMinutes(1), 0.002m), (since.AddMinutes(2), 0.003m) }, since, 0.005m));
        Assert.True(PendingPayments.Covers(new[] { (since, 0.005m) }, since, 0.005m));
    }

    [Fact]
    public async Task AnOrderThatDoesNotConfirmTheBtcAddressIsNotShown()
    {
        var (service, _) = Create(new FakePegasus { OmitReceiveAddress = true });
        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal(PegasusState.Failed, status.State);
        Assert.Null(status.Payment);
    }

    [Fact]
    public async Task AnOrderThatDoesNotStateItsBtcAmountIsNotShown()
    {
        var (service, _) = Create(new FakePegasus { OmitReceiveAmount = true });
        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal(PegasusState.Failed, status.State);
        Assert.Null(status.Payment);
    }

    [Fact]
    public async Task NoOrderIsMadeBeforeSavedOrdersAreRestored()
    {
        var (service, fake) = Create();
        service.Restored = false;
        Assert.Equal(PegasusState.Preparing, service.Get(Config(), "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.01m).State);
        await service.Pending("inv1");
        Assert.Empty(fake.Created);

        service.Restored = true;
        Assert.Equal(PegasusState.Ready, (await Ready(service, Config(), 0.01m)).State);
    }

    [Fact]
    public async Task AFailedHoldIsTriedAgain()
    {
        // Recording fails (that round's hold too): the invoice is held on the next round, then left alone.
        var pending = new FakePending { Failures = 2, CannotRecord = true };
        var (service, fake) = Create(pending: pending);
        await Ready(service, Config(), 0.01m);

        fake.Status = PegasusStatus.Confirmation;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Empty(pending.Holds);
        // The status no longer changes, yet the next rounds try again until it is done, and then stop.
        await service.FollowAll(CancellationToken.None);
        await service.FollowAll(CancellationToken.None);
        await service.FollowAll(CancellationToken.None);
        Assert.True(Assert.Single(pending.Holds).First);
        Assert.Empty(pending.Added);
    }

    [Fact]
    public async Task AFailedRecordingIsTriedAgain()
    {
        var pending = new FakePending { Failures = 2 };
        var (service, fake) = Create(pending: pending);
        await Ready(service, Config(), 0.01m);

        fake.Status = PegasusStatus.Confirmation;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        // The first round's recording and hold both fail; the next round records it, and nothing more is needed.
        await service.FollowAll(CancellationToken.None);
        Assert.Empty(pending.Added);
        Assert.Empty(pending.Holds);
        await service.FollowAll(CancellationToken.None);
        await service.FollowAll(CancellationToken.None);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Added).Order);
        Assert.True(Assert.Single(pending.AddedFirst));
        Assert.Empty(pending.Holds);
        Assert.Equal(3, pending.Calls);
    }

    [Theory]
    [InlineData(PegasusStatus.Success)]
    [InlineData(PegasusStatus.Refund)]
    [InlineData(PegasusStatus.Overdue)]
    public async Task NoPendingPaymentIsRecordedForAnOrderThatIsNotSwapping(int status)
    {
        // Paid out before it was ever seen swapping: the BTC itself shows the invoice as Processing. Refunded or overdue:
        // nothing will pay out.
        var pending = new FakePending();
        var (service, fake) = Create(pending: pending);
        await Ready(service, Config(), 0.01m);
        fake.Status = status;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(5);
        await service.FollowAll(CancellationToken.None);
        Assert.Empty(pending.Added);
        Assert.Empty(pending.Holds);
    }

    [Fact]
    public async Task AResumedOrderStillRetiresItsPendingPayment()
    {
        var pending = new FakePending();
        var (service, _) = Create(pending: pending);
        // Saved after the exchange refunded it, before its pending payment could be retired.
        service.Restore("inv9", "store1", Monero.PaymentMethodId, Config(),
        [
            new PersistedPegasusSwap { OrderNumber = "O1", Address = "8saved", Amount = "1.5", TargetSats = 1_000_000, Status = PegasusStatus.Refund,
                Created = DateTimeOffset.UtcNow, PendingAdded = true }
        ]);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Retired));
        Assert.Empty(pending.Added);
        await service.FollowAll(CancellationToken.None);
        Assert.Single(pending.Retired);
    }

    [Theory]
    [InlineData(PegasusStatus.Refund, 0)]
    [InlineData(PegasusStatus.Overdue, 0)]
    [InlineData(PegasusStatus.Exchanging, 25)] // had the XMR, never paid out within the day
    public async Task AnAbandonedOrderRetiresItsPendingPaymentEvenIfTheFlagWasNotSaved(int status, int hoursOld)
    {
        var pending = new FakePending();
        var (service, _) = Create(pending: pending);
        // The pending payment was written, then BTCPay stopped before the order's PendingAdded flag was saved.
        service.Restore("inv9", "store1", Monero.PaymentMethodId, Config(),
        [
            new PersistedPegasusSwap { OrderNumber = "O1", Address = "8saved", Amount = "1.5", TargetSats = 1_000_000, Status = status,
                Created = DateTimeOffset.UtcNow.AddHours(-hoursOld), PendingAdded = false }
        ]);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Retired));
        Assert.Empty(pending.Added);
        // Retired once, then left alone.
        await service.FollowAll(CancellationToken.None);
        Assert.Single(pending.Retired);
    }

    [Fact]
    public async Task ANewOrderIsShownOnlyOnceItIsSaved()
    {
        var (service, fake) = Create();
        var saves = 0;
        var failures = 2;
        List<PersistedPegasusSwap>? written = null;
        service.WriteSwaps = (_, _, swaps) =>
        {
            saves++;
            if (failures-- > 0)
                throw new InvalidOperationException("database unavailable");
            written = swaps;
            return Task.CompletedTask;
        };
        // Made, but not saved: no address to pay yet.
        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal(PegasusState.Preparing, status.State);
        Assert.Null(status.Payment);

        // The checkout keeps saving that same order until it is saved, then shows it.
        for (var i = 0; i < 5 && status.State == PegasusState.Preparing; i++)
            status = await Ready(service, Config(), 0.01m);
        Assert.Equal(PegasusState.Ready, status.State);
        Assert.Single(fake.Created);
        Assert.Equal(3, saves);
        // What is shown is exactly what was saved, so a restart finds it.
        var saved = Assert.Single(written!);
        Assert.Equal(status.Payment!.OrderNumber, saved.OrderNumber);
        Assert.Equal(status.Payment.Address, saved.Address);
    }

    [Fact]
    public async Task AnUnsavedOrderIsNeverShownOrReplacedAndIsSavedAgainInTheBackground()
    {
        var (service, fake) = Create();
        var fail = true;
        service.WriteSwaps = (_, _, _) => fail ? throw new InvalidOperationException("database unavailable") : Task.CompletedTask;
        for (var i = 0; i < 4; i++)
        {
            var status = await Ready(service, Config(), 0.01m);
            Assert.Equal(PegasusState.Preparing, status.State);
            Assert.Null(status.Payment);
        }
        await service.Pending("inv1");
        Assert.Single(fake.Created);

        fail = false;
        await service.FollowAll(CancellationToken.None);
        var shown = service.Get(Config(), "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.01m);
        Assert.Equal(PegasusState.Ready, shown.State);
        Assert.NotNull(shown.Payment);
        Assert.Single(fake.Created);
    }

    [Fact]
    public async Task AnEarlierVersionsPaidOutOrderIsFollowedUntilItsPendingPaymentIsRetired()
    {
        var (service, _, pending) = Legacy(PegasusStatus.Success, "0.01");
        await service.FollowAll(CancellationToken.None);
        Assert.Empty(pending.Retired);

        // Long idle, but within the day: still kept, so the pending payment can be retired if the BTC never comes.
        service.Now = () => DateTimeOffset.UtcNow.AddHours(13);
        await service.FollowAll(CancellationToken.None);
        Assert.Empty(pending.Retired);
        service.Now = () => DateTimeOffset.UtcNow.AddHours(25);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Retired));
        Assert.Empty(pending.Holds);
    }

    [Fact]
    public async Task AnEarlierVersionsPaidOutOrderRetiresItsPendingPaymentOnceTheBtcIsThere()
    {
        var (service, _, pending) = Legacy(PegasusStatus.Success, "0.01");
        await service.FollowAll(CancellationToken.None);
        Assert.Empty(pending.RetiredPaid);

        // The BTC arrived but the listener could not retire the pending payment: the next round does.
        pending.Paid = true;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(2);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.RetiredPaid));
        // What Pegasus says it paid out decides how much BTC retires the pending payment.
        Assert.Equal(0.01m, pending.PayoutsAsked[^1]);
    }

    [Fact]
    public async Task AnEarlierVersionsPaidOutOrderIsAskedAgainUntilItSaysHowMuchItPaid()
    {
        var (service, fake, pending) = Legacy(PegasusStatus.Success);
        fake.OmitPayout = true;
        await service.FollowAll(CancellationToken.None);
        Assert.All(pending.PayoutsAsked, p => Assert.Null(p));
        var asked = fake.Requests.Count(r => r.RequestUri!.AbsolutePath == "/api/private/get-transaction");
        Assert.True(asked > 0);

        // The payout amount shows up later: the order is still asked about, and the amount reaches the pending payment.
        fake.OmitPayout = false;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(3);
        await service.FollowAll(CancellationToken.None);
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(5);
        await service.FollowAll(CancellationToken.None);
        Assert.True(fake.Requests.Count(r => r.RequestUri!.AbsolutePath == "/api/private/get-transaction") > asked);
        Assert.True(pending.PayoutsAsked[^1] > 0m);

        // Once it has, it is not asked again.
        asked = fake.Requests.Count(r => r.RequestUri!.AbsolutePath == "/api/private/get-transaction");
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(7);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal(asked, fake.Requests.Count(r => r.RequestUri!.AbsolutePath == "/api/private/get-transaction"));
    }

    [Fact]
    public async Task AnOrderThatNeverPaysOutStopsCountingAsPaid()
    {
        var pending = new FakePending();
        var (service, fake) = Create(pending: pending);
        await Ready(service, Config(), 0.01m);
        fake.Status = PegasusStatus.Stuck;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Single(pending.Added);
        Assert.Empty(pending.Holds);
        Assert.Empty(pending.Retired);

        service.Now = () => DateTimeOffset.UtcNow.AddHours(25);
        await service.FollowAll(CancellationToken.None);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Retired));
    }

    [Fact]
    public async Task AnOrderGivenUpOnShowsAsFailedAndIsNotOfferedAgain()
    {
        var pending = new FakePending();
        var (service, fake) = Create(pending: pending);
        await Ready(service, Config(), 0.01m);
        fake.Status = PegasusStatus.Stuck;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        service.Now = () => DateTimeOffset.UtcNow.AddHours(25);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Retired));
        // Its pending payment no longer counts, so the checkout must not say the payment was received.
        var status = service.Get(Config(), "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.01m);
        Assert.Equal(PegasusState.Failed, status.State);
        Assert.Contains("O1", status.Error);
        await service.Pending("inv1");
        Assert.Single(fake.Created);

        // A waiting order given up on is never offered for paying again: a new one is made.
        var (service2, fake2) = Create();
        await Ready(service2, Config(), 0.01m);
        service2.Now = () => DateTimeOffset.UtcNow.AddHours(25);
        await service2.FollowAll(CancellationToken.None);
        var next = await Ready(service2, Config(), 0.01m);
        Assert.Equal(2, fake2.Created.Count);
        Assert.Equal("O2", next.Payment!.OrderNumber);
    }

    [Fact]
    public async Task AShortPayoutGetsANewOrderForTheRest()
    {
        var (service, fake) = Create();
        await Ready(service, Config(), 0.01m);
        fake.Status = PegasusStatus.Success;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal(PegasusState.Received, service.Get(Config(), "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.01m).State);

        fake.Status = PegasusStatus.New;
        var rest = await Ready(service, Config(), 0.001m);
        Assert.Equal(PegasusState.Ready, rest.State);
        Assert.Equal("O2", rest.Payment!.OrderNumber);
    }

    [Fact]
    public void MoneroHasNoDirectPaymentLink()
    {
        var handler = new SwapToBtcPaymentMethodHandler(Monero, null!, null!, null!, null!, null!);
        var prompt = new BTCPayServer.Services.Invoices.PaymentPrompt { Destination = BtcAddress };
        Assert.Null(new SwapToBtcPaymentLinkExtension(handler).GetPaymentLink(prompt, null));
    }

    [Fact]
    public async Task AnOverdueOrderGetsReplaced()
    {
        var (service, fake) = Create();
        await Ready(service, Config(), 0.01m);
        fake.Status = PegasusStatus.Overdue;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);

        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal("O2", status.Payment!.OrderNumber);
    }

    [Fact]
    public async Task AnOrderPaidAfterItWentOverdueIsRecordedAsAPendingPayment()
    {
        var pending = new FakePending();
        var (service, fake) = Create(pending: pending);
        await Ready(service, Config(), 0.01m);
        // Overdue first: nothing to keep open.
        fake.Status = PegasusStatus.Overdue;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Empty(pending.Holds);

        // The XMR arrives late and the exchange swaps it: recorded like any other (the invoice, if it already expired,
        // gets none: see PendingPaymentsTests).
        fake.Status = PegasusStatus.Exchanging;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(2);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Added).Order);
        Assert.Empty(pending.Holds);
    }

    [Fact]
    public async Task ASwappingOrderIsNotForgottenBeforeItsPendingPaymentIsRecorded()
    {
        // Overdue (retired), then swapping after all, while recording fails and there is nothing to keep open: the order
        // is still swapping without a pending payment, so it is never dropped, however long the invoice goes untouched.
        var pending = new FakePending { CannotRecord = true, HoldAnswer = HoldResult.NotOpen };
        var (service, fake) = Create(pending: pending);
        // Search terms save, so nothing but the order itself keeps the invoice followed.
        service.WriteSearchTerms = (_, _) => Task.CompletedTask;
        await Ready(service, Config(), 0.01m);
        var start = DateTimeOffset.UtcNow;
        fake.Status = PegasusStatus.Overdue;
        service.Now = () => start.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        fake.Status = PegasusStatus.Exchanging;
        service.Now = () => start.AddMinutes(2);
        await service.FollowAll(CancellationToken.None);
        Assert.Single(pending.Holds);
        Assert.Empty(pending.Added);

        service.Now = () => start.AddHours(13);
        await service.FollowAll(CancellationToken.None);
        pending.CannotRecord = false;
        service.Now = () => start.AddHours(13).AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Added).Order);
    }

    [Fact]
    public async Task AStuckPendingPaymentSavedByAnEarlierVersionIsRetiredOnceTheBtcSettles()
    {
        var pending = new FakePending { Paid = true };
        pending.Counting("O1");
        var (service, _) = Create(pending: pending);
        // Saved with the retirement from when it was overdue still set, after its pending payment was recorded.
        service.Restore("inv9", "store1", Monero.PaymentMethodId, Config(),
        [
            new PersistedPegasusSwap { OrderNumber = "O1", Address = "8saved", Amount = "1.5", TargetSats = 1_000_000, Status = PegasusStatus.Success,
                Created = DateTimeOffset.UtcNow.AddHours(-2), PendingAdded = true, PendingRetired = true, PayoutBtc = "0.01" }
        ]);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.RetiredPaid));
    }

    [Fact]
    public async Task AStuckPendingPaymentSavedByAnEarlierVersionIsRetiredOnceItsFollowTimeIsOver()
    {
        var pending = new FakePending();
        var (service, _) = Create(pending: pending);
        service.Restore("inv9", "store1", Monero.PaymentMethodId, Config(),
        [
            new PersistedPegasusSwap { OrderNumber = "O1", Address = "8saved", Amount = "1.5", TargetSats = 1_000_000, Status = PegasusStatus.Success,
                Created = DateTimeOffset.UtcNow.AddHours(-30), PendingAdded = true, PendingRetired = true, PayoutBtc = "0.01" }
        ]);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Retired));
        // Retired once, then left alone.
        await service.FollowAll(CancellationToken.None);
        Assert.Single(pending.Retired);
    }

    [Theory]
    [InlineData(PegasusStatus.Refund)]
    [InlineData(PegasusStatus.Overdue)]
    public async Task ARetiredOrderThatStillWillNotPayOutStaysRetiredAfterARestart(int status)
    {
        var pending = new FakePending();
        var (service, _) = Create(pending: pending);
        service.Restore("inv9", "store1", Monero.PaymentMethodId, Config(),
        [
            new PersistedPegasusSwap { OrderNumber = "O1", Address = "8saved", Amount = "1.5", TargetSats = 1_000_000, Status = status,
                Created = DateTimeOffset.UtcNow.AddHours(-2), PendingAdded = true, PendingRetired = true }
        ]);
        await service.FollowAll(CancellationToken.None);
        Assert.Empty(pending.Retired);
        Assert.Empty(pending.Added);
        Assert.Empty(pending.Reinstated);
    }

    [Fact]
    public async Task ARefundedOrderShowsAsRefunded()
    {
        var (service, fake) = Create();
        await Ready(service, Config(), 0.01m);
        fake.Status = PegasusStatus.Refund;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal(PegasusState.Refunded, service.Get(Config(), "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.01m).State);
    }

    [Fact]
    public async Task ResumesSavedOrders()
    {
        var (service, fake) = Create();
        service.Restore("inv9", "store1", Monero.PaymentMethodId, Config(),
        [
            new PersistedPegasusSwap { OrderNumber = "O1", Address = "8saved", Amount = "1.5", TargetSats = 1_000_000, Status = PegasusStatus.New, Created = DateTimeOffset.UtcNow }
        ]);
        fake.Created.Add(new JObject { ["depositAmount"] = 1.5m, ["receiveAddress"] = BtcAddress });
        fake.Status = PegasusStatus.Confirmation;
        await service.FollowAll(CancellationToken.None);
        var status = service.Get(Config(), "store1", Monero.PaymentMethodId, "inv9", BtcAddress, 0.01m);
        Assert.Equal(PegasusState.Received, status.State);
        Assert.Equal("8saved", status.Payment!.Address);
    }

    [Fact]
    public async Task MoneroIsUnavailableOutsideTheExchangeLimits()
    {
        var (service, fake) = Create(new FakePegasus { MinimumError = "Minimum amount to exchange is 0.1" });
        Assert.Equal("Below the exchange's minimum", await service.Unavailable("store1", Config(), 0.0001m, CancellationToken.None));
        var asked = fake.Requests.Count(r => r.RequestUri!.AbsolutePath == "/api/private/exchange-coin");
        // Remembered: a smaller order is refused without asking again.
        Assert.Equal("Below the exchange's minimum", await service.Unavailable("store1", Config(), 0.00005m, CancellationToken.None));
        Assert.Equal(asked, fake.Requests.Count(r => r.RequestUri!.AbsolutePath == "/api/private/exchange-coin"));

        fake.MinimumError = null;
        Assert.Null(await service.Unavailable("store1", Config(), 0.01m, CancellationToken.None));
    }

    [Fact]
    public async Task MoneroIsUnavailableOutsideTheLimitsInAnEstimate()
    {
        // The estimate succeeds but states limits (0.05 to 500 XMR): 0.0001 BTC is 0.025 XMR, 3 BTC is 750 XMR.
        var (service, _) = Create();
        Assert.Equal("Below the exchange's minimum", await service.Unavailable("store1", Config(), 0.0001m, CancellationToken.None));
        Assert.Equal("Above the exchange's maximum", await service.Unavailable("store1", Config(), 3m, CancellationToken.None));
        Assert.Null(await service.Unavailable("store1", Config(), 0.01m, CancellationToken.None));
    }

    [Fact]
    public async Task NeverCreatesAnOrderOutsideTheFreshEstimatesLimits()
    {
        // The checkout's own estimate (not the one from invoice creation) has a lower maximum: no order is asked.
        var (service, fake) = Create(new FakePegasus { MaxXmr = 2m });
        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal(PegasusState.Failed, status.State);
        Assert.Empty(fake.Created);

        // Asking again with more XMR stops before it crosses the maximum.
        (service, fake) = Create(new FakePegasus { MaxXmr = 2.51m, PayoutShare = 0.99m });
        status = await Ready(service, Config(), 0.01m);
        Assert.Equal(PegasusState.Failed, status.State);
        Assert.Single(fake.Created);
    }

    [Fact]
    public async Task TheLimitsAreCheckedOnTheRoundedXmrAmount()
    {
        // 0.01000001 BTC is 2.5000025 XMR, asked as 2.500003: above a 2.5000025 maximum, so Monero is not offered.
        var (service, _) = Create(new FakePegasus { MaxXmr = 2.5000025m });
        Assert.Equal("Above the exchange's maximum", await service.Unavailable("store1", Config(), 0.01000001m, CancellationToken.None));
    }

    [Fact]
    public async Task NeverShowsADepositAddressThatIsNotAMainnetMoneroAddress()
    {
        Assert.All(Enumerable.Range(1, 20), n => Assert.True(AddressChecks.IsMoneroAddress(FakePegasus.DepositAddress(n))));
        // Malformed, a Bitcoin address, and a stagenet address: none is ever shown.
        foreach (var bad in new[] { "8xmrdeposit1", BtcAddress, "5" + XmrAddress[1..] })
        {
            var (service, _) = Create(new FakePegasus { BadDepositAddress = bad });
            var status = await Ready(service, Config(), 0.01m);
            Assert.Equal(PegasusState.Failed, status.State);
            Assert.Null(status.Payment);
        }
    }

    [Fact]
    public async Task MoneroIsUnavailableWhenTheEstimateGivesNoXmrAmount()
    {
        var (service, _) = Create(new FakePegasus { OmitEstimateXmr = true });
        Assert.NotNull(await service.Unavailable("store1", Config(), 0.01m, CancellationToken.None));
    }

    [Fact]
    public async Task AnEarlierVersionsPendingPaymentCountsAgainWhenTheBtcThatRetiredItIsDemoted()
    {
        var (service, _, pending) = Legacy(PegasusStatus.Success, "0.01");
        pending.Paid = true;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.RetiredPaid));

        // A reorganization demotes the BTC: the order's pending payment counts again.
        pending.Paid = false;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(3);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Reinstated));
    }

    [Fact]
    public async Task APaidOutOrderWhoseBtcNeverCameShowsAsFailedOnceGivenUp()
    {
        var pending = new FakePending();
        var (service, fake) = Create(pending: pending);
        await Ready(service, Config(), 0.01m);
        fake.Status = PegasusStatus.Success;
        service.Now = () => DateTimeOffset.UtcNow.AddMinutes(1);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal(PegasusState.Received, service.Get(Config(), "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.01m).State);
        service.Now = () => DateTimeOffset.UtcNow.AddHours(25);
        await service.FollowAll(CancellationToken.None);
        Assert.Equal("O1", Assert.Single(pending.Retired));
        var status = service.Get(Config(), "store1", Monero.PaymentMethodId, "inv1", BtcAddress, 0.01m);
        Assert.Equal(PegasusState.Failed, status.State);
        Assert.Contains("O1", status.Error);
    }

    [Fact]
    public async Task MoneroNeedsKeysAndARefundAddress()
    {
        var (service, _) = Create();
        var noKeys = Config();
        noKeys.PegasusSecret = null;
        Assert.NotNull(await service.Unavailable("store1", noKeys, 0.01m, CancellationToken.None));
        var noRefund = Config();
        noRefund.RefundMonero = null;
        Assert.NotNull(await service.Unavailable("store1", noRefund, 0.01m, CancellationToken.None));
    }

    [Fact]
    public void ChecksMoneroRefundAddresses()
    {
        Assert.True(AddressChecks.IsMoneroAddress(XmrAddress));
        Assert.False(AddressChecks.IsMoneroAddress(XmrAddress[..^1] + "B"));
        Assert.False(AddressChecks.IsMoneroAddress(BtcAddress));
        Assert.Contains(SwapToBtcPaymentMethodHandler.Validate(new SwapToBtcPaymentMethodConfig { Integrator = "x", RefundMonero = "4abc" }),
            e => e.Field == nameof(SwapToBtcPaymentMethodConfig.RefundMonero));
        Assert.DoesNotContain(SwapToBtcPaymentMethodHandler.Validate(new SwapToBtcPaymentMethodConfig { Integrator = "x", RefundMonero = XmrAddress }),
            e => e.Field == nameof(SwapToBtcPaymentMethodConfig.RefundMonero));
    }

    [Fact]
    public void ParsesValidationErrorsAndWrappedResponses()
    {
        var tx = PegasusClient.Transaction(JObject.Parse("""
            {"orderNumber":"OEFRW0","status":"12","txId":"dep","pairs":{"deposit":{"coin":{"value":"1.25"},"address":"8a"},"receive":{"coin":{"value":0.005},"address":"bc1q"}},
             "receiveTransaction":{"txId":"pay","amount":0.0049}}
            """));
        Assert.Equal(PegasusStatus.Sending, tx.Status);
        Assert.Equal(1.25m, tx.DepositAmount);
        Assert.Equal(0.005m, tx.ReceiveAmount);
        Assert.Equal("pay", tx.PayoutTxId);
        Assert.Equal("dep", tx.DepositTxId);
    }

    [Fact]
    public async Task ShowsAndSavesTheDepositAddressWithoutStrayWhitespace()
    {
        var (service, _) = Create(new FakePegasus { BadDepositAddress = " " + FakePegasus.DepositAddress(1) + "\n" });
        var status = await Ready(service, Config(), 0.01m);
        Assert.Equal(PegasusState.Ready, status.State);
        Assert.Equal(FakePegasus.DepositAddress(1), status.Payment!.Address);
    }
}
