using DataAccess.Models;
using Microsoft.EntityFrameworkCore;

namespace DataAccess.Services.StockList;

// Builds the stock list from DAILY_STOCK_SUMMARY (closing entered by user),
// ESTIMATE, GRN summary, STOCK_ADJUSTMENT and STOCK_TRANSFER tables.
// Net weight is used throughout; ProductStock (tag level) is not used.
public sealed class DailyStockListService : IDailyStockListService
{
    private const string DefaultMetal = "GOLD";

    // Transfer types that bring stock INTO the shop; every other transfer type is treated as OUT.
    private static readonly string[] TransferInTypes = { "WorkshopReceipt", "BranchTransferIn" };

    private readonly MijmsContext _db;

    public DailyStockListService(MijmsContext db)
    {
        _db = db;
    }

    public async Task<StockListResponse> GetAsync(StockListRequest request, CancellationToken ct = default)
    {
        var day = request.Date.Date;
        var previous = day.AddDays(-1);
        var isYesterdayMode = string.Equals(request.Mode, "Yesterday", StringComparison.OrdinalIgnoreCase);

        var response = new StockListResponse
        {
            Date = day,
            Mode = isYesterdayMode ? "Yesterday" : "Current"
        };

        var previousRows = await _db.DailyStockSummaries
            .Where(x => x.TransactionDate.HasValue && x.TransactionDate.Value.Date == previous)
            .ToListAsync(ct);

        if (previousRows.Count == 0)
        {
            response.IsBlocked = true;
            response.Message = $"No closing stock entered for {previous:dd-MMM-yyyy}. Enter the day's stock first.";
            return response;
        }

        if (isYesterdayMode)
        {
            response.Rows = previousRows
                .Select(x => new StockListRow
                {
                    Metal = x.Metal ?? DefaultMetal,
                    ProductCategory = x.ProductCategory ?? string.Empty,
                    OpeningNet = x.OpeningStockNetWeight ?? 0,
                    StockInNet = x.StockInNetWeight ?? 0,
                    StockOutNet = x.StockOutNetWeight ?? 0,
                    ClosingNet = x.ClosingStockNetWeight ?? 0,
                    OpeningQty = x.OpeningStockQty ?? 0,
                    ClosingQty = x.ClosingStockQty ?? 0
                })
                .OrderBy(x => x.Metal).ThenBy(x => x.ProductCategory)
                .ToList();
        }
        else
        {
            var todayRows = await _db.DailyStockSummaries
                .Where(x => x.TransactionDate.HasValue && x.TransactionDate.Value.Date == day)
                .ToListAsync(ct);

            if (todayRows.Count == 0)
            {
                response.IsBlocked = true;
                response.Message = $"No stock entered for {day:dd-MMM-yyyy}. Enter the day's stock first.";
                return response;
            }

            var rows = await BuildCurrentStockAsync(day, previousRows, todayRows, ct);

            // Opening today must equal yesterday's closing for every category.
            var openingMismatch = todayRows
                .Where(t => {
                    var y = previousRows.FirstOrDefault(p => p.ProductCategory == t.ProductCategory);
                    return y is null || (t.OpeningStockNetWeight ?? 0) != (y.ClosingStockNetWeight ?? 0);
                })
                .Select(t => t.ProductCategory)
                .ToList();

            if (openingMismatch.Count > 0)
            {
                response.IsBlocked = true;
                response.Message = "Opening stock does not match yesterday's closing for: " +
                                   string.Join(", ", openingMismatch) + ".";
                return response;
            }

            response.Rows = rows;
        }

        response.TotalClosingNet = response.Rows.Sum(r => r.ClosingNet);
        response.TotalClosingQty = response.Rows.Sum(r => r.ClosingQty);
        return response;
    }

