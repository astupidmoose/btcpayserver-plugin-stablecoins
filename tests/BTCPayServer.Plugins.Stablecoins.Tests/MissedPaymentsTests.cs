using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Stablecoins.Controllers;
using BTCPayServer.Plugins.Stablecoins.Swap;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NBitcoin;

namespace BTCPayServer.Plugins.Stablecoins.Tests;

/// <summary>The missed swap payments page: finds swap BTC that reached the wallet but not its invoice, and repairs the invoice.</summary>
public class MissedPaymentsTests
{
    static readonly DateTimeOffset Now = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    static WalletCoin Coin(int tx, uint index, string destination, decimal amount, long confirmations = 3) =>
        new(new OutPoint(new uint256((ulong)tx), index), destination, amount, confirmations, Now, "0/1");

    static InvoiceState Expired(InvoiceExceptionStatus ex = InvoiceExceptionStatus.None) => new(InvoiceStatus.Expired, ex);

    [Fact]
    public void FindsOnlyTheBtcPaidToTheInvoicesAddressesThatIsNotOnTheInvoice()
    {
        var mine = Coin(1, 0, "address-a", 0.001m);
        var recorded = Coin(2, 0, "address-a", 0.002m);
        var otherInvoice = Coin(3, 0, "address-b", 0.003m);
        var secondOutput = Coin(1, 1, "address-c", 0.0005m);

        var found = MissedPayments.Unrecorded(
            [mine, recorded, otherInvoice, secondOutput, mine],
            new HashSet<string> { "address-a", "address-c" },
            new HashSet<string> { recorded.OutPoint.ToString() });

        Assert.Equal([mine.OutPoint, secondOutput.OutPoint], found.Select(c => c.OutPoint));
        Assert.Equal(0.0015m, found.Sum(c => c.Amount));
    }

    [Theory]
    [InlineData(SpeedPolicy.HighSpeed, 1)] // 0 for BTCPay's own payments, but an expired invoice is no longer watched for a replaced payment.
    [InlineData(SpeedPolicy.MediumSpeed, 1)]
    [InlineData(SpeedPolicy.LowMediumSpeed, 2)]
    [InlineData(SpeedPolicy.LowSpeed, 6)]
    public void RecordsOnlyConfirmedBtcAndAtLeastOneConfirmation(SpeedPolicy policy, int required) =>
        Assert.Equal(required, MissedPayments.ConfirmationsToRecord(policy));

    static readonly PaymentMethodId SwapPmi = SwapSourceChain.Find("BASE")!.PaymentMethodId;
    static readonly PaymentMethodId OtherSwapPmi = SwapSourceChain.Find("ETHEREUM")!.PaymentMethodId;
    static readonly PaymentMethodId OnChain = PaymentMethodId.Parse("BTC-CHAIN");

    static CountedPayment Paid(WalletCoin coin, PaymentStatus status = PaymentStatus.Settled, PaymentMethodId? pmi = null) =>
        new(coin.OutPoint.ToString(), pmi ?? SwapPmi, (pmi ?? SwapPmi) != OnChain, coin.Amount, status);

    static Dictionary<(PaymentMethodId, string), WalletCoin> Wallet(params WalletCoin[] coins) =>
        coins.ToDictionary(c => (SwapPmi, c.OutPoint.ToString()));

    [Fact]
    public void ConfirmedBtcIsRecordedAndUnconfirmedBtcWaits()
    {
        Assert.Equal(MissedStep.Record, MissedPayments.NextStep(true, true, false, Expired(), false, PaymentsCheck.Unverified));
        Assert.Equal(MissedStep.Wait, MissedPayments.NextStep(false, true, false, Expired(), false, PaymentsCheck.Unverified));
        Assert.Equal(MissedStep.None, MissedPayments.NextStep(false, false, false, Expired(), false, PaymentsCheck.Unverified));
        // An invoice the merchant already marked settled by hand still gets its BTC, so it shows the payment.
        Assert.Equal(MissedStep.Record, MissedPayments.NextStep(true, false, false, new InvoiceState(InvoiceStatus.Settled, InvoiceExceptionStatus.Marked), false, PaymentsCheck.Unverified));
        // A recorded payment whose saved state is behind the node is brought up to date first.
        Assert.Equal(MissedStep.Record, MissedPayments.NextStep(false, false, true, Expired(InvoiceExceptionStatus.PaidLate), false, PaymentsCheck.Confirming));
    }

