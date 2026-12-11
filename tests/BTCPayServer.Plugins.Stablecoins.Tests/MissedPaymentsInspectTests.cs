using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Stablecoins.Swap;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using NBXplorer;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Stablecoins.Tests;

/// <summary>
/// The missed payments page's check of one invoice, on a real invoice entity with invented regtest data and the wallet's
/// history given directly (no node or database). Covers the cases Baron Afanas reproduced on 0.13.8's first version.
/// </summary>
public class MissedPaymentsInspectTests
{
    const string Derivation = "fake-regtest-derivation";
    const string Destination = "fake-tracked-destination";

    readonly SwapToBtcPaymentMethodHandler _handler;
    readonly MissedPaymentFinder _finder;

    public MissedPaymentsInspectTests()
    {
        var nbx = new NBXplorerNetworkProvider(ChainName.Regtest);
        var btc = new BTCPayNetwork { CryptoCode = "BTC", NBXplorerNetwork = nbx.GetFromCryptoCode("BTC") };
        var networks = new BTCPayNetworkProvider([btc], nbx, new Logs { Configuration = NullLogger.Instance });
        _handler = new SwapToBtcPaymentMethodHandler(SwapSourceChain.Find("BASE")!, networks, null!, null!, null!, null!);
        _finder = new MissedPaymentFinder(null!, new PaymentMethodHandlerDictionary([_handler]), networks, null!, null!, null!,
            NullLogger<MissedPaymentFinder>.Instance);
    }

    static OutPoint Out(int n) => new(new uint256((ulong)n), 0);

    PaymentEntity Payment(OutPoint outPoint, decimal value, int confirmations, bool rbf, SpeedPolicy policy, PaymentStatus? status = null)
    {
        var data = new SwapToBtcPaymentData { Outpoint = outPoint.ToString(), ConfirmationCount = confirmations, RBF = rbf };
        return new PaymentEntity
        {
            Id = outPoint.ToString(), Currency = "BTC", Value = value, PaymentMethodId = _handler.PaymentMethodId, Divisibility = 8,
            Status = status ?? SwapToBtcListener.GetStatus(policy, data),
            Details = JToken.FromObject(data, _handler.Serializer)
        };
    }

    InvoiceEntity Invoice(InvoiceState state, SpeedPolicy policy, params PaymentEntity[] payments)
    {
        var invoice = new InvoiceEntity
        {
            Id = "regtest-invoice", StoreId = "regtest-store", Currency = "BTC", Price = 0.003m,
            Status = state.Status, ExceptionStatus = state.ExceptionStatus, SpeedPolicy = policy,
            Addresses = [(_handler.PaymentMethodId, Destination)],
#pragma warning disable CS0618 // BTCPay sets it the same way when it loads an invoice.
            Payments = payments.ToList()
#pragma warning restore CS0618
        };
        invoice.SetPaymentPrompt(_handler.PaymentMethodId, new PaymentPrompt
        {
            Currency = "BTC", Divisibility = 8, Destination = Destination,
            Details = JToken.FromObject(new SwapToBtcPromptDetails { AccountDerivation = Derivation }, _handler.Serializer)
        });
        invoice.UpdateTotals();
        return invoice;
    }

    Task<MissedInvoice?> Inspect(InvoiceEntity invoice, params WalletCoin[] wallet) =>
        _finder.Inspect(invoice, new Dictionary<string, WalletCoin[]> { [Derivation] = wallet }, CancellationToken.None);

    static WalletCoin Coin(OutPoint outPoint, decimal amount, long confirmations) =>
        new(outPoint, Destination, amount, confirmations, DateTimeOffset.UnixEpoch, null);

    static readonly InvoiceState PaidLate = new(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidLate);

