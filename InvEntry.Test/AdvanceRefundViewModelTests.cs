using DevExpress.Mvvm;
using InvEntry.Contracts.Advances;
using InvEntry.Models;
using InvEntry.Models.Settlements;
using InvEntry.Services;
using InvEntry.ViewModels;
using InvEntry.ViewModels.Invoices;

namespace InvEntry.Test;

[TestFixture]
public sealed class AdvanceRefundViewModelTests
{
    private const int CustomerGkey = 501;

    private FakeAdvanceAccounts _accounts = null!;
    private FakeMessages _messages = null!;
    private FakePrinter _printer = null!;
    private AdvanceRefundViewModel _viewModel = null!;

    [SetUp]
    public void SetUp()
    {
        _accounts = new FakeAdvanceAccounts();
        _messages = new FakeMessages();
        _printer = new FakePrinter();

        _viewModel = new AdvanceRefundViewModel(
            new FakeCustomers(),
            _accounts,
            new FakeReferences(),
            _messages,
            _printer);
    }

    [Test]
    public void Only_payment_modes_that_pay_money_are_offered()
    {
        Assert.That(_viewModel.RefundModes, Is.EqualTo(new[] { "Cash", "UPI" }));
    }

    [Test]
    public async Task Rd_accounts_are_not_offered_and_a_single_advance_is_selected_with_its_balance()
    {
        await _viewModel.LoadForCustomerAsync(CustomerGkey, "CUSTOMER", "9999999999");

        Assert.That(_viewModel.Accounts.Select(x => x.AdvanceAccountGkey), Is.EqualTo(new[] { 7 }));
        Assert.That(_viewModel.SelectedAccount?.AdvanceAccountGkey, Is.EqualTo(7));
        Assert.That(_viewModel.Amount, Is.EqualTo(1000M));
    }

    [Test]
    public async Task Amount_above_the_balance_is_not_sent()
    {
        await _viewModel.LoadForCustomerAsync(CustomerGkey, "CUSTOMER", "9999999999");
        _viewModel.Amount = 1000.01M;

        await _viewModel.SaveCommand.ExecuteAsync(null);

        Assert.That(_accounts.Requests, Is.Empty);
        Assert.That(_messages.Last, Does.Contain("Only Rs."));
    }

    [Test]
    public async Task Declining_the_confirmation_sends_nothing()
    {
        await _viewModel.LoadForCustomerAsync(CustomerGkey, "CUSTOMER", "9999999999");
        _messages.Answer = MessageResult.No;

        await _viewModel.SaveCommand.ExecuteAsync(null);

        Assert.That(_accounts.Requests, Is.Empty);
    }

    [Test]
    public async Task Saving_sends_the_refund_and_clears_the_screen()
    {
        var completed = false;
        _viewModel.RefundCompleted += (_, _) => completed = true;
        await _viewModel.LoadForCustomerAsync(CustomerGkey, "CUSTOMER", "9999999999");

        await _viewModel.SaveCommand.ExecuteAsync(null);

        var request = _accounts.Requests.Single();
        Assert.That(request.CustomerGkey, Is.EqualTo(CustomerGkey));
        Assert.That(request.AdvanceAccountGkey, Is.EqualTo(7));
        Assert.That(request.Amount, Is.EqualTo(1000M));
        Assert.That(request.Mode, Is.EqualTo("Cash"));
        Assert.That(_printer.Printed, Is.EqualTo(new[] { 55 }));
        Assert.That(completed, Is.True);
        Assert.That(_viewModel.SelectedAccount, Is.Null);
        Assert.That(_viewModel.RefundProblem(), Is.Not.Null);
    }

    [Test]
    public async Task Retrying_a_failed_save_reuses_the_request_id()
    {
        await _viewModel.LoadForCustomerAsync(CustomerGkey, "CUSTOMER", "9999999999");
        _accounts.FailNext = true;

        await _viewModel.SaveCommand.ExecuteAsync(null);
        await _viewModel.SaveCommand.ExecuteAsync(null);

        Assert.That(_accounts.Requests, Has.Count.EqualTo(2));
        Assert.That(_accounts.Requests[1].ClientRequestId, Is.EqualTo(_accounts.Requests[0].ClientRequestId));
    }

