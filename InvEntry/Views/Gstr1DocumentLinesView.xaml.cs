using System.Windows.Controls;

namespace InvEntry.Views
{
    /// <summary>
    /// Popup showing the HSN / item lines of one GSTR-1 document.
    /// The Close button is provided by the dialog host.
    /// </summary>
    public partial class Gstr1DocumentLinesView : UserControl
    {
        public Gstr1DocumentLinesView()
        {
            InitializeComponent();
        }
    }
}
