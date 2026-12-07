using DataAccess.Models;
using DataAccess.Services.Schemes;
using InvEntry.Contracts.Advances;
using InvEntry.Contracts.Invoices;
using InvEntry.Contracts.Schemes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DataAccess.Services.Advances;

/// <summary>
/// Server-side handling of customer advance and RD balances.
///
/// CUSTOMER_ADVANCE_ACCOUNT.BALANCE_AMOUNT / TOTAL_RECEIVED_AMOUNT are a cache of
/// ADVANCE_LEDGER and are only changed by a conditional UPDATE in the same
/// transaction as the ledger insert. Ledger rows are never updated or deleted.
/// </summary>
public sealed class AdvanceAccountService : IAdvanceAccountService
{
    public const string AdvanceAdjMode = "Advance Adj";
    public const string RdAdjMode = "RD Adj";
    public const string CreditMode = "Credit";
    public const string DiscountMode = "Discount";

    public const int AdvanceLedgerAccountCode = 1000;
    public const int RdLedgerAccountCode = 3000;

    // Ledger the money comes from on a receipt voucher (as the client used to send).
    public const int ReceiptFromLedgerAccountCode = 2000;

    public const string AccountTypeOpen = "OPEN";
    public const string AccountTypeScheme = "SCHEME";
    public const string AccountTypeOrder = "ORDER";
    public const string StatusActive = "ACTIVE";

    private const string ReceiptVoucherTransType = "Receipt";

    private readonly MijmsContext _context;
    private readonly IVoucherNumberService _voucherNumberService;
    private readonly IAuditIdentityProvider _auditIdentityProvider;
    private readonly FinanceSyncService? _financeSyncService;
    private readonly FinanceSyncOptions? _financeSyncOptions;
    private readonly bool _requireRdBalance;

    public AdvanceAccountService(
        MijmsContext context,
        IVoucherNumberService voucherNumberService,
        IAuditIdentityProvider auditIdentityProvider,
        FinanceSyncService? financeSyncService = null,
        IOptions<FinanceSyncOptions>? financeSyncOptions = null,
        IOptions<SettlementRulesOptions>? settlementRules = null)
    {
        _context = context;
        _voucherNumberService = voucherNumberService;
        _auditIdentityProvider = auditIdentityProvider;
        _financeSyncService = financeSyncService;
        _financeSyncOptions = financeSyncOptions?.Value;
        _requireRdBalance = settlementRules?.Value.RequireRdBalance ?? true;
    }

    /// <summary>
    /// Saved in the voucher's transaction: the money can never be in InvEntry
    /// but missing from FinanceTracker.
    /// </summary>
    private async Task QueueFinanceSyncAsync(
        int voucherGkey,
        CancellationToken cancellationToken)
    {
        if (_financeSyncService is null || _financeSyncOptions is not { Enabled: true })
            return;

        await _financeSyncService.QueueAdvanceSyncAsync(
            voucherGkey,
            _financeSyncOptions.OrgGkey,
            _financeSyncOptions.LocationGkey,
            cancellationToken);
    }

    public static string ReceiptSourceRef(Guid clientRequestId) =>
        $"RECEIPT-{clientRequestId:N}";

    public static string OrderReceiptSourceRef(int voucherGkey) =>
        $"ORDER-RECEIPT-{voucherGkey}";

    public static string RefundSourceRef(Guid clientRequestId) =>
        $"REFUND-{clientRequestId:N}";

    public static string InvoiceAdjustmentSourceRef(int invoiceGkey, int advanceAccountGkey) =>
        $"INVOICE-{invoiceGkey}-ADJ-{advanceAccountGkey}";

    public static bool IsAdjustmentMode(string? mode) =>
        string.Equals(mode?.Trim(), AdvanceAdjMode, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mode?.Trim(), RdAdjMode, StringComparison.OrdinalIgnoreCase);

    /// <summary>RD money lives in SCHEME accounts; every other account type is an advance.</summary>
    public static string SettlementModeFor(string accountType) =>
        string.Equals(accountType, AccountTypeScheme, StringComparison.OrdinalIgnoreCase)
            ? RdAdjMode
            : AdvanceAdjMode;

    // =========================================================
    // RECEIPT
    // =========================================================

    public async Task<AdvanceReceiptResponse> CreateReceiptAsync(
        AdvanceReceiptRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.ClientRequestId == Guid.Empty)
            throw new AdvanceAccountBusinessException("ClientRequestId is required.");

        if (request.CustomerGkey <= 0)
            throw new AdvanceAccountBusinessException("Customer is required.");

        if (request.Amount <= 0M)
            throw new AdvanceAccountBusinessException("Receipt amount must be greater than zero.");

        if (decimal.Round(request.Amount, 2) != request.Amount)
            throw new AdvanceAccountBusinessException("Receipt amount cannot have more than two decimals.");

        if (string.IsNullOrWhiteSpace(request.Mode))
            throw new AdvanceAccountBusinessException("Receipt mode is required.");

        var receiptType = NormaliseReceiptType(request.ReceiptType);
        var sourceRef = ReceiptSourceRef(request.ClientRequestId);

        var existing = await FindReplayAsync(sourceRef, cancellationToken);
        if (existing is not null)
            return existing;

        await using var transaction =
            await _context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            var customerExists = await _context.OrgCustomers
                .AnyAsync(x => x.Gkey == request.CustomerGkey, cancellationToken);

            if (!customerExists)
                throw new AdvanceAccountBusinessException(
                    $"Customer {request.CustomerGkey} was not found.");

            var isRd = receiptType == AdvanceReceiptType.RecurringDeposit;
            var toLedger = await GetSingleLedgerAsync(
                isRd ? RdLedgerAccountCode : AdvanceLedgerAccountCode, cancellationToken);

            var fromLedgerGkey = await _context.MtblLedgers
                .Where(x => x.LedgerAccountCode == ReceiptFromLedgerAccountCode)
                .Select(x => (int?)x.Gkey)
                .FirstOrDefaultAsync(cancellationToken);

