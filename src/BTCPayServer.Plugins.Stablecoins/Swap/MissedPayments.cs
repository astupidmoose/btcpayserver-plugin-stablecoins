#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NBitcoin;
using NBXplorer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Stablecoins.Swap;

/// <summary>A BTC output the store's wallet received at a swap invoice's address.</summary>
public record WalletCoin(OutPoint OutPoint, string Destination, decimal Amount, long Confirmations, DateTimeOffset Seen, string? KeyPath);

/// <summary>What the missed payments page can do for an invoice.</summary>
public enum MissedStep
{
    /// <summary>Nothing to do.</summary>
    None,
    /// <summary>
    /// BTC is in the wallet but not on the invoice and confirmed, or a recorded payment's saved state is behind the node:
    /// record or update it (and settle the invoice if it is covered).
    /// </summary>
    Record,
    /// <summary>BTC is in the wallet, on the invoice or not, without enough confirmations yet: come back later.</summary>
    Wait,
    /// <summary>The swap BTC is on the invoice, confirmed and covers it, but the invoice expired before it was counted: mark it settled.</summary>
    Settle
}

/// <summary>How the invoice's counted payments compare with the node.</summary>
public enum PaymentsCheck
{
    /// <summary>Every counted payment is swap BTC that the wallet has, for the same amount, with enough confirmations.</summary>
    Confirmed,
    /// <summary>Every counted payment is swap BTC that the wallet has, but some need more confirmations.</summary>
    Confirming,
    /// <summary>
    /// No counted payment, or one the page cannot check: another payment method, a pending Monero payment, or BTC the
    /// wallet does not have (replaced) or has for another amount.
    /// </summary>
    Unverified
}

/// <summary>A payment the invoice counts, as the page checks it.</summary>
public record CountedPayment(string Id, PaymentMethodId PaymentMethodId, bool Swap, decimal Value, PaymentStatus Status);

/// <summary>What happened to an invoice the page marked settled, read back from the database just after.</summary>
public enum SettleOutcome
{
    /// <summary>Still settled, with the same payments that were checked.</summary>
    Held,
    /// <summary>BTCPay wrote another status over it (an update it had started before the invoice was marked).</summary>
    Overwritten,
    /// <summary>Still settled, but its payments changed while it was being marked: the merchant should look at it.</summary>
    PaymentsChanged
}

/// <summary>A swap invoice whose BTC reached the store's wallet but did not settle it.</summary>
public record MissedInvoice(
    InvoiceEntity Invoice,
    IReadOnlyList<(SwapToBtcPaymentMethodHandler Handler, WalletCoin Coin)> Unrecorded,
    int ConfirmationsRequired,
    PaymentsCheck Payments,
    bool Stale,
    MissedStep Step)
{
    public IEnumerable<WalletCoin> Ready => Unrecorded.Where(u => u.Coin.Confirmations >= ConfirmationsRequired).Select(u => u.Coin);
}

/// <summary>One page of the search: the invoices found, how many were checked, and where to continue when not all were.</summary>
public record MissedSearch(List<MissedInvoice> Invoices, int Checked, DateTimeOffset? ContinueBefore);

