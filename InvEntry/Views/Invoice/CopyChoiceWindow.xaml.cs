using DevExpress.Xpf.Core;
using System.Windows;

namespace InvEntry.Views.Invoice
{
    /// <summary>Which copies to print when reprinting a finalised invoice.</summary>
    public enum CopyChoice
    {
        Customer,
        Shop,
        Both
    }

    public partial class CopyChoiceWindow : ThemedWindow
    {
        private CopyChoice _choice;

        public CopyChoiceWindow()
        {
            InitializeComponent();
        }

        /// <summary>Shows the dialog; returns null when cancelled.</summary>
        public static CopyChoice? Choose(Window? owner)
        {
            var window = new CopyChoiceWindow { Owner = owner };

            return window.ShowDialog() == true
                ? window._choice
                : null;
        }

        private void Customer_Click(object sender, RoutedEventArgs e) => Pick(CopyChoice.Customer);

        private void Shop_Click(object sender, RoutedEventArgs e) => Pick(CopyChoice.Shop);

        private void Both_Click(object sender, RoutedEventArgs e) => Pick(CopyChoice.Both);

        private void Pick(CopyChoice choice)
        {
            _choice = choice;
            DialogResult = true;
        }
    }
}
