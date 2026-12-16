using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Generic;

namespace InvEntry.Models.Settlements;

public partial class InvoiceSettlementLine : ObservableObject
{
    /// <summary>
    /// CASH, UPI, CARD, NEFT, IMPS, RTGS, CHEQUE, DD, etc.
    /// </summary>
    [ObservableProperty]
    private string? paymentMode;

    /// <summary>
    /// Amount received through this payment mode.
    /// </summary>
    [ObservableProperty]
    private decimal amount;

    /// <summary>
    /// Customer advance / RD account used by an "Advance Adj" or "RD Adj"
    /// line (from api/AdvanceAccount/customer/{gkey}/available).
    /// </summary>
    [ObservableProperty]
    private int? advanceAccountGkey;

    /// <summary>
    /// Accounts the line can use: the customer's accounts whose settlement
    /// mode matches PaymentMode. Empty for every other payment mode.
    /// </summary>
    [ObservableProperty]
    private IReadOnlyList<AdvanceAccountOption> accountOptions =
        Array.Empty<AdvanceAccountOption>();

    /// <summary>
    /// Electronic transaction identifier.
    /// Example: UPI transaction ID, UTR, card transaction ID.
    /// </summary>
    [ObservableProperty]
    private string? transactionId;

    /// <summary>
    /// Date of the electronic transaction.
    /// </summary>
    [ObservableProperty]
    private DateTime? transactionDate;

    /// <summary>
    /// Cheque number, DD number or similar instrument number.
    /// </summary>
    [ObservableProperty]
    private string? instrumentNumber;

    /// <summary>
    /// Cheque date, DD date, etc.
    /// May be a future date.
    /// </summary>
    [ObservableProperty]
    private DateTime? instrumentDate;

    /// <summary>
    /// Customer/sender/issuing bank where applicable.
    /// </summary>
    [ObservableProperty]
    private string? bankName;

    /// <summary>
    /// Company's receiving bank account where applicable.
    /// </summary>
    [ObservableProperty]
    private string? companyBankAccountNbr;

    /// <summary>
    /// Optional additional payment reference or remarks.
    /// </summary>
    [ObservableProperty]
    private string? otherReference;

    /// <summary>
    /// True for the refund line created automatically for money received in
    /// excess. Cleared when the user edits its amount or mode.
    /// </summary>
    [ObservableProperty]
    private bool isAutoRefund;

    /// <summary>
    /// True when this row is a refund paid to the customer, false for a receipt.
    /// Set by the view model, which shows both in one payment grid.
    /// </summary>
    [ObservableProperty]
    private bool isRefundLine;

    partial void OnIsRefundLineChanged(bool value) =>
        OnPropertyChanged(nameof(Direction));

    partial void OnPaymentModeChanged(string? value) =>
        OnPropertyChanged(nameof(IsAccountLine));

    /// <summary>
    /// "Received" or "Refund", shown in the payment grid.
    /// </summary>
    public string Direction =>
        IsRefundLine ? "Refund" : "Received";

    /// <summary>
    /// Only Advance Adj and RD Adj rows use an advance / RD account.
    /// </summary>
    public bool IsAccountLine =>
        string.Equals(PaymentMode?.Trim(), "Advance Adj", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(PaymentMode?.Trim(), "RD Adj", StringComparison.OrdinalIgnoreCase);
}