/// <summary>
/// Finds and repairs swap invoices whose BTC reached the store's wallet but that expired without counting it, as every swap
/// invoice did while the plugin could not record BTC (BTCPay 2.5 with plugin 0.13.6 and older). BTCPay watches only new and
/// processing invoices, so a fixed plugin does not go back to these by itself.
/// Only confirmed BTC is recorded, and an invoice is settled only when the node confirms every payment it counts: an expired
/// invoice is no longer watched, so an unconfirmed payment could be replaced afterwards without the invoice noticing.
/// </summary>
public class MissedPaymentFinder(
    InvoiceRepository invoiceRepository,
    PaymentMethodHandlerDictionary handlers,
    BTCPayNetworkProvider networkProvider,
    ExplorerClientProvider explorerClientProvider,
    SwapToBtcListener listener,
    MissedPaymentSettler settler,
    ILogger<MissedPaymentFinder> logger)
{
    /// <summary>How long to wait for BTCPay to count newly recorded or updated BTC on an expired invoice before settling it.</summary>
    public static TimeSpan WatcherWait { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long after marking an invoice settled to read it back, to catch a BTCPay update that was already under way.</summary>
    public static TimeSpan SettleCheckDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The most invoices one page checks; the page then links to the older ones.</summary>
    public const int MaxInvoices = 5000;

    /// <summary>Invoices loaded from the database at a time.</summary>
    public const int Chunk = 250;

    BTCPayNetwork Network => networkProvider.BTC;

    IEnumerable<SwapToBtcPaymentMethodHandler> SwapHandlers =>
        SwapSourceChain.PaymentMethods
            .Select(c => handlers.TryGetValue(c.PaymentMethodId, out var h) ? h as SwapToBtcPaymentMethodHandler : null)
            .OfType<SwapToBtcPaymentMethodHandler>();

    /// <summary>
    /// The store's swap invoices created between <paramref name="since"/> and <paramref name="until"/> that the page can
    /// repair, newest first. Checks at most <see cref="MaxInvoices"/> invoices; when there are more, says where to continue.
    /// </summary>
    public async Task<MissedSearch> Find(string storeId, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken)
    {
        var (invoices, more) = await MissedPayments.Scan((skip, take) => invoiceRepository.GetInvoices(new InvoiceQuery
        {
            StoreId = [storeId],
            StartDate = since,
            EndDate = until,
            Status = [InvoiceStatus.Expired.ToString(), InvoiceStatus.Settled.ToString()],
            IncludeAddresses = true,
            IncludeArchived = true,
            OrderByDesc = true,
            Skip = skip,
            Take = take
        }, cancellationToken), i => i.Id, Chunk, MaxInvoices);
        var history = new Dictionary<string, WalletCoin[]>();
        var found = new List<MissedInvoice>();
        foreach (var invoice in invoices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await Inspect(invoice, history, cancellationToken) is { Step: not MissedStep.None } missed)
                    found.Add(missed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not check invoice {InvoiceId} for missed swap payments", invoice.Id);
            }
        }
        return new MissedSearch(found, invoices.Count, more ? MissedPayments.ContinueBefore(invoices.Select(i => i.InvoiceTime)) : null);
    }

    /// <summary>
    /// The BTC of this invoice's swap addresses that is not on the invoice, how its counted payments compare with the
    /// wallet, and what to do about it. Null for other invoices. <paramref name="history"/> caches the wallet per account.
    /// </summary>
    public async Task<MissedInvoice?> Inspect(InvoiceEntity invoice, Dictionary<string, WalletCoin[]> history, CancellationToken cancellationToken)
    {
        var state = invoice.GetInvoiceState();
        // Settled by BTCPay itself: nothing went wrong. Settled by hand: the BTC can still be added so the invoice shows it.
        if (state.Status == InvoiceStatus.Settled && state.ExceptionStatus != InvoiceExceptionStatus.Marked)
            return null;
        var unrecorded = new List<(SwapToBtcPaymentMethodHandler, WalletCoin)>();
        // The wallet's BTC at each swap payment method's addresses, to check the payments the invoice already counts.
        var walletCoins = new Dictionary<(PaymentMethodId, string), WalletCoin>();
        var isSwap = false;
        foreach (var handler in SwapHandlers)
        {
            var pmi = handler.PaymentMethodId;
            if (invoice.GetPaymentPrompt(pmi) is not { Activated: true, Details: not null } prompt)
                continue;
            isSwap = true;
            if (handler.ParsePaymentPromptDetails(prompt.Details).AccountDerivation is not { } derivation)
                continue;
            if (!history.TryGetValue(derivation, out var coins))
            {
                coins = await WalletCoins(derivation, cancellationToken);
                history.Add(derivation, coins);
            }
            var addresses = (invoice.Addresses ?? []).Where(a => a.PaymentMethodId == pmi).Select(a => a.Address).ToHashSet();
            foreach (var coin in coins.Where(c => addresses.Contains(c.Destination)))
                walletCoins.TryAdd((pmi, coin.OutPoint.ToString()), coin);
            var recorded = invoice.GetPayments(false).Where(p => p.PaymentMethodId == pmi).Select(p => p.Id).ToHashSet();
            unrecorded.AddRange(MissedPayments.Unrecorded(coins, addresses, recorded).Select(c => (handler, c)));
        }
        if (!isSwap)
            return null;
        var required = MissedPayments.ConfirmationsToRecord(invoice.SpeedPolicy);
        var counted = invoice.GetPayments(true)
            .Select(p => new CountedPayment(p.Id, p.PaymentMethodId, SwapSourceChain.Find(p.PaymentMethodId) is not null, p.Value, p.Status))
            .ToList();
        var check = MissedPayments.CheckPayments(counted, walletCoins, required);
        // Every recorded swap payment, the ones that stopped counting included: a replaced-looking payment can confirm later.
        var recordedSwap = invoice.GetPayments(false)
            .Where(p => SwapSourceChain.Find(p.PaymentMethodId) is not null)
            .Select(p => new CountedPayment(p.Id, p.PaymentMethodId, true, p.Value, p.Status))
            .ToList();
        var stale = MissedPayments.AnyStale(recordedSwap, walletCoins, required);
        var step = MissedPayments.NextStep(
            unrecorded.Any(u => u.Item2.Confirmations >= required),
            unrecorded.Any(u => u.Item2.Confirmations < required),
            stale,
            state,
            invoice.IsUnderPaid,
            check);
        return new MissedInvoice(invoice, unrecorded, required, check, stale, step);
    }

    /// <summary>Every output the wallet received, spent or not, with where it was paid to. Replaced transactions are left out.</summary>
    async Task<WalletCoin[]> WalletCoins(string derivation, CancellationToken cancellationToken)
    {
        var strategy = Network.NBXplorerNetwork.DerivationStrategyFactory.Parse(derivation);
        var history = await explorerClientProvider.GetExplorerClient(Network).GetTransactionsAsync(strategy, cancellation: cancellationToken);
        return history.ConfirmedTransactions.Transactions.Concat(history.UnconfirmedTransactions.Transactions)
            .SelectMany(t => t.Outputs
                .Where(o => o.Value.IsCompatible(Network))
                .Select(o => new WalletCoin(new OutPoint(t.TransactionId, o.Index), Network.GetTrackedDestination(o.ScriptPubKey),
                    o.Value.GetValue(Network), t.Confirmations, t.Timestamp, o.KeyPath?.ToString())))
            .ToArray();
    }

    /// <summary>
    /// Records the invoice's confirmed missing BTC and brings its recorded BTC up to date with the node, waits for BTCPay to
    /// count it, then checks the invoice again from the database and the node and marks it settled only if its swap BTC,
    /// all confirmed, covers it. Reads it back afterwards to catch a BTCPay update that overwrote the mark.
    /// Says on the invoice what was done. Returns a sentence for the page.
    /// </summary>
    public async Task<(bool Changed, string Message)> Fix(string storeId, string invoiceId, CancellationToken cancellationToken)
    {
        var invoice = await invoiceRepository.GetInvoice(invoiceId, true);
        if (invoice is null || invoice.StoreId != storeId)
            return (false, $"Invoice {invoiceId} was not found in this store.");
        var missed = await Inspect(invoice, new Dictionary<string, WalletCoin[]>(), cancellationToken);
        if (missed is null || missed.Step == MissedStep.None)
            return (false, $"Invoice {invoiceId} has nothing to fix.");
        if (missed.Step == MissedStep.Wait)
            return (false, $"Invoice {invoiceId}: the BTC needs {missed.ConfirmationsRequired} confirmation(s) first. Try again later.");

        var notes = new List<(string Text, InvoiceEventData.EventSeverity Severity)>();
        var recorded = 0;
        foreach (var (handler, coin) in missed.Unrecorded.Where(u => u.Coin.Confirmations >= missed.ConfirmationsRequired))
        {
            await listener.RecordMissed(invoice, handler, coin.OutPoint, coin.Amount, coin.KeyPath);
            recorded++;
            notes.Add(($"Recorded {coin.Amount} BTC in {coin.OutPoint} ({coin.Confirmations} confirmations), found in the store's wallet by the missed payments page.", InvoiceEventData.EventSeverity.Info));
            logger.LogInformation("Recorded missed swap BTC {Outpoint} on invoice {InvoiceId}", coin.OutPoint, invoiceId);
        }
        // The recorded payments' saved confirmations may be behind the node: BTCPay stopped updating them when the invoice expired.
        var refreshed = await invoiceRepository.GetInvoice(invoiceId, true) ?? invoice;
        foreach (var handler in SwapHandlers.Where(h => refreshed.GetPayments(false).Any(p => p.PaymentMethodId == h.PaymentMethodId)))
            await listener.RefreshMissed(refreshed, handler);

        // Always wait for BTCPay to count what is on the invoice now: a recorded or updated payment starts an update, and
        // the saved state may be behind the payments (a payment that stopped counting).
        var (current, counted) = await WaitForWatcher(invoiceId, cancellationToken);
        var settled = false;
        var outcome = "";
        if (counted)
        {
            // Checked again, from the database and the node, right before marking.
            var check = await Inspect(current, new Dictionary<string, WalletCoin[]>(), cancellationToken);
            if (check is { Step: MissedStep.Settle })
            {
                // Marked only if the invoice and its payments are still exactly what was just checked, in one locked
                // transaction: otherwise nothing is written and no settled event goes to the shop.
                var before = MissedPayments.Fingerprint(current.GetPayments(false));
                if (await settler.SettleIfUnchanged(invoiceId, before, cancellationToken))
                {
                    await Task.Delay(SettleCheckDelay, cancellationToken);
                    current = await invoiceRepository.GetInvoice(invoiceId, true);
                    switch (MissedPayments.AfterSettle(current.GetInvoiceState(), before, MissedPayments.Fingerprint(current.GetPayments(false))))
                    {
                        case SettleOutcome.Held:
                            settled = true;
                            notes.Add(("Marked settled from the missed payments page: the confirmed swap BTC covers the invoice.", InvoiceEventData.EventSeverity.Info));
                            break;
                        case SettleOutcome.PaymentsChanged:
                            settled = true;
                            outcome = " Its payments changed just after it was settled: check them.";
                            notes.Add(("Marked settled from the missed payments page; the invoice's payments changed just after: check them.", InvoiceEventData.EventSeverity.Warning));
                            break;
                        case SettleOutcome.Overwritten:
                            outcome = " BTCPay updated it just after it was settled, so it is no longer settled. Check it.";
                            notes.Add(("The missed payments page marked the invoice settled, but BTCPay changed its status just after: check it.", InvoiceEventData.EventSeverity.Warning));
                            break;
                    }
                }
                else
                {
                    current = await invoiceRepository.GetInvoice(invoiceId, true) ?? current;
                    outcome = " Its payments or status changed while it was being settled, so it was not settled. Try again in a minute.";
                }
            }
        }
        else
        {
            outcome = " BTCPay has not finished counting its payments yet, so it was not settled. Try again in a minute.";
        }
        if (notes.Count > 0)
        {
            var logs = new InvoiceLogs();
            foreach (var (text, severity) in notes)
                logs.Write(text, severity);
            await invoiceRepository.AddInvoiceLogs(invoiceId, logs);
        }
        var still = MissedPayments.Describe(current.GetInvoiceState(), current.IsUnderPaid);
        return (recorded > 0 || settled, MissedPayments.FixMessage(invoiceId, recorded, settled, still) + outcome);
    }

    /// <summary>
    /// BTCPay updates an expired invoice's state (paid late, paid partial) after a payment is added or changes. Marking it
    /// settled before that could be overwritten by that update, so this waits for it. Says whether it finished in time.
    /// </summary>
    async Task<(InvoiceEntity Invoice, bool Counted)> WaitForWatcher(string invoiceId, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + WatcherWait;
        while (true)
        {
            var invoice = await invoiceRepository.GetInvoice(invoiceId, true);
            if (MissedPayments.WatcherDone(invoice.GetInvoiceState(), invoice.IsUnderPaid, invoice.GetPayments(true).Count > 0))
                return (invoice, true);
            if (DateTimeOffset.UtcNow >= deadline)
                return (invoice, false);
            await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
        }
    }
}

