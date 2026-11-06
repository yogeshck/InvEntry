using DevExpress.Xpf.Core;
using InvEntry.ViewModels;

namespace InvEntry.Views;

/// <summary>The refund screen as a dialog, offered right after settling an invoice.</summary>
public partial class AdvanceRefundWindow : ThemedWindow
{
    public AdvanceRefundWindow(AdvanceRefundViewModel viewModel)
    {
        InitializeComponent();

        DataContext = viewModel;
        viewModel.RefundCompleted += (_, _) => Close();
    }
}
