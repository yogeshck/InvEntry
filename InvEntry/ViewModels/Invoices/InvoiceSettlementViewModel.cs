using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using InvEntry.Models.Settlements;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;

namespace InvEntry.ViewModels.Invoices;

public partial class InvoiceSettlementViewModel : ObservableObject
{
    private const decimal BalanceTolerance = 0.01M;

    /// <summary>
    /// True (default): an "RD Adj" line needs an RD balance and an RD account,
    /// and cannot exceed the account's balance. False (shops that still keep
    /// RD manually): an "RD Adj" line is accepted with just the amount.
    /// Set from appsettings.json SettlementRules:RequireRdBalance.
    /// </summary>
    public bool RequireRdBalance { get; set; } = true;

    private bool IsUncheckedRdLine(string? mode) =>
        !RequireRdBalance && IsRdAdjustmentMode(mode);

    // =========================================================
    // INVOICE INFORMATION
    // =========================================================

    [ObservableProperty]
    private int invoiceGkey;

    [ObservableProperty]
    private string? invoiceNumber;

    [ObservableProperty]
    private string? customerName;

    [ObservableProperty]
    private string? customerMobile;


    // =========================================================
    // INVOICE / ADJUSTMENT SUMMARY
    // =========================================================

    /// <summary>
    /// Invoice value before Old Gold / Advance / RD adjustments.
    /// </summary>
    [ObservableProperty]
    private decimal invoiceAmount;

    [ObservableProperty]
    private decimal oldGoldAdjustment;

    [ObservableProperty]
    private decimal oldSilverAdjustment;

    public decimal OldPurchaseAdjustment =>
        OldGoldAdjustment + OldSilverAdjustment;

    public decimal OldPurchaseAppliedToInvoice =>
        Math.Min(
            OldPurchaseAdjustment,
            Math.Max(0M, InvoiceAmount - DiscountAmount));

    [ObservableProperty]
    private decimal advanceAdjustment;

    [ObservableProperty]
    private decimal rdAdjustment;


    // =========================================================
    // DISCOUNT
    // =========================================================

    /// <summary>
    /// Discount entered during final settlement.
    ///
    /// Discount is NOT a payment mode.
    /// It reduces the amount that has to be settled.
    /// </summary>
    [ObservableProperty]
    private decimal discountAmount;


    // =========================================================
    // NET SETTLEMENT POSITION
    // =========================================================

    /// <summary>
    /// Signed settlement amount calculated by InvoiceViewModel
    /// before the settlement-stage discount.
    ///
    /// > 0 : Customer owes shop.
    /// = 0 : Fully adjusted.
    /// < 0 : Shop owes customer (Refund).
    /// </summary>
    [ObservableProperty]
    private decimal netSettlementAmount;


    /// <summary>
    /// Final settlement position after applying discount.
    ///
    /// For a positive receivable, Discount reduces the amount
    /// payable by the customer.
    ///
    /// Discount reduces the sale invoice before old purchase credit is
    /// applied, so it can legitimately increase a refund position.
    /// </summary>
    public decimal AmountAfterDiscount =>
        NetSettlementAmount - DiscountAmount;


    /// <summary>
    /// Discount cannot be negative and cannot exceed a
    /// positive settlement amount.
    /// </summary>
    public bool IsDiscountValid =>
        DiscountAmount >= 0M &&
        (
            DiscountAmount <= InvoiceAmount
        );

    partial void OnOldGoldAdjustmentChanged(decimal value)
    {
        OnPropertyChanged(nameof(OldPurchaseAdjustment));
        OnPropertyChanged(nameof(OldPurchaseAppliedToInvoice));
    }

    partial void OnOldSilverAdjustmentChanged(decimal value)
    {
        OnPropertyChanged(nameof(OldPurchaseAdjustment));
        OnPropertyChanged(nameof(OldPurchaseAppliedToInvoice));
    }


    // =========================================================
    // CREDIT
    // =========================================================

    /// <summary>
    /// Credit is NOT a receipt.
    /// It represents the amount left outstanding against
    /// the customer.
    /// </summary>
    [ObservableProperty]
    private bool useCredit;

    [ObservableProperty]
    private decimal creditAmount;


    // =========================================================
    // VALIDATION
    // =========================================================

    [ObservableProperty]
    private string? validationMessage;


    // =========================================================
    // PAYMENT MODES
    // =========================================================

    /// <summary>
    /// Reference-table driven list of payment modes.
    ///
    /// Examples:
    /// Cash
    /// Bank
    /// Credit Card
    /// GPAY
    /// Advance Adj
    /// RD Adj
    /// etc.
    /// </summary>
    public ObservableCollection<string> PaymentModes { get; }
        = new();


    // =========================================================
    // ADVANCE / RD ACCOUNTS
    // =========================================================

