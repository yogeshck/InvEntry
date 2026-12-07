using InvEntry.ViewModels;
using System.Windows;

namespace InvEntry.Views
{
    public partial class TransactionPurgeWindow : Window
    {
        public TransactionPurgeWindow(TransactionPurgeViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
        }
    }
}