    private async Task<List<StockListRow>> BuildCurrentStockAsync(
        DateTime day,
        List<DailyStockSummary> previousRows,
        List<DailyStockSummary> todayRows,
        CancellationToken ct)
    {
        var estimates = await _db.EstimateLines
            .Join(_db.EstimateHeaders,
                  l => l.EstimateHdrGkey,
                  h => (int?)h.Gkey,
                  (l, h) => new { l, h })
            .Where(x => x.h.EstDate.HasValue && x.h.EstDate.Value.Date == day)
            .GroupBy(x => x.l.ProdCategory)
            .Select(g => new { Category = g.Key, Net = g.Sum(x => x.l.ProdNetWeight ?? 0), Qty = g.Sum(x => x.l.ProdQty) })
            .ToListAsync(ct);

        var adjustments = await _db.StockAdjustmentLines
            .Join(_db.StockAdjustmentHeaders,
                  l => l.AdjustmentHdrGkey,
                  h => h.Gkey,
                  (l, h) => new { l, h })
            .Where(x => x.h.Status == "POSTED" && x.h.AdjustmentDate.Date == day)
            .Select(x => new { x.l.ProductCategory, x.l.Direction, x.l.NetWeight, x.l.Qty })
            .ToListAsync(ct);

        var transfers = await _db.StockTransferLines
            .Join(_db.StockTransferHeaders,
                  l => l.TransferHdrGkey,
                  h => h.Gkey,
                  (l, h) => new { l, h })
            .Where(x => x.h.TransferDate.Date == day)
            .Select(x => new { Category = x.l.ProductCategory, x.h.TransferType, x.l.NetWeight, x.l.Qty })
            .ToListAsync(ct);

        var grns = await _db.GrnLineSummaries
            .Join(_db.GrnHeaders,
                  l => l.GrnHdrGkey,
                  h => (int?)h.Gkey,
                  (l, h) => new { l, h })
            .Where(x => x.h.GrnDate.HasValue && x.h.GrnDate.Value.Date == day)
            .GroupBy(x => x.l.ProductCategory)
            .Select(g => new { Category = g.Key, Net = g.Sum(x => x.l.NetWeight ?? 0), Qty = g.Sum(x => x.l.SuppliedQty ?? 0) })
            .ToListAsync(ct);

        var categories = previousRows
            .Select(p => (Metal: p.Metal ?? DefaultMetal, Category: p.ProductCategory ?? string.Empty))
            .Union(todayRows.Select(t => (Metal: t.Metal ?? DefaultMetal, Category: t.ProductCategory ?? string.Empty)))
            .Union(estimates.Select(e => (Metal: DefaultMetal, Category: e.Category ?? string.Empty)))
            .Union(adjustments.Select(a => (Metal: DefaultMetal, Category: a.ProductCategory ?? string.Empty)))
            .Union(transfers.Select(t => (Metal: DefaultMetal, Category: t.Category ?? string.Empty)))
            .Union(grns.Select(g => (Metal: DefaultMetal, Category: g.Category ?? string.Empty)))
            .Distinct()
            .OrderBy(c => c.Metal).ThenBy(c => c.Category)
            .ToList();

        var rows = new List<StockListRow>();

        foreach (var (metal, category) in categories)
        {
            var prev = previousRows.FirstOrDefault(p => p.ProductCategory == category);
            var today = todayRows.FirstOrDefault(t => t.ProductCategory == category);
            var est = estimates.FirstOrDefault(e => e.Category == category);
            var grn = grns.FirstOrDefault(g => g.Category == category);

            var adjNet = adjustments.Where(a => a.ProductCategory == category)
                .Sum(a => a.Direction == "IN" ? a.NetWeight : -a.NetWeight);
            var adjQty = adjustments.Where(a => a.ProductCategory == category)
                .Sum(a => a.Direction == "IN" ? a.Qty : -a.Qty);

            var trfNet = transfers.Where(t => t.Category == category)
                .Sum(t => TransferInTypes.Contains(t.TransferType) ? -t.NetWeight : t.NetWeight);
            var trfQty = transfers.Where(t => t.Category == category)
                .Sum(t => TransferInTypes.Contains(t.TransferType) ? -t.Qty : t.Qty);

            var openingNet = prev?.ClosingStockNetWeight ?? 0;
            var openingQty = prev?.ClosingStockQty ?? 0;
            var stockInNet = today?.StockInNetWeight ?? 0;
            var stockInQty = today?.StockInQty ?? 0;
            var stockOutNet = today?.StockOutNetWeight ?? 0;
            var stockOutQty = today?.StockOutQty ?? 0;
            var grnNet = grn?.Net ?? 0;
            var grnQty = grn?.Qty ?? 0;
            var estNet = est?.Net ?? 0;
            var estQty = est?.Qty ?? 0;

            rows.Add(new StockListRow
            {
                Metal = metal,
                ProductCategory = category,
                OpeningNet = openingNet,
                StockInNet = stockInNet,
                GrnNet = grnNet,
                StockOutNet = stockOutNet,
                EstimateNet = estNet,
                AdjustmentNet = adjNet,
                TransferNet = trfNet,
                ClosingNet = openingNet + stockInNet + grnNet - stockOutNet - estNet + adjNet - trfNet,
                OpeningQty = openingQty,
                ClosingQty = openingQty + stockInQty + grnQty - stockOutQty - estQty + adjQty - trfQty
            });
        }

        return rows;
    }
}
