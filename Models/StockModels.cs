using System.Text.Json.Serialization;

namespace IndianStockAnalyzer.Models;

public class StockQuote
{
    public DateTime Date { get; set; }
    public decimal Open { get; set; }
    public decimal High { get; set; }
    public decimal Low { get; set; }
    public decimal Close { get; set; }
    public long Volume { get; set; }
}

public class TechnicalIndicators
{
    public decimal? Ema20 { get; set; }
    public decimal? Ema50 { get; set; }
    public decimal? Ema200 { get; set; }
    public decimal? Rsi14 { get; set; }
    public decimal? MacdLine { get; set; }
    public decimal? MacdSignal { get; set; }
    public decimal? MacdHistogram { get; set; }
    public decimal? Atr14 { get; set; }
    public long AvgVolume20 { get; set; }
    public decimal VolumeRatio { get; set; }
    public decimal SupportLevel { get; set; }
    public decimal ResistanceLevel { get; set; }
    public decimal? BollingerUpper { get; set; }
    public decimal? BollingerMiddle { get; set; }
    public decimal? BollingerLower { get; set; }
    public string OverallTrend { get; set; } = "Neutral";
    public bool MinerviniTrendPassed { get; set; }
    public decimal DistanceFrom52WHighPct { get; set; }
    public decimal DistanceFrom52WLowPct { get; set; }
}

public class TradeSignal
{
    public string Action { get; set; } = "HOLD / NEUTRAL"; // STRONG BUY, BUY, ACCUMULATE, HOLD, SELL
    public string TradingStyle { get; set; } = "Swing Trading"; // Swing Trading vs Positional Trading
    public decimal SuggestedEntry { get; set; }
    public string EntryZoneText { get; set; } = string.Empty;
    public decimal StopLoss { get; set; }
    public decimal StopLossPercent { get; set; }
    public decimal Target1 { get; set; }
    public decimal Target1Percent { get; set; }
    public decimal Target2 { get; set; }
    public decimal Target2Percent { get; set; }
    public decimal RiskRewardRatio { get; set; }
    public string SetupType { get; set; } = string.Empty;
    public int ConfidenceScore { get; set; }
    public int WinProbabilityPercent { get; set; }
    public decimal ExpectedValue { get; set; }
    public string RiskGrade { get; set; } = "B"; // A+, A, B, C (Avoid)
    public string InstitutionalVolumeStatus { get; set; } = "Normal";
    public bool MinerviniTrendPassed { get; set; }
    public List<string> Rationales { get; set; } = new();
    public Dictionary<string, bool> Checklist { get; set; } = new();
    public string MarketRegime { get; set; } = "Bullish"; // Bullish, Sideways, Bearish
    public string RegimeStrategyApplied { get; set; } = "Trend Momentum";
    public string TrailingStopGuideline { get; set; } = string.Empty;
    public string ExecutionAdvice { get; set; } = string.Empty;
    public string PositionSizingGuideline { get; set; } = string.Empty;
    public string TimeHorizon { get; set; } = string.Empty;
}

public class StockAnalysisResponse
{
    public string Symbol { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Exchange { get; set; } = "NSE";
    public string Currency { get; set; } = "INR";
    public string MarketCategory { get; set; } = "Large Cap";
    public string DetectedMarketRegime { get; set; } = "Bullish";
    public decimal CurrentPrice { get; set; }
    public decimal Change { get; set; }
    public decimal ChangePercent { get; set; }
    public decimal DayHigh { get; set; }
    public decimal DayLow { get; set; }
    public long Volume { get; set; }
    public decimal FiftyTwoWeekHigh { get; set; }
    public decimal FiftyTwoWeekLow { get; set; }
    public List<StockQuote> Quotes { get; set; } = new();
    public TechnicalIndicators Indicators { get; set; } = new();
    public TradeSignal SwingSignal { get; set; } = new();
    public TradeSignal PositionalSignal { get; set; } = new();
    public bool IsLiveSource { get; set; } = true;
    public string DataSourceName { get; set; } = "Yahoo Finance (NSE Live)";
    public DateTime LastUpdated { get; set; } = DateTime.UtcNow;
}

public class WatchlistItem
{
    public string Symbol { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public string Category { get; set; } = "NIFTY 500";
    public decimal Price { get; set; }
    public decimal ChangePercent { get; set; }
    public long Volume { get; set; }
    public decimal VolumeRatio { get; set; }
    public decimal Rsi { get; set; }
    public string SwingAction { get; set; } = string.Empty;
    public string PositionalAction { get; set; } = string.Empty;
    public string SetupType { get; set; } = string.Empty;
    public decimal Target1 { get; set; }
    public decimal StopLoss { get; set; }
    public decimal RiskReward { get; set; }
    public int WinProbability { get; set; }
    public string RiskGrade { get; set; } = "B";
    public decimal FavourabilityScore { get; set; }
    public int FavourabilityRank { get; set; }
    public string FavourabilityTag { get; set; } = string.Empty;
    public bool IsAnalyzed { get; set; }
}

public class WatchlistScanStatus
{
    public int TotalSymbols { get; set; }
    public int ProcessedSymbols { get; set; }
    public int AnalyzedSymbols { get; set; }
    public int FailedSymbols { get; set; }
    public bool IsScanning { get; set; }
    public bool IsComplete { get; set; }
    public string Regime { get; set; } = "bullish";
}

public class StockMetadata
{
    public string Symbol { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public string Category { get; set; } = "NIFTY 50";
}

public class MarketRegimeInfo
{
    public string DetectedRegime { get; set; } = "bullish"; // bullish, sideways, bearish
    public string DisplayName { get; set; } = "🐂 Bull Trend (Confirmed)";
    public string IndexSymbol { get; set; } = "^NSEI";
    public string IndexName { get; set; } = "NIFTY 50";
    public decimal CurrentPrice { get; set; }
    public decimal ChangePercent { get; set; }
    public decimal Ema50 { get; set; }
    public decimal Ema200 { get; set; }
    public decimal DistanceFrom52WHighPct { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string RecommendedStrategy { get; set; } = string.Empty;
}
