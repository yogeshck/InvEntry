using DevExpress.XtraReports.UI;
using InvEntry.Utils;
using System;
using System.Collections;
using System.ComponentModel;
using System.Drawing;

namespace InvEntry.Reports
{
    /// <summary>Which copy of a finalised invoice is printed.</summary>
    public enum InvoiceCopy
    {
        /// <summary>Given to the customer; the Old Exchange rows are hidden.</summary>
        Customer,

        /// <summary>Kept by the shop; the Old Exchange rows are printed.</summary>
        Shop
    }

    public partial class InvPrint25 : DevExpress.XtraReports.UI.XtraReport
    {
        private string NumberToWordsFormat = "{0} ONLY";

        public InvPrint25()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Marks the report as the customer or shop copy (bold label at the top)
        /// and sets the old gold weight shown for that copy.
        /// Call before CreateDocument.
        /// </summary>
        public void ApplyCopy(InvoiceCopy copy, bool isReprint = false)
        {
            var isShop = copy == InvoiceCopy.Shop;

            var text = isReprint
                ? (isShop ? "DUPLICATE SHOP COPY" : "DUPLICATE CUSTOMER COPY")
                : (isShop ? "SHOP COPY" : "ORIGINAL CUSTOMER COPY");

            const float labelWidth = 260F;

            // Top-right corner of the page, inside the top margin.
            var label = new DevExpress.XtraReports.UI.XRLabel
            {
                Text = text,
                Font = new DevExpress.Drawing.DXFont("Segoe UI", 11F, DevExpress.Drawing.DXFontStyle.Bold),
                TextAlignment = DevExpress.XtraPrinting.TextAlignment.MiddleRight,
                LocationF = new System.Drawing.PointF(PageWidth - Margins.Left - Margins.Right - labelWidth, 0F),
                SizeF = new System.Drawing.SizeF(labelWidth, 22F),
                ForeColor = System.Drawing.Color.Black,
                Borders = DevExpress.XtraPrinting.BorderSide.None
            };

            TopMargin.HeightF = Math.Max(TopMargin.HeightF, 26F);
            TopMargin.Controls.Add(label);

            // Old Exchange table (old gold / old silver): printed on the shop copy
            // only, for the shop's records. Clearing its bindings stops the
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
