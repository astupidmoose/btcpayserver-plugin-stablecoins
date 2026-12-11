using System;
using System.Data.Common;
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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NBitcoin;
using NBXplorer;
using Newtonsoft.Json.Linq;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace BTCPayServer.Plugins.Stablecoins.Tests;

/// <summary>
/// The missed payments page's settling write, on BTCPay's real invoice repository with invented regtest data. It must
/// write nothing and send no settled event when the invoice changed after it was checked, and send exactly one when it
/// settles. Runs on an in-memory database, and on PostgreSQL (row locks, retries) when one is configured.
/// </summary>
public abstract class MissedPaymentsSettleTestsBase
{
    protected readonly string InvoiceId = $"regtest-settle-{Guid.NewGuid():N}";
    protected readonly OutPoint Output = new(RandomUtils.GetUInt256(), 0);
    protected readonly SwapToBtcPaymentMethodHandler Handler;
    protected readonly EventAggregator Events = new(new Logs { Configuration = NullLogger.Instance });
    protected int SettledEvents;
    InvoiceEvent? _settledEvent;

    protected MissedPaymentsSettleTestsBase()
    {
        var nbx = new NBXplorerNetworkProvider(ChainName.Regtest);
        var btc = new BTCPayNetwork { CryptoCode = "BTC", NBXplorerNetwork = nbx.GetFromCryptoCode("BTC") };
        var networks = new BTCPayNetworkProvider([btc], nbx, new Logs { Configuration = NullLogger.Instance });
        Handler = new SwapToBtcPaymentMethodHandler(SwapSourceChain.Find("BASE")!, networks, null!, null!, null!, null!);
        Events.Subscribe<InvoiceEvent>(e =>
        {
            if (e.Name != InvoiceEvent.MarkedCompleted)
                return;
            Interlocked.Increment(ref SettledEvents);
            _settledEvent = e;
        });
    }

    /// <summary>The database, ready for a test (or the test is skipped).</summary>
    protected abstract Task<ApplicationDbContextFactory> Database();

    protected async Task<InvoiceRepository> Repository() => new(await Database(), Events);

    protected async Task<MissedPaymentSettler> Settler(ApplicationDbContextFactory? database = null) =>
        new(database ?? await Database(), await Repository(), Events);

    /// <summary>An expired invoice for 0.003 BTC with one swap payment of 0.003 BTC.</summary>
    protected InvoiceEntity Invoice(PaymentStatus status, int confirmations, InvoiceExceptionStatus exception,
        SpeedPolicy policy = SpeedPolicy.MediumSpeed, bool rbf = true)
    {
        var data = new SwapToBtcPaymentData { Outpoint = Output.ToString(), RBF = rbf, ConfirmationCount = confirmations };
        var invoice = new InvoiceEntity
        {
            Id = InvoiceId, StoreId = "regtest-store", Currency = "BTC", Price = 0.003m, InvoiceTime = DateTimeOffset.UnixEpoch,
            SpeedPolicy = policy, Status = InvoiceStatus.Expired, ExceptionStatus = exception,
#pragma warning disable CS0618 // BTCPay sets it the same way when it loads an invoice.
            Payments =
            [
                new PaymentEntity
                {
                    Id = Output.ToString(), Currency = "BTC", Value = 0.003m, Divisibility = 8, Status = status,
                    PaymentMethodId = Handler.PaymentMethodId, Details = JToken.FromObject(data, Handler.Serializer)
                }
            ]
#pragma warning restore CS0618
        };
        invoice.SetPaymentPrompt(Handler.PaymentMethodId, new PaymentPrompt
        {
            Currency = "BTC", Divisibility = 8, Destination = "fake-tracked-destination",
            Details = JToken.FromObject(new SwapToBtcPromptDetails { AccountDerivation = "fake-regtest-derivation" }, Handler.Serializer)
        });
        invoice.UpdateTotals();
        return invoice;
    }

