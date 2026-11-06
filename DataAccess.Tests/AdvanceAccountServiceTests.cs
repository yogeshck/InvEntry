using DataAccess.Models;
using DataAccess.Repository;
using DataAccess.Services;
using DataAccess.Services.Advances;
using InvEntry.Contracts.Advances;
using InvEntry.Contracts.Invoices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using NUnit.Framework;

namespace DataAccess.Tests;

/// <summary>
/// Runs on SQLite in memory so the conditional UPDATEs (ExecuteUpdate), the
/// unique SOURCE_REF index and transactions behave as they do on SQL Server.
/// </summary>
[TestFixture]
public sealed class AdvanceAccountServiceTests
{
    private const int CustomerGkey = 501;
    private const int OtherCustomerGkey = 502;

    private SqliteConnection _connection = null!;
    private MijmsContext _context = null!;
    private AdvanceAccountService _service = null!;
    private int _advanceLedgerGkey;
    private int _rdLedgerGkey;

    [SetUp]
    public void SetUp()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _context = CreateContext();
        _context.Database.EnsureCreated();

        _context.OrgCustomers.AddRange(
            new OrgCustomer { Gkey = CustomerGkey },
            new OrgCustomer { Gkey = OtherCustomerGkey });

        var advanceLedger = new MtblLedger { LedgerName = "Advance", LedgerAccountCode = 1000 };
        var rdLedger = new MtblLedger { LedgerName = "RD", LedgerAccountCode = 3000 };
        _context.MtblLedgers.AddRange(
            advanceLedger,
            rdLedger,
            new MtblLedger { LedgerName = "Cash", LedgerAccountCode = 2000 });

        _context.VoucherTypes.AddRange(
            new VoucherType
            {
                Gkey = 1,
                DocumentType = AdvanceReceiptType.AdvanceReceipt,
                DocNbrPrefix = "AR-", DocNbrLength = 4, LastUsedNumber = 7, IsActive = true
            },
            new VoucherType
            {
                Gkey = 2,
                DocumentType = AdvanceReceiptType.RecurringDeposit,
                DocNbrPrefix = "RD-", DocNbrLength = 4, LastUsedNumber = 0, IsActive = true
            },
            new VoucherType
            {
                Gkey = 3,
                DocumentType = AdvanceRefundVoucher.VoucherType,
                DocNbrPrefix = "ARF-", DocNbrLength = 4, LastUsedNumber = 0, IsActive = true
            });

        _context.SaveChanges();
        _context.ChangeTracker.Clear();

        _advanceLedgerGkey = advanceLedger.Gkey;
        _rdLedgerGkey = rdLedger.Gkey;

