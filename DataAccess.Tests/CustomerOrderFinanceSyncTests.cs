using DataAccess.Models;
using DataAccess.Models.FinanceIntegration;
using DataAccess.Repository;
using DataAccess.Services;
using DataAccess.Workflows;
using InvEntry.Contracts.CustomerOrders;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace DataAccess.Tests;

// Advance taken on the Customer Order screen reaches FinanceTracker like any other.
public sealed class CustomerOrderFinanceSyncTests
{
    [TestCase("Cash", "CASH")]
    [TestCase("GPAY", "NON_CASH")]
    public async Task New_order_receipt_is_queued_for_finance(string mode, string group)
    {
        var database = Guid.NewGuid().ToString();
        await using var context = CreateContext(database);
        SeedVoucherTypes(context);

        await CreateWorkflow(context).SaveAsync(NewOrder(mode, 5000M));

        var voucher = await context.Vouchers.AsNoTracking().SingleAsync();
        var item = await context.FinanceSyncOutboxes.AsNoTracking().SingleAsync();
        var payload = System.Text.Json.JsonSerializer.Deserialize<FinanceDocumentPayload>(
            item.Payload, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        Assert.Multiple(() =>
        {
            Assert.That(item.SourceType, Is.EqualTo("ADVANCE"));
            Assert.That(item.SourceEventId, Is.EqualTo($"VOUCHER-{voucher.Gkey}-ADVANCE"));
            Assert.That(item.DocumentNo, Is.EqualTo(voucher.VoucherNbr));
            Assert.That(payload.DocumentAmount, Is.EqualTo(5000M));
            Assert.That(payload.Movements.Single().Direction, Is.EqualTo("IN"));
            Assert.That(payload.Movements.Single().PaymentGroup, Is.EqualTo(group));
        });
    }

    [Test]
    public async Task Saving_the_order_again_keeps_the_receipt_dates_and_queues_nothing_more()
    {
        var database = Guid.NewGuid().ToString();
        await using var context = CreateContext(database);
        SeedVoucherTypes(context);
        var saved = await CreateWorkflow(context).SaveAsync(NewOrder("Cash", 5000M));
        var voucher = await context.Vouchers.AsNoTracking().SingleAsync();

        await using var nextSave = CreateContext(database);
        await CreateWorkflow(nextSave).SaveAsync(Resend(saved, voucher, "Cash", 5000M));

        await using var check = CreateContext(database);
        var after = await check.Vouchers.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(after.VoucherDate, Is.EqualTo(voucher.VoucherDate));
            Assert.That(after.TransDate, Is.EqualTo(voucher.TransDate));
            Assert.That(check.FinanceSyncOutboxes.Count(), Is.EqualTo(1));
        });
    }

    [TestCase("Cash", 6000)]
    [TestCase("GPAY", 5000)]
    public async Task Amount_and_mode_cannot_change_once_the_receipt_has_gone_to_finance(
        string mode, decimal amount)
    {
        var database = Guid.NewGuid().ToString();
        await using var context = CreateContext(database);
        SeedVoucherTypes(context);
        var saved = await CreateWorkflow(context).SaveAsync(NewOrder("Cash", 5000M));
        var voucher = await context.Vouchers.AsNoTracking().SingleAsync();

        await using var nextSave = CreateContext(database);
        var error = Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateWorkflow(nextSave).SaveAsync(Resend(saved, voucher, mode, amount)));

        Assert.That(error!.Message, Does.Contain("FinanceTracker"));

        await using var check = CreateContext(database);
        var after = await check.Vouchers.AsNoTracking().SingleAsync();
        Assert.That(after.TransAmount, Is.EqualTo(5000M));
        Assert.That(after.Mode, Is.EqualTo("Cash"));
    }

    [Test]
    public async Task Receipt_saved_before_this_sync_can_still_be_corrected()
    {
        var database = Guid.NewGuid().ToString();
        await using var context = CreateContext(database);
        SeedVoucherTypes(context);
        var saved = await CreateWorkflow(context, enabled: false).SaveAsync(NewOrder("Cash", 5000M));
        var voucher = await context.Vouchers.AsNoTracking().SingleAsync();

        await using var nextSave = CreateContext(database);
        await CreateWorkflow(nextSave).SaveAsync(Resend(saved, voucher, "Cash", 6000M));

        await using var check = CreateContext(database);
        Assert.That((await check.Vouchers.AsNoTracking().SingleAsync()).TransAmount, Is.EqualTo(6000M));
        Assert.That(check.FinanceSyncOutboxes.Count(), Is.EqualTo(0));
    }

    private static SaveCustomerOrderRequest NewOrder(string mode, decimal amount) => new()
    {
        Header = new() { CustGkey = 22, OrderDate = new DateTime(2026, 11, 6) },
        Lines = [new() { ProductId = "P1" }],
        Receipts = [new() { VoucherType = "Advance Receipt", Mode = mode, TransAmount = amount }]
    };

    // What the client sends for a saved receipt: no dates, description or ledgers.
    private static SaveCustomerOrderRequest Resend(SaveCustomerOrderResponse saved, Voucher voucher,
        string mode, decimal amount) => new()
    {
        Header = new() { Gkey = saved.Gkey, CustGkey = 22, OrderDate = new DateTime(2026, 11, 6) },
        Lines = [new() { ProductId = "P1" }],
        Receipts =
        [
            new()
            {
                Gkey = voucher.Gkey, TransType = "Receipt", VoucherType = "Advance Receipt",
                Mode = mode, TransAmount = amount
            }
        ]
    };

    private static void SeedVoucherTypes(MijmsContext context)
    {
        context.VoucherTypes.AddRange(
            new VoucherType { Gkey = 1, DocumentType = "Customer Order", DocNbrPrefix = "CO-", DocNbrLength = 4, LastUsedNumber = 0 },
            new VoucherType { Gkey = 2, DocumentType = "Advance Receipt", DocNbrPrefix = "AR-", DocNbrLength = 4, LastUsedNumber = 0 });
        context.SaveChanges();
    }

    private static MijmsContext CreateContext(string databaseName) =>
        new(new DbContextOptionsBuilder<MijmsContext>()
            .UseInMemoryDatabase(databaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private static CustomerOrderWorkflow CreateWorkflow(MijmsContext context, bool enabled = true) =>
        new(new RepositoryBase<CustomerOrder>(context),
            new RepositoryBase<CustomerOrderLine>(context),
            new RepositoryBase<OldMetalTransaction>(context),
            new RepositoryBase<Voucher>(context),
            new RepositoryBase<VoucherType>(context),
            new UnitOfWork(context),
            new FinanceSyncService(context, new FinanceInvoicePayloadBuilder(context),
                new UnusedPoster(), new UnusedStatusReader()),
            Options.Create(new FinanceSyncOptions { Enabled = enabled, OrgGkey = 1, LocationGkey = 1 }));

    private sealed class UnusedPoster : IFinanceDocumentPoster
    {
        public Task<FinancePostingResult> PostAsync(FinanceDocumentPayload payload,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class UnusedStatusReader : IFinanceDocumentStatusReader
    {
        public Task<FinanceRemoteEventState> GetStatusAsync(int orgGkey, string sourceSystem,
            string sourceEventId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
