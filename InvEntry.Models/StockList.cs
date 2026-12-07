using System;
using System.Collections.Generic;

namespace InvEntry.Models
{
    public class StockListRequest
    {
        public DateTime Date { get; set; }

        // "Yesterday" or "Current"
        public string Mode { get; set; } = "Current";
    }

    public class StockListRow
    {
        public string Metal { get; set; } = string.Empty;

        public string ProductCategory { get; set; } = string.Empty;

        public decimal OpeningNet { get; set; }

        public decimal StockInNet { get; set; }

        public decimal GrnNet { get; set; }

        public decimal StockOutNet { get; set; }

        public decimal EstimateNet { get; set; }

        public decimal AdjustmentNet { get; set; }

        public decimal TransferNet { get; set; }

        public decimal ClosingNet { get; set; }

        public int OpeningQty { get; set; }

        public int ClosingQty { get; set; }
    }

    public class StockListResponse
    {
        public DateTime Date { get; set; }

        public string Mode { get; set; } = string.Empty;

        public bool IsBlocked { get; set; }

        public string? Message { get; set; }

        public List<StockListRow> Rows { get; set; } = new();

        public decimal TotalClosingNet { get; set; }

        public int TotalClosingQty { get; set; }
    }
}