        _service = CreateService(_context);
    }

    [TearDown]
    public void TearDown()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // =========================================================
    // RECEIPT
    // =========================================================

    [Test]
    public async Task Receipt_creates_voucher_ledger_row_and_balance_together()
    {
        var request = Receipt(AdvanceReceiptType.AdvanceReceipt, 5000M);

        var response = await _service.CreateReceiptAsync(request);

        var voucher = await _context.Vouchers.AsNoTracking().SingleAsync();
        var ledger = await _context.AdvanceLedgers.AsNoTracking().SingleAsync();
        var account = await _context.CustomerAdvanceAccounts.AsNoTracking().SingleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(response.IsReplay, Is.False);
            Assert.That(response.VoucherNbr, Is.EqualTo("AR-0008"));
            Assert.That(response.BalanceAmount, Is.EqualTo(5000M));

            Assert.That(voucher.TransType, Is.EqualTo("Receipt"));
            Assert.That(voucher.VoucherType, Is.EqualTo("Advance Receipt"));
            Assert.That(voucher.CustomerGkey, Is.EqualTo(CustomerGkey));
            Assert.That(voucher.ToLedgerGkey, Is.EqualTo(_advanceLedgerGkey));
            Assert.That(voucher.TransAmount, Is.EqualTo(5000M));
            Assert.That(voucher.Mode, Is.EqualTo("Cash"));
            Assert.That(voucher.SeqNbr, Is.EqualTo(1));

            Assert.That(account.AccountType, Is.EqualTo("OPEN"));
            Assert.That(account.AccountNbr, Is.EqualTo($"ADV-{account.Gkey:D6}"));
            Assert.That(account.MtblLedgersGkey, Is.EqualTo(_advanceLedgerGkey));
            Assert.That(account.BalanceAmount, Is.EqualTo(5000M));
            Assert.That(account.TotalReceivedAmount, Is.EqualTo(5000M));

            Assert.That(ledger.EntryType, Is.EqualTo("RECEIPT"));
            Assert.That(ledger.Amount, Is.EqualTo(5000M));
            Assert.That(ledger.VoucherGkey, Is.EqualTo(voucher.Gkey));
            Assert.That(ledger.AdvanceAccountGkey, Is.EqualTo(account.Gkey));
            Assert.That(ledger.SourceRef,
                Is.EqualTo(AdvanceAccountService.ReceiptSourceRef(request.ClientRequestId)));
        });
    }

    [Test]
    public async Task Second_receipt_adds_to_the_same_account()
    {
        await _service.CreateReceiptAsync(Receipt(AdvanceReceiptType.AdvanceReceipt, 5000M));
        var second = await _service.CreateReceiptAsync(Receipt(AdvanceReceiptType.AdvanceReceipt, 2500M));

        var account = await _context.CustomerAdvanceAccounts.AsNoTracking().SingleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.BalanceAmount, Is.EqualTo(7500M));
            Assert.That(account.BalanceAmount, Is.EqualTo(7500M));
            Assert.That(account.TotalReceivedAmount, Is.EqualTo(7500M));
            Assert.That(_context.AdvanceLedgers.Count(), Is.EqualTo(2));
            Assert.That(_context.Vouchers.Count(), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task Retried_receipt_with_same_request_id_is_recorded_once()
    {
        var request = Receipt(AdvanceReceiptType.AdvanceReceipt, 1000M);

        var first = await _service.CreateReceiptAsync(request);

        // A fresh context, as a retried HTTP request would get.
        using var retryContext = CreateContext();
        var retry = await CreateService(retryContext).CreateReceiptAsync(request);

        var account = await _context.CustomerAdvanceAccounts.AsNoTracking().SingleAsync();
        var voucherType = await _context.VoucherTypes.AsNoTracking()
            .SingleAsync(x => x.DocumentType == AdvanceReceiptType.AdvanceReceipt);

        Assert.Multiple(() =>
        {
            Assert.That(retry.IsReplay, Is.True);
            Assert.That(retry.VoucherGkey, Is.EqualTo(first.VoucherGkey));
            Assert.That(retry.VoucherNbr, Is.EqualTo(first.VoucherNbr));
            Assert.That(retry.AdvanceLedgerGkey, Is.EqualTo(first.AdvanceLedgerGkey));
            Assert.That(_context.Vouchers.Count(), Is.EqualTo(1));
            Assert.That(_context.AdvanceLedgers.Count(), Is.EqualTo(1));
            Assert.That(account.AccountType, Is.EqualTo("OPEN"));
            Assert.That(account.MtblLedgersGkey, Is.EqualTo(_advanceLedgerGkey));
            Assert.That(account.BalanceAmount, Is.EqualTo(1000M));
            Assert.That(account.TotalReceivedAmount, Is.EqualTo(1000M));
            Assert.That(voucherType.LastUsedNumber, Is.EqualTo(8));
        });
    }

    [Test]
    public async Task Concurrent_first_receipt_credits_the_open_account_the_other_request_created()
    {
        var interceptor = new CompetingOpenAccountInterceptor(
            () => CreateContext(), CustomerGkey, _advanceLedgerGkey);

        using var context = CreateContext(interceptor);
        var response = await CreateService(context)
            .CreateReceiptAsync(Receipt(AdvanceReceiptType.AdvanceReceipt, 5000M));

        var account = await _context.CustomerAdvanceAccounts.AsNoTracking().SingleAsync();
        var ledger = await _context.AdvanceLedgers.AsNoTracking().SingleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(interceptor.CompetingAccountGkey, Is.Not.Null);
            Assert.That(account.Gkey, Is.EqualTo(interceptor.CompetingAccountGkey));
            Assert.That(response.AdvanceAccountGkey, Is.EqualTo(account.Gkey));
            Assert.That(account.BalanceAmount, Is.EqualTo(5000M));
            Assert.That(ledger.AdvanceAccountGkey, Is.EqualTo(account.Gkey));
            Assert.That(_context.Vouchers.Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Second_active_open_account_for_a_customer_is_rejected()
    {
        await AddAccountAsync("OPEN", 0M);

        Assert.ThrowsAsync<DbUpdateException>(() => AddAccountAsync("OPEN", 0M));
        _context.ChangeTracker.Clear();

        // Closed OPEN accounts and other customers are not affected.
        await AddAccountAsync("OPEN", 0M, status: "CLOSED");
        await AddAccountAsync("OPEN", 0M, customerGkey: OtherCustomerGkey);
    }

    // =========================================================
    // VOUCHER NUMBERING
    // =========================================================

    [Test]
    public async Task Voucher_numbers_are_unique_across_contexts_and_a_stale_tracked_type_is_not_written_back()
    {
        // Loaded and tracked before numbering, as a workflow might.
        var tracked = await _context.VoucherTypes
            .SingleAsync(x => x.DocumentType == AdvanceReceiptType.AdvanceReceipt);

        var numbers = new VoucherNumberService(_context);
        var first = await numbers.GetNextNumberAsync(AdvanceReceiptType.AdvanceReceipt);
        var second = await numbers.GetNextNumberAsync(AdvanceReceiptType.AdvanceReceipt);

        using var otherContext = CreateContext();
        var third = await new VoucherNumberService(otherContext)
            .GetNextNumberAsync(AdvanceReceiptType.AdvanceReceipt);

        // An unrelated save of the stale context must not reset the counter.
        await _context.SaveChangesAsync();

        var stored = await otherContext.VoucherTypes.AsNoTracking()
            .SingleAsync(x => x.DocumentType == AdvanceReceiptType.AdvanceReceipt);

        Assert.Multiple(() =>
        {
            Assert.That(new[] { first, second, third },
                Is.EqualTo(new[] { "AR-0008", "AR-0009", "AR-0010" }));
            Assert.That(tracked.LastUsedNumber, Is.EqualTo(9));
            Assert.That(stored.LastUsedNumber, Is.EqualTo(10));
        });
    }

    [Test]
    public async Task Voucher_number_taken_in_a_rolled_back_transaction_is_reused()
    {
        var numbers = new VoucherNumberService(_context);

        await using (var transaction = await _context.Database.BeginTransactionAsync())
        {
            Assert.That(await numbers.GetNextNumberAsync(AdvanceReceiptType.AdvanceReceipt),
                Is.EqualTo("AR-0008"));
            await transaction.RollbackAsync();
        }

        Assert.That(await numbers.GetNextNumberAsync(AdvanceReceiptType.AdvanceReceipt),
            Is.EqualTo("AR-0008"));
    }

    [Test]
    public async Task Receipt_into_a_closed_account_writes_nothing()
    {
        var account = await AddAccountAsync("OPEN", 0M, status: "CLOSED");

        var request = Receipt(AdvanceReceiptType.AdvanceReceipt, 100M);
        request.AdvanceAccountGkey = account.Gkey;

        Assert.ThrowsAsync<AdvanceAccountBusinessException>(
            () => _service.CreateReceiptAsync(request));

        Assert.Multiple(() =>
        {
            Assert.That(_context.Vouchers.Count(), Is.Zero);
            Assert.That(_context.AdvanceLedgers.Count(), Is.Zero);
            Assert.That(_context.VoucherTypes.AsNoTracking()
                .Single(x => x.DocumentType == AdvanceReceiptType.AdvanceReceipt)
                .LastUsedNumber, Is.EqualTo(7));
        });
    }

    [Test]
    public async Task Rd_receipt_cannot_credit_an_advance_account()
    {
        var account = await AddAccountAsync("OPEN", 0M);

        var request = Receipt(AdvanceReceiptType.RecurringDeposit, 100M);
        request.AdvanceAccountGkey = account.Gkey;

        Assert.ThrowsAsync<AdvanceAccountBusinessException>(
            () => _service.CreateReceiptAsync(request));
    }

    // =========================================================
    // INVOICE DEBIT
    // =========================================================

    [Test]
    public async Task Invoice_adjustment_debits_balance_and_adds_adjustment_row()
    {
        var account = await AddAccountAsync("OPEN", 5000M);
        var invoice = Invoice(9001);

        await using (var tx = await _context.Database.BeginTransactionAsync())
        {
            await _service.ApplyInvoiceAdjustmentsAsync(invoice, new[]
            {
                Adj(AdvanceAccountService.AdvanceAdjMode, account.Gkey, 1500M),
                Adj(AdvanceAccountService.AdvanceAdjMode, account.Gkey, 500M),
                new InvoiceSettlementSaveModel { PaymentMode = "Cash", Amount = 999M }
            });
            await _context.SaveChangesAsync();
            await tx.CommitAsync();
        }

        var ledger = await _context.AdvanceLedgers.AsNoTracking().SingleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(Balance(account.Gkey), Is.EqualTo(3000M));
            Assert.That(ledger.EntryType, Is.EqualTo("ADJUSTMENT"));
            Assert.That(ledger.Amount, Is.EqualTo(-2000M));
            Assert.That(ledger.InvoiceGkey, Is.EqualTo(9001));
            Assert.That(ledger.InvoiceNbr, Is.EqualTo("B9001"));
            Assert.That(ledger.SourceRef, Is.EqualTo($"INVOICE-9001-ADJ-{account.Gkey}"));
        });
    }

    [Test]
    public async Task Insufficient_balance_fails_and_rolls_back()
    {
        var account = await AddAccountAsync("SCHEME", 1000M);
        var lines = new[] { Adj(AdvanceAccountService.RdAdjMode, account.Gkey, 1000.01M) };

        Assert.ThrowsAsync<AdvanceAccountBusinessException>(
            () => _service.ValidateInvoiceAdjustmentsAsync(CustomerGkey, lines));

        await using (var tx = await _context.Database.BeginTransactionAsync())
        {
            var ex = Assert.ThrowsAsync<AdvanceAccountBusinessException>(
                () => _service.ApplyInvoiceAdjustmentsAsync(Invoice(9002), lines));
            Assert.That(ex!.Message, Does.Contain("Insufficient balance"));
            await tx.RollbackAsync();
        }

        _context.ChangeTracker.Clear();

        Assert.Multiple(() =>
        {
            Assert.That(Balance(account.Gkey), Is.EqualTo(1000M));
            Assert.That(_context.AdvanceLedgers.Count(), Is.Zero);
        });
    }

    [Test]
    public async Task Balance_used_by_another_invoice_after_validation_fails_the_second_debit()
    {
        var account = await AddAccountAsync("OPEN", 3000M);
        var lines = new[] { Adj(AdvanceAccountService.AdvanceAdjMode, account.Gkey, 2000M) };

        // Both invoices pass validation against the same cached balance.
        await _service.ValidateInvoiceAdjustmentsAsync(CustomerGkey, lines);
        await _service.ValidateInvoiceAdjustmentsAsync(CustomerGkey, lines);

        await using (var tx = await _context.Database.BeginTransactionAsync())
        {
            await _service.ApplyInvoiceAdjustmentsAsync(Invoice(9003), lines);
            await _context.SaveChangesAsync();
            await tx.CommitAsync();
        }

        await using (var tx = await _context.Database.BeginTransactionAsync())
        {
            Assert.ThrowsAsync<AdvanceAccountBusinessException>(
                () => _service.ApplyInvoiceAdjustmentsAsync(Invoice(9004), lines));
            await tx.RollbackAsync();
        }

        _context.ChangeTracker.Clear();

        Assert.Multiple(() =>
        {
            Assert.That(Balance(account.Gkey), Is.EqualTo(1000M));
            Assert.That(_context.AdvanceLedgers.Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Retried_invoice_adjustment_debits_once()
    {
        var account = await AddAccountAsync("OPEN", 5000M);
        var lines = new[] { Adj(AdvanceAccountService.AdvanceAdjMode, account.Gkey, 1200M) };

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var tx = await _context.Database.BeginTransactionAsync();
            await _service.ApplyInvoiceAdjustmentsAsync(Invoice(9005), lines);
            await _context.SaveChangesAsync();
            await tx.CommitAsync();
        }

        Assert.Multiple(() =>
        {
            Assert.That(Balance(account.Gkey), Is.EqualTo(3800M));
            Assert.That(_context.AdvanceLedgers.Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Adjustment_line_must_name_an_account_of_the_invoice_customer_and_matching_mode()
    {
        var advance = await AddAccountAsync("OPEN", 5000M);
        var others = await AddAccountAsync("OPEN", 5000M, customerGkey: OtherCustomerGkey);

        Assert.Multiple(() =>
        {
            Assert.ThrowsAsync<AdvanceAccountBusinessException>(() =>
                _service.ValidateInvoiceAdjustmentsAsync(CustomerGkey,
                    new[] { Adj(AdvanceAccountService.AdvanceAdjMode, null, 100M) }));

            Assert.ThrowsAsync<AdvanceAccountBusinessException>(() =>
                _service.ValidateInvoiceAdjustmentsAsync(CustomerGkey,
                    new[] { Adj(AdvanceAccountService.AdvanceAdjMode, others.Gkey, 100M) }));

            Assert.ThrowsAsync<AdvanceAccountBusinessException>(() =>
                _service.ValidateInvoiceAdjustmentsAsync(CustomerGkey,
                    new[] { Adj(AdvanceAccountService.RdAdjMode, advance.Gkey, 100M) }));
        });
    }

    // =========================================================
    // REFUND
    // =========================================================

    private static AdvanceRefundRequest Refund(
        int accountGkey,
        decimal amount,
        int customerGkey = CustomerGkey,
        string mode = "Cash") =>
        new()
        {
            ClientRequestId = Guid.NewGuid(),
            CustomerGkey = customerGkey,
            AdvanceAccountGkey = accountGkey,
            Amount = amount,
            Mode = mode
        };

    [Test]
    public async Task Refund_creates_payment_voucher_ledger_row_and_reduces_balance()
    {
        var advance = await AddAccountAsync("OPEN", 1000M);

        var response = await _service.CreateRefundAsync(Refund(advance.Gkey, 1000M));

        Assert.That(response.VoucherNbr, Is.EqualTo("ARF-0001"));
        Assert.That(response.Amount, Is.EqualTo(1000M));
        Assert.That(response.BalanceAmount, Is.EqualTo(0M));
        Assert.That(response.IsReplay, Is.False);
        Assert.That(Balance(advance.Gkey), Is.EqualTo(0M));

        var voucher = _context.Vouchers.AsNoTracking().Single();
        Assert.That(voucher.TransType, Is.EqualTo("Payment"));
        Assert.That(voucher.VoucherType, Is.EqualTo("Advance Refund"));
        Assert.That(voucher.TransAmount, Is.EqualTo(1000M));
        Assert.That(voucher.RefDocGkey, Is.Null);

        var ledger = _context.AdvanceLedgers.AsNoTracking().Single();
        Assert.That(ledger.EntryType, Is.EqualTo(AdvanceLedgerEntryType.Refund));
        Assert.That(ledger.Amount, Is.EqualTo(-1000M));
        Assert.That(ledger.VoucherGkey, Is.EqualTo(voucher.Gkey));

        // The account stays open for the customer's future advances,
        // and what they paid in over time is unchanged.
        var account = _context.CustomerAdvanceAccounts.AsNoTracking().Single();
        Assert.That(account.Status, Is.EqualTo("ACTIVE"));
        Assert.That(account.TotalReceivedAmount, Is.EqualTo(1000M));
    }

    [Test]
    public async Task Partial_refund_leaves_the_rest_for_billing()
    {
        var advance = await AddAccountAsync("OPEN", 1000M);

        var response = await _service.CreateRefundAsync(Refund(advance.Gkey, 400M));

        Assert.That(response.BalanceAmount, Is.EqualTo(600M));
        Assert.That(
            (await _service.GetAvailableAccountsAsync(CustomerGkey)).Single().BalanceAmount,
            Is.EqualTo(600M));
    }

    [Test]
    public async Task Two_refunds_are_allowed_until_the_balance_runs_out()
    {
        var advance = await AddAccountAsync("OPEN", 1000M);

        await _service.CreateRefundAsync(Refund(advance.Gkey, 400M));
        await _service.CreateRefundAsync(Refund(advance.Gkey, 600M));

        Assert.That(Balance(advance.Gkey), Is.EqualTo(0M));
        Assert.That(_context.AdvanceLedgers.AsNoTracking().Count(), Is.EqualTo(2));
    }

    [Test]
    public async Task Retried_refund_with_same_request_id_pays_once()
    {
        var advance = await AddAccountAsync("OPEN", 1000M);
        var request = Refund(advance.Gkey, 400M);

        var first = await _service.CreateRefundAsync(request);
        var retry = await _service.CreateRefundAsync(request);

        Assert.That(retry.IsReplay, Is.True);
        Assert.That(retry.VoucherGkey, Is.EqualTo(first.VoucherGkey));
        Assert.That(retry.Amount, Is.EqualTo(400M));
        Assert.That(Balance(advance.Gkey), Is.EqualTo(600M));
        Assert.That(_context.Vouchers.AsNoTracking().Count(), Is.EqualTo(1));
    }

    [Test]
    public async Task Refund_above_the_balance_writes_nothing()
    {
        var advance = await AddAccountAsync("OPEN", 1000M);

        Assert.ThrowsAsync<AdvanceAccountBusinessException>(() =>
            _service.CreateRefundAsync(Refund(advance.Gkey, 1000.01M)));

        Assert.That(Balance(advance.Gkey), Is.EqualTo(1000M));
        Assert.That(_context.Vouchers.AsNoTracking().Count(), Is.EqualTo(0));
        Assert.That(_context.AdvanceLedgers.AsNoTracking().Count(), Is.EqualTo(0));
    }

    [Test]
    public async Task Refund_is_rejected_for_rd_closed_and_other_customers_accounts()
    {
        var rd = await AddAccountAsync("SCHEME", 1000M);
        var closed = await AddAccountAsync("OPEN", 1000M, status: "CLOSED");
        var other = await AddAccountAsync("OPEN", 1000M, customerGkey: OtherCustomerGkey);

        Assert.Multiple(() =>
        {
            Assert.ThrowsAsync<AdvanceAccountBusinessException>(() =>
                _service.CreateRefundAsync(Refund(rd.Gkey, 100M)));
            Assert.ThrowsAsync<AdvanceAccountBusinessException>(() =>
                _service.CreateRefundAsync(Refund(closed.Gkey, 100M)));
            Assert.ThrowsAsync<AdvanceAccountBusinessException>(() =>
                _service.CreateRefundAsync(Refund(other.Gkey, 100M)));
        });

        Assert.That(_context.Vouchers.AsNoTracking().Count(), Is.EqualTo(0));
    }

    [TestCase("Advance Adj")]
    [TestCase("RD Adj")]
    [TestCase("Credit")]
    [TestCase("Discount")]
    [TestCase(" ")]
    public async Task Refund_must_use_a_mode_that_pays_money(string mode)
    {
        var advance = await AddAccountAsync("OPEN", 1000M);

        Assert.ThrowsAsync<AdvanceAccountBusinessException>(() =>
            _service.CreateRefundAsync(Refund(advance.Gkey, 100M, mode: mode)));
    }

    [Test]
    public async Task Refund_without_a_configured_voucher_type_writes_nothing()
    {
        var advance = await AddAccountAsync("OPEN", 1000M);

        _context.VoucherTypes.Remove(
            _context.VoucherTypes.Single(x => x.DocumentType == AdvanceRefundVoucher.VoucherType));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.CreateRefundAsync(Refund(advance.Gkey, 100M)));

        Assert.That(Balance(advance.Gkey), Is.EqualTo(1000M));
    }

    [Test]
    public async Task Refund_voucher_prints_the_amount_paid_and_the_balance_after_it()
    {
        var receipt = await _service.CreateReceiptAsync(Receipt(AdvanceReceiptType.AdvanceReceipt, 21000M));
        var refund = await _service.CreateRefundAsync(Refund(receipt.AdvanceAccountGkey, 1000M));

        var print = await _service.GetReceiptPrintAsync(refund.VoucherGkey);

        Assert.That(print, Is.Not.Null);
        Assert.That(print!.IsRefund, Is.True);
        Assert.That(print.Amount, Is.EqualTo(1000M));
        Assert.That(print.BalanceAfter, Is.EqualTo(20000M));
        Assert.That(print.TotalReceivedToDate, Is.EqualTo(21000M));

        var receiptPrint = await _service.GetReceiptPrintAsync(receipt.VoucherGkey);
        Assert.That(receiptPrint!.IsRefund, Is.False);
        Assert.That(receiptPrint.Amount, Is.EqualTo(21000M));
    }

    [Test]
    public async Task Refund_voucher_shows_how_the_advance_was_used()
    {
        var receipt = await _service.CreateReceiptAsync(Receipt(AdvanceReceiptType.AdvanceReceipt, 51000M));

        await using (var tx = await _context.Database.BeginTransactionAsync())
        {
            await _service.ApplyInvoiceAdjustmentsAsync(Invoice(9101), new[]
            {
                Adj(AdvanceAccountService.AdvanceAdjMode, receipt.AdvanceAccountGkey, 50000M)
            });
            await _context.SaveChangesAsync();
            await tx.CommitAsync();
        }

        var first = await _service.CreateRefundAsync(Refund(receipt.AdvanceAccountGkey, 400M));
        var second = await _service.CreateRefundAsync(Refund(receipt.AdvanceAccountGkey, 600M));

        var firstPrint = await _service.GetReceiptPrintAsync(first.VoucherGkey);
        Assert.That(firstPrint!.UtilisedToDate, Is.EqualTo(50000M));
        Assert.That(firstPrint.RefundedBefore, Is.EqualTo(0M));
        Assert.That(firstPrint.BalanceAfter, Is.EqualTo(600M));

        var secondPrint = await _service.GetReceiptPrintAsync(second.VoucherGkey);
        Assert.That(secondPrint!.TotalReceivedToDate, Is.EqualTo(51000M));
        Assert.That(secondPrint.UtilisedToDate, Is.EqualTo(50000M));
        Assert.That(secondPrint.RefundedBefore, Is.EqualTo(400M));
        Assert.That(secondPrint.Amount, Is.EqualTo(600M));
        Assert.That(secondPrint.BalanceAfter, Is.EqualTo(0M));
    }

    // =========================================================
    // CUSTOMER ORDER RECEIPTS
    // =========================================================

    private DataAccess.Workflows.CustomerOrderWorkflow CreateOrderWorkflow() =>
        new(new RepositoryBase<CustomerOrder>(_context),
            new RepositoryBase<CustomerOrderLine>(_context),
            new RepositoryBase<OldMetalTransaction>(_context),
            new RepositoryBase<Voucher>(_context),
            new RepositoryBase<VoucherType>(_context),
            new UnitOfWork(_context),
            advanceAccountService: _service);

    private void SeedOrderVoucherType()
    {
        _context.VoucherTypes.Add(new VoucherType
        {
            Gkey = 4, DocumentType = "Customer Order", DocNbrPrefix = "CO-", DocNbrLength = 4,
            LastUsedNumber = 0, IsActive = true
        });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    private static InvEntry.Contracts.CustomerOrders.SaveCustomerOrderRequest OrderWith(
        decimal amount, int gkey = 0, int receiptGkey = 0) => new()
    {
        Header = new() { Gkey = gkey, CustGkey = CustomerGkey, OrderDate = DateTime.Today },
        Lines = [new() { ProductId = "P1" }],
        Receipts =
        [
            new()
            {
                Gkey = receiptGkey, VoucherType = AdvanceReceiptType.AdvanceReceipt,
                Mode = "Cash", TransAmount = amount
            }
        ]
    };

    [Test]
    public async Task Order_receipt_opens_an_order_account_billing_can_adjust()
    {
        SeedOrderVoucherType();

        var saved = await CreateOrderWorkflow().SaveAsync(OrderWith(21000M));
        _context.ChangeTracker.Clear();

        var available = (await _service.GetAvailableAccountsAsync(CustomerGkey)).Single();
        var ledger = _context.AdvanceLedgers.AsNoTracking().Single();
        var voucher = _context.Vouchers.AsNoTracking().Single();

        Assert.Multiple(() =>
        {
            Assert.That(available.AccountType, Is.EqualTo("ORDER"));
            Assert.That(available.AccountNbr, Does.StartWith("ORD-"));
            Assert.That(available.SettlementMode, Is.EqualTo("Advance Adj"));
            Assert.That(available.BalanceAmount, Is.EqualTo(21000M));
            Assert.That(available.CustomerOrderNbr, Is.EqualTo(saved.OrderNbr));
            Assert.That(ledger.EntryType, Is.EqualTo(AdvanceLedgerEntryType.Receipt));
            Assert.That(ledger.Amount, Is.EqualTo(21000M));
            Assert.That(ledger.VoucherGkey, Is.EqualTo(voucher.Gkey));
        });
    }

    [Test]
    public async Task Second_receipt_on_an_order_adds_to_the_same_account()
    {
        SeedOrderVoucherType();

        var saved = await CreateOrderWorkflow().SaveAsync(OrderWith(21000M));
        _context.ChangeTracker.Clear();
        await CreateOrderWorkflow().SaveAsync(OrderWith(4000M, gkey: saved.Gkey));
        _context.ChangeTracker.Clear();

        var account = _context.CustomerAdvanceAccounts.AsNoTracking().Single();
        Assert.That(account.BalanceAmount, Is.EqualTo(25000M));
        Assert.That(account.TotalReceivedAmount, Is.EqualTo(25000M));
        Assert.That(_context.AdvanceLedgers.AsNoTracking().Count(), Is.EqualTo(2));
    }

    [Test]
    public async Task Saving_an_order_again_does_not_credit_its_receipt_twice()
    {
        SeedOrderVoucherType();

        var saved = await CreateOrderWorkflow().SaveAsync(OrderWith(21000M));
        var voucherGkey = _context.Vouchers.AsNoTracking().Single().Gkey;
        _context.ChangeTracker.Clear();

        await CreateOrderWorkflow().SaveAsync(OrderWith(21000M, saved.Gkey, voucherGkey));
        _context.ChangeTracker.Clear();

        Assert.That(_context.CustomerAdvanceAccounts.AsNoTracking().Single().BalanceAmount, Is.EqualTo(21000M));
        Assert.That(_context.AdvanceLedgers.AsNoTracking().Count(), Is.EqualTo(1));
    }

    [Test]
    public async Task Order_receipt_in_the_balance_cannot_change_amount()
    {
        SeedOrderVoucherType();

        var saved = await CreateOrderWorkflow().SaveAsync(OrderWith(21000M));
        var voucherGkey = _context.Vouchers.AsNoTracking().Single().Gkey;
        _context.ChangeTracker.Clear();

        var error = Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateOrderWorkflow().SaveAsync(OrderWith(9000M, saved.Gkey, voucherGkey)));
        _context.ChangeTracker.Clear();

        Assert.That(error!.Message, Does.Contain("advance balance"));
        Assert.That(_context.Vouchers.AsNoTracking().Single().TransAmount, Is.EqualTo(21000M));
    }

    [Test]
    public async Task Order_advance_is_used_on_an_invoice_and_the_rest_refunded()
    {
        SeedOrderVoucherType();
        await CreateOrderWorkflow().SaveAsync(OrderWith(21000M));
        _context.ChangeTracker.Clear();
        var account = _context.CustomerAdvanceAccounts.AsNoTracking().Single();

        await using (var tx = await _context.Database.BeginTransactionAsync())
        {
            await _service.ApplyInvoiceAdjustmentsAsync(Invoice(9201), new[]
            {
                Adj(AdvanceAccountService.AdvanceAdjMode, account.Gkey, 20000M)
            });
            await _context.SaveChangesAsync();
            await tx.CommitAsync();
        }

        var refund = await _service.CreateRefundAsync(Refund(account.Gkey, 1000M));

        Assert.That(refund.BalanceAmount, Is.EqualTo(0M));
    }

    // =========================================================
    // FINANCE SYNC
    // =========================================================

    private AdvanceAccountService CreateSyncingService(bool enabled = true) =>
        new(_context,
            new VoucherNumberService(_context),
            new AuditIdentityProvider(),
            new FinanceSyncService(_context, new FinanceInvoicePayloadBuilder(_context),
                new UnusedPoster(), new UnusedStatusReader()),
            Microsoft.Extensions.Options.Options.Create(new FinanceSyncOptions
            {
                Enabled = enabled, OrgGkey = 1, LocationGkey = 1
            }));

    [Test]
    public async Task Receipt_and_refund_are_queued_for_finance_with_the_voucher()
    {
        var service = CreateSyncingService();

        var receipt = await service.CreateReceiptAsync(Receipt(AdvanceReceiptType.AdvanceReceipt, 21000M));
        var refund = await service.CreateRefundAsync(Refund(receipt.AdvanceAccountGkey, 1000M));

        var events = _context.FinanceSyncOutboxes.AsNoTracking().OrderBy(x => x.Gkey).ToList();

        Assert.That(events.Select(x => x.SourceEventId), Is.EqualTo(new[]
        {
            $"VOUCHER-{receipt.VoucherGkey}-ADVANCE",
            $"VOUCHER-{refund.VoucherGkey}-ADVANCE"
        }));
        Assert.That(events.Select(x => x.SourceType).Distinct().Single(), Is.EqualTo("ADVANCE"));
        Assert.That(events.Select(x => x.Status).Distinct().Single(), Is.EqualTo("PENDING"));
        Assert.That(events[1].DocumentNo, Is.EqualTo(refund.VoucherNbr));
    }

    [Test]
    public async Task Retried_receipt_is_queued_once()
    {
        var service = CreateSyncingService();
        var request = Receipt(AdvanceReceiptType.AdvanceReceipt, 5000M);

        await service.CreateReceiptAsync(request);
        await service.CreateReceiptAsync(request);

        Assert.That(_context.FinanceSyncOutboxes.AsNoTracking().Count(), Is.EqualTo(1));
    }

    [Test]
    public async Task Nothing_is_queued_when_finance_sync_is_switched_off()
    {
        await CreateSyncingService(enabled: false)
            .CreateReceiptAsync(Receipt(AdvanceReceiptType.AdvanceReceipt, 5000M));

        Assert.That(_context.FinanceSyncOutboxes.AsNoTracking().Count(), Is.EqualTo(0));
    }

    private sealed class UnusedPoster : IFinanceDocumentPoster
    {
        public Task<FinancePostingResult> PostAsync(
            DataAccess.Models.FinanceIntegration.FinanceDocumentPayload payload,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class UnusedStatusReader : IFinanceDocumentStatusReader
    {
        public Task<FinanceRemoteEventState> GetStatusAsync(int orgGkey, string sourceSystem,
            string sourceEventId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    // =========================================================
    // AVAILABLE ACCOUNTS
    // =========================================================

    [Test]
    public async Task Available_accounts_are_active_with_balance_and_carry_settlement_mode()
    {
        var advance = await AddAccountAsync("OPEN", 2500M);
        var rd = await AddAccountAsync("SCHEME", 6000M);
        // Zero balance: not offered. (Only one active OPEN account per customer.)
        await AddAccountAsync("SCHEME", 0M);
        await AddAccountAsync("OPEN", 900M, status: "CLOSED");
        await AddAccountAsync("OPEN", 700M, customerGkey: OtherCustomerGkey);

        var accounts = await _service.GetAvailableAccountsAsync(CustomerGkey);

        Assert.That(accounts.Select(x => (x.AdvanceAccountGkey, x.SettlementMode, x.BalanceAmount)),
            Is.EquivalentTo(new[]
            {
                (advance.Gkey, "Advance Adj", 2500M),
                (rd.Gkey, "RD Adj", 6000M)
            }));
    }

    // =========================================================
    // HELPERS
    // =========================================================

    private MijmsContext CreateContext(params IInterceptor[] interceptors) =>
        new SqliteMijmsContext(new DbContextOptionsBuilder<MijmsContext>()
            .UseSqlite(_connection)
            .AddInterceptors(interceptors)
            .Options);

    private static AdvanceAccountService CreateService(MijmsContext context) =>
        new(context,
            new VoucherNumberService(context),
            new AuditIdentityProvider());

    /// <summary>
    /// Simulates a concurrent first receipt: just before this context inserts
    /// the customer's OPEN account, another context opens one in the same
    /// database transaction, so the insert hits UX_CUSTOMER_ADVANCE_ACCOUNT_OPEN.
    /// </summary>
    private sealed class CompetingOpenAccountInterceptor(
        Func<MijmsContext> createContext,
        int customerGkey,
        int ledgerGkey) : SaveChangesInterceptor
    {
        public int? CompetingAccountGkey { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var context = eventData.Context!;

            if (CompetingAccountGkey is null &&
                context.ChangeTracker.Entries<CustomerAdvanceAccount>()
                    .Any(x => x.State == EntityState.Added))
            {
                using var other = createContext();
                other.Database.UseTransaction(
                    context.Database.CurrentTransaction!.GetDbTransaction());

                var competing = new CustomerAdvanceAccount
                {
                    AccountNbr = "ADV-OTHER",
                    AccountType = "OPEN",
                    CustGkey = customerGkey,
                    MtblLedgersGkey = ledgerGkey,
                    Status = "ACTIVE",
                    OpenedOn = DateOnly.FromDateTime(DateTime.Today),
                    CreatedBy = "OTHER",
                    CreatedOn = DateTime.Now
                };

                other.CustomerAdvanceAccounts.Add(competing);
                await other.SaveChangesAsync(cancellationToken);
                CompetingAccountGkey = competing.Gkey;
            }

            return result;
        }
    }

    private static AdvanceReceiptRequest Receipt(string type, decimal amount) => new()
    {
        ClientRequestId = Guid.NewGuid(),
        CustomerGkey = CustomerGkey,
        ReceiptType = type,
        Amount = amount,
        Mode = "Cash",
        TransDesc = "test receipt"
    };

    private static InvoiceSettlementSaveModel Adj(string mode, int? accountGkey, decimal amount) => new()
    {
        SettlementType = InvoiceSettlementType.Receipt,
        PaymentMode = mode,
        AdvanceAccountGkey = accountGkey,
        Amount = amount
    };

    private static InvoiceHeader Invoice(int gkey) => new()
    {
        Gkey = gkey,
        InvNbr = $"B{gkey}",
        InvDate = DateTime.Today,
        CustGkey = CustomerGkey
    };

    private async Task<CustomerAdvanceAccount> AddAccountAsync(
        string type,
        decimal balance,
        string status = "ACTIVE",
        int customerGkey = CustomerGkey)
    {
        var account = new CustomerAdvanceAccount
        {
            AccountNbr = $"T-{Guid.NewGuid():N}",
            AccountType = type,
            CustGkey = customerGkey,
            MtblLedgersGkey = type == "SCHEME" ? _rdLedgerGkey : _advanceLedgerGkey,
            Status = status,
            OpenedOn = DateOnly.FromDateTime(DateTime.Today),
            ClosedOn = status == "CLOSED" ? DateOnly.FromDateTime(DateTime.Today) : null,
            BalanceAmount = balance,
            TotalReceivedAmount = balance,
            CreatedBy = "TEST",
            CreatedOn = DateTime.Now
        };

        _context.CustomerAdvanceAccounts.Add(account);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return account;
    }

    private decimal Balance(int accountGkey) =>
        _context.CustomerAdvanceAccounts.AsNoTracking()
            .Single(x => x.Gkey == accountGkey).BalanceAmount;

    /// <summary>
    /// SQLite has no ROWVERSION and stores decimals as text (compared as text),
    /// so the test model generates the row version and stores money as REAL.
    /// </summary>
    internal sealed class SqliteMijmsContext(DbContextOptions<MijmsContext> options)
        : MijmsContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<CustomerAdvanceAccount>()
                .Property(x => x.RowVersion)
                .HasDefaultValueSql("randomblob(8)");

            foreach (var property in modelBuilder.Model.GetEntityTypes()
                         .SelectMany(x => x.GetProperties())
                         .Where(x => x.ClrType == typeof(decimal) || x.ClrType == typeof(decimal?)))
            {
                property.SetValueConverter(property.ClrType == typeof(decimal)
                    ? new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<decimal, double>(
                        v => (double)v, v => (decimal)v)
                    : new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<decimal?, double?>(
                        v => (double?)v, v => (decimal?)v));
                property.SetColumnType("REAL");
            }
        }
    }
}
