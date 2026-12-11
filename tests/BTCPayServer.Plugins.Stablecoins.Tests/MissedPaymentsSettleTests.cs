using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.Stablecoins.Swap;
using BTCPayServer.Services.Invoices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NBitcoin;
using NBXplorer;
using Newtonsoft.Json.Linq;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace BTCPayServer.Plugins.Stablecoins.Tests;

/// <summary>
/// The missed payments page's settling write, on BTCPay's real invoice repository over an in-memory database with invented
/// regtest data. It must write nothing and send no settled event when the invoice changed after it was checked.
/// The PostgreSQL row locks that close the gap during the transaction itself cannot run in memory.
/// </summary>
public class MissedPaymentsSettleTests
{
    const string InvoiceId = "regtest-settle";
    readonly SwapToBtcPaymentMethodHandler _handler;
    readonly MemoryFactory _db = new();
    readonly EventAggregator _events = new(new Logs { Configuration = NullLogger.Instance });
    readonly InvoiceRepository _repository;
    readonly MissedPaymentSettler _settler;
    int _settledEvents;
    InvoiceEvent? _settledEvent;

    public MissedPaymentsSettleTests()
    {
        var nbx = new NBXplorerNetworkProvider(ChainName.Regtest);
        var btc = new BTCPayNetwork { CryptoCode = "BTC", NBXplorerNetwork = nbx.GetFromCryptoCode("BTC") };
        var networks = new BTCPayNetworkProvider([btc], nbx, new Logs { Configuration = NullLogger.Instance });
        _handler = new SwapToBtcPaymentMethodHandler(SwapSourceChain.Find("BASE")!, networks, null!, null!, null!, null!);
        _repository = new InvoiceRepository(_db, _events);
        _settler = new MissedPaymentSettler(_db, _repository, _events);
        _events.Subscribe<InvoiceEvent>(e =>
        {
            if (e.Name != InvoiceEvent.MarkedCompleted)
                return;
            Interlocked.Increment(ref _settledEvents);
            _settledEvent = e;
        });
    }

    static readonly OutPoint Output = new(new uint256(111), 0);

    /// <summary>An expired invoice for 0.003 BTC with one swap payment of 0.003 BTC.</summary>
    InvoiceEntity Invoice(PaymentStatus status, int confirmations, InvoiceExceptionStatus exception)
    {
        var data = new SwapToBtcPaymentData { Outpoint = Output.ToString(), RBF = true, ConfirmationCount = confirmations };
        var invoice = new InvoiceEntity
        {
            Id = InvoiceId, StoreId = "regtest-store", Currency = "BTC", Price = 0.003m, InvoiceTime = DateTimeOffset.UnixEpoch,
            SpeedPolicy = SpeedPolicy.MediumSpeed, Status = InvoiceStatus.Expired, ExceptionStatus = exception,
#pragma warning disable CS0618 // BTCPay sets it the same way when it loads an invoice.
            Payments =
            [
                new PaymentEntity
                {
                    Id = Output.ToString(), Currency = "BTC", Value = 0.003m, Divisibility = 8, Status = status,
                    PaymentMethodId = _handler.PaymentMethodId, Details = JToken.FromObject(data, _handler.Serializer)
                }
            ]
#pragma warning restore CS0618
        };
        invoice.SetPaymentPrompt(_handler.PaymentMethodId, new PaymentPrompt
        {
            Currency = "BTC", Divisibility = 8, Destination = "fake-tracked-destination",
            Details = JToken.FromObject(new SwapToBtcPromptDetails { AccountDerivation = "fake-regtest-derivation" }, _handler.Serializer)
        });
        invoice.UpdateTotals();
        return invoice;
    }

    /// <summary>Saves the invoice as BTCPay would have it in the database.</summary>
    async Task Save(InvoiceEntity invoice)
    {
        var row = new BTCPayServer.Data.InvoiceData
        {
            Id = invoice.Id, StoreDataId = invoice.StoreId, Created = invoice.InvoiceTime,
            Status = invoice.Status.ToString(), ExceptionStatus = invoice.ExceptionStatus.ToString(), Payments = [], AddressInvoices = []
        };
        row.SetBlob(invoice);
        var entity = invoice.GetPayments(false)[0];
        var payment = new PaymentData
        {
            Id = entity.Id, InvoiceDataId = invoice.Id, PaymentMethodId = _handler.PaymentMethodId.ToString(),
            Currency = "BTC", Amount = entity.Value, Status = entity.Status, Created = DateTimeOffset.UnixEpoch
        };
        payment.Set(invoice, _handler, _handler.ParsePaymentDetails(entity.Details));
        row.Payments.Add(payment);
        await using var context = _db.CreateContext();
        context.Add(row);
        await context.SaveChangesAsync();
    }

    Task<bool> Settle(InvoiceEntity checkedInvoice) =>
        _settler.SettleIfUnchanged(InvoiceId, MissedPayments.Fingerprint(checkedInvoice.GetPayments(false)), CancellationToken.None);