    [Test]
    public void Settlement_reports_only_advance_accounts_it_used()
    {
        var settlement = new InvoiceSettlementViewModel { NetSettlementAmount = 20000M };

        settlement.LoadAdvanceAccounts(new[]
        {
            new AdvanceAccountOption
            {
                AdvanceAccountGkey = 7, AccountNbr = "ADV-000007", AccountType = "OPEN",
                SettlementMode = "Advance Adj", BalanceAmount = 21000M
            },
            new AdvanceAccountOption
            {
                AdvanceAccountGkey = 9, AccountNbr = "RD-000009", AccountType = "SCHEME",
                SettlementMode = "RD Adj", BalanceAmount = 6000M
            }
        });

        settlement.Receipts.Add(new InvoiceSettlementLine
        {
            PaymentMode = "Advance Adj", Amount = 15000M, AdvanceAccountGkey = 7
        });
        settlement.Receipts.Add(new InvoiceSettlementLine
        {
            PaymentMode = "RD Adj", Amount = 4000M, AdvanceAccountGkey = 9
        });
        settlement.Receipts.Add(new InvoiceSettlementLine
        {
            PaymentMode = "Cash", Amount = 1000M
        });

        Assert.That(settlement.UsedAdvanceAccountGkeys, Is.EqualTo(new[] { 7 }));
    }

    private sealed class FakeAdvanceAccounts : IAdvanceAccountService
    {
        public List<AdvanceRefundRequest> Requests { get; } = new();

        public bool FailNext { get; set; }

        public Task<AdvanceRefundResponse> CreateRefund(AdvanceRefundRequest request)
        {
            Requests.Add(request);

            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("Network down");
            }

            return Task.FromResult(new AdvanceRefundResponse
            {
                VoucherGkey = 55,
                VoucherNbr = "ARF-0001",
                AccountNbr = "ADV-000007",
                Amount = request.Amount
            });
        }

        public Task<IReadOnlyList<AdvanceAccountSummary>> GetAvailableAccounts(int customerGkey) =>
            Task.FromResult<IReadOnlyList<AdvanceAccountSummary>>(new[]
            {
                new AdvanceAccountSummary
                {
                    AdvanceAccountGkey = 7, AccountNbr = "ADV-000007", AccountType = "OPEN",
                    SettlementMode = "Advance Adj", BalanceAmount = 1000M
                },
                new AdvanceAccountSummary
                {
                    AdvanceAccountGkey = 9, AccountNbr = "RD-000009", AccountType = "SCHEME",
                    SettlementMode = "RD Adj", BalanceAmount = 6000M
                }
            });

        public Task<AdvanceReceiptResponse> CreateReceipt(AdvanceReceiptRequest request) =>
            throw new NotSupportedException();

        public Task<AdvanceReceiptPrintDto> GetReceiptPrint(int voucherGkey) =>
            throw new NotSupportedException();
    }

    private sealed class FakeCustomers : ICustomerService
    {
        public Task<Customer> GetCustomer(string mobileNbr) => throw new NotSupportedException();

        public Task<List<Customer>> GetCustomers(List<string> mobileNumbers) => throw new NotSupportedException();

        public Task<Customer?> GetCustomerByGkey(int customerGkey) => throw new NotSupportedException();

        public Task<Customer> CreateCustomer(Customer customer) => throw new NotSupportedException();

        public Task UpdateCustomer(Customer customer) => throw new NotSupportedException();
    }

    private sealed class FakeReferences : IMtblReferencesService
    {
        public Task<IEnumerable<MtblReference>> GetAllReferences() =>
            Task.FromResult<IEnumerable<MtblReference>>(Array.Empty<MtblReference>());

        public Task<IEnumerable<MtblReference>> GetReferenceList(string refName) =>
            Task.FromResult<IEnumerable<MtblReference>>(new[]
            {
                new MtblReference { RefValue = "Cash" },
                new MtblReference { RefValue = "UPI" },
                new MtblReference { RefValue = "Advance Adj" },
                new MtblReference { RefValue = "rd adj" },
                new MtblReference { RefValue = "Credit" }
            });

        public Task<MtblReference> GetReference(string refName, string refCode) => throw new NotSupportedException();

        public Task<MtblReference> GetReferenceByCode(string refName, string refCode) => throw new NotSupportedException();

        public Task<List<string>> GetReferenceByValueList(string refName, string refValue) => throw new NotSupportedException();

        public Task<MtblReference> CreatReference(MtblReference mtblReference) => throw new NotSupportedException();

        public Task UpdateReference(MtblReference mtblReference) => throw new NotSupportedException();
    }

    private sealed class FakeMessages : IMessageBoxService
    {
        public MessageResult Answer { get; set; } = MessageResult.Yes;

        public string? Last { get; private set; }

        public MessageResult Show(
            string messageBoxText,
            string caption,
            MessageButton button,
            MessageIcon icon,
            MessageResult defaultResult)
        {
            Last = messageBoxText;
            return Answer;
        }
    }

    private sealed class FakePrinter : IAdvanceReceiptPrinter
    {
        public List<int> Printed { get; } = new();

        public bool Handles(string? transType, string? voucherType) => false;

        public Task PreviewAsync(int voucherGkey, bool isReprint)
        {
            Printed.Add(voucherGkey);
            return Task.CompletedTask;
        }
    }
}
