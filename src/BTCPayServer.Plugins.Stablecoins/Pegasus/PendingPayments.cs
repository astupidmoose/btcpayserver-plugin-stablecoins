#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Stablecoins.Swap;
using BTCPayServer.Services.Invoices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Stablecoins.Pegasus;

public enum HoldResult
{
    /// <summary>The invoice is open until the time asked (or later).</summary>
    Held,
    /// <summary>The invoice is not waiting for payment (expired, paid, settled, invalid, or gone): nothing to keep open.</summary>
    NotOpen,
    /// <summary>Could not be done; try again.</summary>
    Failed
}

public enum LegacyPending
{
    /// <summary>The invoice has no pending payment for the order.</summary>
    None,
    /// <summary>It has one, now brought in line with the BTC on the invoice.</summary>
    Found,
    /// <summary>Could not be checked; try again.</summary>
    Failed
}

public interface IPendingPayments
{
    /// <summary>
    /// Brings the order's pending payment in line like <see cref="Sync"/>, but only if the invoice already has one (written
    /// by an earlier version, possibly without its order remembering it): never records a new one.
    /// </summary>
    Task<LegacyPending> SyncExisting(string invoiceId, PaymentMethodId pmi, string orderNumber, decimal btc, DateTimeOffset orderCreated, decimal? payoutBtc);
    /// <summary>
    /// Keeps an invoice that is still waiting for payment open until <paramref name="until"/>, without recording any
    /// payment: it neither expires nor counts as paid while the exchange swaps. Never shortens its expiry or its
    /// monitoring. <paramref name="first"/> logs why, once per order.
    /// </summary>
    Task<HoldResult> Hold(string invoiceId, string orderNumber, DateTimeOffset until, bool first);
    /// <summary>
    /// Records the order's pending payment, or makes it count again, while settled BTC does not cover the order; retires it
    /// once settled BTC does. False when it could not be done and should be tried again; true when done or not needed.
    /// </summary>
    Task<bool> Sync(string invoiceId, PaymentMethodId pmi, string orderNumber, decimal btc, DateTimeOffset orderCreated, decimal? payoutBtc, bool first);
    /// <summary>False when it could not be done and should be tried again; true when done or not needed.</summary>
    Task<bool> Retire(string invoiceId, PaymentMethodId pmi, string? orderNumber, string reason);
    /// <summary>
    /// Retires each pending payment that the settled BTC received since it was recorded covers in full. Other BTC reaching
    /// the address (a direct payment, a late payout of an older order) leaves a larger pending payment in place, and BTC
    /// that could still be replaced does not count until it settles.
    /// </summary>
    Task RetireCovered(string invoiceId, PaymentMethodId pmi, string reason);
}

