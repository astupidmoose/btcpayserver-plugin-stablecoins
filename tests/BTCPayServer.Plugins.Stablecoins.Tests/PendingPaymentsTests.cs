using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Stablecoins.Pegasus;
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
/// The Pegasus pending payment on BTCPay's real invoice repository and payment service (an in-memory database, invented
/// regtest data), with the invoice's status worked out by BTCPay's own invoice watcher rules: the pending payment shows
/// the invoice as Processing as soon as the exchange has the XMR, and only settled BTC that covers the amount due
/// settles it.
/// </summary>
public class PendingPaymentsTests
{
    const string Order = "T1";
    const decimal Due = 0.003m;
    readonly string _invoiceId = $"regtest-pending-{Guid.NewGuid():N}";
    readonly DateTimeOffset _orderCreated = DateTimeOffset.UtcNow.AddMinutes(-5);
    readonly MemoryFactory _database = new();
    readonly EventAggregator _events = new(new Logs { Configuration = NullLogger.Instance });
    readonly SwapToBtcPaymentMethodHandler _handler;
    readonly InvoiceRepository _repository;
    readonly PaymentService _payments;
    readonly PendingPayments _pending;
    int _receivedEvents;

    public PendingPaymentsTests()
    {
        var nbx = new NBXplorerNetworkProvider(ChainName.Regtest);
        var btc = new BTCPayNetwork { CryptoCode = "BTC", NBXplorerNetwork = nbx.GetFromCryptoCode("BTC") };
        var networks = new BTCPayNetworkProvider([btc], nbx, new Logs { Configuration = NullLogger.Instance });
        _handler = new SwapToBtcPaymentMethodHandler(SwapSourceChain.Find("MONERO")!, networks, null!, null!, null!, null!);
        var handlers = new PaymentMethodHandlerDictionary([_handler]);
        _repository = new InvoiceRepository(_database, _events);
        _payments = new PaymentService(_events, _database, handlers, _repository);
        _pending = new PendingPayments(_database, _payments, _repository, handlers, _events, NullLogger<PendingPayments>.Instance);
        _events.Subscribe<InvoiceEvent>(e =>
        {
            if (e.Name == InvoiceEvent.ReceivedPayment)
                _receivedEvents++;
        });
    }

    PaymentMethodId Pmi => _handler.PaymentMethodId;

    [Fact]
    public async Task APendingPaymentShowsTheInvoiceAsProcessingAndOnlySettledBtcSettlesIt()
    {
        await NewInvoice();
        Assert.True(await _pending.Sync(_invoiceId, Pmi, Order, Due, _orderCreated, null, first: true));
        var pending = Assert.Single(await Payments());
        Assert.Equal((PendingPayments.PaymentId(Order), PaymentStatus.Processing, Due), (pending.Id, pending.Status, pending.Value));
        Assert.Equal(1, _receivedEvents);

        // BTCPay marks it paid (Processing, which the shop hears about), not settled.
        var (status, events) = await Watch();
        Assert.Equal(InvoiceStatus.Processing, status);
        Assert.Contains(events, e => e.Name == InvoiceEvent.PaidInFull);
        Assert.DoesNotContain(events, e => e.Name is InvoiceEvent.Confirmed or InvoiceEvent.Completed);
        // Asked again (a retry, a restart): never a second one.
        Assert.True(await _pending.Sync(_invoiceId, Pmi, Order, Due, _orderCreated, null, first: true));
        Assert.Single(await Payments());
        Assert.Equal(1, _receivedEvents);

        // The real BTC arrives, still without its confirmations: still Processing, the pending payment still counts.
        var real = await AddBtc(Due, PaymentStatus.Processing);
        Assert.True(await _pending.Sync(_invoiceId, Pmi, Order, Due, _orderCreated, Due, first: false));
        Assert.Equal(InvoiceStatus.Processing, (await Watch()).Status);
        Assert.True((await Payments()).Single(p => p.Id == pending.Id).Accounted);

        // Confirmed: the pending payment stops counting, and the real BTC alone settles the invoice.
        real.Status = PaymentStatus.Settled;
        await _payments.UpdatePayments([real]);
        Assert.True(await _pending.Sync(_invoiceId, Pmi, Order, Due, _orderCreated, Due, first: false));
        Assert.False((await Payments()).Single(p => p.Id == pending.Id).Accounted);
        (status, events) = await Watch();
        Assert.Equal(InvoiceStatus.Settled, status);
        Assert.Contains(events, e => e.Name == InvoiceEvent.Completed);
    }

