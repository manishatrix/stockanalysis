using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface IStockDataService
{
    Task<StockAnalysisResponse> GetStockAnalysisAsync(string rawSymbol, string range = "1y", string marketRegime = "auto", CancellationToken ct = default, bool refreshFromSource = false);
    Task<List<WatchlistItem>> GetWatchlistAsync(string marketRegime = "auto", CancellationToken ct = default);
    WatchlistScanStatus GetWatchlistScanStatus(string marketRegime = "bullish");
    Task<MarketRegimeInfo> GetMarketRegimeAsync(CancellationToken ct = default);
    List<StockMetadata> SearchSymbols(string query);
}