/// <summary>The decisions of the missed payments page, without the database or the node, so they can be tested.</summary>
public static class MissedPayments
{
    /// <summary>The coins paid to <paramref name="addresses"/> that are not among the invoice's <paramref name="recorded"/> payments.</summary>
    public static List<WalletCoin> Unrecorded(IEnumerable<WalletCoin> coins, IReadOnlySet<string> addresses, IReadOnlySet<string> recorded) =>
        coins.Where(c => addresses.Contains(c.Destination) && !recorded.Contains(c.OutPoint.ToString()))
            .DistinctBy(c => c.OutPoint)
            .ToList();

    /// <summary>
    /// Confirmations needed before BTC is recorded on, or settles, an expired invoice: the store's policy, and at least one,
    /// since BTCPay no longer watches the invoice for a replaced or double-spent payment.
    /// </summary>
    public static int ConfirmationsToRecord(SpeedPolicy speedPolicy) => Math.Max(1, SwapToBtcListener.ConfirmationRequired(speedPolicy, true));

    /// <summary>
    /// Whether the node backs every payment the invoice counts: swap BTC that the wallet received at that payment method's
    /// addresses, for the same amount, with <paramref name="required"/> confirmations. Saved payment states are not trusted.
    /// </summary>
    public static PaymentsCheck CheckPayments(IReadOnlyList<CountedPayment> counted, IReadOnlyDictionary<(PaymentMethodId, string), WalletCoin> wallet, int required)
    {
        if (counted.Count == 0)
            return PaymentsCheck.Unverified;
        var confirming = false;
        foreach (var payment in counted)
        {
            if (!payment.Swap || !wallet.TryGetValue((payment.PaymentMethodId, payment.Id), out var coin) || coin.Amount != payment.Value)
                return PaymentsCheck.Unverified;
            if (coin.Confirmations < required || payment.Status != PaymentStatus.Settled)
                confirming = true;
        }
        return confirming ? PaymentsCheck.Confirming : PaymentsCheck.Confirmed;
    }

