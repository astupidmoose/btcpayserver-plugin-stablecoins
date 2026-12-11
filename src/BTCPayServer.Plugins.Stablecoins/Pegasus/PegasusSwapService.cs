#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Stablecoins.Swap;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Stablecoins.Pegasus;

/// <summary>What the Monero checkout shows: send exactly <see cref="Amount"/> XMR to <see cref="Address"/>.</summary>
public record PegasusPayment(
    string OrderNumber,
    string Address,
    string? Memo,
    decimal Amount,
    long TargetSats,
    int Status,
    DateTimeOffset Created,
    DateTimeOffset CheckedAt,
    decimal? ReceiveBtc = null,
    long DueSats = 0,
    decimal? PayoutBtc = null)
{
    /// <summary>
    /// What the order's pending payment stands for while the exchange swaps: the BTC the order promised, or what was
    /// asked for. It shows the invoice as Processing but never settles it (see <see cref="PendingPayments"/>).
    /// </summary>
    public decimal PendingBtc => ReceiveBtc is > 0m and var r ? r : TargetSats / 100_000_000m;

    /// <summary>
    /// Whether the order was made for this amount due. Orders saved before the amount due was kept compare the target
    /// (the amount due plus the buffer) instead. Matching on the amount due keeps a waiting order on screen when only the
    /// store's buffer changed.
    /// </summary>
    public bool MadeFor(long dueSats, long targetSats) => DueSats > 0 ? DueSats == dueSats : TargetSats == targetSats;
}

public enum PegasusState { Preparing, Ready, Received, Refunded, Failed }

public record PegasusSwapStatus(PegasusState State, PegasusPayment? Payment, string? Error);

/// <summary>A swap as kept on the invoice (prompt details), so tracking survives a restart.</summary>
public class PersistedPegasusSwap
{
    public string OrderNumber { get; set; } = "";
    public string Address { get; set; } = "";
    public string? Memo { get; set; }
    public string Amount { get; set; } = "0";
    public long TargetSats { get; set; }
    /// <summary>The BTC the order pays, as the exchange stated it.</summary>
    public string? ReceiveBtc { get; set; }
    /// <summary>The BTC due when the order was made, in satoshis (0 on orders saved before it was kept).</summary>
    public long DueSats { get; set; }
    /// <summary>The BTC the exchange says it paid out.</summary>
    public string? PayoutBtc { get; set; }
    /// <summary>Until when the invoice was kept open for the swap (unix seconds; 0 if it never was).</summary>
    public long HeldUntil { get; set; }
    /// <summary>No more keeping open: the invoice was no longer waiting for payment when the exchange had the XMR.</summary>
    public bool HoldDone { get; set; }
    /// <summary>
    /// Checked once for a pending payment an earlier version wrote without saving <see cref="PendingAdded"/> (a crash in
    /// between). Orders made by this version start checked: they never get one.
    /// </summary>
    public bool PendingChecked { get; set; }
    public int Status { get; set; } = PegasusStatus.New;
    // BTCPay's serializer writes dates as unix seconds; this reads them back.
    [Newtonsoft.Json.JsonConverter(typeof(NBitcoin.JsonConverters.DateTimeToUnixTimeConverter))]
    public DateTimeOffset Created { get; set; }
    public string[] LoggedTxs { get; set; } = [];
    /// <summary>Search terms not written yet (the write failed); retried until they are.</summary>
    public string[] UnsavedTerms { get; set; } = [];
    /// <summary>The pending payment was recorded (or found not needed).</summary>
    public bool PendingAdded { get; set; }
    /// <summary>The pending payment was retired (refund, overdue, or no payout in time).</summary>
    public bool PendingRetired { get; set; }
    /// <summary>Followed for its full time without paying out.</summary>
    public bool GaveUp { get; set; }
}