    [Fact]
    public void SettlesOnlyAnExpiredInvoiceThatConfirmedSwapBtcCoversNow()
    {
        var paidLate = Expired(InvoiceExceptionStatus.PaidLate);
        Assert.True(MissedPayments.CanSettle(paidLate, false, PaymentsCheck.Confirmed));
        Assert.Equal(MissedStep.Settle, MissedPayments.NextStep(false, false, false, paidLate, false, PaymentsCheck.Confirmed));

        // Short of the amount: the merchant decides.
        Assert.False(MissedPayments.CanSettle(Expired(InvoiceExceptionStatus.PaidPartial), true, PaymentsCheck.Confirmed));
        // Saved as paid late, but the counted payments no longer cover it (BTCPay's update is still due): not settled.
        Assert.False(MissedPayments.CanSettle(paidLate, true, PaymentsCheck.Confirmed));
        Assert.Equal(MissedStep.None, MissedPayments.NextStep(false, false, false, paidLate, true, PaymentsCheck.Confirmed));
        // A payment still confirming on the node: wait.
        Assert.False(MissedPayments.CanSettle(paidLate, false, PaymentsCheck.Confirming));
        Assert.Equal(MissedStep.Wait, MissedPayments.NextStep(false, false, false, paidLate, false, PaymentsCheck.Confirming));
        // Payments the page cannot check against the wallet.
        Assert.False(MissedPayments.CanSettle(paidLate, false, PaymentsCheck.Unverified));
        // Already settled, or invalid.
        Assert.False(MissedPayments.CanSettle(new InvoiceState(InvoiceStatus.Settled, InvoiceExceptionStatus.Marked), false, PaymentsCheck.Confirmed));
        Assert.False(MissedPayments.CanSettle(new InvoiceState(InvoiceStatus.Invalid, InvoiceExceptionStatus.Marked), false, PaymentsCheck.Confirmed));
    }

    [Fact]
    public void ChecksEveryCountedPaymentAgainstTheWalletNotItsSavedState()
    {
        var confirmed = Coin(1, 0, "address-a", 0.002m, 3);
        var unconfirmed = Coin(2, 0, "address-a", 0.001m, 0);
        Assert.Equal(PaymentsCheck.Confirmed, MissedPayments.CheckPayments([Paid(confirmed)], Wallet(confirmed), 1));
        // Saved as settled (a high-speed payment without RBF settles at 0 confirmations), but the page needs 1.
        Assert.Equal(PaymentsCheck.Confirming, MissedPayments.CheckPayments([Paid(confirmed), Paid(unconfirmed)], Wallet(confirmed, unconfirmed), 1));
        // Enough confirmations for 1, not for 6 (low speed).
        Assert.Equal(PaymentsCheck.Confirming, MissedPayments.CheckPayments([Paid(confirmed)], Wallet(confirmed), 6));
        // Saved state behind: still confirming until it is updated.
        Assert.Equal(PaymentsCheck.Confirming, MissedPayments.CheckPayments([Paid(confirmed, PaymentStatus.Processing)], Wallet(confirmed), 1));
        Assert.True(MissedPayments.AnyStale([Paid(confirmed, PaymentStatus.Processing)], Wallet(confirmed), 1));
        Assert.False(MissedPayments.AnyStale([Paid(unconfirmed, PaymentStatus.Processing)], Wallet(unconfirmed), 1));
        // Replaced: the wallet no longer has it.
        Assert.Equal(PaymentsCheck.Unverified, MissedPayments.CheckPayments([Paid(confirmed), Paid(unconfirmed)], Wallet(confirmed), 1));
        // Another amount than the wallet received.
        Assert.Equal(PaymentsCheck.Unverified, MissedPayments.CheckPayments([Paid(confirmed) with { Value = 0.003m }], Wallet(confirmed), 1));
        // The same output under another swap payment method's addresses.
        Assert.Equal(PaymentsCheck.Unverified, MissedPayments.CheckPayments([Paid(confirmed, pmi: OtherSwapPmi)], Wallet(confirmed), 1));
        // Not swap BTC, or nothing counted.
        Assert.Equal(PaymentsCheck.Unverified, MissedPayments.CheckPayments([Paid(confirmed), Paid(confirmed, pmi: OnChain)], Wallet(confirmed), 1));
        Assert.Equal(PaymentsCheck.Unverified, MissedPayments.CheckPayments([], Wallet(confirmed), 1));
    }