    /// <summary>
    /// A recorded swap payment the node confirms enough while its saved state is behind: still confirming, or no longer
    /// counted (it looked replaced, then confirmed). Pass every recorded swap payment, not only the counted ones.
    /// </summary>
    public static bool AnyStale(IEnumerable<CountedPayment> counted, IReadOnlyDictionary<(PaymentMethodId, string), WalletCoin> wallet, int required) =>
        counted.Any(p => p.Swap && p.Status != PaymentStatus.Settled &&
                         wallet.TryGetValue((p.PaymentMethodId, p.Id), out var coin) && coin.Amount == p.Value && coin.Confirmations >= required);

    public static MissedStep NextStep(bool anyReady, bool anyWaiting, bool anyStale, InvoiceState state, bool underPaid, PaymentsCheck payments) =>
        anyReady || anyStale ? MissedStep.Record
        : anyWaiting ? MissedStep.Wait
        : CanSettle(state, underPaid, payments) ? MissedStep.Settle
        : PaidLateAndCovered(state, underPaid) && payments == PaymentsCheck.Confirming ? MissedStep.Wait
        : MissedStep.None;

    /// <summary>
    /// An expired invoice that swap BTC paid in full (BTCPay says "paid late" and the counted amount covers it now), with the
    /// node confirming every payment it counts. Partly paid invoices, those with a payment still confirming, and those with
    /// payments the page cannot check are left for the merchant to decide.
    /// </summary>
    public static bool CanSettle(InvoiceState state, bool underPaid, PaymentsCheck payments) =>
        PaidLateAndCovered(state, underPaid) && payments == PaymentsCheck.Confirmed;

