using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface ITechnicalAnalysisService
{
    TechnicalIndicators CalculateIndicators(List<StockQuote> quotes, decimal currentPrice, long currentVolume, decimal high52w, decimal low52w);
    TradeSignal GenerateSwingSignal(List<StockQuote> quotes, TechnicalIndicators indicators, decimal currentPrice, decimal high52w, decimal low52w, string marketRegime = "strong_bullish", List<StockQuote>? intradayQuotes = null);
    TradeSignal GeneratePositionalSignal(List<StockQuote> quotes, TechnicalIndicators indicators, decimal currentPrice, decimal high52w, decimal low52w, string marketRegime = "strong_bullish");
    string NormalizeRegime(string? marketRegime);
}