    [Fact]
    public async Task SettlesAnInvoiceThatConfirmedSwapBtcCovers()
    {
        var invoice = Invoice(PaidLate, SpeedPolicy.MediumSpeed, Payment(Out(1), 0.003m, 2, true, SpeedPolicy.MediumSpeed));
        var found = await Inspect(invoice, Coin(Out(1), 0.003m, 2));
        Assert.Equal(PaymentsCheck.Confirmed, found!.Payments);
        Assert.Equal(MissedStep.Settle, found.Step);
    }

    [Fact]
    public async Task DoesNotSettleWhenSavedPaidLateNoLongerMatchesTheCountedAmount()
    {
        // A covering payment stopped counting; BTCPay's update to "paid partial" is still due, so the saved state says paid late.
        var invoice = Invoice(PaidLate, SpeedPolicy.HighSpeed,
            Payment(Out(1), 0.001m, 3, true, SpeedPolicy.HighSpeed),
            Payment(Out(2), 0.002m, -1, true, SpeedPolicy.HighSpeed, PaymentStatus.Unaccounted));
        Assert.True(invoice.IsUnderPaid);
        var found = await Inspect(invoice, Coin(Out(1), 0.001m, 3), Coin(Out(2), 0.002m, 3));
        Assert.NotEqual(MissedStep.Settle, found!.Step);
        Assert.False(MissedPayments.WatcherDone(invoice.GetInvoiceState(), invoice.IsUnderPaid, true));
    }

    [Fact]
    public async Task DoesNotSettleOnRecordedBtcWithoutTheRequiredConfirmations()
    {
        // High speed without RBF: BTCPay's rule saves it as settled at 0 confirmations, but the page needs 1.
        var invoice = Invoice(PaidLate, SpeedPolicy.HighSpeed, Payment(Out(1), 0.003m, 0, false, SpeedPolicy.HighSpeed));
        Assert.Equal(PaymentStatus.Settled, invoice.GetPayments(false)[0].Status);
        var found = await Inspect(invoice, Coin(Out(1), 0.003m, 0));
        Assert.Equal(PaymentsCheck.Confirming, found!.Payments);
        Assert.Equal(MissedStep.Wait, found.Step);
    }

    [Fact]
    public async Task DoesNotSettleOnSavedConfirmationsTheNodeNoLongerHas()
    {
        // Saved with 6 confirmations, but the node now has none (a reorganization): wait.
        var invoice = Invoice(PaidLate, SpeedPolicy.LowSpeed, Payment(Out(1), 0.003m, 6, true, SpeedPolicy.LowSpeed));
        Assert.Equal(MissedStep.Wait, (await Inspect(invoice, Coin(Out(1), 0.003m, 0)))!.Step);
        // Replaced: the wallet no longer has the transaction.
        Assert.Equal(MissedStep.None, (await Inspect(invoice))!.Step);
    }

    [Fact]
    public async Task UpdatesARecordedPaymentWhoseSavedStateIsBehindTheNode()
    {
        var invoice = Invoice(PaidLate, SpeedPolicy.MediumSpeed, Payment(Out(1), 0.003m, 0, true, SpeedPolicy.MediumSpeed));
        Assert.Equal(PaymentStatus.Processing, invoice.GetPayments(false)[0].Status);
        var found = await Inspect(invoice, Coin(Out(1), 0.003m, 4));
        Assert.True(found!.Stale);
        Assert.Equal(MissedStep.Record, found.Step);
    }