    static bool PaidLateAndCovered(InvoiceState state, bool underPaid) =>
        state is { Status: InvoiceStatus.Expired, ExceptionStatus: InvoiceExceptionStatus.PaidLate } && !underPaid;

    /// <summary>
    /// Whether BTCPay's saved state agrees with the invoice's counted payments: an expired invoice with payments becomes paid
    /// late, or paid partial if short. While it does not, an update is still due and would overwrite a settled mark.
    /// </summary>
    public static bool WatcherDone(InvoiceState state, bool underPaid, bool hasPayments) =>
        state.Status != InvoiceStatus.Expired ||
        state.ExceptionStatus == (!hasPayments ? InvoiceExceptionStatus.None
            : underPaid ? InvoiceExceptionStatus.PaidPartial : InvoiceExceptionStatus.PaidLate);

    /// <summary>
    /// The invoice's payments as one string, to see whether they changed: method, id, status, amount and saved details
    /// (confirmations included) of each. A payment can keep its status while its confirmations drop: high speed BTC
    /// without RBF stays settled at 0 confirmations.
    /// </summary>
    public static string Fingerprint(IEnumerable<PaymentEntity> payments) =>
        string.Join(";", payments.Select(p =>
                $"{p.PaymentMethodId}|{p.Id}|{p.Status}|{p.Value.ToString("G29", CultureInfo.InvariantCulture)}|{Canonical(p.Details)}")
            .Order(StringComparer.Ordinal));