    [Fact]
    public async Task APendingPaymentNeverSettlesTheInvoiceOnItsOwn()
    {
        await NewInvoice();
        await _pending.Sync(_invoiceId, Pmi, Order, Due, _orderCreated, null, first: true);
        // Long after: as long as no BTC arrives, the invoice stays Processing, however often BTCPay looks at it.
        for (var i = 0; i < 3; i++)
            Assert.Equal(InvoiceStatus.Processing, (await Watch()).Status);
        // Even an order promising twice the amount due settles nothing.
        await _pending.Retire(_invoiceId, Pmi, Order, "test");
        Assert.Equal(InvoiceStatus.New, (await Watch()).Status);
        await _pending.Sync(_invoiceId, Pmi, "T2", Due * 2, _orderCreated, null, first: true);
        Assert.Equal(InvoiceStatus.Processing, (await Watch()).Status);
        Assert.Equal(InvoiceStatus.Processing, (await Watch()).Status);
    }

    [Fact]
    public async Task AShortPayoutLeavesTheInvoiceShortOnceItsBtcSettles()
    {
        await NewInvoice();
        await _pending.Sync(_invoiceId, Pmi, Order, Due, _orderCreated, null, first: true);
        Assert.Equal(InvoiceStatus.Processing, (await Watch()).Status);

        // The exchange pays out 10% less than it promised, and says so.
        const decimal paidOut = Due * 0.9m;
        await AddBtc(paidOut, PaymentStatus.Settled);
        Assert.True(await _pending.Sync(_invoiceId, Pmi, Order, Due, _orderCreated, paidOut, first: false));
        Assert.False((await Payments()).Single(p => p.Id == PendingPayments.PaymentId(Order)).Accounted);
        // Back to waiting for the rest: never settled.
        var (status, events) = await Watch();
        Assert.Equal(InvoiceStatus.New, status);
        Assert.DoesNotContain(events, e => e.Name is InvoiceEvent.Confirmed or InvoiceEvent.Completed);
        Assert.Equal(InvoiceExceptionStatus.PaidPartial, (await _repository.GetInvoice(_invoiceId)).ExceptionStatus);
    }

    [Fact]
    public async Task NoPendingPaymentIsRecordedOnAnExpiredInvoice()
    {
        await NewInvoice(InvoiceStatus.Expired);
        // Done (nothing to try again), but nothing recorded: the BTC, when it comes, shows the invoice as paid late, and the
        // missed payments page can settle it (it needs the invoice free of pending payments).
        Assert.True(await _pending.Sync(_invoiceId, Pmi, Order, Due, _orderCreated, null, first: true));
        Assert.True(await _pending.Sync(_invoiceId, Pmi, Order, Due, _orderCreated, null, first: false));
        Assert.Empty(await Payments());
        Assert.Equal(0, _receivedEvents);
    }

    [Fact]
    public async Task ARetiredPendingPaymentCountsAgainOnAnExpiredInvoiceWhileNoSettledBtcCoversIt()
    {
        // Recorded while the invoice waited, retired (the BTC settled), then that BTC was demoted after the invoice expired.
        await NewInvoice();
        await _pending.Sync(_invoiceId, Pmi, Order, Due, _orderCreated, null, first: true);
        await _pending.Retire(_invoiceId, Pmi, Order, "test");
        await SaveStatus(InvoiceStatus.Expired);
        Assert.True(await _pending.Sync(_invoiceId, Pmi, Order, Due, _orderCreated, null, first: false));
        var only = Assert.Single(await Payments());
        Assert.True(only.Accounted);
    }

    [Theory]
    [InlineData(InvoiceStatus.Settled)]
    [InlineData(InvoiceStatus.Invalid)]
    public async Task NoPendingPaymentIsRecordedOnAFinishedInvoice(InvoiceStatus finished)
    {
        await NewInvoice(finished);
        Assert.True(await _pending.Sync(_invoiceId, Pmi, Order, Due, _orderCreated, null, first: true));
        Assert.Empty(await Payments());
    }

