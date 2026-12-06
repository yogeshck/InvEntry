using DevExpress.Xpf.Core;
using InvEntry.Reports;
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
        public static CopyChoice? Choose(Window? owner, string title = "Print Invoice Copy")
        {
            var window = new CopyChoiceWindow { Owner = owner, Title = title };

            return window.ShowDialog() == true
                ? window._choice
                : null;
        }

        /// <summary>The copies to print for the chosen option; null when cancelled.</summary>
        public static InvoiceCopy[]? ChooseCopies(Window? owner, string title)
        {
            var choice = Choose(owner, title);

            return choice switch
            {
                null => null,
                CopyChoice.Customer => new[] { InvoiceCopy.Customer },
                CopyChoice.Shop => new[] { InvoiceCopy.Shop },
                _ => new[] { InvoiceCopy.Customer, InvoiceCopy.Shop }
            };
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