    /// <summary>JSON with its properties sorted, so the same details give the same text however they were read.</summary>
    static string Canonical(JToken? token) => token is null ? "" : Sorted(token).ToString(Formatting.None);

    static JToken Sorted(JToken token) => token switch
    {
        JObject o => new JObject(o.Properties().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => new JProperty(p.Name, Sorted(p.Value)))),
        JArray a => new JArray(a.Select(Sorted)),
        _ => token.DeepClone()
    };

    /// <summary>
    /// Whether an invoice read inside the settling transaction may still be marked settled: still expired and paid late,
    /// covered by its current totals, and with exactly the payments that were checked against the node.
    /// </summary>
    public static bool StillSettleable(InvoiceState state, bool underPaid, string paymentsNow, string paymentsChecked) =>
        state is { Status: InvoiceStatus.Expired, ExceptionStatus: InvoiceExceptionStatus.PaidLate } && !underPaid &&
        paymentsNow == paymentsChecked;

    /// <summary>What the invoice read back after it was marked settled says about the mark.</summary>
    public static SettleOutcome AfterSettle(InvoiceState after, string paymentsBefore, string paymentsAfter) =>
        after is not { Status: InvoiceStatus.Settled, ExceptionStatus: InvoiceExceptionStatus.Marked } ? SettleOutcome.Overwritten
        : paymentsBefore != paymentsAfter ? SettleOutcome.PaymentsChanged
        : SettleOutcome.Held;

    /// <summary>
    /// Loads <paramref name="chunk"/> rows at a time until there are none left or <paramref name="max"/> were loaded, and says
    /// whether rows remain. Rows seen twice (the list shifted while it was read) are kept once.
    /// </summary>
    public static async Task<(List<T> Rows, bool More)> Scan<T>(Func<int, int, Task<T[]>> load, Func<T, string> id, int chunk, int max)
    {
        var rows = new List<T>();
        var seen = new HashSet<string>();
        var skip = 0;
        while (skip < max)
        {
            var take = Math.Min(chunk, max - skip);
            var page = await load(skip, take);
            foreach (var row in page)
                if (seen.Add(id(row)))
                    rows.Add(row);
            skip += page.Length;
            if (page.Length < take)
                return (rows, false);
        }
        return (rows, (await load(skip, 1)).Length > 0);
    }

    /// <summary>
    /// Where the next page starts when not every invoice was checked: the oldest one checked, which is checked again so that
    /// none created at the same moment is skipped.
    /// </summary>
    public static DateTimeOffset? ContinueBefore(IEnumerable<DateTimeOffset> checkedCreated) =>
        checkedCreated.Select(d => (DateTimeOffset?)d).Min();

    public static string Describe(InvoiceState state, bool underPaid) => state switch
    {
        { Status: InvoiceStatus.Settled } => "settled",
        { Status: InvoiceStatus.Expired } when underPaid => "expired and partly paid: check it and settle it by hand if the amount is acceptable",
        { Status: InvoiceStatus.Expired, ExceptionStatus: InvoiceExceptionStatus.PaidLate } => "paid late, not settled yet: a payment is still confirming, or BTCPay has not counted it yet. Try again in a minute",
        _ => $"{state.Status.ToString().ToLowerInvariant()}"
    };

    public static string FixMessage(string invoiceId, int recorded, bool settled, string state) =>
        (recorded, settled) switch
        {
            (0, true) => $"Invoice {invoiceId} marked settled.",
            (_, true) => $"Invoice {invoiceId}: recorded {recorded} BTC payment(s) and marked it settled.",
            (> 0, false) => $"Invoice {invoiceId}: recorded {recorded} BTC payment(s). It is now {state}.",
            _ => $"Invoice {invoiceId} is {state}."
        };
}

