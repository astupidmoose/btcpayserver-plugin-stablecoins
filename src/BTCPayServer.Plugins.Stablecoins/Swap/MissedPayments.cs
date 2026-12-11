#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Logging;
using NBitcoin;
using NBXplorer;

namespace BTCPayServer.Plugins.Stablecoins.Swap;

/// <summary>A BTC output the store's wallet received at a swap invoice's address.</summary>
public record WalletCoin(OutPoint OutPoint, string Destination, decimal Amount, long Confirmations, DateTimeOffset Seen, string? KeyPath);

/// <summary>What the missed payments page can do for an invoice.</summary>
public enum MissedStep
{
    /// <summary>Nothing to do.</summary>
    None,
    /// <summary>BTC is in the wallet but not on the invoice, and confirmed: record it (and settle the invoice if it is covered).</summary>
    Record,
    /// <summary>BTC is in the wallet but not on the invoice, and not confirmed enough yet: come back later.</summary>
    Wait,
    /// <summary>The swap BTC is on the invoice, confirmed and covers it, but the invoice expired before it was counted: mark it settled.</summary>
    Settle
}

/// <summary>A swap invoice whose BTC reached the store's wallet but did not settle it.</summary>
public record MissedInvoice(
    InvoiceEntity Invoice,
    IReadOnlyList<(SwapToBtcPaymentMethodHandler Handler, WalletCoin Coin)> Unrecorded,
    int ConfirmationsRequired,
    MissedStep Step)
{
    public IEnumerable<WalletCoin> Ready => Unrecorded.Where(u => u.Coin.Confirmations >= ConfirmationsRequired).Select(u => u.Coin);
}

