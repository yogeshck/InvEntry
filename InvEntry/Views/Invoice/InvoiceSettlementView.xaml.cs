using DevExpress.Xpf.Core;
using InvEntry.ViewModels.Invoices;
using System.Windows;

namespace InvEntry.Views.Invoice
{
    /// <summary>
    /// Interaction logic for InvoiceSettlementView.xaml
    /// </summary>
    public partial class InvoiceSettlementView : ThemedWindow
    {
        public InvoiceSettlementView()
        {
            InitializeComponent();
        }

        public InvoiceSettlementView(
        InvoiceSettlementViewModel viewModel)
        : this()
        {
            DataContext = viewModel;
        }

        private void ConfirmSettlement_Click(
        object sender,
        RoutedEventArgs e)
        {
            if (DataContext is not InvoiceSettlementViewModel vm)
                return;

            if (!ReceiptTableView.CommitEditing())
                return;

            if (!vm.ValidateForFinalise())
            {
                FocusIncompleteLine(vm);
                return;
            }

            DialogResult = true;
        }

        private void AddPayment_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (DataContext is not InvoiceSettlementViewModel vm ||
                !ReceiptTableView.CommitEditing())
            {
                return;
            }

            vm.AddReceiptCommand.Execute(null);

            if (vm.ReceiptRequiringCompletion is not null)
            {
                ReceiptGrid.CurrentItem = vm.ReceiptRequiringCompletion;
                ReceiptGrid.Focus();
            }
        }

        // Refund rows live in the same payment grid as receipts.
        private void AddRefund_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (DataContext is not InvoiceSettlementViewModel vm ||
                !ReceiptTableView.CommitEditing())
            {
                return;
            }

            vm.AddRefundCommand.Execute(null);

            if (vm.RefundRequiringCompletion is not null)
            {
                ReceiptGrid.CurrentItem = vm.RefundRequiringCompletion;
                ReceiptGrid.Focus();
            }
        }

        private void FocusIncompleteLine(
            InvoiceSettlementViewModel vm)
        {
            var line = vm.ReceiptRequiringCompletion ?? vm.RefundRequiringCompletion;

            if (line is not null)
            {
                ReceiptGrid.CurrentItem = line;
                ReceiptGrid.Focus();
            }
        }
    }
}