/// <summary>
/// Marks an invoice settled only if it is unchanged since it was checked, as BTCPay's own "Mark settled" does but with
/// that condition inside the same transaction. On PostgreSQL the invoice row and its payment rows are locked first
/// (<c>FOR UPDATE</c>): a payment update waits for the transaction, and a new payment, whose foreign key needs a share lock
/// on the invoice row, waits too. The settled event is published only after the write commits, exactly once.
/// </summary>
public class MissedPaymentSettler(ApplicationDbContextFactory dbContextFactory, InvoiceRepository invoiceRepository, EventAggregator eventAggregator)
{
    /// <summary>One call's settling write, kept across the database's retries.</summary>
    sealed class Attempt
    {
        /// <summary>PostgreSQL's number for the transaction that wrote the mark, once it is about to commit.</summary>
        public long? TransactionId;
        /// <summary>The event that transaction's mark sends.</summary>
        public InvoiceEvent? Event;
    }

    public async Task<bool> SettleIfUnchanged(string invoiceId, string paymentsChecked, CancellationToken cancellationToken)
    {
        // BTCPay's database retries on connection failures, which needs the whole transaction inside its execution
        // strategy (as BTCPay's own locked writes do): a transaction opened outside it is refused.
        // A failure can also come after the commit went through. The strategy then asks whether this call's own
        // transaction committed (by its number, not by the invoice's status, which a merchant's mark also sets) and,
        // if so, keeps its event instead of retrying.
        var attempt = new Attempt();
        await using var strategyContext = dbContextFactory.CreateContext();
        var settled = await strategyContext.Database.CreateExecutionStrategy().ExecuteAsync(
            attempt,
            (_, a, ct) => TrySettle(invoiceId, paymentsChecked, a, ct),
            async (_, a, ct) => new Microsoft.EntityFrameworkCore.Storage.ExecutionResult<InvoiceEvent?>(
                await Committed(a, ct), a.Event),
            cancellationToken);
        if (settled is null)
            return false;
        // Only after the write committed: this is what tells the shop the order is paid.
        eventAggregator.Publish(settled);
        return true;
    }

