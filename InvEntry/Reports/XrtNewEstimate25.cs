using DevExpress.XtraReports.UI;
using InvEntry.Utils;
using System;
using System.Collections;
using System.ComponentModel;
using System.Drawing;

namespace InvEntry.Reports
{
    public partial class XrtNewEstimate25 : DevExpress.XtraReports.UI.XtraReport
    {
        private string NumberToWordsFormat = "{0} ONLY";

        public XrtNewEstimate25()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Marks the estimate as the customer or shop copy (heading in the top-right corner)
        /// and hides the Old Exchange table on the customer copy. Call before CreateDocument.
        /// </summary>
        public void ApplyCopy(InvoiceCopy copy, bool isReprint = false)
        {
            var isShop = copy == InvoiceCopy.Shop;

            var text = isReprint
                ? (isShop ? "DUPLICATE SHOP COPY" : "DUPLICATE CUSTOMER COPY")
                : (isShop ? "SHOP COPY" : "ORIGINAL CUSTOMER COPY");

            const float labelWidth = 260F;

            var label = new DevExpress.XtraReports.UI.XRLabel
            {
                Text = text,
                Font = new DevExpress.Drawing.DXFont("Segoe UI", 11F, DevExpress.Drawing.DXFontStyle.Bold),
                TextAlignment = DevExpress.XtraPrinting.TextAlignment.MiddleRight,
                LocationF = new PointF(PageWidth - Margins.Left - Margins.Right - labelWidth, 0F),
                SizeF = new SizeF(labelWidth, 22F),
                ForeColor = Color.Black,
                Borders = DevExpress.XtraPrinting.BorderSide.None
            };

            TopMargin.HeightF = Math.Max(TopMargin.HeightF, 26F);
            TopMargin.Controls.Add(label);

            // Old Exchange table: shop copy only. Clearing its bindings stops the
            // BeforePrint Visible rule from showing it again on the customer copy.
            if (!isShop)
            {
                oldExTable.ExpressionBindings.Clear();
                oldExTable.Visible = false;
            }
        }

        private void CalculatedField1_GetValue(object sender, DevExpress.XtraReports.UI.GetValueEventArgs e)
        {
            var words = NumberToWords.Convert(invGrandTotal.Value);

            if (!string.IsNullOrEmpty(words))
                e.Value = string.Format(NumberToWordsFormat, words);
            else
                e.Value = "NIL";
        }

    }
}
