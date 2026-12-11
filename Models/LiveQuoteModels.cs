namespace IndianStockAnalyzer.Models;

public class LiveQuoteTick
{
    public string Symbol { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public decimal Open { get; set; }
    public decimal High { get; set; }
    public decimal Low { get; set; }
    public decimal PrevClose { get; set; }
    public decimal Change { get; set; }
    public decimal ChangePercent { get; set; }
    public long Volume { get; set; }
    public string BarDate { get; set; } = string.Empty; // YYYY-MM-DD (IST)
    public long UnixTimeSeconds { get; set; }           // For 1m intraday bar updates
    public string Source { get; set; } = "Yahoo Real-Time"; // "Kite Live", "Kite Holdings Live", "Yahoo Real-Time", "Yahoo Delayed"
    public string TimestampIst { get; set; } = string.Empty; // HH:mm:ss
}

public class LiveQuoteBatchResponse
{
    public bool KiteConnected { get; set; }
    public bool KitePaidQuotesEnabled { get; set; }
    public string FeedMode { get; set; } = "Yahoo Live Stream";
    public string ServerTimeIst { get; set; } = string.Empty;
    public int TickSequence { get; set; }
    public List<LiveQuoteTick> Ticks { get; set; } = new();
}

public class IntradayBarDto
{
    public long Time { get; set; } // Unix seconds (IST-shifted for TradingView display)
    public decimal Open { get; set; }
    public decimal High { get; set; }
    public decimal Low { get; set; }
    public decimal Close { get; set; }
    public long Volume { get; set; }
}

public class LiveIntradayBarsResponse
{
    public string Symbol { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public decimal CurrentPrice { get; set; }
    public decimal PrevClose { get; set; }
    public decimal Change { get; set; }
    public decimal ChangePercent { get; set; }
    public List<IntradayBarDto> Bars { get; set; } = new();
}
