using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DevExpress.Mvvm;
using InvEntry.Contracts.Advances;
using InvEntry.Helpers;
using InvEntry.Models.Settlements;
using InvEntry.Services;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace InvEntry.ViewModels;

/// <summary>
/// Pays unused advance money back to a customer. The server writes the payment
/// voucher, the advance ledger row and the new balance together. RD (scheme)
/// accounts are not offered here.
/// </summary>
public partial class AdvanceRefundViewModel : ObservableObject
{
    private const string AdvanceAdjMode = "Advance Adj";
    private const string CashMode = "Cash";

    private static readonly string[] NonPayingModes = { AdvanceAdjMode, "RD Adj", "Credit", "Discount" };

    private readonly ICustomerService _customerService;
    private readonly IAdvanceAccountService _advanceAccountService;
    private readonly IMtblReferencesService _mtblReferencesService;
    private readonly IMessageBoxService _messageBoxService;
    private readonly IAdvanceReceiptPrinter _receiptPrinter;

    private int? _customerGkey;

    // Kept after a failed save: retrying the same refund cannot pay it twice.
    private AdvanceRefundRequest? _pendingRefund;

    [ObservableProperty]
    private string? _customerPhoneNumber;

    [ObservableProperty]
    private string? _customerName;

    [ObservableProperty]
    private AdvanceAccountOption? _selectedAccount;

    [ObservableProperty]
    private decimal _amount;

    [ObservableProperty]
    private string _mode = CashMode;

    [ObservableProperty]
    private string? _notes;

    public ObservableCollection<AdvanceAccountOption> Accounts { get; } = new();

    public ObservableCollection<string> RefundModes { get; } = new() { CashMode };

    /// <summary>Raised after a refund is saved and any print preview has closed.</summary>
    public event EventHandler? RefundCompleted;

    public AdvanceRefundViewModel(
        ICustomerService customerService,
        IAdvanceAccountService advanceAccountService,
        IMtblReferencesService mtblReferencesService,
        IMessageBoxService messageBoxService,
        IAdvanceReceiptPrinter receiptPrinter)
    {
        _customerService = customerService;
        _advanceAccountService = advanceAccountService;
        _mtblReferencesService = mtblReferencesService;
        _messageBoxService = messageBoxService;
        _receiptPrinter = receiptPrinter;

        _ = LoadRefundModesAsync();
    }

    partial void OnSelectedAccountChanged(AdvanceAccountOption? value)
    {
        Amount = value?.BalanceAmount ?? 0M;
    }