    [Fact]
    public async Task SettlesAnUnchangedInvoiceAndSendsOneSettledEvent()
    {
        await Save(Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate));
        // The page's check reads the invoice through the same repository.
        var checkedInvoice = await _repository.GetInvoice(InvoiceId);
        Assert.True(await Settle(checkedInvoice));
        var after = await _repository.GetInvoice(InvoiceId);
        Assert.Equal(new InvoiceState(InvoiceStatus.Settled, InvoiceExceptionStatus.Marked), after.GetInvoiceState());
        Assert.Equal(1, _settledEvents);
        // The same event BTCPay's own "Mark settled" sends.
        Assert.Equal(InvoiceId, _settledEvent!.Invoice.Id);
        Assert.Equal(InvoiceStatus.Settled, _settledEvent.Invoice.Status);
        Assert.Equal(InvoiceStatus.Expired, _settledEvent.PreviousStatus);
    }

    [Fact]
    public async Task WritesNothingAndSendsNoEventWhenAPaymentStoppedCountingAfterTheCheck()
    {
        // Checked: covered and confirmed. Then, before the write, the listener saved the payment as replaced and BTCPay
        // moved the invoice to partly paid; BTCPay's own "mark settled" would still settle it and notify the shop.
        var checkedInvoice = Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate);
        await Save(Invoice(PaymentStatus.Unaccounted, -1, InvoiceExceptionStatus.PaidPartial));
        Assert.False(await Settle(checkedInvoice));
        var after = await _repository.GetInvoice(InvoiceId);
        Assert.Equal(new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidPartial), after.GetInvoiceState());
        Assert.Equal(0, _settledEvents);
    }

    [Fact]
    public async Task WritesNothingWhenAPaymentChangedButBtcpayHasNotUpdatedTheInvoiceYet()
    {
        // The saved state still says paid late, but the payment no longer counts, so the invoice is short.
        var checkedInvoice = Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate);
        await Save(Invoice(PaymentStatus.Unaccounted, -1, InvoiceExceptionStatus.PaidLate));
        Assert.False(await Settle(checkedInvoice));
        Assert.Equal(new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidLate), (await _repository.GetInvoice(InvoiceId)).GetInvoiceState());
        Assert.Equal(0, _settledEvents);
    }

    [Fact]
    public async Task WritesNothingWhenTheInvoiceStateChangedWithTheSamePayments()
    {
        var checkedInvoice = Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate);
        await Save(Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidPartial));
        Assert.False(await Settle(checkedInvoice));
        Assert.Equal(0, _settledEvents);
    }

    [Fact]
    public async Task WritesNothingWhenAPaymentIsStillConfirmingInTheDatabase()
    {
        // Same amount, but its saved status differs from the one that was checked.
        var checkedInvoice = Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate);
        await Save(Invoice(PaymentStatus.Processing, 0, InvoiceExceptionStatus.PaidLate));
        Assert.False(await Settle(checkedInvoice));
        Assert.Equal(0, _settledEvents);
    }

    [Fact]
    public async Task WritesNothingForAMissingInvoice()
    {
        Assert.False(await Settle(Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate)));
        Assert.Equal(0, _settledEvents);
    }

    [Fact]
    public void SettlesOnlyAPaidLateInvoiceItsCurrentPaymentsCoverWithTheCheckedPayments()
    {
        var paidLate = new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidLate);
        Assert.True(MissedPayments.StillSettleable(paidLate, false, "checked", "checked"));
        Assert.False(MissedPayments.StillSettleable(paidLate, true, "checked", "checked"));
        Assert.False(MissedPayments.StillSettleable(paidLate, false, "changed", "checked"));
        Assert.False(MissedPayments.StillSettleable(new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidPartial), false, "checked", "checked"));
        Assert.False(MissedPayments.StillSettleable(new InvoiceState(InvoiceStatus.Settled, InvoiceExceptionStatus.Marked), false, "checked", "checked"));
    }

    [Fact]
    public void FingerprintIgnoresHowTheAmountIsWritten()
    {
        var a = Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate).GetPayments(false);
        var b = Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate).GetPayments(false);
        b[0].Value = 0.00300000m;
        Assert.Equal(MissedPayments.Fingerprint(a), MissedPayments.Fingerprint(b));
        b[0].Value = 0.0031m;
        Assert.NotEqual(MissedPayments.Fingerprint(a), MissedPayments.Fingerprint(b));
    }

    /// <summary>BTCPay's database context over an in-memory database, one per test.</summary>
    sealed class MemoryFactory() : ApplicationDbContextFactory(Options.Create(new BTCPayServer.Abstractions.Models.DatabaseOptions()), NullLoggerFactory.Instance)
    {
        readonly DbContextOptions<ApplicationDbContext> _options =
            new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase($"regtest-settle-{Guid.NewGuid()}").Options;

        public override ApplicationDbContext CreateContext(Action<NpgsqlDbContextOptionsBuilder>? npgsqlOptionsAction = null) => new(_options);
    }
}