    /// <summary>A 0.003 BTC invoice paid through Pegasus Swap, made just before the order.</summary>
    async Task NewInvoice(InvoiceStatus status = InvoiceStatus.New)
    {
        var invoice = new InvoiceEntity
        {
            Id = _invoiceId, StoreId = "regtest-store", Currency = "BTC", Price = Due, InvoiceTime = _orderCreated.AddMinutes(-1),
            ExpirationTime = DateTimeOffset.UtcNow.AddMinutes(10), MonitoringExpiration = DateTimeOffset.UtcNow.AddHours(24),
            SpeedPolicy = SpeedPolicy.MediumSpeed, Status = status,
#pragma warning disable CS0618 // BTCPay sets it the same way when it loads an invoice.
            Payments = []
#pragma warning restore CS0618
        };
        invoice.SetPaymentPrompt(Pmi, new PaymentPrompt
        {
            Currency = "BTC", Divisibility = 8, Destination = "fake-tracked-destination",
            Details = JToken.FromObject(new SwapToBtcPromptDetails { AccountDerivation = "fake-regtest-derivation" }, _handler.Serializer)
        });
        invoice.UpdateTotals();
        var row = new BTCPayServer.Data.InvoiceData
        {
            Id = invoice.Id, StoreDataId = invoice.StoreId, Created = invoice.InvoiceTime,
            Status = invoice.Status.ToString(), ExceptionStatus = invoice.ExceptionStatus.ToString(), Payments = [], AddressInvoices = []
        };
        row.SetBlob(invoice);
        await using var context = _database.CreateContext();
        context.Add(row);
        await context.SaveChangesAsync();
    }

    /// <summary>Real swap BTC reaching the invoice's address, as the listener records it.</summary>
    async Task<PaymentEntity> AddBtc(decimal amount, PaymentStatus status)
    {
        var invoice = await _repository.GetInvoice(_invoiceId);
        var output = new OutPoint(RandomUtils.GetUInt256(), 0);
        var data = new PaymentData
        {
            Id = output.ToString(), Created = DateTimeOffset.UtcNow, Status = status, Amount = amount, Currency = "BTC"
        }.Set(invoice, _handler, new SwapToBtcPaymentData { Outpoint = output.ToString(), RBF = true, ConfirmationCount = status == PaymentStatus.Settled ? 2 : 0 });
        return (await _payments.AddPayment(data))!;
    }

    async Task<List<PaymentEntity>> Payments() => (await _repository.GetInvoice(_invoiceId)).GetPayments(false).ToList();

    /// <summary>
    /// Runs BTCPay's invoice watcher rules on the invoice as saved, and saves the status they reach (as the watcher does).
    /// </summary>
    async Task<(InvoiceStatus Status, List<InvoiceEvent> Events)> Watch()
    {
        var invoice = await _repository.GetInvoice(_invoiceId);
        var contextType = typeof(InvoiceWatcher).GetNestedType("UpdateInvoiceContext", BindingFlags.NonPublic)!;
        var context = Activator.CreateInstance(contextType, invoice)!;
        typeof(InvoiceWatcher).GetMethod("UpdateInvoice", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(RuntimeHelpers.GetUninitializedObject(typeof(InvoiceWatcher)), [context]);
        var events = ((List<object>)contextType.GetProperty("Events")!.GetValue(context)!).OfType<InvoiceEvent>().ToList();
        await SaveStatus(invoice.Status, invoice.ExceptionStatus);
        return (invoice.Status, events);
    }

    async Task SaveStatus(InvoiceStatus status, InvoiceExceptionStatus exception = InvoiceExceptionStatus.None)
    {
        await using var context = _database.CreateContext();
        var row = (await context.Invoices.FindAsync(_invoiceId))!;
        var blob = row.GetBlob();
        blob.Status = status;
        blob.ExceptionStatus = exception;
        row.SetBlob(blob);
        row.Status = status.ToString();
        row.ExceptionStatus = exception.ToString();
        await context.SaveChangesAsync();
    }

    /// <summary>BTCPay's database context over an in-memory database, one per test.</summary>
    sealed class MemoryFactory() : ApplicationDbContextFactory(Options.Create(new BTCPayServer.Abstractions.Models.DatabaseOptions()), NullLoggerFactory.Instance)
    {
        readonly DbContextOptions<ApplicationDbContext> _options =
            new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase($"regtest-pending-{Guid.NewGuid()}").Options;

        public override ApplicationDbContext CreateContext(Action<NpgsqlDbContextOptionsBuilder>? npgsqlOptionsAction = null) => new(_options);
    }
}