    /// <summary>The settled event to send if the invoice was marked settled, or null if nothing was written.</summary>
    async Task<InvoiceEvent?> TrySettle(string invoiceId, string paymentsChecked, Attempt attempt, CancellationToken cancellationToken)
    {
        await using var context = dbContextFactory.CreateContext();
        var relational = context.Database.IsRelational(); // false only for the tests' in-memory database
        await using var transaction = relational ? await context.Database.BeginTransactionAsync(cancellationToken) : null;
        if (relational)
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Invoices\" WHERE \"Id\" = {invoiceId} FOR UPDATE", cancellationToken);
            await context.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Payments\" WHERE \"InvoiceDataId\" = {invoiceId} FOR UPDATE", cancellationToken);
            // A retry: the earlier transaction has ended (it held these locks). If it committed, its mark is this call's.
            if (attempt.TransactionId is { } earlier && await Status(context, earlier, cancellationToken) == "committed")
                return attempt.Event;
        }
        attempt.TransactionId = null;
        attempt.Event = null;
        var row = await context.Invoices.Include(i => i.Payments).FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);
        if (row is null)
            return null;
        var invoice = invoiceRepository.ToEntity(row);
        var state = invoice.GetInvoiceState();
        if (!MissedPayments.StillSettleable(state, invoice.IsUnderPaid, MissedPayments.Fingerprint(invoice.GetPayments(false)), paymentsChecked))
            return null;
        row.Status = InvoiceStatus.Settled.ToString();
        row.ExceptionStatus = InvoiceExceptionStatus.Marked.ToString();
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            var settledEvent = WithPreviousStatus(new InvoiceEvent(invoiceRepository.ToEntity(row), InvoiceEvent.MarkedCompleted), state.Status);
            if (transaction is not null)
            {
                attempt.TransactionId = await context.Database
                    .SqlQuery<long>($"SELECT txid_current() AS \"Value\"").SingleAsync(cancellationToken);
                attempt.Event = settledEvent;
                await transaction.CommitAsync(cancellationToken);
            }
            return settledEvent;
        }
        catch (DbUpdateConcurrencyException)
        {
            return null; // Changed by someone else at the same moment: nothing written.
        }
    }

    /// <summary>Whether this call's own transaction committed, asked after a failure the database may retry.</summary>
    async Task<bool> Committed(Attempt attempt, CancellationToken cancellationToken)
    {
        if (attempt is not { TransactionId: { } id, Event: not null })
            return false;
        await using var context = dbContextFactory.CreateContext();
        return await Status(context, id, cancellationToken) == "committed";
    }

    /// <summary>PostgreSQL's status of a transaction: committed, aborted or in progress (null if too old to know).</summary>
    static async Task<string?> Status(ApplicationDbContext context, long transactionId, CancellationToken cancellationToken) =>
        await context.Database.SqlQuery<string?>($"SELECT txid_status({transactionId})::text AS \"Value\"").SingleAsync(cancellationToken);

    /// <summary>
    /// Sets the status before settling, as BTCPay's own "Mark settled" does from 2.5.0 (it puts back the stock an expired
    /// order held). BTCPay 2.4.5's event has no such field, so it is set only where it exists.
    /// </summary>
    internal static InvoiceEvent WithPreviousStatus(InvoiceEvent invoiceEvent, InvoiceStatus previous)
    {
        typeof(InvoiceEvent).GetProperty("PreviousStatus")?.SetValue(invoiceEvent, previous);
        return invoiceEvent;
    }
}
