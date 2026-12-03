using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public sealed class MarketChartResult
{
    public string Symbol { get; init; } = string.Empty;
    public string CompanyName { get; init; } = string.Empty;
    public decimal CurrentPrice { get; init; }
    public decimal Change { get; init; }
    public decimal ChangePercent { get; init; }
    public decimal DayHigh { get; init; }
    public decimal DayLow { get; init; }
    public long Volume { get; init; }
    public decimal FiftyTwoWeekHigh { get; init; }
    public decimal FiftyTwoWeekLow { get; init; }
    public List<StockQuote> DailyQuotes { get; init; } = new();
    public List<StockQuote> IntradayQuotes { get; init; } = new();
    public List<CorporateEventInfo> Events { get; init; } = new();
    public DataQualityInfo DataQuality { get; init; } = new();
}

public interface IMarketDataProvider
{
    string ProviderName { get; }
    Task<MarketChartResult> FetchChartAsync(string symbol, string range, bool includeExtendedData, CancellationToken ct = default);
    Task<List<StockQuote>> FetchIntradayQuotesAsync(string symbol, string interval = "60m", string range = "1mo", CancellationToken ct = default);
    Task<MarketChartResult> FetchChartPeriodAsync(string symbol, DateTime period1Utc, DateTime period2Utc, CancellationToken ct = default)
        => FetchChartAsync(symbol, "1y", includeExtendedData: false, ct);
}