/// <summary>
/// Finds and repairs swap invoices whose BTC reached the store's wallet but that expired without counting it, as every swap
/// invoice did while the plugin could not record BTC (BTCPay 2.5 with plugin 0.13.6 and older). BTCPay watches only new and
/// processing invoices, so a fixed plugin does not go back to these by itself.
/// Only confirmed BTC is recorded: an expired invoice is no longer watched, so an unconfirmed payment could be replaced
/// afterwards without the invoice noticing.
/// </summary>
public class MissedPaymentFinder(
    InvoiceRepository invoiceRepository,
    PaymentMethodHandlerDictionary handlers,
    BTCPayNetworkProvider networkProvider,
    ExplorerClientProvider explorerClientProvider,
    SwapToBtcListener listener,
    ILogger<MissedPaymentFinder> logger)
{
    /// <summary>How long to wait for BTCPay to count newly recorded BTC on an expired invoice before settling it.</summary>
    public static TimeSpan WatcherWait { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The most invoices one page looks at.</summary>
    public const int MaxInvoices = 1000;

    BTCPayNetwork Network => networkProvider.BTC;

    IEnumerable<SwapToBtcPaymentMethodHandler> SwapHandlers =>
        SwapSourceChain.PaymentMethods
            .Select(c => handlers.TryGetValue(c.PaymentMethodId, out var h) ? h as SwapToBtcPaymentMethodHandler : null)
            .OfType<SwapToBtcPaymentMethodHandler>();

    /// <summary>
    /// The store's swap invoices created since <paramref name="since"/> that the page can repair, newest first. Truncated when
    /// more than <see cref="MaxInvoices"/> invoices were created since then: only the newest were checked.
    /// </summary>
    public async Task<(List<MissedInvoice> Invoices, bool Truncated)> Find(string storeId, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var invoices = await invoiceRepository.GetInvoices(new InvoiceQuery
        {
            StoreId = [storeId],
            StartDate = since,
            Status = [InvoiceStatus.Expired.ToString(), InvoiceStatus.Settled.ToString()],
            IncludeAddresses = true,
            IncludeArchived = true,
            OrderByDesc = true,
            Take = MaxInvoices
        }, cancellationToken);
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
        return (found, invoices.Length >= MaxInvoices);
    }

    /// <summary>The BTC of this invoice's swap addresses that is not on the invoice, and what to do about it. Null for other invoices.</summary>
    async Task<MissedInvoice?> Inspect(InvoiceEntity invoice, Dictionary<string, WalletCoin[]> history, CancellationToken cancellationToken)
    {
        var state = invoice.GetInvoiceState();
        // Settled by BTCPay itself: nothing went wrong. Settled by hand: the BTC can still be added so the invoice shows it.
        if (state.Status == InvoiceStatus.Settled && state.ExceptionStatus != InvoiceExceptionStatus.Marked)
            return null;
        var unrecorded = new List<(SwapToBtcPaymentMethodHandler, WalletCoin)>();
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
            var recorded = invoice.GetPayments(false).Where(p => p.PaymentMethodId == pmi).Select(p => p.Id).ToHashSet();
            unrecorded.AddRange(MissedPayments.Unrecorded(coins, addresses, recorded).Select(c => (handler, c)));
        }
        if (!isSwap)
            return null;
        var required = MissedPayments.ConfirmationsToRecord(invoice.SpeedPolicy);
        var swapPayments = invoice.GetPayments(true).Where(p => SwapSourceChain.Find(p.PaymentMethodId) is not null).ToList();
        var step = MissedPayments.NextStep(
            unrecorded.Any(u => u.Item2.Confirmations >= required),
            unrecorded.Any(u => u.Item2.Confirmations < required),
            state,
            swapPayments.Count > 0,
            invoice.GetPayments(true).Select(p => p.Status));
        return new MissedInvoice(invoice, unrecorded, required, step);
    }

    /// <summary>Every output the wallet received, spent or not, with where it was paid to.</summary>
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
    /// Records the invoice's confirmed missing BTC, then marks the invoice settled if its swap BTC, all confirmed, covers it.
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

        var notes = new List<string>();
        var recorded = 0;
        foreach (var (handler, coin) in missed.Unrecorded.Where(u => u.Coin.Confirmations >= missed.ConfirmationsRequired))
        {
            await listener.RecordMissed(invoice, handler, coin.OutPoint, coin.Amount, coin.KeyPath);
            recorded++;
            notes.Add($"Recorded {coin.Amount} BTC in {coin.OutPoint} ({coin.Confirmations} confirmations), found in the store's wallet by the missed payments page.");
            logger.LogInformation("Recorded missed swap BTC {Outpoint} on invoice {InvoiceId}", coin.OutPoint, invoiceId);
        }

        invoice = recorded > 0 ? await WaitForWatcher(invoiceId, cancellationToken) : invoice;
        var state = invoice.GetInvoiceState();
        var swapPaid = invoice.GetPayments(true).Any(p => SwapSourceChain.Find(p.PaymentMethodId) is not null);
        var settled = false;
        if (MissedPayments.CanSettle(state, swapPaid, invoice.GetPayments(true).Select(p => p.Status)))
        {
            settled = await invoiceRepository.MarkInvoiceStatus(invoiceId, InvoiceStatus.Settled);
            if (settled)
                notes.Add("Marked settled from the missed payments page: the confirmed swap BTC covers the invoice.");
        }
        if (notes.Count > 0)
        {
            var logs = new InvoiceLogs();
            foreach (var note in notes)
                logs.Write(note, InvoiceEventData.EventSeverity.Info);
            await invoiceRepository.AddInvoiceLogs(invoiceId, logs);
        }
        var still = MissedPayments.Describe(invoice.GetInvoiceState(), invoice.IsUnderPaid);
        return (recorded > 0 || settled, MissedPayments.FixMessage(invoiceId, recorded, settled, still));
    }

    /// <summary>
    /// BTCPay updates an expired invoice's state (paid late, paid partial) after a payment is added. Marking it settled before
    /// that could be overwritten by that update, so this waits for it.
    /// </summary>
    async Task<InvoiceEntity> WaitForWatcher(string invoiceId, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + WatcherWait;
        while (true)
        {
            var invoice = await invoiceRepository.GetInvoice(invoiceId, true);
            if (MissedPayments.WatcherDone(invoice.GetInvoiceState(), invoice.IsUnderPaid) || DateTimeOffset.UtcNow >= deadline)
                return invoice;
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
    /// Confirmations needed before BTC is recorded on an expired invoice: the store's policy, and at least one, since BTCPay
    /// no longer watches the invoice for a replaced or double-spent payment.
    /// </summary>
    public static int ConfirmationsToRecord(SpeedPolicy speedPolicy) => Math.Max(1, SwapToBtcListener.ConfirmationRequired(speedPolicy, true));

    public static MissedStep NextStep(bool anyReady, bool anyWaiting, InvoiceState state, bool swapPaid, IEnumerable<PaymentStatus> accounted) =>
        anyReady ? MissedStep.Record
        : anyWaiting ? MissedStep.Wait
        : CanSettle(state, swapPaid, accounted) ? MissedStep.Settle
        : MissedStep.None;

    /// <summary>
    /// An expired invoice that swap BTC paid in full (BTCPay says "paid late"), with every payment confirmed. Partly paid
    /// invoices, and those with a payment still confirming, are left for the merchant to decide.
    /// </summary>
    public static bool CanSettle(InvoiceState state, bool swapPaid, IEnumerable<PaymentStatus> accounted)
    {
        var statuses = accounted.ToList();
        return state is { Status: InvoiceStatus.Expired, ExceptionStatus: InvoiceExceptionStatus.PaidLate } &&
               swapPaid && statuses.Count > 0 && statuses.All(s => s == PaymentStatus.Settled);
    }

    /// <summary>Whether BTCPay has counted the payments on the invoice: an expired one becomes paid late, or paid partial if short.</summary>
    public static bool WatcherDone(InvoiceState state, bool underPaid) =>
        state.Status != InvoiceStatus.Expired ||
        state.ExceptionStatus == (underPaid ? InvoiceExceptionStatus.PaidPartial : InvoiceExceptionStatus.PaidLate);

    public static string Describe(InvoiceState state, bool underPaid) => state switch
    {
        { Status: InvoiceStatus.Settled } => "settled",
        { Status: InvoiceStatus.Expired } when underPaid && state.ExceptionStatus == InvoiceExceptionStatus.PaidPartial => "expired and partly paid: check it and settle it by hand if the amount is acceptable",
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
