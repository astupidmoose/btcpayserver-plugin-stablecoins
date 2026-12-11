using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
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

    [Fact]
    public void ConfirmedBtcIsRecordedAndUnconfirmedBtcWaits()
    {
        Assert.Equal(MissedStep.Record, MissedPayments.NextStep(true, true, Expired(), false, []));
        Assert.Equal(MissedStep.Wait, MissedPayments.NextStep(false, true, Expired(), false, []));
        Assert.Equal(MissedStep.None, MissedPayments.NextStep(false, false, Expired(), false, []));
        // An invoice the merchant already marked settled by hand still gets its BTC, so it shows the payment.
        Assert.Equal(MissedStep.Record, MissedPayments.NextStep(true, false, new InvoiceState(InvoiceStatus.Settled, InvoiceExceptionStatus.Marked), false, []));
    }

    [Fact]
    public void SettlesOnlyAnExpiredInvoiceThatConfirmedSwapBtcPaidInFull()
    {
        var paidLate = Expired(InvoiceExceptionStatus.PaidLate);
        Assert.True(MissedPayments.CanSettle(paidLate, true, [PaymentStatus.Settled, PaymentStatus.Settled]));
        Assert.Equal(MissedStep.Settle, MissedPayments.NextStep(false, false, paidLate, true, [PaymentStatus.Settled]));

        // Short of the amount: the merchant decides.
        Assert.False(MissedPayments.CanSettle(Expired(InvoiceExceptionStatus.PaidPartial), true, [PaymentStatus.Settled]));
        // A payment still confirming.
        Assert.False(MissedPayments.CanSettle(paidLate, true, [PaymentStatus.Settled, PaymentStatus.Processing]));
        // Paid late with plain BTC only: BTCPay's own case, not a missed swap.
        Assert.False(MissedPayments.CanSettle(paidLate, false, [PaymentStatus.Settled]));
        Assert.False(MissedPayments.CanSettle(paidLate, true, []));
        // Already settled, or invalid.
        Assert.False(MissedPayments.CanSettle(new InvoiceState(InvoiceStatus.Settled, InvoiceExceptionStatus.Marked), true, [PaymentStatus.Settled]));
        Assert.False(MissedPayments.CanSettle(new InvoiceState(InvoiceStatus.Invalid, InvoiceExceptionStatus.Marked), true, [PaymentStatus.Settled]));
    }

    [Fact]
    public void WaitsForBtcpayToCountThePaymentBeforeSettling()
    {
        // BTCPay writes "paid late" (or "paid partial") after a payment is added; settling before that could be undone by it.
        Assert.False(MissedPayments.WatcherDone(Expired(), false));
        Assert.False(MissedPayments.WatcherDone(Expired(InvoiceExceptionStatus.PaidPartial), false));
        Assert.True(MissedPayments.WatcherDone(Expired(InvoiceExceptionStatus.PaidLate), false));
        Assert.True(MissedPayments.WatcherDone(Expired(InvoiceExceptionStatus.PaidPartial), true));
        Assert.False(MissedPayments.WatcherDone(Expired(InvoiceExceptionStatus.PaidLate), true));
        Assert.True(MissedPayments.WatcherDone(new InvoiceState(InvoiceStatus.Settled, InvoiceExceptionStatus.Marked), false));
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