/// <summary>
/// Prepares Pegasus Swap fixed-rate swaps for Monero checkouts: XMR in, the BTC due out to this invoice's own address.
/// Shows the swap's one-time XMR deposit address and amount, and follows every swap made for an invoice in the background
/// until it is settled, whether or not anyone has the checkout open, and across restarts (<see cref="PegasusTracker"/>).
/// The BTC itself is credited by <see cref="SwapToBtcListener"/> when it reaches the address, like every other swap.
/// </summary>
public class PegasusSwapService(PegasusClient client, InvoiceRepository invoiceRepository, ILogger<PegasusSwapService> logger,
    SwapSecrets? secrets = null, IPendingPayments? pendingPayments = null)
{
    public const string DepositCoin = "xmr";
    public const string ReceiveCoin = "btc";
    /// <summary>XMR amounts are sent with at most this many decimals: exact for any wallet, and below a cent.</summary>
    public const int AmountDecimals = 6;
    /// <summary>Environment variable that points the client somewhere else (a local test double). Not a store setting.</summary>
    public const string UrlVariable = "BTCPAY_STABLECOINS_PEGASUS_URL";

    static readonly TimeSpan RecheckEvery = TimeSpan.FromSeconds(20);
    /// <summary>How often an order's pending payment is brought in line with the BTC on the invoice.</summary>
    static readonly TimeSpan SyncEvery = TimeSpan.FromMinutes(1);
    /// <summary>One slow answer from the exchange holds up only its own invoice, and not for long.</summary>
    static readonly TimeSpan RecheckTimeout = TimeSpan.FromSeconds(30);
    /// <summary>Invoices followed at the same time by <see cref="FollowAll"/>.</summary>
    const int FollowConcurrency = 8;
    static readonly TimeSpan RetryFailedAfter = TimeSpan.FromSeconds(30);
    static readonly TimeSpan NetworksFor = TimeSpan.FromHours(1);
    /// <summary>An unsettled swap is followed this long: a late deposit or a slow exchange is still worth logging.</summary>
    static readonly TimeSpan FollowFor = TimeSpan.FromHours(24);
    static readonly TimeSpan ForgetAfter = TimeSpan.FromHours(12);
    /// <summary>A minimum or maximum the exchange stated is trusted this long before asking again.</summary>
    static readonly TimeSpan LimitsFor = TimeSpan.FromMinutes(30);
    /// <summary>Swaps kept per invoice: one per amount due (a partial payment asks a new one). Bounds what callers can make it ask.</summary>
    const int MaxSwapsPerInvoice = 6;
    /// <summary>Orders created for one checkout before giving up on getting one that pays what is due.</summary>
    const int MaxCreateAttempts = 3;
    /// <summary>
    /// How far below the market price the exchange may pay without the invoice ending short: the XMR asked is always enough
    /// for the BTC due (plus the store's buffer) at the market price less this, whatever the exchange's own rate says.
    /// Covers the exchange's usual spread and the XMR price moving while the swap runs.
    /// </summary>
    public const decimal MarketMarginPercent = 3m;
    /// <summary>A market price older than this is looked up again.</summary>
    static readonly TimeSpan PriceListFor = TimeSpan.FromMinutes(1);
    static readonly TimeSpan MarketRateTimeout = TimeSpan.FromSeconds(15);
    /// <summary>
    /// While the exchange swaps, the invoice is kept open this long at a time (renewed while it still swaps), so it
    /// neither expires nor counts as paid before the BTC arrives.
    /// </summary>
    static readonly TimeSpan HoldFor = TimeSpan.FromHours(1);
    static readonly TimeSpan HoldRenewBefore = TimeSpan.FromMinutes(30);

    static readonly Newtonsoft.Json.JsonSerializer DetailsSerializer = BlobSerializer.CreateSerializer().Serializer;
    static readonly Regex MinimumPattern = new(@"minimum amount[^\d]*([\d.,]+)", RegexOptions.IgnoreCase);
    static readonly Regex MaximumPattern = new(@"maximum amount[^\d]*([\d.,]+)", RegexOptions.IgnoreCase);

    class Swap
    {
        public required PegasusPayment Payment;
        public readonly HashSet<string> LoggedTxs = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> UnsavedTerms = new(StringComparer.OrdinalIgnoreCase);
        public bool Final => Payment.Status is PegasusStatus.Success or PegasusStatus.Refund;
        /// <summary>
        /// Still asked about: not finished, or paid out without saying how much while its pending payment counts (the
        /// amount decides how much settled BTC retires it, so a short payout is not held to the full promised amount).
        /// </summary>
        public bool Polled => !Final || Watched && Payment.Status == PegasusStatus.Success && Payment.PayoutBtc is null;
        /// <summary>Followed for its full time: its pending payment, if any, stops counting.</summary>
        public bool GaveUp;
        public bool PendingAdded;
        public bool PendingRetired;
        /// <summary>
        /// Made but not saved on the invoice yet: its deposit address is not shown, so a customer never pays an order a
        /// restart could lose. Saving is retried (by the checkout and <see cref="FollowAll"/>) until it succeeds; no other
        /// order is made meanwhile.
        /// </summary>
        public bool Unpersisted;
        /// <summary>Until when the invoice was kept open for this swap (default: never).</summary>
        public DateTimeOffset HeldUntil;
        /// <summary>The invoice was no longer waiting for payment when the exchange had the XMR: nothing to keep open.</summary>
        public bool HoldDone;
        /// <summary>
        /// The exchange has the customer's XMR and is swapping, and no pending payment is recorded yet: one is recorded for
        /// the BTC the order promised, so the invoice shows as Processing (paid, not settled) as soon as the XMR is in. It
        /// never settles the invoice: BTCPay settles only once the real BTC that arrives covers the amount due and has its
        /// confirmations. Not for an order that already paid out (the BTC itself then shows the invoice as Processing).
        /// </summary>
        public bool NeedsAdd => !PendingAdded && InProgress(Payment.Status) && !Abandoned;
        /// <summary>
        /// The exchange has the XMR and is still swapping, but its pending payment could not be recorded (yet): the
        /// invoice is kept open meanwhile so it does not expire. Renewed before the last renewal runs out, until the
        /// order's follow time ends.
        /// </summary>
        public bool NeedsHold(DateTimeOffset now) =>
            Holding && HeldUntil - now < HoldRenewBefore && now - Payment.Created < FollowFor;
        /// <summary>
        /// Still swapping within its follow time without a pending payment, so its hold must keep being renewed: never
        /// <see cref="Done"/>, whatever the retirement flags say. Its follow time ending sets <see cref="GaveUp"/>, and
        /// recording the pending payment sets <see cref="PendingAdded"/>, either of which ends this.
        /// </summary>
        bool Holding => !HoldDone && !GaveUp && !PendingAdded && InProgress(Payment.Status);
        /// <summary>See <see cref="PersistedPegasusSwap.PendingChecked"/>.</summary>
        public bool PendingChecked;
        /// <summary>
        /// Saved by an earlier version, the exchange paid out the XMR, and no pending payment is known: one may exist from a
        /// crash before <see cref="PendingAdded"/> was saved. Looked for once, never created. (A swapping order records
        /// one through <see cref="NeedsAdd"/>, which finds an existing one first.)
        /// </summary>
        public bool NeedsPendingCheck => !PendingChecked && !PendingAdded && !NeedsAdd && Received(Payment.Status) && !Abandoned;
        /// <summary>
        /// The order will not pay out: a pending payment recorded for it should stop counting. Not gated on
        /// <see cref="PendingAdded"/>: the payment is written before that flag is saved, so after a crash in between it can
        /// exist with the flag false. Retiring is idempotent and does nothing when no pending payment was recorded.
        /// </summary>
        public bool NeedsRetire => !PendingRetired && Abandoned;
        /// <summary>
        /// The order still counts and has (or had) a pending payment: kept in line with the BTC on the invoice, which can
        /// settle (it stops counting) or be demoted again (it counts again), until the order's follow time ends.
        /// </summary>
        public bool Watched => PendingAdded && !PendingRetired && !Abandoned;
        /// <summary>When <see cref="Watched"/> was last brought in line.</summary>
        public DateTimeOffset SyncedAt;
        bool Abandoned => GaveUp || Payment.Status is PegasusStatus.Refund or PegasusStatus.Overdue;
        /// <summary>
        /// Nothing left to follow: no pending payment to record, watch or retire, and the order is either past its follow
        /// time, retired, or finished without one. An order with a pending payment is kept until its follow time ends, in
        /// case the BTC never comes or is demoted after it settled.
        /// </summary>
        public bool Done => !NeedsAdd && !Holding && !NeedsPendingCheck && !NeedsRetire && !Watched && (GaveUp || PendingRetired || Final && !PendingAdded);
    }

    class Entry
    {
        public required string InvoiceId;
        public required string StoreId;
        public required PaymentMethodId PaymentMethodId;
        public SwapToBtcPaymentMethodConfig Config = new();
        public readonly List<Swap> Swaps = new();
        public long Target;
        public string? Error;
        public DateTimeOffset ErrorAt;
        public string? LoggedError;
        public Task? Running;
        public DateTimeOffset Touched;
        /// <summary>The last save failed: <see cref="FollowAll"/> saves again, and the entry is kept until it succeeds.</summary>
        public bool Unsaved;
        /// <summary>Taken out of <see cref="_entries"/> by <see cref="Forget"/>: callers holding it get the current one instead.</summary>
        public bool Removed;
    }

    readonly ConcurrentDictionary<string, Entry> _entries = new();
    (string Deposit, string Receive, DateTimeOffset At)? _networks;
    /// <summary>
    /// The estimate asked at invoice creation, per store and BTC amount, reused when the checkout opens soon after so the
    /// address shows sooner. Only the XMR amount comes from it: every order made is still checked to pay what is due.
    /// </summary>
    readonly ConcurrentDictionary<(string Store, decimal Btc), (PegasusEstimate Estimate, DateTimeOffset At)> _estimates = new();
    static readonly TimeSpan EstimateFor = TimeSpan.FromMinutes(2);
    /// <summary>Per store: the smallest BTC amount refused as too small and the largest refused as too large, and when.</summary>
    readonly ConcurrentDictionary<string, (decimal? Below, decimal? Above, DateTimeOffset At)> _limits = new();

    /// <summary>
    /// The orders saved on invoices were picked up after a start (<see cref="PegasusTracker"/>). Until then no new order is
    /// made, so a checkout loaded right after a restart never shows a second deposit address next to a saved one.
    /// Tests that do not restore set it.
    /// </summary>
    public bool Restored { get; set; }

    /// <summary>Invoices whose saved orders could not be read: no new order is made for them until they are.</summary>
    readonly ConcurrentDictionary<string, byte> _unrestored = new();

    /// <summary>Settable so tests do not wait.</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>Where the invoice's swaps are saved instead of its prompt details; set by tests. Throwing is a failed save.</summary>
    public Func<string, PaymentMethodId, List<PersistedPegasusSwap>, Task>? WriteSwaps { get; set; }

    /// <summary>Where search terms are added instead of the invoice; set by tests. Throwing is a failed write.</summary>
    public Func<string, List<string>, Task>? WriteSearchTerms { get; set; }

    /// <summary>Settable by tests; otherwise Pegasus Swap's own endpoint, or the environment variable's.</summary>
    public Uri BaseUrl { get; set; } = Intents.IntentsDepositService.SafeUrl(Environment.GetEnvironmentVariable(UrlVariable), PegasusClient.DefaultUrl);

    /// <summary>
    /// The market price of XMR in BTC for an invoice, or null when none can be found (no order is then made). Settable by
    /// tests; otherwise <see cref="LowestMarketRate"/>.
    /// </summary>
    public Func<string, CancellationToken, Task<decimal?>>? MarketRate { get; set; }

    /// <summary>A class, so a checkout on another thread never reads half of one.</summary>
    sealed record PriceList(decimal Rate, DateTimeOffset At);
    volatile PriceList? _priceList;

    /// <summary>
    /// The lower of two independent prices, so neither one being wrong high can make the customer send too little: the
    /// invoice's own XMR rate (the store's rate source, as BTCPay worked it out when the invoice was made) and Pegasus
    /// Swap's public price list (the floating rate it actually pays at). Either alone when the other cannot be had.
    /// </summary>
    async Task<decimal?> LowestMarketRate(string invoiceId, CancellationToken cancellationToken)
    {
        decimal? invoiceRate = null, listRate = null;
        try
        {
            if (await invoiceRepository.GetInvoice(invoiceId) is { } invoice &&
                invoice.TryGetRate(new BTCPayServer.Rating.CurrencyPair("XMR", "BTC"), out var r) && r > 0m)
                invoiceRate = r;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the XMR rate of invoice {InvoiceId}", invoiceId);
        }
        try
        {
            if (_priceList is { } cached && Now() - cached.At < PriceListFor)
                listRate = cached.Rate;
            else if (await client.PublicRate(BaseUrl, DepositCoin, ReceiveCoin, cancellationToken) is > 0m and var p)
            {
                _priceList = new PriceList(p, Now());
                listRate = p;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read Pegasus Swap's public price list");
        }
        return invoiceRate is { } a && listRate is { } b ? Math.Min(a, b) : invoiceRate ?? listRate;
    }

    /// <summary>
    /// The least XMR that pays <paramref name="btc"/> at <paramref name="marketRate"/> (BTC per XMR) less
    /// <see cref="MarketMarginPercent"/>, rounded up to what is sent.
    /// </summary>
    public static decimal MinimumDeposit(decimal btc, decimal marketRate) =>
        RoundUp(btc / (marketRate * (1m - MarketMarginPercent / 100m)), AmountDecimals);

    /// <summary>Used by tests to wait for background work.</summary>
    public Task Pending(string invoiceId) =>
        _entries.TryGetValue(invoiceId, out var e) && e.Running is { } t ? t : Task.CompletedTask;

    async Task<PegasusClient.Credentials?> Keys(string storeId, SwapToBtcPaymentMethodConfig config)
    {
        // Only the plugin's own store setting: a key in a payment method config would be readable through BTCPay's API.
        var keys = secrets is null ? null : await secrets.GetAsync(storeId);
        var publicKey = secrets is null ? config.PegasusPublicKey : keys?.PegasusPublicKey;
        var secret = secrets is null ? config.PegasusSecret : keys?.PegasusSecret;
        return string.IsNullOrWhiteSpace(publicKey) || string.IsNullOrWhiteSpace(secret) ? null : new(publicKey.Trim(), secret.Trim());
    }

    /// <summary>
    /// Why Monero cannot be offered on a new invoice for <paramref name="btcDue"/>, or null when it can.
    /// Asks the exchange for an estimate, so an order below its minimum (or above its maximum) does not offer Monero at all.
    /// </summary>
    public async Task<string?> Unavailable(string storeId, SwapToBtcPaymentMethodConfig config, decimal btcDue, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(config.RefundMonero))
            return "No XMR refund address is set";
        if (await Keys(storeId, config) is not { } keys)
            return "The Pegasus Swap API keys are not set";
        var target = TargetUnits(btcDue, config.BufferPercent) / 100_000_000m;
        var now = Now();
        if (_limits.TryGetValue(storeId, out var limits) && now - limits.At < LimitsFor)
        {
            if (limits.Below is { } below && target <= below)
                return "Below the exchange's minimum";
            if (limits.Above is { } above && target >= above)
                return "Above the exchange's maximum";
        }
        try
        {
            var (deposit, receive) = await Networks(keys, cancellationToken);
            var estimate = await client.Estimate(BaseUrl, keys, DepositCoin, deposit, ReceiveCoin, receive, target, "receive", cancellationToken);
            // Limits the exchange states in an answer (in XMR), not only in a refusal: never offer Monero for an order it
            // would refuse once the checkout opens.
            // An estimate that does not give a positive XMR amount could never become an order: Monero stays off the invoice.
            var xmr = DepositFromEstimate(estimate, target) ?? 0m;
            if (xmr <= 0m)
                return "The exchange gave no usable estimate";
            // Checked on the amount the order would ask (rounded up, as the checkout does), not the raw estimate.
            var asked = RoundUp(xmr, AmountDecimals);
            if (estimate.MinAmount is > 0m and var min && asked < min)
                return "Below the exchange's minimum";
            if (estimate.MaxAmount is > 0m and var max && asked > max)
                return "Above the exchange's maximum";
            foreach (var (key, old) in _estimates.ToArray())
                if (now - old.At >= EstimateFor)
                    _estimates.TryRemove(key, out _);
            _estimates[(storeId, target)] = (estimate, now);
            return null;
        }
        catch (PegasusException ex) when (ex.Status == 400 && Limit(ex.Message) is { } limit)
        {
            _limits.AddOrUpdate(storeId,
                _ => limit == Bound.Minimum ? (target, null, now) : (null, target, now),
                (_, old) => now - old.At >= LimitsFor
                    ? limit == Bound.Minimum ? (target, null, now) : (null, target, now)
                    : limit == Bound.Minimum ? (Math.Max(old.Below ?? 0m, target), old.Above, now) : (old.Below, Math.Min(old.Above ?? target, target), now));
            return limit == Bound.Minimum ? "Below the exchange's minimum" : "Above the exchange's maximum";
        }
        catch (Exception ex)
        {
            // Includes a timeout: a slow exchange leaves Monero off this invoice instead of failing the invoice.
            logger.LogWarning(ex, "Could not get a Monero estimate for store {StoreId}", storeId);
            return "The exchange could not be reached: " + ex.Message;
        }
    }

    enum Bound { Minimum, Maximum }

    static Bound? Limit(string message) =>
        MinimumPattern.IsMatch(message) ? Bound.Minimum : MaximumPattern.IsMatch(message) ? Bound.Maximum : null;

    /// <summary>The BTC due plus the buffer, in satoshis, rounded up.</summary>
    public static long TargetUnits(decimal btcDue, decimal bufferPercent) => Intents.IntentsDepositService.TargetUnits(btcDue, bufferPercent);

    /// <summary>
    /// The swap to show on the Monero checkout: made in the background the first time, then followed.
    /// A new amount due (after a partial payment) asks a new swap; the earlier ones are still followed.
    /// </summary>
    public PegasusSwapStatus Get(SwapToBtcPaymentMethodConfig config, string storeId, PaymentMethodId pmi, string invoiceId,
        string btcAddress, decimal btcDue)
    {
        var target = TargetUnits(btcDue, config.BufferPercent);
        var due = TargetUnits(btcDue, 0m);
        var now = Now();
        PegasusSwapStatus result;
        var entry = Enter(invoiceId, storeId, pmi);
        try
        {
            entry.Touched = now;
            entry.Config = config;
            // A deposit on its way stays on screen even if the amount due changed meanwhile. A finished order only for the
            // amount it was made for: after a short payout, the rest gets a new order.
            // An order given up on (not finished within the follow window) is never offered for paying again; one still
            // under way, or paid out without the BTC arriving, then shows as failed, since its pending payment no longer counts.
            var saved = entry.Swaps.Where(s => !s.Unpersisted).ToList();
            var shown = saved.LastOrDefault(s => Active(s.Payment.Status))
                        ?? saved.LastOrDefault(s => s.Payment.MadeFor(due, target) && !(s.GaveUp && s.Payment.Status == PegasusStatus.New) &&
                                                    s.Payment.Status is PegasusStatus.New or PegasusStatus.Success or PegasusStatus.Refund);
            if (shown is not null)
            {
                if (shown.Polled && now - shown.Payment.CheckedAt > RecheckEvery && entry.Running is not { IsCompleted: false })
                    entry.Running = Task.Run(() => Recheck(entry, shown));
                if (shown.GaveUp && shown.Payment.Status != PegasusStatus.Refund)
                    return new(PegasusState.Failed, shown.Payment,
                        $"Pegasus Swap order {shown.Payment.OrderNumber} could not be completed. Please contact the merchant and quote this order number.");
                return StatusOf(shown.Payment);
            }
            if (entry.Running is { IsCompleted: false } || !Restored || _unrestored.ContainsKey(invoiceId))
                return new(PegasusState.Preparing, null, null);
            // An order made but not saved yet: save that same order again rather than make another, and show nothing until
            // it is saved.
            if (entry.Swaps.Any(s => s.Unpersisted))
            {
                entry.Running = Task.Run(() => Save(entry));
                return new(PegasusState.Preparing, null, null);
            }
            if (entry.Error is not null && entry.Target == target && now - entry.ErrorAt < RetryFailedAfter)
                return new(PegasusState.Failed, null, entry.Error);
            if (entry.Swaps.Count >= MaxSwapsPerInvoice)
                return new(PegasusState.Failed, null, "Paying with Monero is unavailable right now. Please choose another payment method.");
            entry.Target = target;
            entry.Error = null;
            entry.Running = Task.Run(() => Prepare(entry, btcAddress, target, due));
            result = new(PegasusState.Preparing, null, null);
        }
        finally
        {
            Monitor.Exit(entry);
        }
        Forget(now);
        return result;
    }

    /// <summary>The exchange has the customer's XMR and has not finished: confirming, swapping, paying out, or held up (error, pause, stuck).</summary>
    static bool InProgress(int status) => status is PegasusStatus.Confirmation or PegasusStatus.Exchanging or PegasusStatus.Sending
        or PegasusStatus.Error or PegasusStatus.Pause or PegasusStatus.Stuck;

    /// <summary>
    /// An order that stays on screen whatever the amount due: in progress, or a status this code does not know. Unknown
    /// statuses fail closed (no second deposit address while the customer may have paid the first); only the known
    /// waiting, finished and replaceable statuses let another order be made.
    /// </summary>
    static bool Active(int status) => status is not (PegasusStatus.New or PegasusStatus.Success or PegasusStatus.Refund or PegasusStatus.Overdue);

    /// <summary>The exchange has the customer's XMR (or already paid out).</summary>
    static bool Received(int status) => InProgress(status) || status == PegasusStatus.Success;

    static PegasusSwapStatus StatusOf(PegasusPayment payment) => payment.Status switch
    {
        PegasusStatus.New => new(PegasusState.Ready, payment, null),
        PegasusStatus.Refund => new(PegasusState.Refunded, payment, null),
        var s when Received(s) => new(PegasusState.Received, payment, null),
        // A status this code does not know: never claim the XMR arrived (no pending payment holds the invoice), and never
        // offer the address again. The order is still followed.
        _ => new(PegasusState.Failed, payment,
            $"Pegasus Swap order {payment.OrderNumber} reports a status this checkout does not recognise. If you have sent XMR, please contact the merchant and quote this order number.")
    };

    async Task<(string Deposit, string Receive)> Networks(PegasusClient.Credentials keys, CancellationToken cancellationToken)
    {
        if (_networks is { } n && Now() - n.At < NetworksFor)
            return (n.Deposit, n.Receive);
        var xmr = await client.GetCoinNetworks(BaseUrl, keys, DepositCoin, cancellationToken);
        var btc = await client.GetCoinNetworks(BaseUrl, keys, ReceiveCoin, cancellationToken);
        var deposit = PickNetwork(xmr.Deposit, DepositCoin) ?? throw new PegasusException(null, "Pegasus Swap lists no network to deposit XMR on");
        var receive = PickNetwork(btc.Withdraw, ReceiveCoin) ?? throw new PegasusException(null, "Pegasus Swap lists no network to receive BTC on");
        _networks = (deposit, receive, Now());
        return (deposit, receive);
    }

    /// <summary>The coin's own network (XMR for xmr), or the only one listed.</summary>
    public static string? PickNetwork(string[] networks, string coin) =>
        networks.FirstOrDefault(n => n.Equals(coin, StringComparison.OrdinalIgnoreCase)) ?? (networks.Length == 1 ? networks[0] : null);

    /// <summary>
    /// The XMR to send, from an estimate asked for the BTC amount: the side that is not the BTC itself
    /// (the docs do not say which field carries which side when the receive amount is given).
    /// </summary>
    public static decimal? DepositFromEstimate(PegasusEstimate estimate, decimal btc)
    {
        static bool Near(decimal? value, decimal btc) => value is { } v && btc > 0m && Math.Abs(v - btc) / btc < 0.01m;
        if (Near(estimate.Receive, btc) && estimate.Amount is > 0m && !Near(estimate.Amount, btc))
            return estimate.Amount;
        if (Near(estimate.Amount, btc) && estimate.Receive is > 0m && !Near(estimate.Receive, btc))
            return estimate.Receive;
        return null;
    }

    /// <summary>
    /// The estimate's own limits (minimum and maximum XMR deposit), checked on the amount actually sent, so no order is
    /// asked that the exchange would refuse. Thrown as the exchange's own refusal would be.
    /// </summary>
    static void CheckLimits(PegasusEstimate estimate, decimal deposit)
    {
        if (estimate.MinAmount is > 0m and var min && deposit < min)
            throw new PegasusException(400, $"Minimum amount is {min.ToString(CultureInfo.InvariantCulture)} XMR; {deposit.ToString(CultureInfo.InvariantCulture)} XMR asked");
        if (estimate.MaxAmount is > 0m and var max && deposit > max)
            throw new PegasusException(400, $"Maximum amount is {max.ToString(CultureInfo.InvariantCulture)} XMR; {deposit.ToString(CultureInfo.InvariantCulture)} XMR asked");
    }

    public static decimal RoundUp(decimal amount, int decimals)
    {
        var factor = 1m;
        for (var i = 0; i < decimals; i++) factor *= 10m;
        return decimal.Ceiling(amount * factor) / factor;
    }

    async Task Prepare(Entry entry, string btcAddress, long target, long due)
    {
        var config = entry.Config;
        try
        {
            var keys = await Keys(entry.StoreId, config) ?? throw new PegasusException(null, "The Pegasus Swap API keys are not set");
            var refund = config.RefundMonero?.Trim() is { Length: > 0 } r ? r : throw new PegasusException(null, "No XMR refund address is set");
            var (depositNetwork, receiveNetwork) = await Networks(keys, CancellationToken.None);
            var btc = target / 100_000_000m;
            var estimate = _estimates.TryRemove((entry.StoreId, btc), out var cached) && Now() - cached.At < EstimateFor
                ? cached.Estimate
                : await client.Estimate(BaseUrl, keys, DepositCoin, depositNetwork, ReceiveCoin, receiveNetwork, btc, "receive", CancellationToken.None);
            var xmr = DepositFromEstimate(estimate, btc) ??
                      throw new PegasusException(null, $"Unexpected estimate for {btc} BTC: amount {estimate.Amount}, receive {estimate.Receive}");
            // Never trust the exchange's rate alone: it can promise more than the market and then pay at its real rate. The
            // XMR asked always covers the BTC due (plus the buffer) at the market price less the margin. Without a market
            // price no order is made, so Monero is never offered unchecked.
            decimal market;
            using (var timeout = new CancellationTokenSource(MarketRateTimeout))
                market = await (MarketRate ?? LowestMarketRate)(entry.InvoiceId, timeout.Token) is > 0m and var m
                    ? m
                    : throw new PegasusException(null, "No market price for XMR could be found to check Pegasus Swap's rate against");
            var floor = MinimumDeposit(btc, market);
            var deposit = Math.Max(RoundUp(xmr, AmountDecimals), floor);
            if (deposit > RoundUp(xmr, AmountDecimals))
                await Log(entry.InvoiceId,
                    $"Pegasus Swap's estimate asked {RoundUp(xmr, AmountDecimals)} XMR for {btc} BTC, more BTC per XMR than the market price of {market} BTC per XMR. " +
                    $"Asking {deposit} XMR instead, so the BTC is covered even if Pegasus Swap pays {MarketMarginPercent}% below the market price.");
            CheckLimits(estimate, deposit);
            var request = new PegasusCreateRequest
            {
                DepositCoin = DepositCoin,
                DepositAmount = deposit,
                DepositNetwork = depositNetwork,
                ReceiveAddress = btcAddress,
                ReceiveCoin = ReceiveCoin,
                ReceiveNetwork = receiveNetwork,
                RefundAddress = refund
            };
            var tx = await client.Create(BaseUrl, keys, request, CancellationToken.None);
            // The fixed rate can differ a little from the estimate: while the order pays less than is due, ask again for
            // proportionally more, a bounded number of times, and never show an order known to be short.
            for (var attempt = 1; tx.ReceiveAmount is > 0m and var paid && paid < btc; attempt++)
            {
                if (attempt >= MaxCreateAttempts)
                    throw new PegasusException(null, $"Pegasus Swap order {tx.OrderNumber} would pay {paid} BTC, less than the {btc} due, after {attempt} tries");
                await Log(entry.InvoiceId, $"Pegasus Swap order {tx.OrderNumber} would pay {paid} BTC, less than the {btc} due; asking again with more XMR.");
                request.DepositAmount = RoundUp(request.DepositAmount * btc / paid * 1.001m, AmountDecimals);
                CheckLimits(estimate, request.DepositAmount);
                tx = await client.Create(BaseUrl, keys, request, CancellationToken.None);
            }
            if (string.IsNullOrEmpty(tx.OrderNumber) || string.IsNullOrEmpty(tx.DepositAddress))
                throw new PegasusException(null, "The swap has no order number or deposit address");
            // Only a mainnet Monero address is ever shown: anything else could never be paid, or would lose the XMR.
            // The address checked is the one shown and saved: no stray whitespace from the API reaches the customer's wallet.
            var depositAddress = tx.DepositAddress.Trim();
            if (!AddressChecks.IsMoneroAddress(depositAddress))
                throw new PegasusException(null, $"Pegasus Swap order {tx.OrderNumber} gave a deposit address that is not a mainnet Monero address");
            // Its BTC amount must be stated and cover what is due: an order whose payout is unknown is never shown.
            if (tx.ReceiveAmount is not > 0m)
                throw new PegasusException(null, $"Pegasus Swap order {tx.OrderNumber} does not say how much BTC it pays");
            // The order must confirm it pays this invoice's address before its deposit address is shown.
            if (tx.ReceiveAddress != btcAddress)
                throw new PegasusException(null, string.IsNullOrEmpty(tx.ReceiveAddress)
                    ? $"The swap does not say where it pays; expected this invoice's address {btcAddress}"
                    : $"The swap pays {tx.ReceiveAddress}, not this invoice's address {btcAddress}");
            var amount = tx.DepositAmount is > 0m and var a ? RoundUp(a, AmountDecimals) : request.DepositAmount;
            // The customer sends what the order says: an order that asks less than the market floor is never shown.
            if (amount < floor)
                throw new PegasusException(null, $"Pegasus Swap order {tx.OrderNumber} asks {amount} XMR, less than the {floor} XMR that covers {btc} BTC at the market price");
            var now = Now();
            var payment = new PegasusPayment(tx.OrderNumber, depositAddress, tx.DepositMemo, amount, target, tx.Status ?? PegasusStatus.New, now, now, tx.ReceiveAmount, due);
            // Hidden until it is saved on the invoice (below): the checkout shows its address only then.
            var created = new Swap { Payment = payment, Unpersisted = true, PendingChecked = true };
            lock (entry)
                entry.Swaps.Add(created);
            await Log(entry.InvoiceId,
                $"Monero: send {amount} XMR to {payment.Address}" + (payment.Memo is null ? "" : $" with memo {payment.Memo}") +
                $". Pegasus Swap order {tx.OrderNumber} (fixed rate): " + (tx.ReceiveAmount is { } out_ ? $"{out_} BTC" : $"{btc} BTC asked") +
                $" to {btcAddress}, checked against the market price of {market} BTC per XMR. A swap that cannot complete is refunded in XMR to {refund}.");
            // Support can find the invoice by pasting the order number or the deposit address into the invoice search.
            await SearchTerms(entry.InvoiceId, created, payment.Address, tx.OrderNumber);
            await Save(entry);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not prepare a Monero payment for {Address}", btcAddress);
            bool log;
            lock (entry)
            {
                entry.Error = ex is PegasusException { Status: 400 } pe && Limit(pe.Message) is not null
                    ? "This order is outside the amounts Monero can pay right now. Please choose another payment method."
                    : "Paying with Monero is unavailable right now. Please try again shortly or choose another payment method.";
                entry.ErrorAt = Now();
                // The reason goes in the invoice's log (for the store, not the customer), once per distinct reason.
                log = entry.LoggedError != ex.Message;
                entry.LoggedError = ex.Message;
            }
            if (log)
                await Log(entry.InvoiceId, $"Could not get a Monero deposit address from Pegasus Swap: {ex.Message}", InvoiceEventData.EventSeverity.Warning);
        }
    }

    async Task Recheck(Entry entry, Swap swap)
    {
        var payment = swap.Payment;
        var updated = payment with { CheckedAt = Now() };
        var changed = false;
        try
        {
            if (await Keys(entry.StoreId, entry.Config) is { } keys)
            {
                using var timeout = new CancellationTokenSource(RecheckTimeout);
                var tx = await client.Get(BaseUrl, keys, payment.OrderNumber, timeout.Token);
                updated = updated with { PayoutBtc = tx.PayoutAmount is > 0m ? tx.PayoutAmount : payment.PayoutBtc };
                // A missing or unreadable status keeps the last one, so a funded order never looks new again.
                updated = updated with { Status = tx.Status ?? payment.Status };
                changed = updated.Status != payment.Status;
                if (changed)
                    await Log(entry.InvoiceId, $"Pegasus Swap order {payment.OrderNumber}: {PegasusStatus.Name(updated.Status)}" +
                                               (updated.Status == PegasusStatus.Success && updated.PayoutBtc is { } paid ? $", paid out {paid} BTC" : ""),
                        updated.Status is PegasusStatus.Error or PegasusStatus.Stuck or PegasusStatus.Pause or PegasusStatus.Refund or PegasusStatus.Overdue
                            ? InvoiceEventData.EventSeverity.Warning
                            : InvoiceEventData.EventSeverity.Info);
                changed |= updated.PayoutBtc != payment.PayoutBtc;
                changed |= await LogTx(entry.InvoiceId, swap, tx.DepositTxId, "Customer's XMR deposit transaction");
                changed |= await LogTx(entry.InvoiceId, swap, tx.PayoutTxId, "Pegasus Swap's BTC payout transaction");
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not check Pegasus Swap order {OrderNumber}", payment.OrderNumber);
        }
        lock (entry)
            swap.Payment = updated;
        changed |= await SyncPending(entry, swap);
        if (changed)
            await Save(entry);
    }

    /// <summary>
    /// Keeps the invoice in step with the order. Once the exchange has the XMR and is swapping, a pending payment for the
    /// BTC the order promised is recorded: the invoice shows as Processing, but only the real BTC, once it has its
    /// confirmations, settles it. The pending payment is retired once settled BTC covers the order (what the exchange
    /// says it paid out, so a short payout leaves the invoice short rather than settled), or if the order is refunded,
    /// goes overdue or never pays out. If it cannot be recorded, the invoice is kept open meanwhile so it does not expire.
    /// A failed write is tried again on every round of <see cref="FollowAll"/> until it is done. True when something was done.
    /// </summary>
    async Task<bool> SyncPending(Entry entry, Swap swap)
    {
        if (pendingPayments is null)
            return false;
        bool add, hold, first, check, retire, watch;
        PegasusPayment payment;
        var now = Now();
        lock (entry)
        {
            add = swap.NeedsAdd;
            hold = swap.NeedsHold(now);
            first = swap.HeldUntil == default;
            check = swap.NeedsPendingCheck;
            retire = swap.NeedsRetire;
            watch = swap.Watched && now - swap.SyncedAt >= SyncEvery;
            payment = swap.Payment;
        }
        var changed = false;
        if (add && await pendingPayments.Sync(entry.InvoiceId, entry.PaymentMethodId, payment.OrderNumber, payment.PendingBtc, payment.Created,
                payment.PayoutBtc, first: true))
        {
            // Recorded (or one already there brought in line): from here it is watched, and no hold is needed.
            lock (entry)
            {
                swap.PendingAdded = true;
                swap.PendingRetired = false;
                swap.PendingChecked = true;
                swap.SyncedAt = now;
            }
            return true;
        }
        if (check)
        {
            switch (await pendingPayments.SyncExisting(entry.InvoiceId, entry.PaymentMethodId, payment.OrderNumber, payment.PendingBtc, payment.Created,
                        payment.PayoutBtc))
            {
                case LegacyPending.Found:
                    // Brought in line with the BTC on the invoice just now; from here it is watched like any recorded one.
                    lock (entry)
                    {
                        swap.PendingAdded = true;
                        swap.PendingRetired = false;
                        swap.PendingChecked = true;
                        swap.SyncedAt = now;
                    }
                    watch = false;
                    changed = true;
                    break;
                case LegacyPending.None:
                    lock (entry)
                        swap.PendingChecked = true;
                    changed = true;
                    break;
            }
        }
        if (hold)
        {
            var until = payment.Created + FollowFor < now + HoldFor ? payment.Created + FollowFor : now + HoldFor;
            switch (await pendingPayments.Hold(entry.InvoiceId, payment.OrderNumber, until, first))
            {
                case HoldResult.Held:
                    lock (entry)
                        swap.HeldUntil = until;
                    changed = true;
                    break;
                case HoldResult.NotOpen:
                    lock (entry)
                        swap.HoldDone = true;
                    changed = true;
                    break;
            }
        }
        if (retire && await pendingPayments.Retire(entry.InvoiceId, entry.PaymentMethodId, payment.OrderNumber,
                swap.GaveUp
                    ? payment.Status == PegasusStatus.Success
                        ? $"Pegasus Swap order {payment.OrderNumber} paid out and has been followed for {FollowFor.TotalHours:0} hours; the BTC it sent counts on its own"
                        : $"Pegasus Swap order {payment.OrderNumber} has not paid out within {FollowFor.TotalHours:0} hours"
                    : $"Pegasus Swap order {payment.OrderNumber} is {PegasusStatus.Name(payment.Status)}"))
        {
            lock (entry)
                swap.PendingRetired = true;
            return true;
        }
        // The listener retires it as the BTC settles; this catches a retirement that failed there, and makes it count again
        // if that BTC is demoted. Nothing to save: it is worked out again from the invoice each time.
        if (watch && await pendingPayments.Sync(entry.InvoiceId, entry.PaymentMethodId, payment.OrderNumber, payment.PendingBtc, payment.Created,
                payment.PayoutBtc, first: false))
        {
            lock (entry)
                swap.SyncedAt = now;
        }
        return changed;
    }

    /// <summary>Follows every open swap, whether or not anyone is looking at the checkout. Called by <see cref="PegasusTracker"/>.</summary>
    public async Task FollowAll(CancellationToken cancellationToken)
    {
        var now = Now();
        // A few invoices at a time, so one slow order never holds up the others (each keeps its own gate).
        using var slots = new SemaphoreSlim(FollowConcurrency);
        await Task.WhenAll(_entries.Values.ToArray().Select(async entry =>
        {
            await slots.WaitAsync(CancellationToken.None);
            try
            {
                if (!cancellationToken.IsCancellationRequested)
                    await Follow(entry, now);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not follow the Pegasus Swap orders of invoice {InvoiceId}", entry.InvoiceId);
            }
            finally
            {
                slots.Release();
            }
        }));
        Forget(now);
    }

    async Task Follow(Entry entry, DateTimeOffset now)
    {
        {
            Swap[] open, unsaved, unsynced;
            var saved = false;
            lock (entry)
            {
                if (entry.Running is { IsCompleted: false })
                    return;
                open = entry.Swaps.Where(s => s.Polled && now - s.Payment.Created < FollowFor && now - s.Payment.CheckedAt > RecheckEvery).ToArray();
                // A day on, an order that never paid out stops holding the invoice in Processing.
                foreach (var s in entry.Swaps.Where(s => !s.GaveUp && now - s.Payment.Created >= FollowFor))
                {
                    s.GaveUp = true;
                    saved = true;
                }
                unsaved = entry.Swaps.Where(s => { lock (s.UnsavedTerms) return s.UnsavedTerms.Count > 0; }).ToArray();
                unsynced = entry.Swaps.Where(s => !open.Contains(s) && (s.NeedsAdd || s.NeedsHold(now) || s.NeedsPendingCheck || s.NeedsRetire || s.Watched)).ToArray();
                saved |= entry.Unsaved;
            }
            foreach (var swap in unsaved)
                saved |= await SearchTerms(entry.InvoiceId, swap);
            foreach (var swap in unsynced)
                saved |= await SyncPending(entry, swap);
            if (saved)
                await Save(entry);
            if (open.Length == 0)
                return;
            // Through the same per-invoice gate as the checkout's rechecks, so two answers for one order never race.
            Task run;
            lock (entry)
            {
                if (entry.Running is { IsCompleted: false })
                    return;
                run = entry.Running = Task.Run(async () =>
                {
                    foreach (var swap in open)
                        await Recheck(entry, swap);
                });
            }
            await run;
        }
    }

    /// <summary>
    /// Picks up the swaps saved on invoices BTCPay still monitors (after a restart or an update).
    /// False when some could not be listed: <see cref="PegasusTracker"/> calls it again until it succeeds.
    /// </summary>
    public async Task<bool> Restore(StoreRepository storeRepository, CancellationToken cancellationToken)
    {
        bool complete = true, listed = true;
        foreach (var chain in SwapSourceChain.PaymentMethods.Where(c => c.Provider == SwapProvider.Pegasus))
        {
            InvoiceEntity[] invoices;
            try
            {
                invoices = await invoiceRepository.GetMonitoredInvoices(chain.PaymentMethodId, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not list invoices to resume Pegasus Swap orders for {Chain}; trying again shortly", chain.Name);
                complete = listed = false;
                continue;
            }
            foreach (var invoice in invoices)
            {
                try
                {
                    if (invoice.GetPaymentPrompt(chain.PaymentMethodId)?.Details is not { } details)
                        continue;
                    var saved = details.ToObject<SwapToBtcPromptDetails>(DetailsSerializer)?.PegasusSwaps;
                    if (saved is not { Count: > 0 })
                        continue;
                    var config = await storeRepository.GetSettingAsync<SwapToBtcPaymentMethodConfig>(invoice.StoreId, Controllers.UISwapStoreController.StoreSettingName)
                                 ?? new SwapToBtcPaymentMethodConfig();
                    Restore(invoice.Id, invoice.StoreId, chain.PaymentMethodId, config, saved);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Only this invoice waits (no new order for it); a record that can never be read holds up no other.
                    logger.LogWarning(ex, "Could not resume the Pegasus Swap orders of invoice {InvoiceId}; trying again shortly", invoice.Id);
                    _unrestored[invoice.Id] = 0;
                    complete = false;
                }
            }
        }
        // Every invoice was listed: the ones that could not be read are held back one by one.
        if (listed)
            Restored = true;
        return complete;
    }

    /// <summary>Adds saved swaps to the invoice's entry (tests call it directly).</summary>
    /// <summary>
    /// Adds saved swaps to the invoice's entry (orders already followed are left as they are). Throws, adding none, when a
    /// saved swap cannot be read.
    /// </summary>
    public void Restore(string invoiceId, string storeId, PaymentMethodId pmi, SwapToBtcPaymentMethodConfig config, IEnumerable<PersistedPegasusSwap> saved)
    {
        static decimal? Btc(string? value) => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
        // Read every saved swap before adding any; until they can be read, no new order is made for the invoice.
        List<Swap> swaps;
        try
        {
            swaps = saved.Select(s =>
            {
                var swap = new Swap
                {
                    Payment = new PegasusPayment(s.OrderNumber, s.Address, s.Memo, decimal.Parse(s.Amount, CultureInfo.InvariantCulture), s.TargetSats,
                        s.Status, s.Created, DateTimeOffset.MinValue, Btc(s.ReceiveBtc), s.DueSats, Btc(s.PayoutBtc)),
                    PendingAdded = s.PendingAdded,
                    // Saved by 0.13.2 or earlier, a retirement done while the order was overdue stayed set when the XMR came
                    // late and a pending payment was recorded: that payment was then never retired. Only a refunded or
                    // overdue order keeps its retirement here; any other is checked again (retiring is idempotent, and
                    // the BTC on the invoice decides).
                    PendingRetired = s.PendingRetired && (!s.PendingAdded || s.Status is PegasusStatus.Refund or PegasusStatus.Overdue),
                    GaveUp = s.GaveUp,
                    HeldUntil = s.HeldUntil > 0 ? DateTimeOffset.FromUnixTimeSeconds(s.HeldUntil) : default,
                    HoldDone = s.HoldDone,
                    PendingChecked = s.PendingChecked
                };
                swap.LoggedTxs.UnionWith(s.LoggedTxs ?? []);
                swap.UnsavedTerms.UnionWith(s.UnsavedTerms ?? []);
                return swap;
            }).ToList();
        }
        catch
        {
            _unrestored[invoiceId] = 0;
            throw;
        }
        var entry = Enter(invoiceId, storeId, pmi);
        try
        {
            entry.Config = config;
            entry.Touched = Now();
            foreach (var swap in swaps)
                if (!entry.Swaps.Any(e => e.Payment.OrderNumber == swap.Payment.OrderNumber))
                    entry.Swaps.Add(swap);
        }
        finally
        {
            Monitor.Exit(entry);
        }
        _unrestored.TryRemove(invoiceId, out _);
    }

    /// <summary>
    /// Writes the invoice's swaps into its prompt details. True when they were written: the swaps written are then no longer
    /// <see cref="Swap.Unpersisted"/>, so the checkout can show them.
    /// </summary>
    async Task<bool> Save(Entry entry)
    {
        var gate = PromptDetailsGate.For(entry.InvoiceId);
        await gate.WaitAsync();
        try
        {
            Swap[] written;
            List<PersistedPegasusSwap> swaps;
            lock (entry)
            {
                entry.Unsaved = false;
                written = entry.Swaps.ToArray();
                swaps = written.Select(s => new PersistedPegasusSwap
                {
                    OrderNumber = s.Payment.OrderNumber,
                    Address = s.Payment.Address,
                    Memo = s.Payment.Memo,
                    Amount = s.Payment.Amount.ToString(CultureInfo.InvariantCulture),
                    TargetSats = s.Payment.TargetSats,
                    ReceiveBtc = s.Payment.ReceiveBtc?.ToString(CultureInfo.InvariantCulture),
                    DueSats = s.Payment.DueSats,
                    PayoutBtc = s.Payment.PayoutBtc?.ToString(CultureInfo.InvariantCulture),
                    HeldUntil = s.HeldUntil == default ? 0 : s.HeldUntil.ToUnixTimeSeconds(),
                    HoldDone = s.HoldDone,
                    PendingChecked = s.PendingChecked,
                    Status = s.Payment.Status,
                    Created = s.Payment.Created,
                    LoggedTxs = s.LoggedTxs.ToArray(),
                    UnsavedTerms = UnsavedOf(s),
                    PendingAdded = s.PendingAdded,
                    PendingRetired = s.PendingRetired,
                    GaveUp = s.GaveUp
                }).ToList();
            }
            if (WriteSwaps is not null)
                await WriteSwaps(entry.InvoiceId, entry.PaymentMethodId, swaps);
            else
            {
                var invoice = await invoiceRepository.GetInvoice(entry.InvoiceId);
                // Nowhere to save (the invoice is gone): its orders are never shown.
                if (invoice?.GetPaymentPrompt(entry.PaymentMethodId) is not { Details: { } details })
                    return false;
                var parsed = details.ToObject<SwapToBtcPromptDetails>(DetailsSerializer) ?? new SwapToBtcPromptDetails();
                parsed.PegasusSwaps = swaps;
                await invoiceRepository.UpdatePaymentDetails(entry.InvoiceId, entry.PaymentMethodId, Newtonsoft.Json.Linq.JObject.FromObject(parsed, DetailsSerializer));
            }
            lock (entry)
                foreach (var s in written)
                    s.Unpersisted = false;
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not save the Pegasus Swap orders of invoice {InvoiceId}; trying again shortly", entry.InvoiceId);
            lock (entry)
                entry.Unsaved = true;
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>True when the transaction was new.</summary>
    async Task<bool> LogTx(string invoiceId, Swap swap, string? txId, string what)
    {
        if (string.IsNullOrWhiteSpace(txId))
            return false;
        lock (swap.LoggedTxs)
        {
            if (!swap.LoggedTxs.Add(txId))
                return false;
        }
        await Log(invoiceId, $"{what}: {txId}");
        await SearchTerms(invoiceId, swap, txId);
        return true;
    }

    /// <summary>
    /// Makes the order findable from the invoice search. A failed write keeps the terms on the swap (saved with the invoice),
    /// and <see cref="FollowAll"/> tries them again, so the order number and transaction ids always end up searchable.
    /// </summary>
    async Task<bool> SearchTerms(string invoiceId, Swap swap, params string?[] terms)
    {
        var list = terms.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList();
        lock (swap.UnsavedTerms)
            list.AddRange(swap.UnsavedTerms.Where(t => !list.Contains(t, StringComparer.OrdinalIgnoreCase)));
        if (list.Count == 0)
            return true;
        try
        {
            await (WriteSearchTerms ?? invoiceRepository.AddSearchTerms)(invoiceId, list);
            lock (swap.UnsavedTerms)
                swap.UnsavedTerms.ExceptWith(list);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not add search terms to invoice {InvoiceId}; trying again later", invoiceId);
            lock (swap.UnsavedTerms)
                swap.UnsavedTerms.UnionWith(list);
            return false;
        }
    }

    static string[] UnsavedOf(Swap swap)
    {
        lock (swap.UnsavedTerms)
            return swap.UnsavedTerms.ToArray();
    }

    async Task Log(string invoiceId, string message, InvoiceEventData.EventSeverity severity = InvoiceEventData.EventSeverity.Info)
    {
        try
        {
            var logs = new InvoiceLogs();
            logs.Write(message, severity);
            await invoiceRepository.AddInvoiceLogs(invoiceId, logs);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not log to invoice {InvoiceId}", invoiceId);
        }
    }

    /// <summary>
    /// The invoice's entry, locked (the caller exits it). One that <see cref="Forget"/> took out after it was looked up is
    /// never used: the current one is, so no checkout works on an entry the tracker no longer sees.
    /// </summary>
    Entry Enter(string invoiceId, string storeId, PaymentMethodId pmi)
    {
        while (true)
        {
            var entry = _entries.GetOrAdd(invoiceId, _ => new Entry { InvoiceId = invoiceId, StoreId = storeId, PaymentMethodId = pmi });
            Monitor.Enter(entry);
            if (!entry.Removed)
                return entry;
            Monitor.Exit(entry);
        }
    }

    void Forget(DateTimeOffset now)
    {
        foreach (var (key, entry) in _entries.ToArray())
        {
            // Checked and taken out under the entry's lock, and only if this same entry is still the one mapped, so a
            // checkout that touched it meanwhile, or a replacement put in its place, is never taken out.
            lock (entry)
            {
                if (entry.Removed || now - entry.Touched <= ForgetAfter || entry.Unsaved || entry.Running is { IsCompleted: false } ||
                    !entry.Swaps.All(s => s.Done && UnsavedOf(s).Length == 0))
                    continue;
                if (_entries.TryRemove(new KeyValuePair<string, Entry>(key, entry)))
                    entry.Removed = true;
            }
        }
    }
}