            var now = DateTime.Now;
            var transDate = request.TransDate ?? now;
            var identity = _auditIdentityProvider.GetCurrentIdentity();

            var account = await ResolveReceiptAccountAsync(
                request, isRd, toLedger.Gkey, transDate, identity, cancellationToken);

            // RD receipts pay a scheme: its terms decide the schedule and,
            // for a weight scheme, the grams bought at today's rate.
            SchemePlanDto? schemeTerms = null;
            DailyRate? rate = null;
            var weight = 0M;

            if (isRd)
            {
                var termsSnapshot = await _context.SchemeEnrollments
                    .AsNoTracking()
                    .Where(x => x.AdvanceAccountGkey == account.Gkey)
                    .Select(x => x.TermsSnapshot)
                    .FirstOrDefaultAsync(cancellationToken)
                    ?? throw new AdvanceAccountBusinessException(
                        $"RD account {account.AccountNbr} has no scheme enrollment.");

                schemeTerms = SchemeTerms.ReadSnapshot(termsSnapshot);

                if (schemeTerms.SchemeType == SchemeType.Weight)
                {
                    rate = await FindDailyRateAsync(
                        schemeTerms.Metal, schemeTerms.Purity, transDate, cancellationToken);

                    weight = SchemeTerms.Grams(request.Amount, rate.Price!.Value);

                    if (weight <= 0M)
                        throw new AdvanceAccountBusinessException(
                            $"₹{request.Amount:N2} buys less than 0.001 g at ₹{rate.Price:N2} per gram.");
                }
            }

            var voucher = new Voucher
            {
                SeqNbr = await NextDailySequenceAsync(transDate, cancellationToken),
                CustomerGkey = request.CustomerGkey,
                TransType = ReceiptVoucherTransType,
                VoucherType = receiptType,
                Mode = request.Mode.Trim(),
                TransAmount = request.Amount,
                VoucherNbr = await _voucherNumberService.GetNextNumberAsync(
                    receiptType, cancellationToken),
                VoucherDate = transDate,
                TransDate = transDate,
                TransDesc = Truncate(request.TransDesc, 50),
                FromLedgerGkey = fromLedgerGkey,
                ToLedgerGkey = toLedger.Gkey
            };

            _context.Vouchers.Add(voucher);
            await _context.SaveChangesAsync(cancellationToken);

            var ledger = new AdvanceLedger
            {
                AdvanceAccountGkey = account.Gkey,
                EntryType = AdvanceLedgerEntryType.Receipt,
                EntryDate = DateOnly.FromDateTime(transDate),
                Amount = request.Amount,
                Weight = weight,
                MetalRate = rate?.Price,
                DailyRateGkey = rate?.Gkey,
                VoucherGkey = voucher.Gkey,
                SourceRef = sourceRef,
                Narration = Truncate(
                    weight > 0M
                        ? $"{receiptType} {voucher.VoucherNbr} ({voucher.Mode}) {weight:N3} g @ {rate!.Price:N2}"
                        : $"{receiptType} {voucher.VoucherNbr} ({voucher.Mode})", 250),
                CreatedBy = identity,
                CreatedOn = now
            };

            _context.AdvanceLedgers.Add(ledger);