    /// <summary>
    /// The customer's active advance / RD accounts with a balance.
    /// An "Advance Adj" / "RD Adj" line must name one of them.
    /// </summary>
    public ObservableCollection<AdvanceAccountOption> AdvanceAccounts { get; }
        = new();

    /// <summary>
    /// Opens the Advance Receipt entry popup for this customer. Set by the
    /// invoice screen, which owns the window and reloads the accounts afterwards.
    /// </summary>
    public Func<Task>? OpenAdvanceReceiptEntry { get; set; }

    [RelayCommand]
    private async Task AddAdvanceReceiptEntryAsync()
    {
        if (OpenAdvanceReceiptEntry is null)
            return;

        await OpenAdvanceReceiptEntry();
    }

    public void LoadAdvanceAccounts(
        IEnumerable<AdvanceAccountOption> accounts)
    {
        AdvanceAccounts.Clear();

        foreach (var account in accounts)
        {
            AdvanceAccounts.Add(account);
        }

        foreach (var line in Receipts)
        {
            ApplyAccountOptions(line);
        }

        Recalculate();
    }

    private IReadOnlyList<AdvanceAccountOption> AccountsForMode(
        string? mode)
    {
        if (!IsAdjustmentMode(mode))
            return Array.Empty<AdvanceAccountOption>();

        return AdvanceAccounts
            .Where(x => string.Equals(
                x.SettlementMode,
                mode?.Trim(),
                StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Offers the accounts matching the line's mode. A single matching
    /// account is selected automatically; a selection that no longer
    /// matches the mode is cleared.
    /// </summary>
    private void ApplyAccountOptions(
        InvoiceSettlementLine line)
    {
        var options = AccountsForMode(line.PaymentMode);

        line.AccountOptions = options;

        if (line.AdvanceAccountGkey is int selected &&
            options.Any(x => x.AdvanceAccountGkey == selected))
        {
            return;
        }

        line.AdvanceAccountGkey =
            options.Count == 1
                ? options[0].AdvanceAccountGkey
                : null;
    }

    /// <summary>
    /// First problem with the Advance Adj / RD Adj lines, or null:
    /// no balance of that kind, no account selected, or more used than
    /// the account holds.
    /// </summary>
    private string? AdvanceAccountProblem()
    {
        var adjustmentLines = Receipts
            .Where(x => IsAdjustmentMode(x.PaymentMode) &&
                        !IsUncheckedRdLine(x.PaymentMode))
            .ToList();

        foreach (var line in adjustmentLines)
        {
            if (AccountsForMode(line.PaymentMode).Count == 0)
            {
                return IsRdAdjustmentMode(line.PaymentMode)
                    ? "This customer has no RD balance to adjust."
                    : "This customer has no advance balance to adjust.";
            }

            if (line.AdvanceAccountGkey is null)
            {
                return $"Select the account for the {line.PaymentMode?.Trim()} line.";
            }
        }

        foreach (var group in adjustmentLines
                     .Where(x => x.AdvanceAccountGkey is not null)
                     .GroupBy(x => x.AdvanceAccountGkey!.Value))
        {
            var account = AdvanceAccounts
                .FirstOrDefault(x => x.AdvanceAccountGkey == group.Key);

            if (account is null)
                return "The selected advance / RD account is not available for this customer.";

            var used = group.Sum(x => x.Amount);

            if (used > account.BalanceAmount + BalanceTolerance)
            {
                return $"Only ₹{account.BalanceAmount:N2} is available in " +
                       $"{account.AccountNbr}; ₹{used:N2} is entered.";
            }
        }

        return null;
    }


    // =========================================================
    // COLLECTIONS
    // =========================================================

    /// <summary>
    /// Settlement received FROM customer.
    ///
    /// Normal payment modes represent money received.
    /// Advance Adj / RD Adj are adjustments and will be
    /// interpreted appropriately by the backend.
    /// </summary>
    public ObservableCollection<InvoiceSettlementLine> Receipts { get; }
        = new();


    /// <summary>
    /// Money paid TO customer.
    ///
    /// Used when the final settlement position is negative.
    /// </summary>
    public ObservableCollection<InvoiceSettlementLine> Refunds { get; }
        = new();

    /// <summary>
    /// Rows shown in the single payment grid: receipts first, then refunds.
    /// Rebuilt whenever Receipts or Refunds change; the rows are the same
    /// objects, so edits made in the grid go straight to the source lists.
    /// </summary>
    public ObservableCollection<InvoiceSettlementLine> PaymentLines { get; }
        = new();

    private void RebuildPaymentLines()
    {
        PaymentLines.Clear();

        foreach (var line in Receipts)
        {
            line.IsRefundLine = false;
            PaymentLines.Add(line);
        }

        foreach (var line in Refunds)
        {
            line.IsRefundLine = true;
            PaymentLines.Add(line);
        }
    }

    public InvoiceSettlementLine? ReceiptRequiringCompletion { get; private set; }

    public InvoiceSettlementLine? RefundRequiringCompletion { get; private set; }


    // =========================================================
    // SETTLEMENT DIRECTION
    // =========================================================

    public bool IsReceivable =>
        AmountAfterDiscount > BalanceTolerance;


    public bool IsRefund =>
        AmountAfterDiscount < -BalanceTolerance;


    public bool IsFullyAdjusted =>
        Math.Abs(AmountAfterDiscount)
        <= BalanceTolerance;


    // =========================================================
    // RECEIVABLE
    // =========================================================

    public decimal ReceivableAmount =>
        IsReceivable
            ? AmountAfterDiscount
            : 0M;


    private static bool IsAdvanceAdjustmentMode(string? mode)
    {
        return string.Equals(
            mode?.Trim(),
            "Advance Adj",
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRdAdjustmentMode(string? mode)
    {
        return string.Equals(
            mode?.Trim(),
            "RD Adj",
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAdjustmentMode(string? mode)
    {
        return IsAdvanceAdjustmentMode(mode) ||
               IsRdAdjustmentMode(mode);
    }


    // =========================================================
    // SETTLEMENT ADJUSTMENTS ENTERED THROUGH PAYMENT GRID
    // =========================================================

    public decimal SettlementAdvanceAdjustment =>
        Receipts
            .Where(x => IsAdvanceAdjustmentMode(x.PaymentMode))
            .Sum(x => x.Amount);


    /// <summary>
    /// Advance accounts used by this settlement; any balance left in them can
    /// be refunded once the invoice is finalised.
    /// </summary>
    public IReadOnlyList<int> UsedAdvanceAccountGkeys =>
        Receipts
            .Where(x => IsAdvanceAdjustmentMode(x.PaymentMode) && x.AdvanceAccountGkey is not null)
            .Select(x => x.AdvanceAccountGkey!.Value)
            .Distinct()
            .ToList();


    public decimal SettlementRdAdjustment =>
        Receipts
            .Where(x => IsRdAdjustmentMode(x.PaymentMode))
            .Sum(x => x.Amount);


    // Actual money received only.
    // Advance/RD are NOT new cash receipts.
    public decimal TotalReceived =>
        Receipts
            .Where(x => !IsAdjustmentMode(x.PaymentMode))
            .Sum(x => x.Amount);

    public decimal TotalAdjustments =>
    SettlementAdvanceAdjustment +
    SettlementRdAdjustment;


    public decimal TotalSettlementApplied =>
        TotalReceived +
        TotalAdjustments;


    public decimal EffectiveCreditAmount =>
        IsReceivable && UseCredit
            ? CreditAmount
            : 0M;


    /// <summary>
    /// Amount still to be settled by the customer.
    ///
    /// Positive = still due.
    /// Zero     = fully settled.
    /// Negative = receipt entered in excess.
    /// </summary>
    public decimal ReceivableBalance =>
        ReceivableAmount
        - TotalSettlementApplied
        - EffectiveCreditAmount;


    public bool HasReceivableShortfall =>
        IsReceivable &&
        ReceivableBalance > BalanceTolerance;


    public bool HasReceiptExcess =>
        IsReceivable &&
        ReceivableBalance < -BalanceTolerance;


    // =========================================================
    // REFUND
    // =========================================================

    /// <summary>
    /// Money paid back to the customer that the form must collect.
    ///
    /// Refund direction: the amount the shop owes the customer.
    /// Otherwise: money received (cash, UPI, bank, advance / RD adjustment)
    /// beyond what the invoice needs, returned as a refund.
    /// </summary>
    public decimal RefundPayable =>
        IsRefund
            ? Math.Abs(AmountAfterDiscount)
            : ExcessReceived;

    /// <summary>
    /// Everything received or adjusted beyond the amount payable.
    /// Zero when the invoice is short or exactly settled.
    /// </summary>
    public decimal ExcessReceived =>
        Math.Max(0M, TotalSettlementApplied - ReceivableAmount);

    /// <summary>
    /// True when the form must show refund lines.
    /// </summary>
    public bool ShowRefund =>
        RefundPayable > BalanceTolerance;


    public decimal TotalRefunded =>
        Refunds.Sum(x => x.Amount);


    /// <summary>
    /// Amount still payable by shop to customer.
    ///
    /// Positive = refund still due.
    /// Zero     = refund fully settled.
    /// Negative = refund entered in excess.
    /// </summary>
    public decimal RefundBalance =>
        RefundPayable - TotalRefunded;


    public bool HasRefundShortfall =>
        ShowRefund &&
        RefundBalance > BalanceTolerance;


    public bool HasRefundExcess =>
        ShowRefund &&
        RefundBalance < -BalanceTolerance;


    // =========================================================
    // OVERALL SETTLEMENT STATUS
    // =========================================================

    public bool IsSettlementComplete
    {
        get
        {
            // Any amount due back to the customer must be fully returned.
            if (ShowRefund)
                return Math.Abs(RefundBalance) <= BalanceTolerance;

            if (IsReceivable)
                return Math.Abs(ReceivableBalance) <= BalanceTolerance;

            return true;
        }
    }


    public bool CanFinalise =>
        IsDiscountValid &&
        AreSettlementLinesValid() &&
        IsSettlementComplete;


    // =========================================================
    // CONSTRUCTOR
    // =========================================================

    public InvoiceSettlementViewModel()
    {
        Receipts.CollectionChanged +=
            Receipts_CollectionChanged;

        Refunds.CollectionChanged +=
            Refunds_CollectionChanged;
    }


    // =========================================================
    // DISCOUNT CHANGED
    // =========================================================

    partial void OnDiscountAmountChanged(
        decimal value)
    {
        /*
         * Discount can change the settlement direction/balance.
         *
         * Example:
         *
         * Amount payable : 10,000
         * Discount       :    500
         * Receivable     :  9,500
         */

        Recalculate();
    }


    // =========================================================
    // RECEIPT COMMANDS
    // =========================================================

    [RelayCommand]
    private void AddReceipt()
    {
        if (!TryValidateLinesForAddition(
                Receipts,
                "receipt",
                out var incompleteLine))
        {
            ReceiptRequiringCompletion = incompleteLine;
            return;
        }

        if (!ValidateReceiptUniqueness()) return;
        ReceiptRequiringCompletion = null;

        var line =
            new InvoiceSettlementLine();

        Receipts.Add(line);

        Recalculate();
    }


    [RelayCommand]
    private void RemoveReceipt(
        InvoiceSettlementLine? line)
    {
        if (line is null)
            return;

        if (line.IsRefundLine)
        {
            // A refund row the user removed stays removed; the excess is then
            // shown as still to return until the user adds a refund row.
            _suppressAutoRefund = true;
            Refunds.Remove(line);
            if (ReferenceEquals(SelectedReceipt, line)) SelectedReceipt = null;
            RefundRequiringCompletion = null;
        }
        else
        {
            Receipts.Remove(line);
            if (ReferenceEquals(SelectedReceipt, line)) SelectedReceipt = null;
            ReceiptRequiringCompletion = null;
        }

        Recalculate();
    }


    // Quick payment buttons use the same receipt collection and validation rules.
    [ObservableProperty]
    private InvoiceSettlementLine? selectedReceipt;

    /// <summary>
    /// F2: fills the balance still to collect into the selected receipt row
    /// (or a new Cash row when none is selected).
    /// </summary>
    [RelayCommand]
    private void FillRemaining()
    {
        if (!IsReceivable || ReceivableBalance <= BalanceTolerance)
            return;

        var remaining = ReceivableBalance;

        // Only a receipt row can take the balance; refund rows never do.
        var target = SelectedReceipt is { IsRefundLine: false }
            ? SelectedReceipt
            : null;

        if (target is null)
        {
            AddQuickPayment("CASH");
            target = SelectedReceipt is { IsRefundLine: false }
                ? SelectedReceipt
                : null;
        }

        if (target is null)
            return;

        target.Amount += remaining;
        Recalculate();
    }

    /// <summary>
    /// Total of the customer's advance (not RD) accounts that can still be used.
    /// </summary>
    public decimal AvailableAdvanceBalance =>
        AdvanceAccounts
            .Where(x => string.Equals(
                x.SettlementMode,
                "Advance Adj",
                StringComparison.OrdinalIgnoreCase))
            .Sum(x => x.BalanceAmount);

    /// <summary>
    /// Credit can be taken only for a balance the customer still owes.
    /// </summary>
    public bool CanUseCredit =>
        IsReceivable &&
        ReceivableBalance > BalanceTolerance;

    /// <summary>
    /// One plain sentence describing where the settlement stands.
    /// </summary>
    public string SettlementStatusText
    {
        get
        {
            if (ShowRefund)
            {
                if (RefundBalance > BalanceTolerance)
                    return $"₹{RefundBalance:N2} still to return to customer";

                if (RefundBalance < -BalanceTolerance)
                    return $"Refund exceeds by ₹{-RefundBalance:N2}";

                return "Refund fully allocated";
            }

            if (IsReceivable)
            {
                if (ReceivableBalance > BalanceTolerance)
                    return $"₹{ReceivableBalance:N2} still to collect";

                return "Settled in full";
            }

            return "Nothing to collect";
        }
    }

    [RelayCommand]
    private void AddQuickPayment(string? requestedMode)
    {
        if (!IsReceivable) return;
        var mode = ResolvePaymentMode(requestedMode);
        if (mode is null)
        {
            ValidationMessage = $"Payment mode '{requestedMode}' is not available in the payment modes master.";
            return;
        }

        if (IsCashMode(mode))
        {
            var existingCash = Receipts.FirstOrDefault(x => IsCashMode(x.PaymentMode));
            if (existingCash is not null)
            {
                SelectedReceipt = existingCash;
                ValidationMessage = "Cash payment is already listed. Please edit its amount instead of adding another Cash row.";
                return;
            }
        }

        // Require previous lines to be completed before adding another.
        if (!TryValidateLinesForAddition(Receipts, "receipt", out var incomplete))
        {
            ReceiptRequiringCompletion = incomplete;
            SelectedReceipt = incomplete;
            return;
        }

        var line = new InvoiceSettlementLine { PaymentMode = mode };
        Receipts.Add(line);
        SelectedReceipt = line;
        ReceiptRequiringCompletion = line;
        ValidationMessage = "Enter the payment amount" + (IsCashMode(mode) ? "." : " and transaction/reference number.");
    }

    private string? ResolvePaymentMode(string? requestedMode)
    {
        if (string.IsNullOrWhiteSpace(requestedMode)) return null;
        // Use actual master values; don't persist invented aliases.
        string[] aliases = requestedMode.Trim().ToUpperInvariant() switch
        {
            "CASH" => new[] { "Cash" },
            "UPI" => new[] { "UPI", "UPI QR", "GPAY", "GPay" },
            "CARD" => new[] { "Card", "Credit Card", "Debit Card" },
            "BANK" => new[] { "Bank Transfer", "Bank", "NEFT", "RTGS", "IMPS" },
            _ => new[] { requestedMode.Trim() }
        };
        return aliases.Select(a => PaymentModes.FirstOrDefault(m =>
                   string.Equals(m.Trim(), a, StringComparison.OrdinalIgnoreCase)))
                      .FirstOrDefault(m => m is not null);
    }

    private static bool IsCashMode(string? mode) =>
        string.Equals(mode?.Trim(), "Cash", StringComparison.OrdinalIgnoreCase);

    private static bool IsExternalPaymentMode(string? mode) =>
        !string.IsNullOrWhiteSpace(mode) && !IsCashMode(mode) && !IsAdjustmentMode(mode);

    private static string? PaymentReference(InvoiceSettlementLine line) =>
        !string.IsNullOrWhiteSpace(line.TransactionId)
            ? line.TransactionId.Trim()
            : line.OtherReference?.Trim();

    // Max length of the UTR/reference kept in VOUCHER.trans_desc (last 40 of 100 characters).
    private const int MaxPaymentReferenceLength = 40;

    private bool ValidateReceiptUniqueness()
    {
        if (Receipts.Count(x => IsCashMode(x.PaymentMode)) > 1)
        {
            ValidationMessage = "Only one Cash payment row is allowed.";
            return false;
        }

        foreach (var line in Receipts.Where(x => IsExternalPaymentMode(x.PaymentMode)))
        {
            var reference = PaymentReference(line);
            if (string.IsNullOrWhiteSpace(reference))
            {
                // Point the user at the row that needs the reference.
                ReceiptRequiringCompletion = line;
                ValidationMessage = $"Enter a transaction/UTR or reference number for {line.PaymentMode}.";
                return false;
            }
            // The voucher description keeps only the last MaxPaymentReferenceLength
            // characters for the UTR/reference; warn here instead of failing in the backend.
            if (reference.Length > MaxPaymentReferenceLength)
            {
                ValidationMessage = $"The transaction/UTR reference for {line.PaymentMode} is {reference.Length} characters. " +
                                    $"Please shorten it to {MaxPaymentReferenceLength} characters or less.";
                return false;
            }
            if (Receipts.Any(other => !ReferenceEquals(other, line) &&
                IsExternalPaymentMode(other.PaymentMode) &&
                string.Equals(PaymentReference(other), reference, StringComparison.OrdinalIgnoreCase)))
            {
                ValidationMessage = $"Reference '{reference}' is already used by another payment row.";
                return false;
            }
        }
        return true;
    }

    // =========================================================
    // REFUND COMMANDS
    // =========================================================

    [RelayCommand]
    private void AddRefund()
    {
        if (!TryValidateLinesForAddition(
                Refunds,
                "refund",
                out var incompleteLine))
        {
            RefundRequiringCompletion = incompleteLine;
            return;
        }

        RefundRequiringCompletion = null;

        var line =
            new InvoiceSettlementLine();

        Refunds.Add(line);

        Recalculate();
    }


    [ObservableProperty]
    private InvoiceSettlementLine? selectedRefund;

    private bool _syncingExcessRefund;

    // Set when the user removes a refund row, so the automatic line is not
    // put back while the excess is still there. Cleared when no excess is left.
    private bool _suppressAutoRefund;

    /// <summary>
    /// Keeps one automatic refund line equal to the excess received, in Cash.
    /// The user can change its mode or amount; editing it turns it into an
    /// ordinary refund line, which is then never resized automatically.
    /// </summary>
    private void SyncExcessRefund()
    {
        if (_syncingExcessRefund || IsRefund)
            return;

        _syncingExcessRefund = true;

        try
        {
            var due = ExcessReceived;

            if (due <= BalanceTolerance)
            {
                foreach (var auto in Refunds.Where(x => x.IsAutoRefund).ToList())
                {
                    Refunds.Remove(auto);
                }

                _suppressAutoRefund = false;
                return;
            }

            if (Refunds.Count == 0)
            {
                if (_suppressAutoRefund)
                    return;

                Refunds.Add(new InvoiceSettlementLine
                {
                    PaymentMode = PaymentModes.FirstOrDefault(IsCashMode) ?? "Cash",
                    Amount = due,
                    IsAutoRefund = true
                });

                return;
            }

            if (Refunds.Count == 1 &&
                Refunds[0].IsAutoRefund &&
                Refunds[0].Amount != due)
            {
                Refunds[0].Amount = due;
            }
        }
        finally
        {
            _syncingExcessRefund = false;
        }
    }

    [RelayCommand]
    private void RemoveRefund(
        InvoiceSettlementLine? refund)
    {
        if (refund is null)
            return;

        Refunds.Remove(refund);
        if (ReferenceEquals(SelectedRefund, refund)) SelectedRefund = null;
        RefundRequiringCompletion = null;

        Recalculate();
    }


    // =========================================================
    // CREDIT
    // =========================================================

    partial void OnUseCreditChanged(
        bool value)
    {
        if (!value)
        {
            CreditAmount = 0M;
        }
        else if (IsReceivable)
        {
            var remaining =
                ReceivableAmount
                - TotalSettlementApplied;

            CreditAmount =
                remaining > 0M
                    ? remaining
                    : 0M;
        }

        Recalculate();
    }


    partial void OnCreditAmountChanged(
        decimal value)
    {
        Recalculate();
    }


    // =========================================================
    // NET SETTLEMENT CHANGED
    // =========================================================

    partial void OnNetSettlementAmountChanged(
        decimal value)
    {
        /*
         * Settlement direction has changed.
         *
         * Receivable:
         *      Customer -> Shop
         *
         * Refund:
         *      Shop -> Customer
         */

        if (IsRefund)
        {
            Receipts.Clear();

            UseCredit = false;
            CreditAmount = 0M;
        }
        else
        {
            // Receipts beyond the amount payable are returned as refunds,
            // so they are kept. Refund lines stay only while there is an
            // excess to return.
            if (!IsReceivable)
            {
                UseCredit = false;
                CreditAmount = 0M;
            }

            if (ExcessReceived <= BalanceTolerance)
            {
                Refunds.Clear();
            }
        }

        Recalculate();
    }


    // =========================================================
    // COLLECTION EVENTS
    // =========================================================

    private void Receipts_CollectionChanged(
        object? sender,
        NotifyCollectionChangedEventArgs e)
    {
        UnsubscribeOldItems(e);
        SubscribeNewItems(e);
        RebuildPaymentLines();

        Recalculate();
    }


    private void Refunds_CollectionChanged(
        object? sender,
        NotifyCollectionChangedEventArgs e)
    {
        UnsubscribeOldItems(e);
        SubscribeNewItems(e);
        RebuildPaymentLines();

        Recalculate();
    }


    private void SubscribeNewItems(
        NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is null)
            return;

        foreach (InvoiceSettlementLine line
                 in e.NewItems)
        {
            ApplyAccountOptions(line);

            line.PropertyChanged +=
                SettlementLine_PropertyChanged;
        }
    }


    private void UnsubscribeOldItems(
        NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is null)
            return;

        foreach (InvoiceSettlementLine line
                 in e.OldItems)
        {
            line.PropertyChanged -=
                SettlementLine_PropertyChanged;
        }
    }


    private void SettlementLine_PropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (sender is InvoiceSettlementLine line &&
            e.PropertyName == nameof(InvoiceSettlementLine.PaymentMode))
        {
            ApplyAccountOptions(line);
        }

        // The user has taken over an automatic refund line.
        if (!_syncingExcessRefund &&
            sender is InvoiceSettlementLine edited &&
            edited.IsAutoRefund &&
            e.PropertyName is nameof(InvoiceSettlementLine.Amount)
                or nameof(InvoiceSettlementLine.PaymentMode))
        {
            edited.IsAutoRefund = false;
        }

        Recalculate();
    }


    // =========================================================
    // VALIDATION
    // =========================================================

    private bool AreSettlementLinesValid()
    {
        // -----------------------------------------------------
        // Discount
        // -----------------------------------------------------

        if (!IsDiscountValid)
            return false;


        // -----------------------------------------------------
        // Receipts
        // -----------------------------------------------------

        if (Receipts.Any(x => !IsSettlementLineComplete(x)))
        {
            return false;
        }


        // -----------------------------------------------------
        // Refunds
        // -----------------------------------------------------

        if (Refunds.Any(x => !IsSettlementLineComplete(x)))
        {
            return false;
        }


        // -----------------------------------------------------
        // Credit
        // -----------------------------------------------------

        if (CreditAmount < 0M)
            return false;

        if (AdvanceAccountProblem() is not null)
            return false;

        return ValidateReceiptUniqueness();
    }

    private bool TryValidateLinesForAddition(
        ObservableCollection<InvoiceSettlementLine> lines,
        string lineType,
        out InvoiceSettlementLine? incompleteLine)
    {
        incompleteLine = lines.FirstOrDefault(x => !IsSettlementLineComplete(x));

        if (incompleteLine is null)
            return true;

        ValidationMessage = incompleteLine.Amount <= 0M
            ? $"{char.ToUpperInvariant(lineType[0])}{lineType[1..]} amount must be greater than zero."
            : $"Please select a {lineType} mode.";

        return false;
    }

    private static bool IsSettlementLineComplete(
        InvoiceSettlementLine line)
    {
        return line.Amount > 0M &&
               !string.IsNullOrWhiteSpace(line.PaymentMode);
    }

    /// <summary>
    /// Adds one empty receipt row so the user can start typing at once.
    /// Only for a receivable settlement; the row is dropped on finalise if
    /// it is still empty.
    /// </summary>
    public void AddBlankReceiptLine()
    {
        if (!IsReceivable || Receipts.Count > 0)
            return;

        // The row starts in Cash, so typing the amount is enough.
        Receipts.Add(new InvoiceSettlementLine
        {
            PaymentMode = PaymentModes.FirstOrDefault(IsCashMode) ?? "Cash"
        });
    }

    private static bool IsBlankLine(InvoiceSettlementLine line) =>
        (string.IsNullOrWhiteSpace(line.PaymentMode) || IsCashMode(line.PaymentMode)) &&
        line.Amount == 0M &&
        string.IsNullOrWhiteSpace(line.TransactionId) &&
        string.IsNullOrWhiteSpace(line.OtherReference) &&
        line.AdvanceAccountGkey is null;

    public bool ValidateForFinalise()
    {
        // An untouched placeholder row is not a receipt.
        foreach (var blank in Receipts.Where(IsBlankLine).ToList())
        {
            Receipts.Remove(blank);
        }

        Recalculate();

        if (!TryValidateLinesForAddition(
                Receipts,
                "receipt",
                out var incompleteReceipt))
        {
            ReceiptRequiringCompletion = incompleteReceipt;
            return false;
        }

        ReceiptRequiringCompletion = null;
        if (!ValidateReceiptUniqueness()) return false;

        var advanceAccountProblem = AdvanceAccountProblem();
        if (advanceAccountProblem is not null)
        {
            ReceiptRequiringCompletion = Receipts.FirstOrDefault(x =>
                IsAdjustmentMode(x.PaymentMode) &&
                !IsUncheckedRdLine(x.PaymentMode) &&
                x.AdvanceAccountGkey is null);
            ValidationMessage = advanceAccountProblem;
            return false;
        }

        if (!TryValidateLinesForAddition(
                Refunds,
                "refund",
                out var incompleteRefund))
        {
            RefundRequiringCompletion = incompleteRefund;
            return false;
        }

        RefundRequiringCompletion = null;
        return CanFinalise;
    }


    private void ValidateSettlement()
    {
        ValidationMessage = null;


        // =====================================================
        // DISCOUNT VALIDATION
        // =====================================================

        if (DiscountAmount < 0M)
        {
            ValidationMessage =
                "Discount cannot be negative.";

            return;
        }


        if (InvoiceAmount > 0M &&
            DiscountAmount >
            InvoiceAmount)
        {
            ValidationMessage =
                "Discount cannot exceed the amount payable.";

            return;
        }


        // =====================================================
        // REFUND LINES (both directions)
        // =====================================================

        if (!ValidateRefundLines())
            return;

        // =====================================================
        // FULLY ADJUSTED
        // =====================================================
        //
        // Anything received here is excess and is returned through the
        // refund lines validated above.

        if (IsFullyAdjusted)
        {
            if (EffectiveCreditAmount >
                BalanceTolerance)
            {
                ValidationMessage =
                    "Credit is not required because the invoice is fully adjusted.";

                return;
            }

            ValidationMessage = null;
            return;
        }


        // =====================================================
        // CUSTOMER OWES SHOP
        // =====================================================

        if (IsReceivable)
        {
            if (Receipts.Any(
                    x => x.Amount <= 0M))
            {
                ValidationMessage =
                    "Receipt amount must be greater than zero.";

                return;
            }


            if (Receipts.Any(x =>
                    string.IsNullOrWhiteSpace(
                        x.PaymentMode)))
            {
                ValidationMessage =
                    "Please select a receipt mode.";

                return;
            }


            if (CreditAmount < 0M)
            {
                ValidationMessage =
                    "Credit amount cannot be negative.";

                return;
            }


            var advanceAccountProblem =
                AdvanceAccountProblem();

            if (advanceAccountProblem is not null)
            {
                ValidationMessage =
                    advanceAccountProblem;

                return;
            }


            // Excess over the amount payable is returned through refund
            // lines, which ValidateRefundLines has already checked.

            if (HasReceivableShortfall)
            {
                ValidationMessage =
                    $"Amount {ReceivableBalance:N2} is still receivable.";

                return;
            }


            ValidationMessage = null;
            return;
        }


        // =====================================================
        // SHOP OWES CUSTOMER
        // =====================================================

        // =====================================================
        // SHOP OWES CUSTOMER
        // =====================================================
        //
        // Refund lines were validated above. Receipts are not allowed
        // in this direction.

        if (IsRefund && Receipts.Count > 0)
        {
            ValidationMessage =
                "Receipts are not allowed when a refund is due to the customer.";

            return;
        }

        ValidationMessage = null;
    }

    /// <summary>
    /// Checks the refund lines against the amount that has to be returned
    /// (RefundPayable). Sets ValidationMessage and returns false on the
    /// first problem.
    /// </summary>
    private bool ValidateRefundLines()
    {
        if (Refunds.Any(x => x.Amount <= 0M))
        {
            ValidationMessage = "Refund amount must be greater than zero.";
            return false;
        }

        if (Refunds.Any(x => string.IsNullOrWhiteSpace(x.PaymentMode)))
        {
            ValidationMessage = "Please select a refund mode.";
            return false;
        }

        if (Refunds.Any(x => IsAdjustmentMode(x.PaymentMode)))
        {
            ValidationMessage =
                "A refund cannot be paid into an advance or RD account. Choose Cash or another payment mode.";
            return false;
        }

        if (!ShowRefund)
        {
            if (TotalRefunded > BalanceTolerance)
            {
                ValidationMessage =
                    "Refund is not required because no amount is received in excess.";
                return false;
            }

            return true;
        }

        if (EffectiveCreditAmount > BalanceTolerance)
        {
            ValidationMessage =
                "Credit cannot be used together with a refund. Remove the credit or reduce the receipt.";
            return false;
        }

        if (HasRefundExcess)
        {
            ValidationMessage =
                $"Refund exceeds the amount to return by ₹{Math.Abs(RefundBalance):N2}.";
            return false;
        }

        if (HasRefundShortfall)
        {
            ValidationMessage =
                $"₹{RefundBalance:N2} is still to be returned to the customer.";
            return false;
        }

        return true;
    }


    // =========================================================
    // RECALCULATION
    // =========================================================

    private void Recalculate()
    {
        SyncExcessRefund();

        // -----------------------------------------------------
        // Discount
        // -----------------------------------------------------

        OnPropertyChanged(
            nameof(AmountAfterDiscount));

        OnPropertyChanged(
            nameof(OldPurchaseAppliedToInvoice));

        OnPropertyChanged(
            nameof(IsDiscountValid));


        // -----------------------------------------------------
        // Settlement direction
        // -----------------------------------------------------

        OnPropertyChanged(
            nameof(IsReceivable));

        OnPropertyChanged(
            nameof(IsRefund));

        OnPropertyChanged(
            nameof(IsFullyAdjusted));


        // -----------------------------------------------------
        // Receivable
        // -----------------------------------------------------

        OnPropertyChanged(
            nameof(ReceivableAmount));

        OnPropertyChanged(
            nameof(SettlementAdvanceAdjustment));

        OnPropertyChanged(
            nameof(SettlementRdAdjustment));

        OnPropertyChanged(
            nameof(TotalAdjustments));

        OnPropertyChanged(
            nameof(TotalSettlementApplied));

        OnPropertyChanged(
            nameof(TotalReceived));

        OnPropertyChanged(
            nameof(EffectiveCreditAmount));

        OnPropertyChanged(
            nameof(ReceivableBalance));

        OnPropertyChanged(
            nameof(HasReceivableShortfall));

        OnPropertyChanged(
            nameof(HasReceiptExcess));


        // -----------------------------------------------------
        // Refund
        // -----------------------------------------------------

        OnPropertyChanged(
            nameof(RefundPayable));

        OnPropertyChanged(
            nameof(ExcessReceived));

        OnPropertyChanged(
            nameof(AvailableAdvanceBalance));

        OnPropertyChanged(
            nameof(CanUseCredit));

        OnPropertyChanged(
            nameof(SettlementStatusText));

        OnPropertyChanged(
            nameof(ShowRefund));

        OnPropertyChanged(
            nameof(TotalRefunded));

        OnPropertyChanged(
            nameof(RefundBalance));

        OnPropertyChanged(
            nameof(HasRefundShortfall));

        OnPropertyChanged(
            nameof(HasRefundExcess));


        // -----------------------------------------------------
        // Overall settlement
        // -----------------------------------------------------

        OnPropertyChanged(
            nameof(IsSettlementComplete));

        ValidateSettlement();
        if (IsReceivable) ValidateReceiptUniqueness();

        OnPropertyChanged(
            nameof(CanFinalise));
    }
}