    /// <summary>Saves the invoice as BTCPay would have it in the database, replacing an earlier version.</summary>
    protected async Task Save(InvoiceEntity invoice)
    {
        var database = await Database();
        await using (var context = database.CreateContext())
        {
            if (await context.Invoices.Include(i => i.Payments).FirstOrDefaultAsync(i => i.Id == invoice.Id) is { } old)
            {
                context.RemoveRange(old.Payments);
                context.Remove(old);
                await context.SaveChangesAsync();
            }
        }
        var row = new BTCPayServer.Data.InvoiceData
        {
            Id = invoice.Id, StoreDataId = invoice.StoreId, Created = invoice.InvoiceTime,
            Status = invoice.Status.ToString(), ExceptionStatus = invoice.ExceptionStatus.ToString(), Payments = [], AddressInvoices = []
        };
        row.SetBlob(invoice);
        var entity = invoice.GetPayments(false)[0];
        var payment = new PaymentData
        {
            Id = entity.Id, InvoiceDataId = invoice.Id, PaymentMethodId = Handler.PaymentMethodId.ToString(),
            Currency = "BTC", Amount = entity.Value, Status = entity.Status, Created = DateTimeOffset.UnixEpoch
        };
        payment.Set(invoice, Handler, Handler.ParsePaymentDetails(entity.Details));
        row.Payments.Add(payment);
        await using var save = database.CreateContext();
        save.Add(row);
        await save.SaveChangesAsync();
    }

    /// <summary>
    /// Saves the invoice as the page checked it and takes its payments' fingerprint the way the page does (read back
    /// through the repository); then, if given, saves the version the invoice changed to before the settling write.
    /// </summary>
    protected async Task<string> CheckedThen(InvoiceEntity checkedVersion, InvoiceEntity? changedTo = null)
    {
        await Save(checkedVersion);
        var fingerprint = MissedPayments.Fingerprint((await (await Repository()).GetInvoice(InvoiceId)).GetPayments(false));
        if (changedTo is not null)
            await Save(changedTo);
        return fingerprint;
    }

    protected async Task<InvoiceState> SavedState() => (await (await Repository()).GetInvoice(InvoiceId)).GetInvoiceState();

    protected static readonly InvoiceState Marked = new(InvoiceStatus.Settled, InvoiceExceptionStatus.Marked);

    [Fact]
    public async Task SettlesAnUnchangedInvoiceAndSendsOneSettledEvent()
    {
        var fingerprint = await CheckedThen(Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate));
        Assert.True(await (await Settler()).SettleIfUnchanged(InvoiceId, fingerprint, CancellationToken.None));
        Assert.Equal(Marked, await SavedState());
        Assert.Equal(1, SettledEvents);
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
        var fingerprint = await CheckedThen(Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate),
            Invoice(PaymentStatus.Unaccounted, -1, InvoiceExceptionStatus.PaidPartial));
        Assert.False(await (await Settler()).SettleIfUnchanged(InvoiceId, fingerprint, CancellationToken.None));
        Assert.Equal(new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidPartial), await SavedState());
        Assert.Equal(0, SettledEvents);
    }

    [Fact]
    public async Task WritesNothingWhenAPaymentChangedButBtcpayHasNotUpdatedTheInvoiceYet()
    {
        // The saved state still says paid late, but the payment no longer counts, so the invoice is short.
        var fingerprint = await CheckedThen(Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate),
            Invoice(PaymentStatus.Unaccounted, -1, InvoiceExceptionStatus.PaidLate));
        Assert.False(await (await Settler()).SettleIfUnchanged(InvoiceId, fingerprint, CancellationToken.None));
        Assert.Equal(new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidLate), await SavedState());
        Assert.Equal(0, SettledEvents);
    }

    [Fact]
    public async Task WritesNothingWhenTheInvoiceStateChangedWithTheSamePayments()
    {
        var fingerprint = await CheckedThen(Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate),
            Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidPartial));
        Assert.False(await (await Settler()).SettleIfUnchanged(InvoiceId, fingerprint, CancellationToken.None));
        Assert.Equal(0, SettledEvents);
    }

    [Fact]
    public async Task WritesNothingWhenAPaymentIsStillConfirmingInTheDatabase()
    {
        // Same amount, but its saved status differs from the one that was checked.
        var fingerprint = await CheckedThen(Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate),
            Invoice(PaymentStatus.Processing, 0, InvoiceExceptionStatus.PaidLate));
        Assert.False(await (await Settler()).SettleIfUnchanged(InvoiceId, fingerprint, CancellationToken.None));
        Assert.Equal(0, SettledEvents);
    }

    [Fact]
    public async Task WritesNothingWhenAPaymentLostItsConfirmationsButKeptItsStatus()
    {
        // High speed without RBF: BTCPay keeps the payment settled at 0 confirmations. The page checked it with 3; before
        // the write its saved confirmations dropped to 0 (a reorganization), with the same status and amount.
        var fingerprint = await CheckedThen(
            Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate, SpeedPolicy.HighSpeed, rbf: false),
            Invoice(PaymentStatus.Settled, 0, InvoiceExceptionStatus.PaidLate, SpeedPolicy.HighSpeed, rbf: false));
        Assert.False(await (await Settler()).SettleIfUnchanged(InvoiceId, fingerprint, CancellationToken.None));
        Assert.Equal(new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidLate), await SavedState());
        Assert.Equal(0, SettledEvents);
    }

    [Fact]
    public async Task WritesNothingForAMissingInvoice()
    {
        Assert.False(await (await Settler()).SettleIfUnchanged(InvoiceId, "", CancellationToken.None));
        Assert.Equal(0, SettledEvents);
    }
}

