namespace InvEntry.Contracts.Advances;

/// <summary>
/// Unused advance money paid back to the customer. This is separate from an
/// invoice refund: the invoice is already settled, and the money leaves the
/// customer's advance account.
/// </summary>
public class AdvanceRefundRequest
{
    /// <summary>
    /// Generated once by the client per refund and reused on every retry, so a
    /// retried request returns the original refund instead of paying twice.
    /// </summary>
    public Guid ClientRequestId { get; set; }

    public int CustomerGkey { get; set; }

    public int AdvanceAccountGkey { get; set; }

    public decimal Amount { get; set; }

    /// <summary>Cash, UPI, Card, Bank, etc.</summary>
    public string Mode { get; set; } = "Cash";

    public string? TransDesc { get; set; }
}

public class AdvanceRefundResponse
{
    public int VoucherGkey { get; set; }

    public string VoucherNbr { get; set; } = string.Empty;

    public DateTime? VoucherDate { get; set; }

    public int AdvanceAccountGkey { get; set; }

    public string AccountNbr { get; set; } = string.Empty;

    public long AdvanceLedgerGkey { get; set; }

    /// <summary>Amount paid to the customer, always positive.</summary>
    public decimal Amount { get; set; }

    /// <summary>Balance left in the account after the refund.</summary>
    public decimal BalanceAmount { get; set; }

    /// <summary>True when the request was a retry of an already recorded refund.</summary>
    public bool IsReplay { get; set; }
}

public static class AdvanceRefundVoucher
{
    /// <summary>VOUCHER.TRANS_TYPE of an advance refund.</summary>
    public const string TransType = "Payment";

    /// <summary>
    /// VOUCHER.VOUCHER_TYPE and VOUCHER_TYPES.DOCUMENT_TYPE of an advance refund.
    /// Deliberately not "Refund", which means a refund on an invoice.
    /// </summary>
    public const string VoucherType = "Advance Refund";
}