    [Fact]
    public void WaitsForBtcpayToCountThePaymentsBeforeSettling()
    {
        // BTCPay writes "paid late" (or "paid partial") after a payment is added or changes; settling before that could be undone by it.
        Assert.False(MissedPayments.WatcherDone(Expired(), false, true));
        Assert.True(MissedPayments.WatcherDone(Expired(), false, false));
        Assert.False(MissedPayments.WatcherDone(Expired(InvoiceExceptionStatus.PaidPartial), false, true));
        Assert.True(MissedPayments.WatcherDone(Expired(InvoiceExceptionStatus.PaidLate), false, true));
        Assert.True(MissedPayments.WatcherDone(Expired(InvoiceExceptionStatus.PaidPartial), true, true));
        // Saved as paid late, but a payment stopped counting: BTCPay's update to paid partial is still due.
        Assert.False(MissedPayments.WatcherDone(Expired(InvoiceExceptionStatus.PaidLate), true, true));
        Assert.True(MissedPayments.WatcherDone(new InvoiceState(InvoiceStatus.Settled, InvoiceExceptionStatus.Marked), false, true));
    }

    [Fact]
    public void CatchesABtcpayUpdateThatOverwritesTheSettledMark()
    {
        var settled = new InvoiceState(InvoiceStatus.Settled, InvoiceExceptionStatus.Marked);
        Assert.Equal(SettleOutcome.Held, MissedPayments.AfterSettle(settled, "a", "a"));
        // BTCPay's update had read the invoice before the mark and wrote its status after it.
        Assert.Equal(SettleOutcome.Overwritten, MissedPayments.AfterSettle(Expired(InvoiceExceptionStatus.PaidPartial), "a", "a"));
        Assert.Equal(SettleOutcome.Overwritten, MissedPayments.AfterSettle(Expired(InvoiceExceptionStatus.PaidLate), "a", "a"));
        Assert.Equal(SettleOutcome.PaymentsChanged, MissedPayments.AfterSettle(settled, "a", "b"));

        var payment = new PaymentEntity { Id = "tx:0", PaymentMethodId = SwapPmi, Currency = "BTC", Value = 0.001m, Status = PaymentStatus.Settled };
        var other = new PaymentEntity { Id = "tx:1", PaymentMethodId = SwapPmi, Currency = "BTC", Value = 0.002m, Status = PaymentStatus.Settled };
        var before = MissedPayments.Fingerprint([payment, other]);
        Assert.Equal(before, MissedPayments.Fingerprint([other, payment]));
        var replaced = new PaymentEntity { Id = "tx:1", PaymentMethodId = SwapPmi, Currency = "BTC", Value = 0.002m, Status = PaymentStatus.Unaccounted };
        Assert.NotEqual(before, MissedPayments.Fingerprint([payment, replaced]));
    }

    [Fact]
    public void SaysWhatWasDone()
    {
        Assert.Equal("Invoice inv-1: recorded 1 BTC payment(s) and marked it settled.", MissedPayments.FixMessage("inv-1", 1, true, "settled"));
        Assert.Equal("Invoice inv-1 marked settled.", MissedPayments.FixMessage("inv-1", 0, true, "settled"));
        Assert.StartsWith("Invoice inv-1: recorded 2 BTC payment(s). It is now expired and partly paid",
            MissedPayments.FixMessage("inv-1", 2, false, MissedPayments.Describe(Expired(InvoiceExceptionStatus.PaidPartial), true)));
    }

    [Fact]
    public void SearchesTheLast30DaysUnlessADateIsGiven()
    {
        Assert.Equal(Now.AddDays(-30), UIMissedPaymentsController.Since(null, Now));
        Assert.Equal(Now.AddDays(-90), UIMissedPaymentsController.Since(Now.AddDays(-90), Now));
        Assert.Equal(Now.AddDays(-30), UIMissedPaymentsController.Since(Now.AddDays(1), Now));
    }

    [Fact]
    public void OnlyStoreOwnersCanUseThePageAndItsFormsNeedTheAntiforgeryToken()
    {
        var type = typeof(UIMissedPaymentsController);
        Assert.Contains(type.GetCustomAttributes<AuthorizeAttribute>(), a => a.Policy == Policies.CanModifyStoreSettings);
        Assert.NotNull(type.GetCustomAttribute<AutoValidateAntiforgeryTokenAttribute>());
        Assert.Equal("stores/{storeId}/stablecoins/missed", type.GetCustomAttribute<RouteAttribute>()!.Template);
        // Fixing changes invoices: never on a GET.
        foreach (var name in new[] { nameof(UIMissedPaymentsController.Fix), nameof(UIMissedPaymentsController.FixAll) })
            Assert.NotNull(type.GetMethod(name)!.GetCustomAttribute<HttpPostAttribute>());
    }
}
