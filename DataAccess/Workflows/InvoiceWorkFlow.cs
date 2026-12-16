using DataAccess.Inventory.ProductStock;
using DataAccess.Models;
using DataAccess.Repository;
using DataAccess.Services;
using DataAccess.Services.Advances;
using InvEntry.Contracts.Invoices;
using Microsoft.Extensions.Options;

namespace DataAccess.Workflows;

public sealed class InvoiceWorkflow : IInvoiceWorkflow
{

    private readonly IRepositoryBase<InvoiceHeader> _invoiceRepository;
    private readonly IRepositoryBase<InvoiceLine> _lineRepository;
    private readonly IRepositoryBase<InvoiceArReceipt> _receiptRepository;
    private readonly IRepositoryBase<OldMetalTransaction> _oldMetalRepository;
    private readonly IRepositoryBase<VoucherType> _voucherTypeRepository;
    private readonly IRepositoryBase<Voucher> _voucherRepository;
    private readonly IRepositoryBase<OrgCustomer> _customerRepository;
    private readonly FinanceSyncService? _financeSyncService;
    private readonly FinanceSyncOptions _financeSyncOptions;
    private readonly ILogger<InvoiceWorkflow> _logger;

    //private readonly IRepositoryBase<ProductStock> _productStockRepository;
    //private readonly IRepositoryBase<ProductStockSummary> _productStockSummaryRepository;
    //private readonly IRepositoryBase<ProductTransaction> _productTransactionRepository;
    private readonly IStockMovementService _stockMovementService;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IGstr1StagingService _gstr1StagingService;
    private readonly IAdvanceAccountService? _advanceAccountService;

  
    //IRepositoryBase<ProductStock> productStockRepository,
    //IRepositoryBase<ProductStockSummary> productStockSummaryRepository,
    //IRepositoryBase<ProductTransaction> productTransactionRepository,

    public InvoiceWorkflow(
        IRepositoryBase<InvoiceHeader> invoiceRepository,
        IRepositoryBase<InvoiceLine> lineRepository,
        IRepositoryBase<InvoiceArReceipt> receiptRepository,
        IRepositoryBase<OldMetalTransaction> oldMetalRepository,
        IRepositoryBase<VoucherType> voucherTypeRepository,
        IRepositoryBase<Voucher> voucherRepository,
        IRepositoryBase<OrgCustomer> customerRepository,
        IStockMovementService stockMovementService,
        IGstr1StagingService gstr1StagingService,
        IUnitOfWork unitOfWork,
        FinanceSyncService? financeSyncService = null,
        IOptions<FinanceSyncOptions>? financeSyncOptions = null,
        ILogger<InvoiceWorkflow>? logger = null,
        IAdvanceAccountService? advanceAccountService = null)
    {
        _invoiceRepository =
            invoiceRepository;

        _lineRepository =
            lineRepository;

        _receiptRepository =
            receiptRepository;

        _oldMetalRepository =
            oldMetalRepository;

        _voucherTypeRepository =
            voucherTypeRepository;

        _voucherRepository =
            voucherRepository;

        _customerRepository =
            customerRepository;

        _gstr1StagingService =
            gstr1StagingService;

        _stockMovementService =
            stockMovementService;

        _unitOfWork =
            unitOfWork;

        _financeSyncService = financeSyncService;
        _financeSyncOptions = financeSyncOptions?.Value ??
            new FinanceSyncOptions { Enabled = financeSyncService != null, OrgGkey = 1, LocationGkey = 1 };
        _logger = logger ??
            Microsoft.Extensions.Logging.Abstractions.NullLogger<InvoiceWorkflow>.Instance;
        _advanceAccountService = advanceAccountService;
    }


    // =========================================================
    // SAVE DRAFT
    // =========================================================

    public async Task<SaveInvoiceResponse> SaveDraftAsync(
        SaveInvoiceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Header);

        ValidateCustomerAssociation(
            request.Header.CustMobile,
            request.Header.CustGkey);

        if (request.Lines == null ||
            request.Lines.Count == 0)
        {
            throw new InvalidOperationException(
                "Invoice must contain at least one line.");
        }

        ValidateInvoiceLines(
            request.Lines.Select((line, index) =>
                InvoiceLineWeightValidator.Validate(
                    index + 1,
                    line.ProductName,
                    line.ProductId,
                    line.Metal,
                    line.ProdGrossWeight,
                    line.ProdStoneWeight,
                    line.ProdNetWeight)));

        var isNew =
            request.Header.Gkey <= 0;

        await using var transaction =
            await _unitOfWork.BeginTransactionAsync(
                cancellationToken);

