using DevExpress.Xpf.WindowsUI;
using InvEntry.ViewModels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace InvEntry.Views
{
    public partial class ReferenceMaintenanceView : NavigationPage
    {
        public ReferenceMaintenanceView()
        {
            InitializeComponent();
            Loaded += async (_, _) => await LoadAsync();
        }

        private ReferenceMaintenanceViewModel? ViewModel => DataContext as ReferenceMaintenanceViewModel;

        private async Task LoadAsync()
        {
            if (ViewModel is not null)
                await ViewModel.RefreshCommand.ExecuteAsync(null);
        }

        private void NewButton_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is not null)
                OpenEditor(ViewModel.CreateNewEditor());
        }

        private void EditButton_Click(object sender, RoutedEventArgs e) => EditSelected();

        private void Grid_MouseDoubleClick(object sender, MouseButtonEventArgs e) => EditSelected();

        private void EditSelected()
        {
            var editor = ViewModel?.CreateEditEditor();
            if (editor is null)
            {
                MessageBox.Show(Window.GetWindow(this), "Select a reference row to edit.", "Reference Data",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            OpenEditor(editor);
        }

        private async void OpenEditor(ReferenceEditViewModel editor)
        {
            var window = new ReferenceEditWindow(editor) { Owner = Window.GetWindow(this) };
            if (window.ShowDialog() == true)
                await LoadAsync();
        }
    }
}