            // Also locks the account row until commit, so concurrent receipts
            // into the same scheme allocate installments one after another.
            var updated = await _context.CustomerAdvanceAccounts
                .Where(x => x.Gkey == account.Gkey && x.Status == StatusActive)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.BalanceAmount, x => x.BalanceAmount + request.Amount)
                    .SetProperty(x => x.TotalReceivedAmount, x => x.TotalReceivedAmount + request.Amount)
                    .SetProperty(x => x.BalanceWeight, x => x.BalanceWeight + weight)
                    .SetProperty(x => x.TotalReceivedWeight, x => x.TotalReceivedWeight + weight)
                    .SetProperty(x => x.ModifiedBy, identity)
                    .SetProperty(x => x.ModifiedOn, now),
                    cancellationToken);

            if (updated == 0)
                throw new AdvanceAccountBusinessException(
                    $"Advance account {account.AccountNbr} is no longer active.");

            int? installmentsPaid = null;

            if (schemeTerms is not null)
            {
                installmentsPaid = await AllocateToInstallmentsAsync(
                    account.Gkey, schemeTerms, ledger, request.Amount, weight,
                    ledger.EntryDate, identity, now, cancellationToken);
            }

            await _context.SaveChangesAsync(cancellationToken);
            await QueueFinanceSyncAsync(voucher.Gkey, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            var balances = await _context.CustomerAdvanceAccounts
                .AsNoTracking()
                .Where(x => x.Gkey == account.Gkey)
                .Select(x => new { x.BalanceAmount, x.BalanceWeight })
                .SingleAsync(cancellationToken);

            return new AdvanceReceiptResponse
            {
                VoucherGkey = voucher.Gkey,
                VoucherNbr = voucher.VoucherNbr ?? string.Empty,
                VoucherDate = voucher.VoucherDate,
                AdvanceAccountGkey = account.Gkey,
                AccountNbr = account.AccountNbr,
                AdvanceLedgerGkey = ledger.Gkey,
                Amount = request.Amount,
                BalanceAmount = balances.BalanceAmount,
                Weight = weight,
                MetalRate = rate?.Price,
                BalanceWeight = balances.BalanceWeight,
                InstallmentsPaid = installmentsPaid,
                IsReplay = false
            };
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            _context.ChangeTracker.Clear();

            // A concurrent retry of the same request inserted the SOURCE_REF first.
            var replay = await FindReplayAsync(sourceRef, cancellationToken);
            if (replay is not null)
                return replay;

            throw;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            _context.ChangeTracker.Clear();
            throw;
        }
    }

    /// <summary>
    /// Spreads the receipt over the scheme's installments (read after the
    /// account row is locked) and records which installments it paid.
    /// Returns the number of installments now fully paid.
    /// </summary>
    private async Task<int> AllocateToInstallmentsAsync(
        int accountGkey,
        SchemePlanDto terms,
        AdvanceLedger ledger,
        decimal amount,
        decimal weight,
        DateOnly paidOn,
        string identity,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var enrollment = await _context.SchemeEnrollments
            .Include(x => x.Installments)
            .SingleAsync(x => x.AdvanceAccountGkey == accountGkey, cancellationToken);

        var allocations = SchemeInstallmentAllocator.Allocate(
            terms, enrollment.Installments.ToList(), amount, weight, paidOn);

        foreach (var allocation in allocations)
        {
            _context.SchemeInstallmentAllocations.Add(new SchemeInstallmentAllocation
            {
                AdvanceLedger = ledger,
                SchemeInstallmentGkey = allocation.Installment.Gkey,
                Amount = allocation.Amount
            });
        }

        enrollment.InstallmentsPaid = enrollment.Installments
            .Count(x => x.Status == SchemeTerms.InstallmentPaid);
        enrollment.ModifiedBy = identity;
        enrollment.ModifiedOn = now;

        return enrollment.InstallmentsPaid;
    }

    /// <summary>The rate entered for the receipt date; weight schemes never use an older rate.</summary>
    private async Task<DailyRate> FindDailyRateAsync(
        string? metal,
        string? purity,
        DateTime transDate,
        CancellationToken cancellationToken)
    {
        var day = transDate.Date;
        var nextDay = day.AddDays(1);

        var rate = await _context.DailyRates
            .AsNoTracking()
            .Where(x => x.Metal == metal &&
                        x.Purity == purity &&
                        x.EffectiveDate >= day &&
                        x.EffectiveDate < nextDay &&
                        x.Price > 0M)
            .OrderByDescending(x => x.EffectiveDate)
            .ThenByDescending(x => x.Gkey)
            .FirstOrDefaultAsync(cancellationToken);

        return rate ?? throw new AdvanceAccountBusinessException(
            $"Enter the {metal} {purity} rate for {day:dd-MM-yyyy} before taking a weight scheme receipt.");
    }

    private async Task<AdvanceReceiptResponse?> FindReplayAsync(
        string sourceRef,
        CancellationToken cancellationToken)
    {
        var row = await (
                from l in _context.AdvanceLedgers.AsNoTracking()
                join a in _context.CustomerAdvanceAccounts.AsNoTracking()
                    on l.AdvanceAccountGkey equals a.Gkey
                join v in _context.Vouchers.AsNoTracking()
                    on l.VoucherGkey equals (int?)v.Gkey into vj
                from v in vj.DefaultIfEmpty()
                where l.SourceRef == sourceRef
                select new
                {
                    l.Gkey,
                    l.Amount,
                    l.Weight,
                    l.MetalRate,
                    a.AccountNbr,
                    AccountGkey = a.Gkey,
                    a.BalanceAmount,
                    a.BalanceWeight,
                    VoucherGkey = (int?)v.Gkey,
                    v.VoucherNbr,
                    v.VoucherDate
                })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
            return null;

        var installmentsPaid = await _context.SchemeEnrollments
            .AsNoTracking()
            .Where(x => x.AdvanceAccountGkey == row.AccountGkey)
            .Select(x => (int?)x.InstallmentsPaid)
            .FirstOrDefaultAsync(cancellationToken);

        return new AdvanceReceiptResponse
        {
            VoucherGkey = row.VoucherGkey ?? 0,
            VoucherNbr = row.VoucherNbr ?? string.Empty,
            VoucherDate = row.VoucherDate,
            AdvanceAccountGkey = row.AccountGkey,
            AccountNbr = row.AccountNbr,
            AdvanceLedgerGkey = row.Gkey,
            Amount = row.Amount,
            BalanceAmount = row.BalanceAmount,
            Weight = row.Weight,
            MetalRate = row.MetalRate,
            BalanceWeight = row.BalanceWeight,
            InstallmentsPaid = installmentsPaid,
            IsReplay = true
        };
    }

    private async Task<CustomerAdvanceAccount> ResolveReceiptAccountAsync(
        AdvanceReceiptRequest request,
        bool isRd,
        int ledgerGkey,
        DateTime transDate,
        string identity,
        CancellationToken cancellationToken)
    {
        if (request.AdvanceAccountGkey is int accountGkey)
        {
            var account = await _context.CustomerAdvanceAccounts
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Gkey == accountGkey, cancellationToken)
                ?? throw new AdvanceAccountBusinessException(
                    $"Advance account {accountGkey} was not found.");

            EnsureUsable(account, request.CustomerGkey, isRd ? RdAdjMode : AdvanceAdjMode);
            return account;
        }

        // Without an explicit account, an advance goes to the customer's open
        // advance account and RD money to their scheme account.
        var accountType = isRd ? AccountTypeScheme : AccountTypeOpen;

        var existing = await FindSingleActiveAccountAsync(
            request.CustomerGkey, accountType, cancellationToken);

        if (existing is not null)
            return existing;

        // RD money belongs to a scheme: its account is opened by enrollment.
        if (isRd)
            throw new AdvanceAccountBusinessException(
                "The customer has no active RD scheme. Enroll the customer in a scheme before taking an RD receipt.");

        // First receipt of this kind for the customer: open an account. The number
        // needs the identity, so a temporary unique number is replaced after insert.
        var created = new CustomerAdvanceAccount
        {
            AccountNbr = $"TMP-{Guid.NewGuid():N}",
            AccountType = accountType,
            CustGkey = request.CustomerGkey,
            MtblLedgersGkey = ledgerGkey,
            Status = StatusActive,
            OpenedOn = DateOnly.FromDateTime(transDate),
            CreatedBy = identity,
            CreatedOn = DateTime.Now
        };

        _context.CustomerAdvanceAccounts.Add(created);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException) when (accountType == AccountTypeOpen)
        {
            // UX_CUSTOMER_ADVANCE_ACCOUNT_OPEN: a concurrent first receipt for
            // this customer opened the OPEN account first. Only the failed
            // statement is rolled back, so the transaction can credit theirs.
            _context.Entry(created).State = EntityState.Detached;

            return await FindSingleActiveAccountAsync(
                       request.CustomerGkey, accountType, cancellationToken)
                   ?? throw new AdvanceAccountBusinessException(
                       "The customer's advance account could not be opened. Try again.");
        }

        created.AccountNbr = $"{(isRd ? "RD" : "ADV")}-{created.Gkey:D6}";
        await _context.SaveChangesAsync(cancellationToken);

        // Detach so the conditional UPDATE below is the only balance writer.
        _context.Entry(created).State = EntityState.Detached;
        return created;
    }

    private async Task<CustomerAdvanceAccount?> FindSingleActiveAccountAsync(
        int customerGkey,
        string accountType,
        CancellationToken cancellationToken)
    {
        var candidates = await _context.CustomerAdvanceAccounts
            .AsNoTracking()
            .Where(x => x.CustGkey == customerGkey &&
                        x.AccountType == accountType &&
                        x.Status == StatusActive)
            .Take(2)
            .ToListAsync(cancellationToken);

        if (candidates.Count > 1)
            throw new AdvanceAccountBusinessException(
                $"The customer has more than one active {accountType} account. " +
                "Select the account to credit.");

        return candidates.SingleOrDefault();
    }

    private async Task<int> NextDailySequenceAsync(
        DateTime voucherDate,
        CancellationToken cancellationToken)
    {
        var start = voucherDate.Date;
        var end = start.AddDays(1);

        var last = await _context.Vouchers
            .Where(x => x.VoucherDate >= start && x.VoucherDate < end)
            .MaxAsync(x => x.SeqNbr, cancellationToken);

        return last.GetValueOrDefault() + 1;
    }

    private async Task<MtblLedger> GetSingleLedgerAsync(
        int accountCode,
        CancellationToken cancellationToken)
    {
        var ledgers = await _context.MtblLedgers
            .AsNoTracking()
            .Where(x => x.LedgerAccountCode == accountCode)
            .Take(2)
            .ToListAsync(cancellationToken);

        if (ledgers.Count != 1)
            throw new AdvanceAccountBusinessException(
                $"Exactly one MTBL_LEDGERS row with account code {accountCode} is required.");

        return ledgers[0];
    }

    private static string NormaliseReceiptType(string? receiptType)
    {
        if (string.Equals(receiptType?.Trim(), AdvanceReceiptType.AdvanceReceipt,
                StringComparison.OrdinalIgnoreCase))
            return AdvanceReceiptType.AdvanceReceipt;

        if (string.Equals(receiptType?.Trim(), AdvanceReceiptType.RecurringDeposit,
                StringComparison.OrdinalIgnoreCase))
            return AdvanceReceiptType.RecurringDeposit;

        throw new AdvanceAccountBusinessException(
            $"Receipt type must be '{AdvanceReceiptType.AdvanceReceipt}' or " +
            $"'{AdvanceReceiptType.RecurringDeposit}'.");
    }

    // =========================================================
    // ORDER RECEIPT
    // =========================================================

    public async Task RecordOrderReceiptAsync(
        CustomerOrder order,
        Voucher voucher,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(voucher);

        if (!string.Equals(voucher.VoucherType?.Trim(), AdvanceReceiptType.AdvanceReceipt,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_context.Database.IsRelational() && _context.Database.CurrentTransaction is null)
            throw new InvalidOperationException(
                "An order receipt must be recorded inside the order transaction.");

        if (order.CustGkey is not int customerGkey || customerGkey <= 0)
            throw new AdvanceAccountBusinessException(
                $"Customer order {order.OrderNbr} has no customer, so its advance cannot be recorded.");

        var sourceRef = OrderReceiptSourceRef(voucher.Gkey);

        if (await _context.AdvanceLedgers.AsNoTracking()
                .AnyAsync(x => x.SourceRef == sourceRef, cancellationToken))
        {
            return;
        }

        var amount = voucher.TransAmount.GetValueOrDefault();
        var receivedOn = voucher.TransDate ?? voucher.VoucherDate ?? DateTime.Now;
        var identity = _auditIdentityProvider.GetCurrentIdentity();
        var now = DateTime.Now;

        var account = await _context.CustomerAdvanceAccounts
            .AsNoTracking()
            .Where(x => x.AccountType == AccountTypeOrder && x.CustomerOrderGkey == order.Gkey)
            .OrderByDescending(x => x.Gkey)
            .FirstOrDefaultAsync(cancellationToken);

        if (account is null)
        {
            var ledgerAccount = await GetSingleLedgerAsync(AdvanceLedgerAccountCode, cancellationToken);

            // The number needs the identity, so a temporary unique number is
            // replaced after insert.
            account = new CustomerAdvanceAccount
            {
                AccountNbr = $"TMP-{Guid.NewGuid():N}",
                AccountType = AccountTypeOrder,
                CustGkey = customerGkey,
                MtblLedgersGkey = ledgerAccount.Gkey,
                CustomerOrderGkey = order.Gkey,
                Status = StatusActive,
                OpenedOn = DateOnly.FromDateTime(receivedOn),
                CreatedBy = identity,
                CreatedOn = now
            };

            _context.CustomerAdvanceAccounts.Add(account);
            await _context.SaveChangesAsync(cancellationToken);

            account.AccountNbr = $"ORD-{account.Gkey:D6}";
            await _context.SaveChangesAsync(cancellationToken);

            // Detach so the conditional UPDATE below is the only balance writer.
            _context.Entry(account).State = EntityState.Detached;
        }
        else if (account.CustGkey != customerGkey)
        {
            throw new AdvanceAccountBusinessException(
                $"Advance account {account.AccountNbr} of order {order.OrderNbr} belongs to another customer.");
        }

        _context.AdvanceLedgers.Add(new AdvanceLedger
        {
            AdvanceAccountGkey = account.Gkey,
            EntryType = AdvanceLedgerEntryType.Receipt,
            EntryDate = DateOnly.FromDateTime(receivedOn),
            Amount = amount,
            Weight = 0M,
            VoucherGkey = voucher.Gkey,
            SourceRef = sourceRef,
            Narration = Truncate(
                $"Order {order.OrderNbr} {voucher.VoucherNbr} ({voucher.Mode})", 250),
            CreatedBy = identity,
            CreatedOn = now
        });

        var updated = await _context.CustomerAdvanceAccounts
            .Where(x => x.Gkey == account.Gkey && x.Status == StatusActive)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.BalanceAmount, x => x.BalanceAmount + amount)
                .SetProperty(x => x.TotalReceivedAmount, x => x.TotalReceivedAmount + amount)
                .SetProperty(x => x.ModifiedBy, identity)
                .SetProperty(x => x.ModifiedOn, now),
                cancellationToken);

        if (updated == 0)
            throw new AdvanceAccountBusinessException(
                $"Advance account {account.AccountNbr} of order {order.OrderNbr} is no longer active.");

        await _context.SaveChangesAsync(cancellationToken);
    }

    public Task<bool> HasLedgerEntryAsync(
        int voucherGkey,
        CancellationToken cancellationToken = default) =>
        _context.AdvanceLedgers.AsNoTracking()
            .AnyAsync(x => x.VoucherGkey == voucherGkey, cancellationToken);

    // =========================================================
    // REFUND
    // =========================================================

    public async Task<AdvanceRefundResponse> CreateRefundAsync(
        AdvanceRefundRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.ClientRequestId == Guid.Empty)
            throw new AdvanceAccountBusinessException("ClientRequestId is required.");

        if (request.CustomerGkey <= 0)
            throw new AdvanceAccountBusinessException("Customer is required.");

        if (request.AdvanceAccountGkey <= 0)
            throw new AdvanceAccountBusinessException("Select the advance account to refund from.");

        if (request.Amount <= 0M)
            throw new AdvanceAccountBusinessException("Refund amount must be greater than zero.");

        if (decimal.Round(request.Amount, 2) != request.Amount)
            throw new AdvanceAccountBusinessException("Refund amount cannot have more than two decimals.");

        if (string.IsNullOrWhiteSpace(request.Mode))
            throw new AdvanceAccountBusinessException("Refund mode is required.");

        if (IsAdjustmentMode(request.Mode) ||
            string.Equals(request.Mode.Trim(), CreditMode, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(request.Mode.Trim(), DiscountMode, StringComparison.OrdinalIgnoreCase))
            throw new AdvanceAccountBusinessException(
                $"{request.Mode.Trim()} cannot be used to pay a refund.");

        var sourceRef = RefundSourceRef(request.ClientRequestId);

        var existing = await FindReplayAsync(sourceRef, cancellationToken);
        if (existing is not null)
            return ToRefundResponse(existing);

        await using var transaction =
            await _context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            var account = await _context.CustomerAdvanceAccounts
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Gkey == request.AdvanceAccountGkey, cancellationToken)
                ?? throw new AdvanceAccountBusinessException(
                    $"Advance account {request.AdvanceAccountGkey} was not found.");

            // Scheme money has its own rules (minimum months, deductions).
            if (string.Equals(account.AccountType, AccountTypeScheme, StringComparison.OrdinalIgnoreCase))
                throw new AdvanceAccountBusinessException(
                    $"{account.AccountNbr} is an RD account and cannot be refunded as an advance.");

            EnsureUsable(account, request.CustomerGkey, AdvanceAdjMode);

            if (account.BalanceAmount < request.Amount)
                throw InsufficientBalance(account.AccountNbr, account.BalanceAmount, request.Amount);

            var cashLedgerGkey = await _context.MtblLedgers
                .Where(x => x.LedgerAccountCode == ReceiptFromLedgerAccountCode)
                .Select(x => (int?)x.Gkey)
                .FirstOrDefaultAsync(cancellationToken);

            var now = DateTime.Now;
            var identity = _auditIdentityProvider.GetCurrentIdentity();

            // RefDocGkey stays empty: this voucher belongs to the advance account,
            // and finance posting reads vouchers linked to an invoice as settlement.
            var voucher = new Voucher
            {
                SeqNbr = await NextDailySequenceAsync(now, cancellationToken),
                CustomerGkey = request.CustomerGkey,
                TransType = AdvanceRefundVoucher.TransType,
                VoucherType = AdvanceRefundVoucher.VoucherType,
                Mode = request.Mode.Trim(),
                TransAmount = request.Amount,
                VoucherNbr = await _voucherNumberService.GetNextNumberAsync(
                    AdvanceRefundVoucher.VoucherType, cancellationToken),
                VoucherDate = now,
                TransDate = now,
                TransDesc = Truncate(request.TransDesc, 50),
                FromLedgerGkey = account.MtblLedgersGkey,
                ToLedgerGkey = cashLedgerGkey
            };

            _context.Vouchers.Add(voucher);
            await _context.SaveChangesAsync(cancellationToken);

            var ledger = new AdvanceLedger
            {
                AdvanceAccountGkey = account.Gkey,
                EntryType = AdvanceLedgerEntryType.Refund,
                EntryDate = DateOnly.FromDateTime(now),
                Amount = -request.Amount,
                Weight = 0M,
                VoucherGkey = voucher.Gkey,
                SourceRef = sourceRef,
                Narration = Truncate(
                    $"{AdvanceRefundVoucher.VoucherType} {voucher.VoucherNbr} ({voucher.Mode})", 250),
                CreatedBy = identity,
                CreatedOn = now
            };

            _context.AdvanceLedgers.Add(ledger);

            // The balance check and the debit are one statement, so a refund and
            // an invoice using the same advance concurrently cannot both succeed.
            var updated = await _context.CustomerAdvanceAccounts
                .Where(x => x.Gkey == account.Gkey &&
                            x.Status == StatusActive &&
                            x.BalanceAmount >= request.Amount)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.BalanceAmount, x => x.BalanceAmount - request.Amount)
                    .SetProperty(x => x.ModifiedBy, identity)
                    .SetProperty(x => x.ModifiedOn, now),
                    cancellationToken);

            if (updated == 0)
            {
                var current = await _context.CustomerAdvanceAccounts
                    .AsNoTracking()
                    .Where(x => x.Gkey == account.Gkey)
                    .Select(x => new { x.BalanceAmount, x.Status })
                    .SingleAsync(cancellationToken);

                if (current.Status != StatusActive)
                    throw new AdvanceAccountBusinessException(
                        $"Advance account {account.AccountNbr} is no longer active.");

                throw InsufficientBalance(account.AccountNbr, current.BalanceAmount, request.Amount);
            }

            await _context.SaveChangesAsync(cancellationToken);
            await QueueFinanceSyncAsync(voucher.Gkey, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            var balance = await _context.CustomerAdvanceAccounts
                .AsNoTracking()
                .Where(x => x.Gkey == account.Gkey)
                .Select(x => x.BalanceAmount)
                .SingleAsync(cancellationToken);

            return new AdvanceRefundResponse
            {
                VoucherGkey = voucher.Gkey,
                VoucherNbr = voucher.VoucherNbr ?? string.Empty,
                VoucherDate = voucher.VoucherDate,
                AdvanceAccountGkey = account.Gkey,
                AccountNbr = account.AccountNbr,
                AdvanceLedgerGkey = ledger.Gkey,
                Amount = request.Amount,
                BalanceAmount = balance,
                IsReplay = false
            };
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            _context.ChangeTracker.Clear();

            // A concurrent retry of the same request inserted the SOURCE_REF first.
            var replay = await FindReplayAsync(sourceRef, cancellationToken);
            if (replay is not null)
                return ToRefundResponse(replay);

            throw;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            _context.ChangeTracker.Clear();
            throw;
        }
    }

    private static AdvanceRefundResponse ToRefundResponse(AdvanceReceiptResponse replay) =>
        new()
        {
            VoucherGkey = replay.VoucherGkey,
            VoucherNbr = replay.VoucherNbr,
            VoucherDate = replay.VoucherDate,
            AdvanceAccountGkey = replay.AdvanceAccountGkey,
            AccountNbr = replay.AccountNbr,
            AdvanceLedgerGkey = replay.AdvanceLedgerGkey,
            Amount = Math.Abs(replay.Amount),
            BalanceAmount = replay.BalanceAmount,
            IsReplay = true
        };

    // =========================================================
    // RECEIPT PRINT
    // =========================================================

    public async Task<AdvanceReceiptPrintDto?> GetReceiptPrintAsync(
        int voucherGkey,
        CancellationToken cancellationToken = default)
    {
        var receipt = await _context.AdvanceLedgers
            .AsNoTracking()
            .Where(x => x.VoucherGkey == voucherGkey &&
                        (x.EntryType == AdvanceLedgerEntryType.Receipt ||
                         x.EntryType == AdvanceLedgerEntryType.Refund))
            .Select(x => new { Ledger = x, x.AdvanceAccount })
            .FirstOrDefaultAsync(cancellationToken);

        if (receipt is null)
            return null;

        var ledger = receipt.Ledger;
        var account = receipt.AdvanceAccount;

        var voucher = await _context.Vouchers
            .AsNoTracking()
            .FirstAsync(x => x.Gkey == voucherGkey, cancellationToken);

        var customer = await _context.OrgCustomers
            .AsNoTracking()
            .Where(x => x.Gkey == account.CustGkey)
            .Select(x => new { x.CustomerName, x.MobileNbr })
            .FirstOrDefaultAsync(cancellationToken);

        // Everything on the account up to and including this receipt.
        var upToReceipt = _context.AdvanceLedgers
            .AsNoTracking()
            .Where(x => x.AdvanceAccountGkey == account.Gkey && x.Gkey <= ledger.Gkey);

        var balanceAfter = await upToReceipt.SumAsync(x => x.Amount, cancellationToken);
        var weightAfter = await upToReceipt.SumAsync(x => x.Weight, cancellationToken);
        var receivedToDate = await upToReceipt
            .Where(x => x.EntryType == AdvanceLedgerEntryType.Receipt || x.EntryType == AdvanceLedgerEntryType.Opening)
            .SumAsync(x => x.Amount, cancellationToken);
        var utilisedToDate = -await upToReceipt
            .Where(x => x.EntryType == AdvanceLedgerEntryType.Adjustment)
            .SumAsync(x => x.Amount, cancellationToken);
        var refundedBefore = -await upToReceipt
            .Where(x => x.EntryType == AdvanceLedgerEntryType.Refund && x.Gkey < ledger.Gkey)
            .SumAsync(x => x.Amount, cancellationToken);

        var print = new AdvanceReceiptPrintDto
        {
            VoucherGkey = voucher.Gkey,
            VoucherNbr = voucher.VoucherNbr ?? string.Empty,
            VoucherDate = voucher.VoucherDate,
            ReceiptType = voucher.VoucherType ?? string.Empty,
            Mode = voucher.Mode,
            // A refund's ledger row is negative; the voucher shows the money paid.
            Amount = Math.Abs(ledger.Amount),
            IsRefund = ledger.EntryType == AdvanceLedgerEntryType.Refund,
            Notes = voucher.TransDesc,
            CustomerName = customer?.CustomerName,
            CustomerMobile = customer?.MobileNbr,
            AccountNbr = account.AccountNbr,
            AccountType = account.AccountType,
            BalanceAfter = balanceAfter,
            TotalReceivedToDate = receivedToDate,
            UtilisedToDate = utilisedToDate,
            RefundedBefore = refundedBefore,
            Weight = ledger.Weight,
            MetalRate = ledger.MetalRate,
            Metal = account.Metal,
            Purity = account.Purity,
            WeightBalanceAfter = weightAfter,
            IsReversed = await _context.AdvanceLedgers
                .AnyAsync(x => x.ReversesLedgerGkey == ledger.Gkey, cancellationToken)
        };

        if (account.CustomerOrderGkey is int orderGkey)
        {
            print.CustomerOrderNbr = await _context.CustomerOrders
                .AsNoTracking()
                .Where(x => x.Gkey == orderGkey)
                .Select(x => x.OrderNbr)
                .FirstOrDefaultAsync(cancellationToken);
        }

        var enrollment = await _context.SchemeEnrollments
            .AsNoTracking()
            .Include(x => x.Installments)
            .FirstOrDefaultAsync(x => x.AdvanceAccountGkey == account.Gkey, cancellationToken);

        if (enrollment is null)
            return print;

        var terms = SchemeTerms.ReadSnapshot(enrollment.TermsSnapshot);

        // Installment payments up to this receipt, and this receipt's own share.
        var allocations = await _context.SchemeInstallmentAllocations
            .AsNoTracking()
            .Where(x => x.SchemeInstallment.SchemeEnrollmentGkey == enrollment.Gkey &&
                        x.AdvanceLedgerGkey <= ledger.Gkey)
            .Select(x => new { x.AdvanceLedgerGkey, x.SchemeInstallmentGkey, x.Amount })
            .ToListAsync(cancellationToken);

        var paidAfter = allocations
            .GroupBy(x => x.SchemeInstallmentGkey)
            .ToDictionary(x => x.Key, x => x.Sum(a => a.Amount));

        var schedule = enrollment.Installments.OrderBy(x => x.SeqNbr).ToList();

        bool IsPaid(SchemeInstallment installment) =>
            installment.Status == SchemeTerms.InstallmentWaived ||
            paidAfter.GetValueOrDefault(installment.Gkey) >= installment.AmountDue;

        var covered = schedule
            .Where(i => allocations.Any(a => a.AdvanceLedgerGkey == ledger.Gkey && a.SchemeInstallmentGkey == i.Gkey))
            .Select(i => IsPaid(i) ? i.SeqNbr.ToString() : $"{i.SeqNbr} (part)")
            .ToList();

        var next = schedule.FirstOrDefault(i => !IsPaid(i));

        print.IsScheme = true;
        print.PlanCode = terms.PlanCode;
        print.PlanName = terms.PlanName;
        print.InstallmentAmount = enrollment.InstallmentAmount;
        print.TenureMonths = terms.TenureMonths;
        print.InstallmentsCovered = covered.Count == 0 ? null : string.Join(", ", covered);
        print.InstallmentsPaid = schedule.Count(i => i.Status != SchemeTerms.InstallmentWaived && IsPaid(i));
        print.NextDueDate = next?.DueDate;
        print.NextDueAmount = next is null ? null : next.AmountDue - paidAfter.GetValueOrDefault(next.Gkey);
        print.MaturityDate = enrollment.MaturityDate;
        print.NomineeName = enrollment.NomineeName;

        return print;
    }

    // =========================================================
    // AVAILABLE ACCOUNTS
    // =========================================================

    public async Task<IReadOnlyList<AdvanceAccountSummary>> GetAvailableAccountsAsync(
        int customerGkey,
        CancellationToken cancellationToken = default)
    {
        var rows = await (
                from a in _context.CustomerAdvanceAccounts.AsNoTracking()
                where a.CustGkey == customerGkey &&
                      a.Status == StatusActive &&
                      a.BalanceAmount > 0M
                join e in _context.SchemeEnrollments.AsNoTracking()
                    on a.Gkey equals e.AdvanceAccountGkey into ej
                from e in ej.DefaultIfEmpty()
                join o in _context.CustomerOrders.AsNoTracking()
                    on a.CustomerOrderGkey equals (int?)o.Gkey into oj
                from o in oj.DefaultIfEmpty()
                orderby a.OpenedOn, a.Gkey
                select new
                {
                    a.Gkey,
                    a.AccountNbr,
                    a.AccountType,
                    a.Status,
                    a.BalanceAmount,
                    a.BalanceWeight,
                    a.OpenedOn,
                    a.ValidUntil,
                    MaturityDate = (DateOnly?)e.MaturityDate,
                    OrderNbr = o.OrderNbr
                })
            .ToListAsync(cancellationToken);

        return rows
            .Select(x => new AdvanceAccountSummary
            {
                AdvanceAccountGkey = x.Gkey,
                AccountNbr = x.AccountNbr,
                AccountType = x.AccountType,
                SettlementMode = SettlementModeFor(x.AccountType),
                Status = x.Status,
                BalanceAmount = x.BalanceAmount,
                BalanceWeight = x.BalanceWeight,
                OpenedOn = x.OpenedOn,
                ValidUntil = x.ValidUntil,
                MaturityDate = x.MaturityDate,
                CustomerOrderNbr = x.OrderNbr
            })
            .ToList();
    }

    // =========================================================
    // INVOICE ADJUSTMENT (DEBIT)
    // =========================================================

    public async Task ValidateInvoiceAdjustmentsAsync(
        int? customerGkey,
        IEnumerable<InvoiceSettlementSaveModel> adjustmentLines,
        CancellationToken cancellationToken = default)
    {
        foreach (var debit in GroupByAccount(adjustmentLines))
        {
            var account = await _context.CustomerAdvanceAccounts
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Gkey == debit.AccountGkey, cancellationToken)
                ?? throw new AdvanceAccountBusinessException(
                    $"Advance account {debit.AccountGkey} was not found.");

            EnsureUsable(account, customerGkey.GetValueOrDefault(), debit.Mode);

            if (account.BalanceAmount < debit.Amount)
                throw InsufficientBalance(account.AccountNbr, account.BalanceAmount, debit.Amount);
        }
    }

    public async Task<IReadOnlyList<AdvanceLedger>> ApplyInvoiceAdjustmentsAsync(
        InvoiceHeader invoice,
        IEnumerable<InvoiceSettlementSaveModel> adjustmentLines,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoice);

        var debits = GroupByAccount(adjustmentLines);
        var added = new List<AdvanceLedger>();

        if (debits.Count == 0)
            return added;

        if (_context.Database.IsRelational() && _context.Database.CurrentTransaction is null)
            throw new InvalidOperationException(
                "Advance adjustments must be applied inside the invoice transaction.");

        if (invoice.Gkey <= 0)
            throw new InvalidOperationException(
                "The invoice must be saved before advance adjustments are applied.");

        var identity = _auditIdentityProvider.GetCurrentIdentity();
        var now = DateTime.Now;
        var entryDate = DateOnly.FromDateTime(invoice.InvDate ?? now);

        foreach (var debit in debits)
        {
            var account = await _context.CustomerAdvanceAccounts
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Gkey == debit.AccountGkey, cancellationToken)
                ?? throw new AdvanceAccountBusinessException(
                    $"Advance account {debit.AccountGkey} was not found.");

            EnsureUsable(account, invoice.CustGkey.GetValueOrDefault(), debit.Mode);

            var sourceRef = InvoiceAdjustmentSourceRef(invoice.Gkey, account.Gkey);

            var alreadyApplied = await _context.AdvanceLedgers
                .AsNoTracking()
                .Where(x => x.SourceRef == sourceRef)
                .Select(x => (decimal?)x.Amount)
                .FirstOrDefaultAsync(cancellationToken);

            if (alreadyApplied is decimal appliedAmount)
            {
                if (-appliedAmount != debit.Amount)
                    throw new AdvanceAccountBusinessException(
                        $"Advance account {account.AccountNbr} was already adjusted by " +
                        $"₹{-appliedAmount:N2} on this invoice; ₹{debit.Amount:N2} was requested.");

                continue;
            }

            // The balance check and the debit are one statement, so two invoices
            // using the same advance concurrently cannot both succeed.
            var updated = await _context.CustomerAdvanceAccounts
                .Where(x => x.Gkey == account.Gkey &&
                            x.Status == StatusActive &&
                            x.BalanceAmount >= debit.Amount)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.BalanceAmount, x => x.BalanceAmount - debit.Amount)
                    .SetProperty(x => x.ModifiedBy, identity)
                    .SetProperty(x => x.ModifiedOn, now),
                    cancellationToken);

            if (updated == 0)
            {
                var current = await _context.CustomerAdvanceAccounts
                    .AsNoTracking()
                    .Where(x => x.Gkey == account.Gkey)
                    .Select(x => new { x.BalanceAmount, x.Status })
                    .SingleAsync(cancellationToken);

                if (current.Status != StatusActive)
                    throw new AdvanceAccountBusinessException(
                        $"Advance account {account.AccountNbr} is no longer active.");

                throw InsufficientBalance(account.AccountNbr, current.BalanceAmount, debit.Amount);
            }

            var ledger = new AdvanceLedger
            {
                AdvanceAccountGkey = account.Gkey,
                EntryType = AdvanceLedgerEntryType.Adjustment,
                EntryDate = entryDate,
                Amount = -debit.Amount,
                Weight = 0M,
                InvoiceGkey = invoice.Gkey,
                InvoiceNbr = invoice.InvNbr,
                SourceRef = sourceRef,
                Narration = Truncate($"{debit.Mode} against invoice {invoice.InvNbr}", 250),
                CreatedBy = identity,
                CreatedOn = now
            };

            _context.AdvanceLedgers.Add(ledger);
            added.Add(ledger);
        }

        return added;
    }

    private sealed record AccountDebit(int AccountGkey, string Mode, decimal Amount);

    private List<AccountDebit> GroupByAccount(
        IEnumerable<InvoiceSettlementSaveModel>? lines)
    {
        // With RequireRdBalance off, RD Adj lines are recorded on the invoice only:
        // no account, no balance check, no debit.
        var adjustmentLines = (lines ?? Enumerable.Empty<InvoiceSettlementSaveModel>())
            .Where(x => IsAdjustmentMode(x.PaymentMode) &&
                        (_requireRdBalance ||
                         !string.Equals(x.PaymentMode?.Trim(), RdAdjMode, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (adjustmentLines.Any(x => x.AdvanceAccountGkey is null or <= 0))
            throw new AdvanceAccountBusinessException(
                "Select the advance / RD account for every Advance Adj and RD Adj line.");

        if (adjustmentLines.Any(x => x.Amount <= 0M))
            throw new AdvanceAccountBusinessException(
                "Advance / RD adjustment amount must be greater than zero.");

        var debits = new List<AccountDebit>();

        foreach (var group in adjustmentLines.GroupBy(x => x.AdvanceAccountGkey!.Value))
        {
            var modes = group
                .Select(x => x.PaymentMode.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (modes.Count > 1)
                throw new AdvanceAccountBusinessException(
                    $"Advance account {group.Key} is used with both Advance Adj and RD Adj.");

            var mode = string.Equals(modes[0], RdAdjMode, StringComparison.OrdinalIgnoreCase)
                ? RdAdjMode
                : AdvanceAdjMode;

            debits.Add(new AccountDebit(group.Key, mode, group.Sum(x => x.Amount)));
        }

        return debits;
    }

    private static void EnsureUsable(
        CustomerAdvanceAccount account,
        int customerGkey,
        string mode)
    {
        if (account.CustGkey != customerGkey)
            throw new AdvanceAccountBusinessException(
                $"Advance account {account.AccountNbr} belongs to another customer.");

        if (account.Status != StatusActive)
            throw new AdvanceAccountBusinessException(
                $"Advance account {account.AccountNbr} is {account.Status}, not ACTIVE.");

        if (SettlementModeFor(account.AccountType) != mode)
            throw new AdvanceAccountBusinessException(
                $"Advance account {account.AccountNbr} is a {account.AccountType} account " +
                $"and cannot be used as {mode}.");
    }

    private static AdvanceAccountBusinessException InsufficientBalance(
        string accountNbr,
        decimal available,
        decimal requested) =>
        new($"Insufficient balance in advance account {accountNbr}. " +
            $"Available: ₹{available:N2}, requested: ₹{requested:N2}.");

    private static string? Truncate(string? value, int maxLength) =>
        value is null || value.Length <= maxLength ? value : value[..maxLength];
}