        try
        {
            InvoiceHeader invoice;

            if (isNew)
            {
                invoice = await CreateDraftHeaderAsync(
                    request.Header,
                    cancellationToken);
            }
            else
            {
                invoice = UpdateDraftHeader(
                    request.Header);
            }

            /*
             * A new Invoice needs its database-generated Gkey
             * before children can be attached.
             */
            if (isNew)
            {
                await _unitOfWork.SaveChangesAsync(
                    cancellationToken);
            }

            SyncLines(
                invoice,
                request.Lines);

            SyncOldMetal(
                invoice,
                request.OldMetalTransactions ??
                    new List<InvoiceOldMetalSaveModel>());

/*            SyncReceipts(
                invoice,
                request.Receipts ??
                    new List<InvoiceReceiptSaveModel>());*/

            await _unitOfWork.SaveChangesAsync(
                cancellationToken);

            await transaction.CommitAsync(
                cancellationToken);

            return new SaveInvoiceResponse
            {
                Gkey = invoice.Gkey,

                /*
                 * Draft deliberately has no final invoice number.
                 */
                InvNbr = invoice.InvNbr ??
                         string.Empty,

                IsNew = isNew,

                Status = invoice.Status
            };
        }
        catch
        {
            await transaction.RollbackAsync(
                cancellationToken);

            throw;
        }
    }

    private void PostInvoiceStock(
        InvoiceHeader invoice,
        IReadOnlyCollection<InvoiceLine> lines)
    {
        if (string.IsNullOrWhiteSpace(invoice.InvNbr))
        {
            throw new InvalidOperationException(
                "Official invoice number must be generated before stock is posted.");
        }

        if (lines.Count == 0)
        {
            throw new InvalidOperationException(
                "Invoice contains no lines to post to stock.");
        }

        var requests = lines
            .Select(line =>
                new StockMovementRequest
                {
                    // ---------------------------------------------
                    // Source document
                    // ---------------------------------------------

                    DocumentGkey =
                        invoice.Gkey,

                    DocumentLineGkey =
                        line.Gkey,

                    DocumentNumber =
                        invoice.InvNbr,

                    DocumentDate =
                        invoice.InvDate ?? DateTime.Now,

                    DocumentType =
                        "SALE_INVOICE",


                    // ---------------------------------------------
                    // Product
                    // ---------------------------------------------

                    ProductGkey =
                        line.ProductGkey.GetValueOrDefault(),

                    ProductSku =
                        string.IsNullOrWhiteSpace(line.ProductSku)
                            ? null
                            : line.ProductSku,

                    ProductCategory =
                        line.ProdCategory,


                    // ---------------------------------------------
                    // Movement
                    // ---------------------------------------------

                    Direction =
                        StockMovementDirection.Out,

                    Purpose =
                        StockMovementPurpose.Sale,


                    // ---------------------------------------------
                    // Quantity / Weight
                    // ---------------------------------------------

                    Quantity =
                        line.ProdQty,

                    GrossWeight =
                        line.ProdGrossWeight.GetValueOrDefault(),

                    StoneWeight =
                        line.ProdStoneWeight.GetValueOrDefault(),

                    NetWeight =
                        line.ProdNetWeight.GetValueOrDefault(),


                    // ---------------------------------------------
                    // Commercial
                    // ---------------------------------------------

                    UnitPrice =
                        line.InvlBilledPrice,

                    TransactionValue =
                        line.InvlPayableAmt,


                    // ---------------------------------------------
                    // Reference
                    // ---------------------------------------------

                    Reason =
                        "Invoice Sale",

                    Notes =
                        $"Invoice {invoice.InvNbr}"
                })
            .ToList();


        _stockMovementService.PostMovements(
            requests);
    }

    private void CreateSettlementRecords(
        InvoiceHeader invoice,
        FinaliseInvoiceRequest request)
    {
        if (string.IsNullOrWhiteSpace(invoice.InvNbr))
        {
            throw new InvalidOperationException(
                "Official invoice number must be generated before settlement records are created.");
        }

        var sequenceNumber = 1;

        var invoiceReceivableAmount =
            invoice.AmountPayable.GetValueOrDefault();

        var runningBalance =
            invoiceReceivableAmount;

        var oldPurchaseApplied =
            Math.Min(
                request.OldPurchaseAdjustment,
                Math.Max(0M, invoiceReceivableAmount));

        if (oldPurchaseApplied > 0M)
        {
            var configuredVoucherType =
                _voucherTypeRepository.Get(
                    x => x.DocumentType == "OM Purchase" &&
                         x.IsActive == true);

            if (configuredVoucherType == null)
            {
                throw new InvalidOperationException(
                    "The active OM Purchase voucher type is not configured. " +
                    "Configure it before finalising this invoice.");
            }

            var oldPurchaseReference =
                _oldMetalRepository
                    .GetList(x => x.DocRefGkey == invoice.Gkey)
                    .Select(x => x.TransNbr)
                    .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));

            var balanceBefore = runningBalance;
            runningBalance -= oldPurchaseApplied;

            if (Math.Abs(runningBalance) <= 0.01M)
            {
                runningBalance = 0M;
            }

            _voucherRepository.Add(
                CreateOldPurchaseAdjustmentVoucher(
                    invoice,
                    oldPurchaseApplied,
                    sequenceNumber,
                    oldPurchaseReference));

            _receiptRepository.Add(
                CreateOldPurchaseAdjustmentReceipt(
                    invoice,
                    oldPurchaseApplied,
                    sequenceNumber,
                    balanceBefore,
                    runningBalance,
                    oldPurchaseReference));

            sequenceNumber++;
        }


        // =========================================================
        // RECEIPTS / ADJUSTMENTS
        // Customer -> Shop
        // =========================================================

        foreach (var settlement in
                 request.Receipts ??
                 new List<InvoiceSettlementSaveModel>())
        {
            var balanceBefore =
                runningBalance;

            runningBalance -=
                settlement.Amount;

            // Avoid tiny decimal/rounding residue.
            if (Math.Abs(runningBalance) <= 0.01M)
            {
                runningBalance = 0M;
            }

            var voucher =
                CreateSettlementVoucher(
                    invoice,
                    settlement,
                    sequenceNumber,
                    isRefund: false);

            _voucherRepository.Add(voucher);

            var receipt =
                CreateInvoiceArReceipt(
                    invoice,
                    settlement,
                    sequenceNumber,
                    balanceBefore,
                    runningBalance);

            _receiptRepository.Add(receipt);

            sequenceNumber++;
        }


        // =========================================================
        // CREDIT
        //
        // Credit is NOT an adjustment/receipt.
        // It represents the amount still outstanding.
        //
        // Therefore DO NOT subtract CreditAmount from runningBalance.
        // =========================================================

        if (request.CreditAmount > 0M)
        {
            var creditSettlement =
                new InvoiceSettlementSaveModel
                {
                    SettlementType =
                        InvoiceSettlementType.Receipt,

                    PaymentMode =
                        "Credit",

                    Amount =
                        request.CreditAmount,

                    TransactionDate =
                        DateTime.Now
                };

            var voucher =
                CreateCreditVoucher(
                    invoice,
                    creditSettlement,
                    sequenceNumber);

            _voucherRepository.Add(voucher);

            var creditReceipt =
                CreateCreditArReceipt(
                    invoice,
                    creditSettlement,
                    sequenceNumber,
                    runningBalance);

            _receiptRepository.Add(creditReceipt);

            sequenceNumber++;
        }


        // =========================================================
        // REFUNDS
        // Shop -> Customer
        // =========================================================

        foreach (var settlement in
                 request.Refunds ??
                 new List<InvoiceSettlementSaveModel>())
        {
            var voucher =
                CreateSettlementVoucher(
                    invoice,
                    settlement,
                    sequenceNumber,
                    isRefund: true);

            _voucherRepository.Add(voucher);

            var refundReceipt =
                CreateRefundArReceipt(
                    invoice,
                    settlement,
                    sequenceNumber);

            _receiptRepository.Add(refundReceipt);

            sequenceNumber++;
        }


        // =========================================================
        // FINALISED HEADER RECEIPT / BALANCE
        // =========================================================

        var totalCashReceived =
            request.Receipts?
                .Where(x =>
                    !IsAdjustmentMode(x.PaymentMode))
                .Sum(x => x.Amount)
            ?? 0M;

        invoice.RecdAmount =
            totalCashReceived;

        invoice.InvBalance =
            Math.Max(0M, runningBalance);

        invoice.InvRefund =
            request.Refunds?.Sum(x => x.Amount) ?? 0M;
    }

    private static Voucher CreateOldPurchaseAdjustmentVoucher(
        InvoiceHeader invoice,
        decimal appliedAmount,
        int sequenceNumber,
        string? oldPurchaseReference)
    {
        return new Voucher
        {
            SeqNbr = sequenceNumber,
            CustomerGkey = invoice.CustGkey,
            TransType = "Journal",
            VoucherType = "OM Purchase",
            Mode = "OM Purchase",
            TransAmount = appliedAmount,
            VoucherNbr = invoice.InvNbr,
            VoucherDate = invoice.InvDate,
            RefDocGkey = invoice.Gkey,
            RefDocNbr = invoice.InvNbr,
            RefDocDate = invoice.InvDate,
            TransDesc = string.IsNullOrWhiteSpace(oldPurchaseReference)
                ? "Old Purc Adj/Inv Recvble"
                : $"Old Purc Adj/{oldPurchaseReference}/Inv Recvble",
            TransDate = DateTime.Now
        };
    }

    private static InvoiceArReceipt CreateOldPurchaseAdjustmentReceipt(
        InvoiceHeader invoice,
        decimal appliedAmount,
        int sequenceNumber,
        decimal balanceBefore,
        decimal balanceAfter,
        string? oldPurchaseReference)
    {
        return new InvoiceArReceipt
        {
            SeqNbr = sequenceNumber,
            CustGkey = invoice.CustGkey,
            InvoiceGkey = invoice.Gkey,
            InvoiceNbr = invoice.InvNbr,
            InvoiceReceivableAmount = invoice.AmountPayable,
            BalBeforeAdj = balanceBefore,
            AdjustedAmount = appliedAmount,
            BalanceAfterAdj = balanceAfter,
            TransactionType = "OM Purchase",
            ModeOfReceipt = "OM Purchase",
            InternalVoucherNbr = invoice.InvNbr,
            InternalVoucherDate = invoice.InvDate,
            InvoiceReceiptNbr = GenerateReceiptReference(invoice.InvNbr),
            Status = balanceAfter <= 0.01M ? "Adj" : "Partial",
            ExternalTransactionDate = DateTime.Now,
            OtherReference = oldPurchaseReference
        };
    }


    private static Voucher CreateSettlementVoucher(
    InvoiceHeader invoice,
    InvoiceSettlementSaveModel settlement,
    int sequenceNumber,
    bool isRefund)
    {
        var transactionDate =
            settlement.TransactionDate ??
            DateTime.Now;

        var isAdjustment =
            IsAdjustmentMode(
                settlement.PaymentMode);

        return new Voucher
        {
            SeqNbr =
                sequenceNumber,

            CustomerGkey =
                invoice.CustGkey,

            TransType =
                isRefund
                    ? "Payment"
                    : isAdjustment
                        ? "Journal"
                        : "Receipt",

            VoucherType =
                isRefund
                    ? "Refund"
                    : settlement.PaymentMode,

            Mode =
                settlement.PaymentMode,

            TransAmount =
                settlement.Amount,

            VoucherNbr =
                invoice.InvNbr,

            VoucherDate =
                invoice.InvDate,

            RefDocGkey =
                invoice.Gkey,

            RefDocNbr =
                invoice.InvNbr,

            RefDocDate =
                invoice.InvDate,

            TransDesc =
                BuildSettlementDescription(
                    settlement,
                    isRefund),

            TransDate =
                transactionDate
        };
    }


    private static string BuildSettlementDescription(
    InvoiceSettlementSaveModel settlement,
    bool isRefund)
    {
        var parts = new List<string>
    {
        isRefund
            ? "Invoice Refund"
            : "Invoice Receipt",

        settlement.PaymentMode
    };

        if (!string.IsNullOrWhiteSpace(
                settlement.TransactionId))
        {
            parts.Add(
                settlement.TransactionId);
        }

        if (!string.IsNullOrWhiteSpace(
                settlement.InstrumentNumber))
        {
            parts.Add(
                settlement.InstrumentNumber);
        }

        if (!string.IsNullOrWhiteSpace(
                settlement.BankName))
        {
            parts.Add(
                settlement.BankName);
        }

        if (!string.IsNullOrWhiteSpace(
                settlement.OtherReference))
        {
            parts.Add(
                settlement.OtherReference);
        }

        return string.Join(
            " / ",
            parts.Where(
                x => !string.IsNullOrWhiteSpace(x)));
    }

    private static InvoiceArReceipt CreateInvoiceArReceipt(
        InvoiceHeader invoice,
        InvoiceSettlementSaveModel settlement,
        int sequenceNumber,
        decimal balanceBefore,
        decimal balanceAfter)
    {
        return new InvoiceArReceipt
        {
            SeqNbr =
                sequenceNumber,

            CustGkey =
                invoice.CustGkey,

            InvoiceGkey =
                invoice.Gkey,

            InvoiceNbr =
                invoice.InvNbr,

            InvoiceReceivableAmount =
                invoice.AmountPayable,

            BalBeforeAdj =
                balanceBefore,

            AdjustedAmount =
                settlement.Amount,

            BalanceAfterAdj =
                balanceAfter,

            TransactionType =
                settlement.PaymentMode,

            ModeOfReceipt =
                settlement.PaymentMode,

            InternalVoucherNbr =
                invoice.InvNbr,

            InternalVoucherDate =
                invoice.InvDate,

            InvoiceReceiptNbr =
                GenerateReceiptReference(
                    invoice.InvNbr),

            Status =
                balanceAfter <= 0.01M
                    ? "Adj"
                    : "Partial",

            BankName =
                settlement.BankName,

            ExternalTransactionId =
                settlement.TransactionId,

            ExternalTransactionDate =
                settlement.TransactionDate ??
                DateTime.Now,

            OtherReference =
                GetSettlementReference(
                    settlement),

            CompanyBankAccountNbr =
                settlement.CompanyBankAccountNbr
        };
    }

    private static string GenerateReceiptReference(
    string? invoiceNumber)
    {
        if (string.IsNullOrWhiteSpace(invoiceNumber))
            return string.Empty;

        if (invoiceNumber.StartsWith(
                "B",
                StringComparison.OrdinalIgnoreCase))
        {
            return "R" +
                   invoiceNumber.Substring(1);
        }

        return $"R-{invoiceNumber}";
    }

    private static Voucher CreateCreditVoucher(
    InvoiceHeader invoice,
    InvoiceSettlementSaveModel settlement,
    int sequenceNumber)
    {
        return new Voucher
        {
            SeqNbr =
                sequenceNumber,

            CustomerGkey =
                invoice.CustGkey,

            TransType =
                "Journal",

            VoucherType =
                "Credit",

            Mode =
                "Credit",

            TransAmount =
                settlement.Amount,

            VoucherNbr =
                invoice.InvNbr,

            VoucherDate =
                invoice.InvDate,

            RefDocGkey =
                invoice.Gkey,

            RefDocNbr =
                invoice.InvNbr,

            RefDocDate =
                invoice.InvDate,

            TransDesc =
                "Invoice Credit / Customer Receivable",

            TransDate =
                settlement.TransactionDate ??
                DateTime.Now
        };
    }

    private static InvoiceArReceipt CreateCreditArReceipt(
        InvoiceHeader invoice,
        InvoiceSettlementSaveModel settlement,
        int sequenceNumber,
        decimal outstandingBalance)
    {
        return new InvoiceArReceipt
        {
            SeqNbr =
                sequenceNumber,

            CustGkey =
                invoice.CustGkey,

            InvoiceGkey =
                invoice.Gkey,

            InvoiceNbr =
                invoice.InvNbr,

            InvoiceReceivableAmount =
                invoice.AmountPayable,

            TransactionType =
                "Credit",

            ModeOfReceipt =
                "Credit",

            // Credit is the outstanding balance,
            // NOT money received.
            BalBeforeAdj =
                outstandingBalance,

            AdjustedAmount =
                0M,

            BalanceAfterAdj =
                outstandingBalance,

            InternalVoucherNbr =
                invoice.InvNbr,

            InternalVoucherDate =
                invoice.InvDate,

            InvoiceReceiptNbr =
                GenerateReceiptReference(
                    invoice.InvNbr),

            Status =
                "Outstanding",

            ExternalTransactionDate =
                settlement.TransactionDate ??
                DateTime.Now
        };
    }

    private static InvoiceArReceipt CreateRefundArReceipt(
    InvoiceHeader invoice,
    InvoiceSettlementSaveModel settlement,
    int sequenceNumber)
    {
        return new InvoiceArReceipt
        {
            SeqNbr =
                sequenceNumber,

            CustGkey =
                invoice.CustGkey,

            InvoiceGkey =
                invoice.Gkey,

            InvoiceNbr =
                invoice.InvNbr,

            InvoiceReceivableAmount =
                invoice.AmountPayable,

            TransactionType =
                "Refund",

            ModeOfReceipt =
                settlement.PaymentMode,

            AdjustedAmount =
                settlement.Amount,

            InternalVoucherNbr =
                invoice.InvNbr,

            InternalVoucherDate =
                invoice.InvDate,

            InvoiceReceiptNbr =
                GenerateReceiptReference(
                    invoice.InvNbr),

            Status =
                "Refund",

            BankName =
                settlement.BankName,

            ExternalTransactionId =
                settlement.TransactionId,

            ExternalTransactionDate =
                settlement.TransactionDate ??
                DateTime.Now,

            OtherReference =
                GetSettlementReference(
                    settlement),

            CompanyBankAccountNbr =
                settlement.CompanyBankAccountNbr
        };
    }

    private static string? GetSettlementReference(
        InvoiceSettlementSaveModel settlement)
    {
        if (!string.IsNullOrWhiteSpace(settlement.InstrumentNumber))
            return settlement.InstrumentNumber;

        return string.IsNullOrWhiteSpace(settlement.OtherReference)
            ? null
            : settlement.OtherReference;
    }

    public Task<InvoiceEditResponse> GetForEditAsync(
    int invoiceGkey,
    CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (invoiceGkey <= 0)
            throw new ArgumentException(
                "A valid invoice GKey is required.",
                nameof(invoiceGkey));

        var invoice =
            _invoiceRepository.Get(
                x => x.Gkey == invoiceGkey);

        if (invoice == null)
        {
            throw new KeyNotFoundException(
                $"Invoice GKey {invoiceGkey} was not found.");
        }

        /*
         * For the current Edit Invoice workflow,
         * only DRAFT invoices are editable.
         */
        if (!InvoiceStatus.IsDraft(invoice.Status))
        {
            throw new InvalidOperationException(
                $"Invoice {invoiceGkey} cannot be edited because " +
                $"its status is '{invoice.Status}'.");
        }

        var lines =
            _lineRepository
                .GetList(
                    x => x.InvoiceHdrGkey == invoiceGkey)
                .OrderBy(x => x.InvLineNbr)
                .ToList();

        var oldMetal =
            _oldMetalRepository
                .GetList(
                    x => x.DocRefGkey == invoiceGkey)
                .OrderBy(x => x.Gkey)
                .ToList();

/*        var receipts =
            _receiptRepository
                .GetList(
                    x => x.InvoiceGkey == invoiceGkey)
                .OrderBy(x => x.SeqNbr)
                .ToList();*/

        var response = new InvoiceEditResponse
        {
            Header = MapHeaderToContract(invoice),

            Lines = lines
                .Select(MapLineToContract)
                .ToList(),

            OldMetalTransactions = oldMetal
                .Select(MapOldMetalToContract)  
                .ToList(),

            Receipts =
                new List<InvoiceReceiptSaveModel>()

        };

        return Task.FromResult(response);
    }

    // =========================================================
    // CREATE DRAFT HEADER
    // =========================================================

    private Task<InvoiceHeader> CreateDraftHeaderAsync(
        InvoiceHeaderSaveModel source,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var invoice =
            new InvoiceHeader();

        MapHeader(
            source,
            invoice);

        /*
         * These values MUST be controlled by the backend.
         *
         * Never trust Status or InvNbr sent by WPF.
         */
        invoice.InvNbr = null;
        invoice.Status = InvoiceStatus.Draft;

        invoice.FinalisedOn = null;

        invoice.CreatedOn =
            DateTime.Now;

        invoice.ModifiedOn =
            null;

        _invoiceRepository.Add(
            invoice);

        return Task.FromResult(invoice);
    }

    // =========================================================
    // UPDATE EXISTING DRAFT
    // =========================================================

    private InvoiceHeader UpdateDraftHeader(
        InvoiceHeaderSaveModel source)
    {
        var invoice =
            _invoiceRepository.Get(
                x => x.Gkey == source.Gkey);

        if (invoice == null)
        {
            throw new InvalidOperationException(
                $"Invoice draft GKey {source.Gkey} was not found.");
        }

        /*
         * FINALISED and CANCELLED documents are immutable through
         * SaveDraft.
         */
        if (!InvoiceStatus.IsDraft(
                invoice.Status))
        {
            throw new InvalidOperationException(
                $"Invoice cannot be modified because its " +
                $"current status is '{invoice.Status}'.");
        }

        MapHeader(
            source,
            invoice);

        /*
         * Protect workflow-controlled fields.
         */
        invoice.Status =
            InvoiceStatus.Draft;

        invoice.ModifiedOn =
            DateTime.Now;

        _invoiceRepository.Update(
            invoice);

        return invoice;
    }

    // =========================================================
    // SYNC LINES
    // =========================================================

    private void SyncLines(
        InvoiceHeader invoice,
        IReadOnlyCollection<InvoiceLineSaveModel> incomingLines)
    {
        var existingLines =
            _lineRepository
                .GetList(
                    x => x.InvoiceHdrGkey ==
                         invoice.Gkey)
                .ToList();

        var incomingExistingKeys =
            incomingLines
                .Where(x => x.Gkey > 0)
                .Select(x => x.Gkey)
                .ToHashSet();

        // -----------------------------------------------------
        // Delete lines removed from the Draft
        // -----------------------------------------------------

        foreach (var existing in existingLines)
        {
            if (!incomingExistingKeys.Contains(
                    existing.Gkey))
            {
                _lineRepository.Remove(
                    existing);
            }
        }

        // -----------------------------------------------------
        // Add/update current lines
        // -----------------------------------------------------

        var lineNumber = 1;

        foreach (var source in incomingLines)
        {
            InvoiceLine line;

            if (source.Gkey > 0)
            {
                line =
                    existingLines.FirstOrDefault(
                        x => x.Gkey ==
                             source.Gkey)
                    ?? throw new InvalidOperationException(
                        $"Invoice line GKey {source.Gkey} " +
                        $"does not belong to Draft " +
                        $"{invoice.Gkey}.");

                MapLine(
                    source,
                    line);

                line.ModifiedOn =
                    DateTime.Now;

                _lineRepository.Update(
                    line);
            }
            else
            {
                line =
                    new InvoiceLine();

                MapLine(
                    source,
                    line);

                line.CreatedOn =
                    DateTime.Now;

                line.ModifiedOn =
                    null;

                _lineRepository.Add(
                    line);
            }

            /*
             * Do NOT trust these references from WPF.
             */
            line.InvoiceHdrGkey =
                invoice.Gkey;

            line.InvoiceId =
                null;

            line.InvLineNbr =
                lineNumber++;

            line.TenantGkey =
                invoice.TenantGkey ??
                source.TenantGkey;
        }
    }

    // =========================================================
    // SYNC OLD METAL
    // =========================================================

    private void SyncOldMetal(
        InvoiceHeader invoice,
        IReadOnlyCollection<InvoiceOldMetalSaveModel> incomingItems)
    {
        var existingItems =
            _oldMetalRepository
                .GetList(
                    x => x.DocRefGkey ==
                         invoice.Gkey)
                .ToList();

        var incomingExistingKeys =
            incomingItems
                .Where(x => x.Gkey > 0)
                .Select(x => x.Gkey)
                .ToHashSet();

        foreach (var existing in existingItems)
        {
            if (!incomingExistingKeys.Contains(
                    existing.Gkey))
            {
                _oldMetalRepository.Remove(
                    existing);
            }
        }

        foreach (var source in incomingItems)
        {
            OldMetalTransaction item;

            if (source.Gkey > 0)
            {
                item =
                    existingItems.FirstOrDefault(
                        x => x.Gkey ==
                             source.Gkey)
                    ?? throw new InvalidOperationException(
                        $"Old metal transaction GKey " +
                        $"{source.Gkey} does not belong to " +
                        $"Draft {invoice.Gkey}.");

                MapOldMetal(
                    source,
                    item);

                _oldMetalRepository.Update(
                    item);
            }
            else
            {
                item =
                    new OldMetalTransaction();

                MapOldMetal(
                    source,
                    item);

                _oldMetalRepository.Add(
                    item);
            }

            /*
             * Draft is linked by Gkey.
             * Final invoice number does not exist yet.
             */
            item.DocRefGkey =
                invoice.Gkey;

            item.DocRefNbr =
                null;

            item.DocRefDate =
                invoice.InvDate;

            item.DocRefType =
                "Sale Invoice";

            item.CustGkey =
                invoice.CustGkey;

            item.CustMobile =
                invoice.CustMobile;
        }
    }

    // =========================================================
    // SYNC RECEIPTS / PAYMENT DETAILS
    // =========================================================

    private void SyncReceipts(
        InvoiceHeader invoice,
        IReadOnlyCollection<InvoiceReceiptSaveModel> incomingReceipts)
    {
        var existingReceipts =
            _receiptRepository
                .GetList(
                    x => x.InvoiceGkey ==
                         invoice.Gkey)
                .ToList();

        var incomingExistingKeys =
            incomingReceipts
                .Where(x => x.Gkey > 0)
                .Select(x => x.Gkey)
                .ToHashSet();

        foreach (var existing in existingReceipts)
        {
            if (!incomingExistingKeys.Contains(
                    existing.Gkey))
            {
                _receiptRepository.Remove(
                    existing);
            }
        }

        var sequenceNumber = 1;

        foreach (var source in incomingReceipts)
        {
            InvoiceArReceipt receipt;

            if (source.Gkey > 0)
            {
                receipt =
                    existingReceipts.FirstOrDefault(
                        x => x.Gkey ==
                             source.Gkey)
                    ?? throw new InvalidOperationException(
                        $"Invoice receipt GKey " +
                        $"{source.Gkey} does not belong to " +
                        $"Draft {invoice.Gkey}.");

                MapReceipt(
                    source,
                    receipt);

                _receiptRepository.Update(
                    receipt);
            }
            else
            {
                receipt =
                    new InvoiceArReceipt();

                MapReceipt(
                    source,
                    receipt);

                _receiptRepository.Add(
                    receipt);
            }

            receipt.InvoiceGkey =
                invoice.Gkey;

            /*
             * No final InvoiceNbr during Draft.
             */
            receipt.InvoiceNbr =
                null;

            receipt.CustGkey =
                invoice.CustGkey;

            receipt.SeqNbr =
                sequenceNumber++;
        }
    }

    // =========================================================
    // HEADER MAPPING
    // =========================================================

    private static void MapHeader(
        InvoiceHeaderSaveModel source,
        InvoiceHeader destination)
    {
        destination.InvDate =
            source.InvDate;

        destination.PaymentMode =
            source.PaymentMode;

        destination.CustGkey =
            source.CustGkey;

        destination.CustMobile =
            source.CustMobile;

        destination.InvRefund =
            source.InvRefund;

        /*
         * Contract:
         * InvlTaxableAmount
         *
         * EF:
         * InvTaxableAmount
         */
        destination.InvTaxableAmount =
            source.InvlTaxableAmount;

        destination.IsTaxApplicable =
            source.IsTaxApplicable;

        destination.OldGoldAmount =
            source.OldGoldAmount;

        destination.OldSilverAmount =
            source.OldSilverAmount;

        destination.TaxType =
            source.TaxType;

        destination.GstLocSeller =
            source.GstLocSeller;

        destination.GstLocBuyer =
            source.GstLocBuyer;

        destination.CgstPercent =
            source.CgstPercent;

        destination.CgstAmount =
            source.CgstAmount;

        destination.SgstPercent =
            source.SgstPercent;

        destination.SgstAmount =
            source.SgstAmount;

        destination.IgstPercent =
            source.IgstPercent;

        destination.IgstAmount =
            source.IgstAmount;

        destination.AmountPayable =
            source.AmountPayable;

        destination.DiscountPercent =
            source.DiscountPercent;

        destination.DiscountAmount =
            source.DiscountAmount;

        destination.AdvanceAdj =
            source.AdvanceAdj;

        destination.PaymentDueDate =
            source.PaymentDueDate;

        destination.RdAmountAdj =
            source.RdAmountAdj;

        destination.RecdAmount =
            source.RecdAmount;

        destination.InvBalance =
            source.InvBalance;

        destination.RoundOff =
            source.RoundOff;

        destination.InvNotes =
            source.InvNotes;

        destination.TenantGkey =
            source.TenantGkey;

        destination.GrossRcbAmount =
            source.GrossRcbAmount;

        destination.InvlTaxTotal =
            source.InvlTaxTotal;

        destination.SalesPerson =
            source.SalesPerson;

        /*
         * Do NOT map:
         *
         * Gkey
         * InvNbr
         * Status
         * CreatedOn
         * ModifiedOn
         *
         * These are controlled by backend workflow.
         *
         * PlaceOfSeller / PlaceOfSupply are also currently not
         * present in your EF InvoiceHeader model.
         */
    }

    // =========================================================
    // LINE MAPPING
    // =========================================================

    private static void MapLine(
        InvoiceLineSaveModel source,
        InvoiceLine destination)
    {
        destination.HsnCode =
            source.HsnCode;

        destination.InvNote =
            source.InvNote;

        destination.InvlBilledPrice =
            source.InvlBilledPrice;

        destination.InvlGrossAmt =
            source.InvlGrossAmt;

        destination.InvlMakingCharges =
            source.InvlMakingCharges;

        destination.InvlOtherCharges =
            source.InvlOtherCharges;

        destination.InvlPayableAmt =
            source.InvlPayableAmt;

        destination.InvlStoneAmount =
            source.InvlStoneAmount;

        destination.InvlTaxableAmount =
            source.InvlTaxableAmount;

        destination.InvlWastageAmt =
            source.InvlWastageAmt;

        destination.IsTaxable =
            source.IsTaxable;

        destination.ItemNotes =
            source.ItemNotes;

        /*
         * Contract/WPF currently int?.
         * EF currently bool?.
         */
        destination.ItemPacked =
            source.ItemPacked.HasValue
                ? source.ItemPacked.Value != 0
                : null;

        destination.ProdCategory =
            source.ProdCategory;

        destination.ProdGrossWeight =
            source.ProdGrossWeight;

        destination.ProdNetWeight =
            source.ProdNetWeight;

        destination.ProdQty =
            source.ProdQty ?? 0;

        destination.ProdStoneWeight =
            source.ProdStoneWeight;

        destination.ProductDesc =
            source.ProductDesc;

        destination.ProductGkey =
            source.ProductGkey;

        destination.ProductName =
            source.ProductName;

        destination.ProdPackCode =
            source.ProdPackCode;

        destination.ProductPurity =
            source.ProductPurity;

        destination.TaxAmount =
            source.TaxAmount;

        destination.TaxPercent =
            source.TaxPercent;

        destination.TaxType =
            source.TaxType;

        destination.VaAmount =
            source.VaAmount ?? 0M;

        destination.VaPercent =
            source.VaPercent ?? 0M;

        destination.InvlCgstPercent =
            source.InvlCgstPercent;

        destination.InvlCgstAmount =
            source.InvlCgstAmount;

        destination.InvlIgstPercent =
            source.InvlIgstPercent;

        destination.InvlIgstAmount =
            source.InvlIgstAmount;

        destination.InvlTotal =
            source.InvlTotal;

        destination.InvlSgstAmount =
            source.InvlSgstAmount;

        destination.InvlSgstPercent =
            source.InvlSgstPercent;

        destination.ProductId =
            source.ProductId;

        destination.Metal =
            source.Metal;

        destination.ProductSku =
            source.ProductSku;
    }

    // =========================================================
    // OLD METAL MAPPING
    // =========================================================

    private static void MapOldMetal(
        InvoiceOldMetalSaveModel source,
        OldMetalTransaction destination)
    {
        destination.TransNbr =
            source.TransNbr;

        destination.TransDate =
            source.TransDate;

        destination.TransType =
            source.TransType;

        destination.ProductGkey =
            source.ProductGkey;

        destination.ProductId =
            source.ProductId;

        destination.ProductCategory =
            source.ProductCategory;

        destination.Metal =
            source.Metal;

        destination.Purity =
            source.Purity;

        destination.TransactedRate =
            source.TransactedRate;

        destination.Uom =
            source.Uom;

        destination.GrossWeight =
            source.GrossWeight;

        destination.StoneWeight =
            source.StoneWeight;

        destination.WastagePercent =
            source.WastagePercent;

        destination.WastageWeight =
            source.WastageWeight;

        destination.NetWeight =
            source.NetWeight;

        destination.TotalProposedPrice =
            source.TotalProposedPrice;

        destination.FinalPurchasePrice =
            source.FinalPurchasePrice;

        destination.Remarks =
            source.Remarks;
    }

    // =========================================================
    // RECEIPT MAPPING
    // =========================================================

    private static void MapReceipt(
        InvoiceReceiptSaveModel source,
        InvoiceArReceipt destination)
    {
        destination.InvoiceReceivableAmount =
            source.InvoiceReceivableAmount;

        destination.BalanceAfterAdj =
            source.BalanceAfterAdj;

        destination.TransactionType =
            source.TransactionType;

        destination.ModeOfReceipt =
            source.ModeOfReceipt;

        destination.BalBeforeAdj =
            source.BalBeforeAdj;

        destination.AdjustedAmount =
            source.AdjustedAmount;

        destination.InternalVoucherNbr =
            source.InternalVoucherNbr;

        destination.InternalVoucherDate =
            source.InternalVoucherDate;

        destination.ExternalTransactionId =
            source.ExternalTransactionId;

        destination.ExternalTransactionDate =
            source.ExternalTransactionDate;

        destination.BankName =
            source.BankName;

        destination.OtherReference =
            source.OtherReference;

        destination.SenderBankAccountNbr =
            source.SenderBankAccountNbr;

        destination.SenderBankGkey =
            source.SenderBankGkey;

        destination.SenderBankBranch =
            source.SenderBankBranch;

        destination.SenderBankIfscCode =
            source.SenderBankIfscCode;

        destination.CompanyBankAccountNbr =
            source.CompanyBankAccountNbr;

        destination.Status =
            source.Status;

        destination.InvoiceReceiptNbr =
            source.InvoiceReceiptNbr;
    }

    // =========================================================
    // FINALISE - NEXT STAGE
    // =========================================================

    public async Task<FinaliseInvoiceResponse> FinaliseAsync(
        FinaliseInvoiceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        FinaliseInvoiceResponse response;
        var invoiceGkey = request.InvoiceGkey;

        await using var transaction =
            await _unitOfWork.BeginTransactionAsync(
                cancellationToken);

        try
        {
            // =========================================================
            // LOAD INVOICE
            // =========================================================

            var invoice =
                _invoiceRepository.Get(
                    x => x.Gkey == invoiceGkey);

            if (invoice == null)
            {
                throw new KeyNotFoundException(
                    $"Invoice GKey {invoiceGkey} was not found.");
            }


            // =========================================================
            // IDEMPOTENCY
            // =========================================================

            if (InvoiceStatus.IsFinalised(invoice.Status))
            {
                return new FinaliseInvoiceResponse
                {
                    Gkey = invoice.Gkey,
                    InvNbr = invoice.InvNbr ?? string.Empty,
                    Status = invoice.Status,
                    FinalisedOn = invoice.FinalisedOn
                };
            }


            // =========================================================
            // STATUS VALIDATION
            // =========================================================

            if (!InvoiceStatus.IsDraft(invoice.Status))
            {
                throw new InvalidOperationException(
                    $"Invoice cannot be finalised because its status is " +
                    $"'{invoice.Status}'.");
            }


            // =========================================================
            // LOAD INVOICE LINES
            // =========================================================

            var lines =
                _lineRepository
                    .GetList(
                        x => x.InvoiceHdrGkey == invoiceGkey)
                    .ToList();

            if (lines.Count == 0)
            {
                throw new InvalidOperationException(
                    "Invoice must contain at least one line before finalisation.");
            }

            // Validate the persisted association before invoice numbering,
            // settlement, stock, vouchers, receivables or GST staging.
            ValidateCustomerAssociation(
                invoice.CustMobile,
                invoice.CustGkey);

            // This occurs before numbering, settlement, stock, voucher,
            // receivable, GST or invoice-status mutations.
            ValidateInvoiceLines(
                lines.Select((line, index) =>
                    InvoiceLineWeightValidator.Validate(
                        line.InvLineNbr ?? index + 1,
                        line.ProductName,
                        line.ProductId,
                        line.Metal,
                        line.ProdGrossWeight,
                        line.ProdStoneWeight,
                        line.ProdNetWeight)));


            // =========================================================
            // SETTLEMENT VALIDATION
            // =========================================================

            const decimal settlementTolerance = 0.01M;


            // =========================================================
            // DISCOUNT
            // =========================================================
            //
            // AmountPayable stored on the Draft already includes the
            // Draft's existing DiscountAmount.
            //
            // Recover the pre-discount settlement amount first, then
            // apply the discount submitted during Finalisation.
            //
            // IMPORTANT:
            // Discount applies only against a POSITIVE amount owed
            // by the customer.
            //
            // A negative settlement amount means the shop owes the
            // customer and must NOT be used as "available discount".
            // =========================================================

            var existingDiscount =
                invoice.DiscountAmount.GetValueOrDefault();

            var requestedDiscount =
                request.DiscountAmount;


            // ---------------------------------------------------------
            // Validate discount - basic
            // ---------------------------------------------------------

            if (requestedDiscount < 0M)
            {
                throw new InvalidOperationException(
                    "Discount amount cannot be negative.");
            }


            // ---------------------------------------------------------
            // Recover the sale amount before Draft discount. Old-metal
            // purchases are settlement credits and are not part of this
            // statutory invoice amount.
            // ---------------------------------------------------------

            var preDiscountSettlementAmount =
                invoice.AmountPayable.GetValueOrDefault()
                + existingDiscount;


            // ---------------------------------------------------------
            // Validate requested discount
            // ---------------------------------------------------------
            //
            // Do NOT compare zero discount against a negative
            // settlement amount.
            //
            // Example:
            //
            // Pre-discount settlement = -59,288
            // Requested discount     =       0
            //
            // This is perfectly valid. It is a refund situation.
            // ---------------------------------------------------------

            if (requestedDiscount > settlementTolerance)
            {
                if (preDiscountSettlementAmount <= settlementTolerance)
                {
                    throw new InvalidOperationException(
                        "Discount cannot be applied because there is no " +
                        "positive invoice amount available for discount.");
                }

                if (requestedDiscount >
                    preDiscountSettlementAmount + settlementTolerance)
                {
                    throw new InvalidOperationException(
                        $"Discount amount ₹{requestedDiscount:N2} exceeds " +
                        $"the amount available for discount " +
                        $"₹{preDiscountSettlementAmount:N2}.");
                }
            }


            // =========================================================
            // AUTHORITATIVE FINAL AMOUNT
            // =========================================================

            var finalInvoiceAmount =
                preDiscountSettlementAmount
                - requestedDiscount;


            // Normalise tiny rounding differences.
            if (Math.Abs(finalInvoiceAmount) <= settlementTolerance)
            {
                finalInvoiceAmount = 0M;
            }

            var persistedOldPurchaseAdjustment =
                invoice.OldGoldAmount.GetValueOrDefault()
                + invoice.OldSilverAmount.GetValueOrDefault();

            if (Math.Abs(
                    request.OldPurchaseAdjustment
                    - persistedOldPurchaseAdjustment) > settlementTolerance)
            {
                throw new InvalidOperationException(
                    "The old purchase adjustment has changed. Reopen the " +
                    "settlement screen and review the amounts before finalising.");
            }

            var netSettlementAmount =
                finalInvoiceAmount
                - persistedOldPurchaseAdjustment;

            if (Math.Abs(netSettlementAmount) <= settlementTolerance)
            {
                netSettlementAmount = 0M;
            }


            // Persist final commercial values.
            invoice.DiscountAmount =
                requestedDiscount;

            invoice.AmountPayable =
                finalInvoiceAmount;


            // Draft contains no final receipt amount.
            invoice.RecdAmount = 0M;


            // =========================================================
            // SETTLEMENT LINES
            // =========================================================

            var receiptLines =
                request.Receipts?
                    .Where(x => x.Amount > 0M)
                    .ToList()
                ?? new List<InvoiceSettlementSaveModel>();


            // =========================================================
            // ADVANCE ADJUSTMENT
            // =========================================================

            var advanceAdjustmentAmount =
                receiptLines
                    .Where(x =>
                        string.Equals(
                            x.PaymentMode?.Trim(),
                            "Advance Adj",
                            StringComparison.OrdinalIgnoreCase))
                    .Sum(x => x.Amount);


            // =========================================================
            // RD ADJUSTMENT
            // =========================================================

            var rdAdjustmentAmount =
                receiptLines
                    .Where(x =>
                        string.Equals(
                            x.PaymentMode?.Trim(),
                            "RD Adj",
                            StringComparison.OrdinalIgnoreCase))
                    .Sum(x => x.Amount);


            var adjustmentAmount =
                advanceAdjustmentAmount
                + rdAdjustmentAmount;

            invoice.AdvanceAdj = advanceAdjustmentAmount;
            invoice.RdAmountAdj = rdAdjustmentAmount;


            // =========================================================
            // REAL MONEY RECEIVED
            // =========================================================
            //
            // Advance Adj / RD Adj are NOT new money received.
            //
            // They participate in settlement but must not be treated
            // as normal cash/bank/card receipts.
            // =========================================================

            var receiptAmount =
                receiptLines
                    .Where(x =>
                        !string.Equals(
                            x.PaymentMode?.Trim(),
                            "Advance Adj",
                            StringComparison.OrdinalIgnoreCase)
                        &&
                        !string.Equals(
                            x.PaymentMode?.Trim(),
                            "RD Adj",
                            StringComparison.OrdinalIgnoreCase))
                    .Sum(x => x.Amount);


            // =========================================================
            // REFUNDS
            // =========================================================

            var refundAmount =
                request.Refunds?
                    .Where(x => x.Amount > 0M)
                    .Sum(x => x.Amount)
                ?? 0M;


            // =========================================================
            // CREDIT
            // =========================================================

            var creditAmount =
                request.CreditAmount;


            // =========================================================
            // BASIC AMOUNT VALIDATION
            // =========================================================

            if (request.Receipts?.Any(
                    x => x.Amount <= 0M) == true)
            {
                throw new InvalidOperationException(
                    "Receipt amount must be greater than zero.");
            }


            if (request.Refunds?.Any(
                    x => x.Amount <= 0M) == true)
            {
                throw new InvalidOperationException(
                    "Refund amount must be greater than zero.");
            }


            if (creditAmount < 0M)
            {
                throw new InvalidOperationException(
                    "Credit amount cannot be negative.");
            }


            // =========================================================
            // SETTLEMENT TYPE VALIDATION
            // =========================================================

            if (request.Receipts?.Any(
                    x => !string.Equals(
                        x.SettlementType,
                        InvoiceSettlementType.Receipt,
                        StringComparison.OrdinalIgnoreCase)) == true)
            {
                throw new InvalidOperationException(
                    "Invalid settlement type found in receipt entries.");
            }


            if (request.Refunds?.Any(
                    x => !string.Equals(
                        x.SettlementType,
                        InvoiceSettlementType.Refund,
                        StringComparison.OrdinalIgnoreCase)) == true)
            {
                throw new InvalidOperationException(
                    "Invalid settlement type found in refund entries.");
            }


            if (request.Refunds?.Any(
                    x => IsAdjustmentMode(x.PaymentMode)) == true)
            {
                throw new InvalidOperationException(
                    "A refund cannot be paid into an advance or RD account. " +
                    "Choose Cash or another payment mode.");
            }


            // =========================================================
            // RECEIVABLE
            // =========================================================
            //
            // Customer owes shop.
            //
            // Settlement can consist of:
            //
            //      Real Receipt
            //    + Advance Adjustment
            //    + RD Adjustment
            //    + Credit
            //
            // =========================================================

            if (netSettlementAmount > settlementTolerance)
            {
                // Money received beyond the amount payable is returned as
                // refund lines. Credit and refund never combine.
                if (refundAmount > settlementTolerance &&
                    creditAmount > settlementTolerance)
                {
                    throw new InvalidOperationException(
                        "Credit cannot be used together with a refund.");
                }


                var settledAmount =
                    receiptAmount
                    + adjustmentAmount
                    + creditAmount
                    - refundAmount;


                var difference =
                    netSettlementAmount
                    - settledAmount;


                if (Math.Abs(difference) > settlementTolerance)
                {
                    throw new InvalidOperationException(
                        $"Settlement does not match the invoice amount. " +
                        $"Amount payable: ₹{netSettlementAmount:N2}, " +
                        $"Receipts: ₹{receiptAmount:N2}, " +
                        $"Advance Adj: ₹{advanceAdjustmentAmount:N2}, " +
                        $"RD Adj: ₹{rdAdjustmentAmount:N2}, " +
                        $"Credit: ₹{creditAmount:N2}, " +
                        $"Refunded: ₹{refundAmount:N2}, " +
                        $"Difference: ₹{difference:N2}.");
                }
            }


            // =========================================================
            // REFUND
            // =========================================================
            //
            // Shop owes customer.
            //
            // Explicit refund is mandatory.
            //
            // Receipts, Advance/RD adjustments and Credit are not
            // allowed in this settlement direction.
            // =========================================================

            else if (netSettlementAmount < -settlementTolerance)
            {
                var refundPayable =
                    Math.Abs(netSettlementAmount);


                // -----------------------------------------------------
                // Explicit refund required
                // -----------------------------------------------------

                if (refundAmount <= settlementTolerance)
                {
                    throw new InvalidOperationException(
                        $"A refund of ₹{refundPayable:N2} is due to the customer. " +
                        "Enter the refund details before finalising the invoice.");
                }


                // -----------------------------------------------------
                // No customer receipts
                // -----------------------------------------------------

                if (receiptAmount > settlementTolerance)
                {
                    throw new InvalidOperationException(
                        "Receipts are not allowed when a refund is due to the customer.");
                }


                // -----------------------------------------------------
                // No Advance / RD adjustment
                // -----------------------------------------------------

                if (adjustmentAmount > settlementTolerance)
                {
                    throw new InvalidOperationException(
                        "Advance or RD adjustment is not allowed when " +
                        "a refund is due to the customer.");
                }


                // -----------------------------------------------------
                // No credit
                // -----------------------------------------------------

                if (creditAmount > settlementTolerance)
                {
                    throw new InvalidOperationException(
                        "Credit is not allowed when a refund is due to the customer.");
                }


                // -----------------------------------------------------
                // Refund must exactly settle amount
                // -----------------------------------------------------

                var difference =
                    refundPayable
                    - refundAmount;


                if (Math.Abs(difference) > settlementTolerance)
                {
                    throw new InvalidOperationException(
                        $"Refund is incomplete. " +
                        $"Refund required: ₹{refundPayable:N2}, " +
                        $"Refund entered: ₹{refundAmount:N2}, " +
                        $"Balance: ₹{difference:N2}.");
                }
            }


            // =========================================================
            // FULLY ADJUSTED
            // =========================================================

            else
            {
                // Nothing is payable. Anything received is excess and must
                // be returned in full as refund; credit is never allowed.
                if (creditAmount > settlementTolerance)
                {
                    throw new InvalidOperationException(
                        "Credit is not allowed because the invoice is fully adjusted.");
                }

                var excessReceived =
                    receiptAmount
                    + adjustmentAmount;

                if (Math.Abs(excessReceived - refundAmount) > settlementTolerance)
                {
                    throw new InvalidOperationException(
                        $"The invoice is fully adjusted. Amount received " +
                        $"₹{excessReceived:N2} must be returned in full as refund; " +
                        $"refund entered: ₹{refundAmount:N2}.");
                }
            }

            // =========================================================
            // ADVANCE / RD ACCOUNTS
            // =========================================================
            //
            // Each Advance Adj / RD Adj line names the customer advance
            // account it uses. Checked here so a bad account or a short
            // balance fails before numbering; the balance is debited
            // atomically after the settlement records are created.
            // =========================================================

            if (adjustmentAmount > 0M)
            {
                if (_advanceAccountService is null)
                {
                    throw new InvalidOperationException(
                        "Advance / RD adjustment is not available because the " +
                        "advance account service is not configured.");
                }

                await _advanceAccountService.ValidateInvoiceAdjustmentsAsync(
                    invoice.CustGkey,
                    receiptLines,
                    cancellationToken);
            }

            // =========================================================
            // OFFICIAL INVOICE DATE / TIME
            // =========================================================
            //
            // The Draft InvDate represents when invoice preparation began.
            // Once all finalisation validation has succeeded, replace it
            // with the authoritative issue timestamp.
            //
            // Use the same timestamp for InvDate and FinalisedOn so the
            // printed invoice and audit finalisation time are consistent.
            // =========================================================

            var finalisedAt = DateTime.Now;

            invoice.InvDate = finalisedAt;


            // =========================================================
            // GENERATE OFFICIAL INVOICE NUMBER
            // =========================================================

            if (string.IsNullOrWhiteSpace(invoice.InvNbr))
            {
                invoice.InvNbr =
                    await GenerateInvoiceNumberAsync(
                        cancellationToken);
            }


            // =========================================================
            // SAFETY - DO NOT CREATE SETTLEMENT TWICE
            // =========================================================

            var existingSettlementRecords =
                _receiptRepository
                    .GetList(
                        x => x.InvoiceGkey == invoice.Gkey)
                    .ToList();

            if (existingSettlementRecords.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Invoice {invoice.Gkey} already contains settlement records " +
                    "and cannot be finalised again.");
            }


            // =========================================================
            // STOCK UPDATE
            // =========================================================

            PostInvoiceStock(
                invoice,
                lines);


            // =========================================================
            // FINALISED STATUS
            // =========================================================

            invoice.Status =
                InvoiceStatus.Finalised;

            invoice.FinalisedOn =
                DateTime.Now;


            // =========================================================
            // CHILD DOCUMENT REFERENCES
            // =========================================================

            foreach (var line in lines)
            {
                line.InvoiceId =
                    invoice.InvNbr;
            }


            var oldMetalTransactions =
                _oldMetalRepository
                    .GetList(
                        x => x.DocRefGkey == invoiceGkey)
                    .ToList();

            if (oldMetalTransactions.Count > 0)
            {
                const string oldMetalTransactionType =
                    "OM Purchase";

                // ---------------------------------------------------------
                // OLD METAL PURCHASE DOCUMENT
                //
                // One Invoice can contain multiple old-metal lines:
                //
                //      Gold 916
                //      Gold 750
                //      Silver 925
                //      etc.
                //
                // They all belong to ONE Old Metal Purchase document.
                //
                // Example:
                //
                //      TransNbr  = OM000123
                //      TransType = OM Purchase
                //      DocRefNbr = INV005876
                //
                // ---------------------------------------------------------

                var existingTransactionNumbers =
                    oldMetalTransactions
                        .Where(
                            x => !string.IsNullOrWhiteSpace(
                                x.TransNbr))
                        .Select(
                            x => x.TransNbr!.Trim())
                        .Distinct(
                            StringComparer.OrdinalIgnoreCase)
                        .ToList();

                if (existingTransactionNumbers.Count > 1)
                {
                    throw new InvalidOperationException(
                        "Old metal lines belonging to this invoice " +
                        "contain different transaction numbers.");
                }

                string oldMetalTransactionNumber;

                if (existingTransactionNumbers.Count == 1)
                {
                    oldMetalTransactionNumber =
                        existingTransactionNumbers[0];
                }
                else
                {
                    oldMetalTransactionNumber =
                        GenerateOldMetalTransactionNumber(
                            oldMetalTransactionType);
                }

                foreach (var oldMetal in oldMetalTransactions)
                {
                    // Same Old Metal document number for ALL metals/lines.
                    oldMetal.TransNbr =
                        oldMetalTransactionNumber;

                    oldMetal.TransType =
                        oldMetalTransactionType;

                    // Link Old Metal Purchase back to Sale Invoice.
                    oldMetal.DocRefGkey =
                        invoice.Gkey;

                    oldMetal.DocRefNbr =
                        invoice.InvNbr;

                    oldMetal.DocRefDate =
                        invoice.InvDate;

                    oldMetal.DocRefType =
                        "Sale Invoice";
                }
            }

            PostInvoiceOldMetalStock(
                invoice,
                oldMetalTransactions);

            // Create settlement records after assigning the old-metal
            // document number so the adjustment retains that audit link.
            // The existing finalisation transaction still covers all writes.
            CreateSettlementRecords(
                invoice,
                request);

            // Debit the advance / RD accounts inside this transaction. The
            // conditional UPDATE fails the finalisation if another invoice
            // used the balance after validation.
            if (adjustmentAmount > 0M)
            {
                await _advanceAccountService!.ApplyInvoiceAdjustmentsAsync(
                    invoice,
                    receiptLines,
                    cancellationToken);
            }

            // =========================================================
            // GSTR-1 STAGING
            // =========================================================

            _gstr1StagingService.StageInvoice(
                invoice,
                lines);


            // =========================================================
            // SAVE EVERYTHING
            // =========================================================

            await _unitOfWork.SaveChangesAsync(
                cancellationToken);

            // The save assigns settlement voucher identities. The outbox is
            // then built and saved through the same scoped DbContext while
            // the finalisation transaction is still active.
            if (_financeSyncOptions.Enabled)
            {
                try
                {
                    await _financeSyncService!.QueueFinanceSyncAsync(
                        invoice.Gkey,
                        _financeSyncOptions.OrgGkey,
                        _financeSyncOptions.LocationGkey,
                        cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Required finance outbox creation failed for invoice {InvoiceGkey} ({InvoiceNumber}); finalisation will roll back.",
                        invoice.Gkey, invoice.InvNbr);
                    throw new FinanceSyncQueueException(
                        "The required financial synchronization record could not be created.",
                        ex);
                }
            }

            await transaction.CommitAsync(
                cancellationToken);

            // =========================================================
            // RESPONSE
            // =========================================================

            response =  new FinaliseInvoiceResponse
            {
                Gkey = invoice.Gkey,
                InvNbr = invoice.InvNbr ?? string.Empty,
                Status = invoice.Status,
                FinalisedOn = invoice.FinalisedOn
            };
        }
        catch
        {
            await transaction.RollbackAsync(
                cancellationToken);

            throw;
        }

        // =========================================================
        // RESPONSE
        // =========================================================

        return response;

    }

    private void PostInvoiceOldMetalStock(
    InvoiceHeader invoice,
    IReadOnlyCollection<OldMetalTransaction> oldMetalTransactions)
    {
        if (oldMetalTransactions.Count == 0)
            return;

        var requests =
            oldMetalTransactions
                .Select(oldMetal =>
                    new StockMovementRequest
                    {
                        DocumentGkey =
                            invoice.Gkey,

                        DocumentLineGkey =
                            oldMetal.Gkey,

                        DocumentNumber =
                            oldMetal.TransNbr,

                        DocumentDate =
                            invoice.InvDate ?? DateTime.Now,

                        DocumentType =
                            "OLD_METAL_PURCHASE",

                        ProductGkey =
                            oldMetal.ProductGkey.GetValueOrDefault(),

                        ProductCategory =
                            oldMetal.ProductCategory,

                        ProductSku =
                            null,

                        Direction =
                            StockMovementDirection.In,

                        Purpose =
                            StockMovementPurpose.OldMetalPurchase,

                        // Old metal is weight-based inventory.
                        Quantity =
                            0,

                        GrossWeight =
                            oldMetal.GrossWeight.GetValueOrDefault(),

                        StoneWeight =
                            oldMetal.StoneWeight.GetValueOrDefault(),

                        NetWeight =
                            oldMetal.NetWeight.GetValueOrDefault(),

                        UnitPrice =
                            oldMetal.TransactedRate,

                        TransactionValue =
                            oldMetal.FinalPurchasePrice,

                        Reason =
                            "Invoice Old Metal Purchase",

                        Notes =
                            $"Received against Invoice {invoice.InvNbr}"
                    })
                .ToList();

        _stockMovementService.PostMovements(
            requests);
    }

    private string GenerateOldMetalTransactionNumber(
    string transactionType)
    {
        if (string.IsNullOrWhiteSpace(
                transactionType))
        {
            throw new InvalidOperationException(
                "Old metal transaction type is required.");
        }

        var voucherType =
            _voucherTypeRepository.Get(
                x =>
                    x.DocumentType ==
                    transactionType);

        if (voucherType is null)
        {
            throw new InvalidOperationException(
                $"Voucher type '{transactionType}' " +
                $"was not found for Old Metal.");
        }

        var nextNumber =
            voucherType.LastUsedNumber
                .GetValueOrDefault()
            + 1;

        voucherType.LastUsedNumber =
            nextNumber;

        var prefix =
            voucherType.DocNbrPrefix
            ?? string.Empty;

        var length =
            voucherType.DocNbrLength
                .GetValueOrDefault();

        if (length <= 0)
        {
            length = 4;
        }

        var numericPart =
            nextNumber.ToString(
                $"D{length}");

        return
            prefix +
            numericPart;
    }

    private static bool IsCashReceiptMode(
    string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
            return false;

        return !IsAdjustmentMode(mode) &&
               !IsCreditMode(mode);
    }

    private static bool IsAdjustmentMode(
        string? mode)
    {
        return
            string.Equals(
                mode,
                "Advance Adj",
                StringComparison.OrdinalIgnoreCase) ||

            string.Equals(
                mode,
                "RD Adj",
                StringComparison.OrdinalIgnoreCase); 

    }

    private static bool IsCreditMode(
        string? mode)
    {
        return string.Equals(
            mode,
            "Credit",
            StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> GenerateInvoiceNumberAsync(
    CancellationToken cancellationToken)
    {
        var voucherType =
            _voucherTypeRepository.Get(
                x => x.DocumentType == "Sale Invoice");

        if (voucherType == null)
        {
            throw new InvalidOperationException(
                "Invoice voucher type configuration was not found.");
        }

        var nextNumber =
            voucherType.LastUsedNumber + 1;

        var numberLength =
            voucherType.DocNbrLength ?? 0;

        var prefix =
            voucherType.DocNbrPrefix ?? string.Empty;

        var numericPart =
            nextNumber
                .ToString()
                .PadLeft(
                    numberLength,
                    '0');

        voucherType.LastUsedNumber =
            nextNumber;

        return prefix + numericPart;
    }


    // =========================================================
    // CANCEL - NEXT STAGE
    // =========================================================

    public Task CancelDraftAsync(
        int invoiceGkey,
        CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException(
            "Draft cancellation will be implemented after " +
            "Draft save/reload is verified.");
    }

    private static InvoiceHeaderSaveModel MapHeaderToContract(
    InvoiceHeader source)
    {
        return new InvoiceHeaderSaveModel
        {
            Gkey = source.Gkey,
            InvNbr = source.InvNbr,
            InvDate = source.InvDate,

            CustMobile = source.CustMobile,

            PaymentDueDate = source.PaymentDueDate,

            InvlTaxableAmount = source.InvTaxableAmount,

            AdvanceAdj = source.AdvanceAdj,
            RdAmountAdj = source.RdAmountAdj,

            OldGoldAmount = source.OldGoldAmount,
            OldSilverAmount = source.OldSilverAmount,

            DiscountPercent = source.DiscountPercent,
            DiscountAmount = source.DiscountAmount,

            RoundOff = source.RoundOff,

            AmountPayable = source.AmountPayable,
            RecdAmount = source.RecdAmount,

            InvBalance = source.InvBalance,
            InvRefund = source.InvRefund,

            InvNotes = source.InvNotes,

            IsTaxApplicable = source.IsTaxApplicable,
            TaxType = source.TaxType,

            CgstPercent = source.CgstPercent,
            SgstPercent = source.SgstPercent,
            IgstPercent = source.IgstPercent,

            CgstAmount = source.CgstAmount,
            SgstAmount = source.SgstAmount,
            IgstAmount = source.IgstAmount,

            PaymentMode = source.PaymentMode,

            GrossRcbAmount = source.GrossRcbAmount,
            InvlTaxTotal = source.InvlTaxTotal,

            TenantGkey = source.TenantGkey,
            CustGkey = source.CustGkey,

            GstLocSeller = source.GstLocSeller,
            GstLocBuyer = source.GstLocBuyer,

            SalesPerson = source.SalesPerson,

            Status = source.Status
        };
    }

    private static InvoiceLineSaveModel MapLineToContract(
    InvoiceLine source)
    {
        return new InvoiceLineSaveModel
        {
            Gkey = source.Gkey,

            HsnCode = source.HsnCode,
            InvLineNbr = source.InvLineNbr,
            InvNote = source.InvNote,

            InvlBilledPrice = source.InvlBilledPrice,
            InvlGrossAmt = source.InvlGrossAmt,
            InvlMakingCharges = source.InvlMakingCharges,
            InvlOtherCharges = source.InvlOtherCharges,
            InvlPayableAmt = source.InvlPayableAmt,
            InvlStoneAmount = source.InvlStoneAmount,
            InvlTaxableAmount = source.InvlTaxableAmount,
            InvlWastageAmt = source.InvlWastageAmt,

            IsTaxable = source.IsTaxable,

            ItemNotes = source.ItemNotes,

            ItemPacked = source.ItemPacked.HasValue
                ? source.ItemPacked.Value ? 1 : 0
                : null,

            ProdCategory = source.ProdCategory,
            ProdGrossWeight = source.ProdGrossWeight,
            ProdNetWeight = source.ProdNetWeight,

            ProdQty = source.ProdQty,

            ProdStoneWeight = source.ProdStoneWeight,

            ProductDesc = source.ProductDesc,
            ProductGkey = source.ProductGkey,
            ProductName = source.ProductName,
            ProdPackCode = source.ProdPackCode,
            ProductPurity = source.ProductPurity,

            TaxAmount = source.TaxAmount,
            TaxPercent = source.TaxPercent,
            TaxType = source.TaxType,

            VaAmount = source.VaAmount,
            VaPercent = source.VaPercent,

            InvoiceHdrGkey = source.InvoiceHdrGkey,
            InvoiceId = source.InvoiceId,

            TenantGkey = source.TenantGkey,

            InvlCgstPercent = source.InvlCgstPercent,
            InvlCgstAmount = source.InvlCgstAmount,

            InvlIgstPercent = source.InvlIgstPercent,
            InvlIgstAmount = source.InvlIgstAmount,

            InvlTotal = source.InvlTotal,

            InvlSgstAmount = source.InvlSgstAmount,
            InvlSgstPercent = source.InvlSgstPercent,

            ProductId = source.ProductId,
            Metal = source.Metal,
            ProductSku = source.ProductSku
        };
    }

    private static InvoiceOldMetalSaveModel MapOldMetalToContract(
    OldMetalTransaction source)
    {
        return new InvoiceOldMetalSaveModel
        {
            Gkey = source.Gkey,

            TransNbr = source.TransNbr,
            TransDate = source.TransDate,
            TransType = source.TransType,

            DocRefGkey = source.DocRefGkey,
            DocRefNbr = source.DocRefNbr,
            DocRefDate = source.DocRefDate,
            DocRefType = source.DocRefType,

            CustGkey = source.CustGkey,
            CustMobile = source.CustMobile,

            ProductGkey = source.ProductGkey,
            ProductId = source.ProductId,
            ProductCategory = source.ProductCategory,

            Metal = source.Metal,
            Purity = source.Purity,

            TransactedRate = source.TransactedRate,
            Uom = source.Uom,

            GrossWeight = source.GrossWeight,
            StoneWeight = source.StoneWeight,

            WastagePercent = source.WastagePercent,
            WastageWeight = source.WastageWeight,

            NetWeight = source.NetWeight,

            TotalProposedPrice = source.TotalProposedPrice,
            FinalPurchasePrice = source.FinalPurchasePrice,

            Remarks = source.Remarks
        };
    }

    private static InvoiceReceiptSaveModel MapReceiptToContract(
    InvoiceArReceipt source)
    {
        return new InvoiceReceiptSaveModel
        {
            Gkey = source.Gkey,

            InvoiceGkey = source.InvoiceGkey,
            InvoiceNbr = source.InvoiceNbr,

            CustGkey = source.CustGkey,

            InvoiceReceivableAmount =
                source.InvoiceReceivableAmount,

            BalanceAfterAdj =
                source.BalanceAfterAdj,

            TransactionType =
                source.TransactionType,

            ModeOfReceipt =
                source.ModeOfReceipt,

            BalBeforeAdj =
                source.BalBeforeAdj,

            AdjustedAmount =
                source.AdjustedAmount,

            InternalVoucherNbr =
                source.InternalVoucherNbr,

            InternalVoucherDate =
                source.InternalVoucherDate,

            ExternalTransactionId =
                source.ExternalTransactionId,

            ExternalTransactionDate =
                source.ExternalTransactionDate,

            BankName =
                source.BankName,

            OtherReference =
                source.OtherReference,

            SenderBankAccountNbr =
                source.SenderBankAccountNbr,

            SenderBankGkey =
                source.SenderBankGkey,

            SenderBankBranch =
                source.SenderBankBranch,

            SenderBankIfscCode =
                source.SenderBankIfscCode,

            CompanyBankAccountNbr =
                source.CompanyBankAccountNbr,

            Status =
                source.Status,

            InvoiceReceiptNbr =
                source.InvoiceReceiptNbr,

            SeqNbr =
                source.SeqNbr
        };
    }

    public async Task<CancelInvoiceResponse> CancelAsync(
    int invoiceGkey,
    CancellationToken cancellationToken = default)
    {
        if (invoiceGkey <= 0)
        {
            throw new ArgumentException(
                "A valid invoice GKey is required.",
                nameof(invoiceGkey));
        }

        var invoice =
            _invoiceRepository
                .GetList(x => x.Gkey == invoiceGkey)
                .FirstOrDefault();

        if (invoice is null)
        {
            throw new InvalidOperationException(
                $"Invoice {invoiceGkey} was not found.");
        }

        // ---------------------------------------------------------
        // IDEMPOTENT
        // ---------------------------------------------------------

        if (InvoiceStatus.IsCancelled(invoice.Status))
        {
            return new CancelInvoiceResponse
            {
                InvoiceGkey = invoice.Gkey,
                Status = invoice.Status!,
                ModifiedOn = invoice.ModifiedOn
            };
        }


        // ---------------------------------------------------------
        // ONLY DRAFT CAN BE CANCELLED
        // ---------------------------------------------------------

        if (!InvoiceStatus.IsDraft(invoice.Status))
        {
            throw new InvalidOperationException(
                $"Invoice cannot be cancelled because its current " +
                $"status is '{invoice.Status}'.");
        }


        // ---------------------------------------------------------
        // CANCEL DRAFT
        //
        // IMPORTANT:
        // Do NOT delete invoice lines / old metal.
        // Do NOT post stock.
        // Do NOT create settlement / voucher / AR / ledger.
        // ---------------------------------------------------------

        invoice.Status = InvoiceStatus.Cancelled;
        invoice.ModifiedOn = DateTime.Now;

        _invoiceRepository.Update(invoice);

        await _unitOfWork.SaveChangesAsync(
            cancellationToken);


        return new CancelInvoiceResponse
        {
            InvoiceGkey = invoice.Gkey,
            Status = invoice.Status,
            ModifiedOn = invoice.ModifiedOn
        };
    }

    private void ValidateCustomerAssociation(
        string? invoiceMobile,
        int? customerGkey)
    {
        var key = customerGkey.GetValueOrDefault();
        var customer = key > 0
            ? _customerRepository.Get(x => x.Gkey == key)
            : null;

        var result = InvoiceCustomerAssociationValidator.Validate(
            invoiceMobile,
            customerGkey,
            customer?.MobileNbr,
            customer?.CustomerName,
            customer is not null && customer.DeleteFlag != true);

        if (!result.IsValid)
            throw new InvoiceCustomerBusinessValidationException(result.Message);
    }

    private static void ValidateInvoiceLines(
        IEnumerable<InvoiceLineWeightValidationResult> results)
    {
        var errors = results
            .Where(result => !result.IsValid)
            .Select(result => result.Message)
            .ToList();

        if (errors.Count > 0)
            throw new InvoiceLineBusinessValidationException(errors);
    }


}
