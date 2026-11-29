using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface IStockDataService
{
    Task<StockAnalysisResponse> GetStockAnalysisAsync(string rawSymbol, string range = "1y", string marketRegime = "auto", CancellationToken ct = default, bool refreshFromSource = false, bool includeExtendedData = true);
    Task<List<WatchlistItem>> GetWatchlistAsync(string marketRegime = "auto", CancellationToken ct = default);
    WatchlistScanStatus GetWatchlistScanStatus(string marketRegime = "strong_bullish");
    Task<MarketRegimeInfo> GetMarketRegimeAsync(CancellationToken ct = default);
    Task<List<SectorStrengthItem>> GetSectorStrengthAsync(string marketRegime = "auto", CancellationToken ct = default);
    Task<UniverseOptimizationResult> RunUniverseAlgoOptimizationAsync(int iterations = 8, CancellationToken ct = default);
    UniverseOptimizationResult? GetLatestUniverseOptimization();
    Task<UnifiedBuyRankingsResponse> GetUnifiedBuyRankingsAsync(string marketRegime = "auto", decimal capital = 500000m, decimal riskPerTradePct = 1.0m, CancellationToken ct = default, bool forceRefresh = false);
    Task<StockIntelligenceReport> GetStockIntelligenceAsync(string rawSymbol, bool forceRefresh = false, CancellationToken ct = default);
    Task<GeminiStockVerdictInfo> RunGeminiStockAnalysisAsync(string rawSymbol, string range = "1y", string marketRegime = "auto", bool forceRefresh = false, CancellationToken ct = default);
    List<StockMetadata> SearchSymbols(string query);
    void InvalidateCaches();
}
