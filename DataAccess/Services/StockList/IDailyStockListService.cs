using DataAccess.Models;

namespace DataAccess.Services.StockList;

public interface IDailyStockListService
{
    Task<StockListResponse> GetAsync(StockListRequest request, CancellationToken ct = default);
}