/// <summary>The settling write on an in-memory database, plus its pure rules.</summary>
public class MissedPaymentsSettleTests : MissedPaymentsSettleTestsBase
{
    readonly MemoryFactory _database = new();

    protected override Task<ApplicationDbContextFactory> Database() => Task.FromResult<ApplicationDbContextFactory>(_database);

    [Fact]
    public void SettlesOnlyAPaidLateInvoiceItsCurrentPaymentsCoverWithTheCheckedPayments()
    {
        var paidLate = new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidLate);
        Assert.True(MissedPayments.StillSettleable(paidLate, false, "checked", "checked"));
        Assert.False(MissedPayments.StillSettleable(paidLate, true, "checked", "checked"));
        Assert.False(MissedPayments.StillSettleable(paidLate, false, "changed", "checked"));
        Assert.False(MissedPayments.StillSettleable(new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidPartial), false, "checked", "checked"));
        Assert.False(MissedPayments.StillSettleable(Marked, false, "checked", "checked"));
    }

    [Fact]
    public void FingerprintIgnoresHowTheAmountAndDetailsAreWrittenButNotTheirValues()
    {
        var a = Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate).GetPayments(false);
        var b = Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate).GetPayments(false);
        b[0].Value = 0.00300000m;
        // The same details with their properties in another order.
        b[0].Details = new JObject(((JObject)b[0].Details).Properties().Reverse());
        Assert.Equal(MissedPayments.Fingerprint(a), MissedPayments.Fingerprint(b));
        b[0].Value = 0.0031m;
        Assert.NotEqual(MissedPayments.Fingerprint(a), MissedPayments.Fingerprint(b));
        var c = Invoice(PaymentStatus.Settled, 0, InvoiceExceptionStatus.PaidLate).GetPayments(false);
        Assert.NotEqual(MissedPayments.Fingerprint(a), MissedPayments.Fingerprint(c));
    }

    /// <summary>BTCPay's database context over an in-memory database, one per test.</summary>
    sealed class MemoryFactory() : ApplicationDbContextFactory(Options.Create(new BTCPayServer.Abstractions.Models.DatabaseOptions()), NullLoggerFactory.Instance)
    {
        readonly DbContextOptions<ApplicationDbContext> _options =
            new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase($"regtest-settle-{Guid.NewGuid()}").Options;

        public override ApplicationDbContext CreateContext(Action<NpgsqlDbContextOptionsBuilder>? npgsqlOptionsAction = null) => new(_options);
    }
}

/// <summary>
/// The settling write on PostgreSQL with BTCPay's migrations and retrying execution strategy: row locks, and a failure
/// around the commit. Runs when STABLECOINS_TEST_POSTGRES holds a connection string to a server it may create a
/// database on (CI starts one, and requires them to run); skipped otherwise.
/// </summary>
public class MissedPaymentsSettlePostgresTests : MissedPaymentsSettleTestsBase
{
    const string Variable = "STABLECOINS_TEST_POSTGRES";
    static readonly Lazy<Task<string?>> TestDatabase = new(CreateDatabase);