/// <summary>
/// While the exchange swaps a customer's XMR, a Processing "pending payment" for the BTC the order promised is recorded
/// (<see cref="Sync"/>): the invoice shows as Processing (paid, not settled) as soon as the XMR is in. It never settles
/// the invoice: BTCPay settles only once settled BTC covers the amount due, and the pending payment is retired as soon as
/// the real BTC settles (or the order is refunded, goes overdue or never pays out), so a payout smaller than the order
/// promised leaves the invoice short rather than settled. If it cannot be recorded, the invoice is kept open meanwhile
/// (<see cref="Hold"/>) so it does not expire.
/// </summary>
public class PendingPayments(
    ApplicationDbContextFactory dbContextFactory,
    PaymentService paymentService,
    InvoiceRepository invoiceRepository,
    PaymentMethodHandlerDictionary handlers,
    EventAggregator eventAggregator,
    ILogger<PendingPayments> logger) : IPendingPayments
{
    public static string PaymentId(string orderNumber) => "pegasus-" + orderNumber;

    public async Task<LegacyPending> SyncExisting(string invoiceId, PaymentMethodId pmi, string orderNumber, decimal btc, DateTimeOffset orderCreated,
        decimal? payoutBtc)
    {
        try
        {
            var invoice = await invoiceRepository.GetInvoice(invoiceId);
            // Payment rows are never deleted (retiring only stops them counting), so one seen here is still there for Sync,
            // which then never records another.
            if (invoice?.GetPayments(false).Any(p => p.PaymentMethodId == pmi && p.Id == PaymentId(orderNumber)) != true)
                return LegacyPending.None;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not look for an earlier pending Monero payment on invoice {InvoiceId}; trying again later", invoiceId);
            return LegacyPending.Failed;
        }
        return await Sync(invoiceId, pmi, orderNumber, btc, orderCreated, payoutBtc, first: true) ? LegacyPending.Found : LegacyPending.Failed;
    }

    public async Task<HoldResult> Hold(string invoiceId, string orderNumber, DateTimeOffset until, bool first)
    {
        try
        {
            InvoiceEntity? held = null;
            InvoiceStatus status;
            for (var attempt = 1; ; attempt++)
            {
                await using var ctx = dbContextFactory.CreateContext();
                var data = await ctx.Invoices.FindAsync(invoiceId);
                if (data is null)
                    return HoldResult.NotOpen;
                var invoice = data.GetBlob();
                status = invoice.Status;
                if (!KeepOpen(invoice, until))
                    break;
                data.SetBlob(invoice);
                try
                {
                    await ctx.SaveChangesAsync();
                    held = invoice;
                    break;
                }
                catch (DbUpdateConcurrencyException) when (attempt < 5)
                {
                    // BTCPay changed the invoice meanwhile (a payment, a status): read it again.
                }
            }
            if (status != InvoiceStatus.New)
            {
                if (first && status == InvoiceStatus.Expired)
                    await Log(invoiceId, $"Pegasus Swap order {orderNumber} reported the customer's XMR after the invoice expired. When the BTC arrives, " +
                                         "the invoice shows as paid late: mark it settled if the customer paid in time.", InvoiceEventData.EventSeverity.Warning);
                return HoldResult.NotOpen;
            }
            if (held is not null)
            {
                eventAggregator.Publish(new InvoiceDataChangedEvent(held));
                // BTCPay only checks expiry when it was first due: ask again once the new time has passed.
                _ = CheckAfter(invoiceId, until);
            }
            if (first)
                await Log(invoiceId, $"Pegasus Swap order {orderNumber} has the customer's XMR, but its pending payment could not be " +
                                     $"recorded yet. The invoice is kept open until {until.UtcDateTime:yyyy-MM-dd HH:mm} UTC meanwhile " +
                                     "(longer if it is still swapping).");
            return HoldResult.Held;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not keep invoice {InvoiceId} open for Pegasus Swap order {OrderNumber}; trying again later", invoiceId, orderNumber);
            return HoldResult.Failed;
        }
    }

    /// <summary>
    /// Moves a still-waiting invoice's expiry to <paramref name="until"/> (never earlier), and its monitoring to at least an
    /// hour after, never shortening it, so late BTC is still seen. False when nothing changed: not waiting for payment, or
    /// already open that long.
    /// </summary>
    public static bool KeepOpen(InvoiceEntity invoice, DateTimeOffset until)
    {
        if (invoice.Status != InvoiceStatus.New || invoice.ExpirationTime >= until)
            return false;
        invoice.ExpirationTime = until;
        if (invoice.MonitoringExpiration < until + TimeSpan.FromHours(1))
            invoice.MonitoringExpiration = until + TimeSpan.FromHours(1);
        return true;
    }

    async Task CheckAfter(string invoiceId, DateTimeOffset until)
    {
        var delay = until - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1);
        if (delay > TimeSpan.Zero)
            await Task.Delay(delay);
        eventAggregator.Publish(new InvoiceNeedUpdateEvent(invoiceId));
    }

    public static bool IsPending(PaymentEntity payment, SwapToBtcPaymentMethodHandler handler) =>
        payment.PaymentMethodId == handler.PaymentMethodId && handler.ParsePaymentDetails(payment.Details).PendingOrder is not null;

    /// <summary>
    /// Whether the real BTC received since <paramref name="since"/> adds up to <paramref name="btc"/>. Only then can it be
    /// the order's payout: dust, or a late payout of an older (smaller) order, is not enough.
    /// </summary>
    public static bool Covers(IEnumerable<(DateTimeOffset Received, decimal Value)> real, DateTimeOffset since, decimal btc) =>
        real.Where(p => p.Received >= since).Sum(p => p.Value) >= btc;

    /// <summary>
    /// Real BTC that can no longer be replaced: only this retires a pending payment, which nothing would bring back if the
    /// BTC that retired it were double spent.
    /// </summary>
    static IEnumerable<(DateTimeOffset, decimal)> Settled(IEnumerable<PaymentEntity> payments, SwapToBtcPaymentMethodHandler handler) =>
        payments.Where(p => p.Status == PaymentStatus.Settled && !IsPending(p, handler)).Select(p => (p.ReceivedTime, p.Value));

    /// <summary>
    /// Brings the order's pending payment in line with the BTC on the invoice. It counts while the settled BTC received
    /// since the order was made does not cover the order (what the exchange says it paid out when it says so, so a short
    /// payout lets the customer pay the rest, otherwise <paramref name="btc"/>), and stops counting once it does. Settled
    /// BTC can still be demoted (a reorganization): the pending payment then counts again while the invoice still waits
    /// for payment. Unconfirmed BTC never stands in for it, since it could be replaced. A pending payment is recorded on
    /// an invoice still waiting for payment (New, or Processing, which BTC that could still be replaced may have caused),
    /// never on one that expired: XMR the exchange only reports after expiry is left for the BTC itself, which shows the
    /// invoice as paid late, and for Other Chains, Missed swap payments, which needs the invoice free of pending payments.
    /// One already recorded is made to count again on an expired invoice too. Never on a settled or invalid invoice. Safe
    /// to call any number of times.
    /// </summary>
    public async Task<bool> Sync(string invoiceId, PaymentMethodId pmi, string orderNumber, decimal btc, DateTimeOffset orderCreated,
        decimal? payoutBtc, bool first)
    {
        try
        {
            if (!handlers.TryGetValue(pmi, out var h) || h is not SwapToBtcPaymentMethodHandler handler || btc <= 0m)
                return true;
            var invoice = await invoiceRepository.GetInvoice(invoiceId);
            if (invoice is null)
                return true;
            var payments = invoice.GetPayments(false).Where(p => p.PaymentMethodId == pmi).ToList();
            var existing = payments.FirstOrDefault(p => p.Id == PaymentId(orderNumber));
            var need = payoutBtc is > 0m and var paid ? Math.Min(paid, btc) : btc;
            if (Covers(Settled(payments, handler), orderCreated, need))
                return existing is not { Accounted: true } ||
                       await Retire(invoiceId, pmi, orderNumber, $"the BTC of Pegasus Swap order {orderNumber} arrived and settled");
            var expired = invoice.Status == InvoiceStatus.Expired;
            var waiting = invoice.Status is InvoiceStatus.New or InvoiceStatus.Processing || expired;
            if (existing is { Accounted: true })
            {
                // Recorded by an earlier try that failed afterwards: make sure the invoice is looked at again.
                if (first)
                    eventAggregator.Publish(new InvoiceNeedUpdateEvent(invoiceId));
                return true;
            }
            if (!waiting)
                return true;
            if (existing is null && expired)
            {
                if (first)
                    await Log(invoiceId, $"Pegasus Swap order {orderNumber} reported the customer's XMR after the invoice expired, so it is not " +
                                         "marked as paid yet. When the BTC arrives the invoice shows as paid late: if the customer paid in time, " +
                                         "settle it under Other Chains, Missed swap payments once the BTC has its confirmations.",
                        InvoiceEventData.EventSeverity.Warning);
                return true;
            }
            if (existing is not null)
            {
                existing.Status = PaymentStatus.Processing;
                await paymentService.UpdatePayments([existing]);
                eventAggregator.Publish(new InvoiceNeedUpdateEvent(invoiceId));
                await Log(invoiceId, $"Pending payment of Pegasus Swap order {orderNumber} counted again: no settled BTC on the invoice replaces it.");
                return true;
            }
            var data = new SwapToBtcPaymentData { PendingOrder = orderNumber };
            var paymentData = new PaymentData
            {
                Id = PaymentId(orderNumber),
                Created = DateTimeOffset.UtcNow,
                Status = PaymentStatus.Processing,
                Amount = btc,
                Currency = handler.Network.CryptoCode
            }.Set(invoice, handler, data);
            var payment = await paymentService.AddPayment(paymentData);
            if (payment is null)
                return true;
            // The event first: the invoice turns Processing even if the log write below fails.
            eventAggregator.Publish(new InvoiceEvent(await invoiceRepository.GetInvoice(invoiceId) ?? invoice, InvoiceEvent.ReceivedPayment) { Payment = payment });
            await Log(invoiceId, $"Pegasus Swap order {orderNumber} received the customer's XMR. Recorded as a pending payment of {btc} BTC, " +
                                 "so the invoice shows as Processing; it never settles on its own. The invoice settles once the BTC arrives " +
                                 "and has its confirmations.");
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not update the pending Monero payment of invoice {InvoiceId}; trying again later", invoiceId);
            return false;
        }
    }

    /// <summary>Stops counting the invoice's pending payments (only <paramref name="orderNumber"/>'s, when given).</summary>
    public async Task<bool> Retire(string invoiceId, PaymentMethodId pmi, string? orderNumber, string reason)
    {
        try
        {
            if (!handlers.TryGetValue(pmi, out var h) || h is not SwapToBtcPaymentMethodHandler handler)
                return true;
            var invoice = await invoiceRepository.GetInvoice(invoiceId);
            if (invoice is null)
                return true;
            var retired = new List<PaymentEntity>();
            foreach (var payment in invoice.GetPayments(false))
            {
                if (payment.Status == PaymentStatus.Unaccounted || !IsPending(payment, handler) ||
                    orderNumber is not null && payment.Id != PaymentId(orderNumber))
                    continue;
                payment.Status = PaymentStatus.Unaccounted;
                retired.Add(payment);
            }
            if (retired.Count == 0)
                return true;
            await paymentService.UpdatePayments(retired);
            eventAggregator.Publish(new InvoiceNeedUpdateEvent(invoiceId));
            await Log(invoiceId, $"Pending Monero payment no longer counted: {reason}.");
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not retire the pending Monero payment of invoice {InvoiceId}; trying again later", invoiceId);
            return false;
        }
    }

    public async Task RetireCovered(string invoiceId, PaymentMethodId pmi, string reason)
    {
        try
        {
            if (!handlers.TryGetValue(pmi, out var h) || h is not SwapToBtcPaymentMethodHandler handler)
                return;
            var invoice = await invoiceRepository.GetInvoice(invoiceId);
            if (invoice is null)
                return;
            var payments = invoice.GetPayments(false).Where(p => p.PaymentMethodId == pmi && p.Accounted).ToList();
            var real = Settled(payments, handler).ToList();
            foreach (var pending in payments.Where(p => IsPending(p, handler)))
            {
                if (Covers(real, pending.ReceivedTime, pending.Value))
                    await Retire(invoiceId, pmi, handler.ParsePaymentDetails(pending.Details).PendingOrder, reason);
            }
        }
        catch (Exception ex)
        {
            // The swap follower retires it later (once the order has paid out), so nothing is lost.
            logger.LogWarning(ex, "Could not retire the pending Monero payments of invoice {InvoiceId}", invoiceId);
        }
    }

    /// <summary>Best effort: a log that cannot be written never undoes or repeats the change it describes.</summary>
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
}