    private async Task LoadRefundModesAsync()
    {
        try
        {
            var references = await _mtblReferencesService.GetReferenceList("PAYMENT_MODE");

            foreach (var mode in references?.Select(x => x.RefValue) ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(mode) ||
                    NonPayingModes.Contains(mode.Trim(), StringComparer.OrdinalIgnoreCase) ||
                    RefundModes.Contains(mode.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                RefundModes.Add(mode.Trim());
            }
        }
        catch (Exception ex)
        {
            // Cash stays available when the list cannot be loaded.
            Serilog.Log.Error(ex, "Payment modes could not be loaded for advance refund");
        }
    }

    /// <summary>Opens the screen for a known customer, e.g. right after settling an invoice.</summary>
    public async Task LoadForCustomerAsync(
        int customerGkey,
        string? customerName,
        string? mobile,
        int? accountGkeyToSelect = null)
    {
        _customerGkey = customerGkey;
        CustomerName = customerName;
        CustomerPhoneNumber = mobile;

        await LoadAccountsAsync(accountGkeyToSelect);
    }

    [RelayCommand]
    private async Task FetchCustomer()
    {
        var mobile = CustomerPhoneNumber?.Trim();

        if (string.IsNullOrEmpty(mobile) || mobile.Length < 10)
            return;

        try
        {
            var customer = await _customerService.GetCustomer(mobile);

            if (customer is null)
            {
                ClearCustomer();
                _messageBoxService.ShowMessage(
                    "No customer details found.", "Advance Refund", MessageButton.OK, MessageIcon.Exclamation);
                return;
            }

            _customerGkey = customer.GKey;
            CustomerName = customer.CustomerName;

            await LoadAccountsAsync();

            if (Accounts.Count == 0)
            {
                _messageBoxService.ShowMessage(
                    "This customer has no advance balance to refund.",
                    "Advance Refund", MessageButton.OK, MessageIcon.Information);
            }
        }
        catch (Exception ex)
        {
            ClearCustomer();
            _messageBoxService.ShowMessage(
                "The customer's advance balances could not be loaded." +
                Environment.NewLine + ApiErrorMessage.From(ex),
                "Advance Refund", MessageButton.OK, MessageIcon.Error);
        }
    }

    private async Task LoadAccountsAsync(int? accountGkeyToSelect = null)
    {
        var accounts = await _advanceAccountService.GetAvailableAccounts(_customerGkey!.Value)
                       ?? Array.Empty<AdvanceAccountSummary>();

        Accounts.Clear();

        foreach (var account in accounts.Where(x => string.Equals(
                     x.SettlementMode, AdvanceAdjMode, StringComparison.OrdinalIgnoreCase)))
        {
            Accounts.Add(new AdvanceAccountOption
            {
                AdvanceAccountGkey = account.AdvanceAccountGkey,
                AccountNbr = account.AccountNbr,
                AccountType = account.AccountType,
                SettlementMode = account.SettlementMode,
                BalanceAmount = account.BalanceAmount,
                MaturityDate = account.MaturityDate,
                CustomerOrderNbr = account.CustomerOrderNbr
            });
        }

        SelectedAccount =
            Accounts.FirstOrDefault(x => x.AdvanceAccountGkey == accountGkeyToSelect)
            ?? (Accounts.Count == 1 ? Accounts[0] : null);
    }

    /// <summary>First problem with the entered refund, or null when it can be saved.</summary>
    public string? RefundProblem()
    {
        if (_customerGkey is null)
            return "Enter the customer's mobile number.";

        if (SelectedAccount is null)
            return "Select the advance account to refund from.";

        if (Amount <= 0M)
            return "Enter the amount to refund.";

        if (decimal.Round(Amount, 2) != Amount)
            return "Refund amount cannot have more than two decimals.";

        if (Amount > SelectedAccount.BalanceAmount)
            return $"Only Rs. {SelectedAccount.BalanceAmount:N2} is available in {SelectedAccount.AccountNbr}.";

        if (string.IsNullOrWhiteSpace(Mode))
            return "Select the refund mode.";

        return null;
    }

    [RelayCommand]
    private async Task Save()
    {
        var problem = RefundProblem();

        if (problem is not null)
        {
            _messageBoxService.ShowMessage(problem, "Advance Refund", MessageButton.OK, MessageIcon.Exclamation);
            return;
        }

        var account = SelectedAccount!;

        var confirmed = _messageBoxService.ShowMessage(
            $"Pay Rs. {Amount:N2} by {Mode} to {CustomerName} from {account.AccountNbr}?",
            "Advance Refund", MessageButton.YesNo, MessageIcon.Question, MessageResult.No);

        if (confirmed != MessageResult.Yes)
            return;

        // Same refund retried -> same ClientRequestId; anything changed -> new refund.
        if (_pendingRefund is null ||
            _pendingRefund.CustomerGkey != _customerGkey ||
            _pendingRefund.AdvanceAccountGkey != account.AdvanceAccountGkey ||
            _pendingRefund.Amount != Amount)
        {
            _pendingRefund = new AdvanceRefundRequest
            {
                ClientRequestId = Guid.NewGuid(),
                CustomerGkey = _customerGkey!.Value,
                AdvanceAccountGkey = account.AdvanceAccountGkey,
                Amount = Amount
            };
        }

        _pendingRefund.Mode = Mode;
        _pendingRefund.TransDesc = Notes;

        AdvanceRefundResponse result;

        try
        {
            result = await _advanceAccountService.CreateRefund(_pendingRefund);
        }
        catch (Exception ex)
        {
            _messageBoxService.ShowMessage(
                "The refund could not be saved. Saving again will not record it twice." +
                Environment.NewLine + ApiErrorMessage.From(ex),
                "Error", MessageButton.OK, MessageIcon.Error);
            return;
        }

        _pendingRefund = null;

        var print = _messageBoxService.ShowMessage(
            $"Voucher {result.VoucherNbr} created. Balance in {result.AccountNbr}: Rs. {result.BalanceAmount:N2}" +
            $"{Environment.NewLine}{Environment.NewLine}Print the voucher for the customer to sign?",
            "Refund Saved", MessageButton.YesNo, MessageIcon.Question, MessageResult.Yes);

        if (print == MessageResult.Yes)
            await _receiptPrinter.PreviewAsync(result.VoucherGkey, isReprint: result.IsReplay);

        Reset();

        RefundCompleted?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Reset()
    {
        _pendingRefund = null;
        CustomerPhoneNumber = null;
        Mode = CashMode;
        Notes = null;
        ClearCustomer();
    }

    private void ClearCustomer()
    {
        _customerGkey = null;
        CustomerName = null;
        Accounts.Clear();
        SelectedAccount = null;
    }
}