    /// <summary>A new database for this test run, with BTCPay's tables and the test store.</summary>
    static async Task<string?> CreateDatabase()
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } server)
            return null;
        var name = $"stablecoins_tests_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(server))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
            await create.ExecuteNonQueryAsync();
        }
        var connectionString = new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString;
        var factory = Factory(connectionString);
        await using var context = factory.CreateContext();
        await context.Database.MigrateAsync();
        context.Stores.Add(new BTCPayServer.Data.StoreData { Id = "regtest-store", StoreName = "regtest" });
        await context.SaveChangesAsync();
        return connectionString;
    }

    static ApplicationDbContextFactory Factory(string connectionString) =>
        new(Options.Create(new BTCPayServer.Abstractions.Models.DatabaseOptions { ConnectionString = connectionString }), NullLoggerFactory.Instance);

    protected async Task<string> ConnectionString()
    {
        var connectionString = await TestDatabase.Value;
        // CI sets this so a missing database fails the run instead of skipping these tests.
        if (connectionString is null && Environment.GetEnvironmentVariable($"{Variable}_REQUIRED") == "1")
            Assert.Fail($"{Variable} is required but not set.");
        Assert.SkipWhen(connectionString is null, $"No PostgreSQL configured: set {Variable} to run these.");
        return connectionString!;
    }

    protected override async Task<ApplicationDbContextFactory> Database() => Factory(await ConnectionString());

    [Fact]
    public async Task WaitsForAPaymentUpdateInProgressAndThenWritesNothing()
    {
        var fingerprint = await CheckedThen(Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate));
        await using var other = new NpgsqlConnection(await ConnectionString());
        await other.OpenAsync();
        await using var transaction = await other.BeginTransactionAsync();
        // The listener saving the payment as replaced, not committed yet.
        var replaced = Invoice(PaymentStatus.Unaccounted, -1, InvoiceExceptionStatus.PaidLate);
        var data = new PaymentData();
        data.Set(replaced, Handler, Handler.ParsePaymentDetails(replaced.GetPayments(false)[0].Details));
        await using (var update = new NpgsqlCommand(
            "UPDATE \"Payments\" SET \"Status\" = 'Unaccounted', \"Blob2\" = @blob::jsonb WHERE \"InvoiceDataId\" = @id", other, transaction))
        {
            update.Parameters.AddWithValue("blob", data.Blob2);
            update.Parameters.AddWithValue("id", InvoiceId);
            await update.ExecuteNonQueryAsync();
        }
        var settling = (await Settler()).SettleIfUnchanged(InvoiceId, fingerprint, CancellationToken.None);
        await Task.Delay(1500);
        Assert.False(settling.IsCompleted);
        await transaction.CommitAsync();
        Assert.False(await settling);
        Assert.Equal(new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidLate), await SavedState());
        Assert.Equal(0, SettledEvents);
    }

    [Fact]
    public async Task ANewPaymentOrAPaymentUpdateWaitsWhileTheSettleHoldsItsLocks()
    {
        var fingerprint = await CheckedThen(Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate));
        var connectionString = await ConnectionString();
        PostgresException? insertError = null, updateError = null;
        // Just before the settle commits, the listener tries to add a payment to the invoice and to update its payment.
        var hook = new CommitHook(async () =>
        {
            await using var other = new NpgsqlConnection(connectionString);
            await other.OpenAsync();
            await using (var timeout = new NpgsqlCommand("SET lock_timeout = '1s'", other))
                await timeout.ExecuteNonQueryAsync();
            await using var insert = new NpgsqlCommand(
                "INSERT INTO \"Payments\" (\"Id\", \"PaymentMethodId\", \"InvoiceDataId\", \"Status\", \"Currency\", \"Amount\", \"Created\") " +
                "VALUES (@payment, 'BTC-CHAIN', @id, 'Settled', 'BTC', 0.001, now())", other);
            insert.Parameters.AddWithValue("payment", $"{RandomUtils.GetUInt256()}:0");
            insert.Parameters.AddWithValue("id", InvoiceId);
            insertError = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync());
            await using var update = new NpgsqlCommand("UPDATE \"Payments\" SET \"Status\" = 'Unaccounted' WHERE \"InvoiceDataId\" = @id", other);
            update.Parameters.AddWithValue("id", InvoiceId);
            updateError = await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteNonQueryAsync());
        });
        Assert.True(await (await Settler(new FaultyFactory(connectionString, hook))).SettleIfUnchanged(InvoiceId, fingerprint, CancellationToken.None));
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, insertError?.SqlState);
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, updateError?.SqlState);
        Assert.Equal(1, SettledEvents);
    }

    [Fact]
    public async Task SendsTheSettledEventOnceWhenTheCommitWentThroughButItsAnswerWasLost()
    {
        var fingerprint = await CheckedThen(Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate));
        var fault = new FailingCommit(afterCommit: true);
        Assert.True(await (await Settler(new FaultyFactory(await ConnectionString(), fault))).SettleIfUnchanged(InvoiceId, fingerprint, CancellationToken.None));
        Assert.Equal(1, fault.Failures);
        Assert.Equal(Marked, await SavedState());
        Assert.Equal(1, SettledEvents);
    }

    [Fact]
    public async Task DoesNotTakeAMerchantsMarkForItsOwnAfterItsCommitFailed()
    {
        // This settle's commit fails (nothing written); before the database retries, the merchant marks the invoice
        // settled by hand. The retry must not report that mark as its own or send a second settled event.
        var fingerprint = await CheckedThen(Invoice(PaymentStatus.Settled, 3, InvoiceExceptionStatus.PaidLate));
        var connectionString = await ConnectionString();
        var fault = new FailingCommit(afterCommit: false)
        {
            AfterFailure = async () =>
            {
                await using var merchant = new NpgsqlConnection(connectionString);
                await merchant.OpenAsync();
                await using var mark = new NpgsqlCommand(
                    "UPDATE \"Invoices\" SET \"Status\" = 'Settled', \"ExceptionStatus\" = 'Marked' WHERE \"Id\" = @id", merchant);
                mark.Parameters.AddWithValue("id", InvoiceId);
                await mark.ExecuteNonQueryAsync();
            }
        };
        Assert.False(await (await Settler(new FaultyFactory(connectionString, fault))).SettleIfUnchanged(InvoiceId, fingerprint, CancellationToken.None));
        Assert.Equal(1, fault.Failures);
        Assert.Equal(Marked, await SavedState());
        Assert.Equal(0, SettledEvents);
    }

    /// <summary>
    /// Fails the first commit with a timeout, which BTCPay's database retries: after the commit went through (its answer
    /// was lost), or before it (nothing written). <see cref="AfterFailure"/> runs on the next context the settle opens.
    /// </summary>
    sealed class FailingCommit(bool afterCommit) : DbTransactionInterceptor
    {
        public int Failures;
        public Func<Task>? AfterFailure;

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!afterCommit && Interlocked.CompareExchange(ref Failures, 1, 0) == 0)
                throw new TimeoutException("Invented regtest failure before the commit");
            return result;
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (afterCommit && Interlocked.CompareExchange(ref Failures, 1, 0) == 0)
                throw new TimeoutException("Invented regtest failure after the commit went through");
            return Task.CompletedTask;
        }
    }

    /// <summary>Runs something on another connection while the settle's transaction is open, just before it commits.</summary>
    sealed class CommitHook(Func<Task> beforeCommit) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            await beforeCommit();
            return result;
        }
    }

    sealed class FaultyFactory(string connectionString, DbTransactionInterceptor interceptor) : ApplicationDbContextFactory(
        Options.Create(new BTCPayServer.Abstractions.Models.DatabaseOptions { ConnectionString = connectionString }), NullLoggerFactory.Instance)
    {
        public override ApplicationDbContext CreateContext(Action<NpgsqlDbContextOptionsBuilder>? npgsqlOptionsAction = null)
        {
            if (interceptor is FailingCommit { Failures: > 0 } fault && Interlocked.Exchange(ref fault.AfterFailure, null) is { } afterFailure)
                afterFailure().GetAwaiter().GetResult();
            using var original = base.CreateContext(npgsqlOptionsAction);
            var options = (DbContextOptions<ApplicationDbContext>)original.GetService<IDbContextOptions>();
            return new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>(options).AddInterceptors(interceptor).Options);
        }
    }
}
