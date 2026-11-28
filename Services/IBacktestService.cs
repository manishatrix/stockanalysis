using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface IBacktestService
{
    Task<BacktestResult> RunBacktestAsync(BacktestRequest request, CancellationToken ct = default);
    BacktestResult SimulateStrategy(List<StockQuote> stockQuotes, List<StockQuote>? benchmarkQuotes, BacktestRequest request);
}
