using DataAccess.Models;
using InvEntry.Contracts.Advances;
using InvEntry.Contracts.Invoices;

namespace DataAccess.Services.Advances;

public interface IAdvanceAccountService
{
    /// <summary>
    /// Records money received into an advance / RD account: the VOUCHER, the
    /// ADVANCE_LEDGER RECEIPT row and the account's cached totals, in one
    /// transaction. A retry with the same ClientRequestId returns the original
    /// receipt.
    /// </summary>
    Task<AdvanceReceiptResponse> CreateReceiptAsync(
        AdvanceReceiptRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Pays unused advance money back to the customer: the payment VOUCHER, the
    /// ADVANCE_LEDGER REFUND row and the balance, in one transaction. RD (scheme)
    /// accounts are not refunded here. A retry with the same ClientRequestId
    /// returns the original refund.
    /// </summary>
    Task<AdvanceRefundResponse> CreateRefundAsync(
        AdvanceRefundRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Credits the order's ORDER advance account (opened on its first receipt) with
    /// an already saved order receipt voucher, so billing can adjust it. Must run
    /// inside the caller's order transaction. Safe to call twice for one voucher.
    /// </summary>
    Task RecordOrderReceiptAsync(
        CustomerOrder order,
        Voucher voucher,
        CancellationToken cancellationToken = default);

    /// <summary>True when the voucher's money is already in an advance account.</summary>
    Task<bool> HasLedgerEntryAsync(
        int voucherGkey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Print data of an advance / RD receipt or advance refund voucher, with
    /// balances and installments as they stood right after it. Null when the
    /// voucher is neither.
    /// </summary>
    Task<AdvanceReceiptPrintDto?> GetReceiptPrintAsync(
        int voucherGkey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Active accounts of the customer with a balance, for the billing settlement screen.
    /// </summary>
    Task<IReadOnlyList<AdvanceAccountSummary>> GetAvailableAccountsAsync(
        int customerGkey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks the "Advance Adj" / "RD Adj" settlement lines of an invoice
    /// before anything is written. Throws <see cref="AdvanceAccountBusinessException"/>.
    /// </summary>
    Task ValidateInvoiceAdjustmentsAsync(
        int? customerGkey,
        IEnumerable<InvoiceSettlementSaveModel> adjustmentLines,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Debits each advance account used by the invoice's adjustment lines and adds
    /// an ADJUSTMENT ledger row (SOURCE_REF INVOICE-&lt;gkey&gt;-ADJ-&lt;account&gt;).
    /// Must run inside the caller's invoice transaction; the ledger rows are saved
    /// by the caller's SaveChanges. Fails when a balance is insufficient.
    /// </summary>
    Task<IReadOnlyList<AdvanceLedger>> ApplyInvoiceAdjustmentsAsync(
        InvoiceHeader invoice,
        IEnumerable<InvoiceSettlementSaveModel> adjustmentLines,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A business rule on an advance account was not met (insufficient balance,
/// closed account, account of another customer, ...). Safe to show to the user.
/// </summary>
public sealed class AdvanceAccountBusinessException : InvalidOperationException
{
    public AdvanceAccountBusinessException(string message)
        : base(message)
    {
    }
}
