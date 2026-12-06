using InvEntry.ViewModels;
using System.Windows;

namespace InvEntry.Views
{
    public partial class ReferenceEditWindow : Window
    {
        public ReferenceEditWindow(ReferenceEditViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
            viewModel.SaveCompleted += (_, _) =>
            {
                DialogResult = true;
                Close();
            };
        }
    }
}