    [Fact]
    public async Task UpdatesARecordedPaymentThatStoppedCountingButHasSinceConfirmed()
    {
        // Saved as replaced (not counted, so the invoice reads partly paid), but the node now has it with 3 confirmations:
        // the existing payment is brought up to date, not recorded again.
        var invoice = Invoice(new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidPartial), SpeedPolicy.MediumSpeed,
            Payment(Out(1), 0.003m, -1, true, SpeedPolicy.MediumSpeed, PaymentStatus.Unaccounted));
        Assert.Empty(invoice.GetPayments(true));
        var found = await Inspect(invoice, Coin(Out(1), 0.003m, 3));
        Assert.True(found!.Stale);
        Assert.Empty(found.Unrecorded);
        Assert.Equal(MissedStep.Record, found.Step);
        // Still replaced on the node: nothing to do.
        Assert.False((await Inspect(invoice))!.Stale);
        // Back but unconfirmed: not yet.
        Assert.False((await Inspect(invoice, Coin(Out(1), 0.003m, 0)))!.Stale);
    }

    [Fact]
    public async Task RecordsConfirmedBtcThatIsNotOnTheInvoice()
    {
        var invoice = Invoice(new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.None), SpeedPolicy.MediumSpeed);
        var found = await Inspect(invoice, Coin(Out(1), 0.003m, 1));
        Assert.Equal(MissedStep.Record, found!.Step);
        Assert.Equal([Out(1)], found.Ready.Select(c => c.OutPoint));
        Assert.Equal(MissedStep.Wait, (await Inspect(invoice, Coin(Out(1), 0.003m, 0)))!.Step);
    }

    [Fact]
    public async Task ReachesAMissedInvoiceBehindThousandsOfSettledOnes()
    {
        // Newest first: 6,000 ordinary settled invoices, then the broken one.
        var rows = Enumerable.Range(0, 6000).Select(i => (Id: $"settled-{i}", Created: DateTimeOffset.UnixEpoch.AddDays(10000).AddMinutes(-i), Missed: false))
            .Append((Id: "missed", Created: DateTimeOffset.UnixEpoch.AddDays(9000), Missed: true))
            .ToArray();
        Task<(string Id, DateTimeOffset Created, bool Missed)[]> Load(DateTimeOffset until, int skip, int take) =>
            Task.FromResult(rows.Where(r => r.Created <= until).OrderByDescending(r => r.Created).Skip(skip).Take(take).ToArray());

        // The first page checks 5,000 and says where to continue.
        var until = DateTimeOffset.MaxValue;
        var (first, more) = await MissedPayments.Scan((s, t) => Load(until, s, t), r => r.Id, MissedPaymentFinder.Chunk, MissedPaymentFinder.MaxInvoices);
        Assert.Equal(MissedPaymentFinder.MaxInvoices, first.Count);
        Assert.True(more);
        Assert.DoesNotContain(first, r => r.Missed);

        // The next page, up to the oldest invoice checked, reaches it.
        until = MissedPayments.ContinueBefore(first.Select(r => r.Created))!.Value;
        var (second, more2) = await MissedPayments.Scan((s, t) => Load(until, s, t), r => r.Id, MissedPaymentFinder.Chunk, MissedPaymentFinder.MaxInvoices);
        Assert.False(more2);
        Assert.Contains(second, r => r.Missed);
        Assert.Equal(rows.Length, first.Concat(second).Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public async Task ScanStopsAtTheEndAndKeepsShiftedRowsOnce()
    {
        var (rows, more) = await MissedPayments.Scan((s, t) => Task.FromResult(Enumerable.Range(s, Math.Max(0, Math.Min(t, 10 - s))).ToArray()),
            i => i.ToString(), 4, 100);
        Assert.Equal(Enumerable.Range(0, 10), rows);
        Assert.False(more);
        // Exactly max rows: no more.
        (rows, more) = await MissedPayments.Scan((s, t) => Task.FromResult(Enumerable.Range(s, Math.Max(0, Math.Min(t, 8 - s))).ToArray()),
            i => i.ToString(), 4, 8);
        Assert.Equal(8, rows.Count);
        Assert.False(more);
        // A row that shifted into the next chunk while reading is kept once.
        (rows, _) = await MissedPayments.Scan((s, t) => Task.FromResult(Enumerable.Range(Math.Max(0, s - 1), t).Where(i => i < 6).ToArray()),
            i => i.ToString(), 3, 100);
        Assert.Equal(rows.Distinct(), rows);
    }
}
