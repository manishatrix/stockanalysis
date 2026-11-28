using IndianStockAnalyzer.Services;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);

// Register HTTP Client & Analysis Services
builder.Services.AddHttpClient<IStockDataService, StockDataService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddSingleton<ITechnicalAnalysisService, TechnicalAnalysisService>();
builder.Services.AddSingleton<IStockDataService, StockDataService>();

// Enable CORS for flexibility
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
    });
});

var app = builder.Build();

app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();

// REST API Endpoints

// 1. Analyze specific stock
app.MapGet("/api/stocks/{symbol}", async (string symbol, [FromQuery] string? range, [FromQuery] string? regime, [FromQuery] bool? refreshFromSource, IStockDataService stockService, CancellationToken ct) =>
{
    try
    {
        var result = await stockService.GetStockAnalysisAsync(symbol, range ?? "1y", regime ?? "auto", ct, refreshFromSource ?? false);
        return Results.Ok(result);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to analyze stock");
    }
});

// 2. Watchlist scanner
app.MapGet("/api/watchlist", async ([FromQuery] string? regime, IStockDataService stockService, CancellationToken ct) =>
{
    try
    {
        var list = await stockService.GetWatchlistAsync(regime ?? "auto", ct);
        return Results.Ok(list);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to load watchlist");
    }
});

app.MapGet("/api/watchlist/status", ([FromQuery] string? regime, IStockDataService stockService) =>
{
    return Results.Ok(stockService.GetWatchlistScanStatus(regime ?? "bullish"));
});

// 2.5 Auto Market Regime Engine (NIFTY 50 Analysis)
app.MapGet("/api/market-regime", async (IStockDataService stockService, CancellationToken ct) =>
{
    try
    {
        var info = await stockService.GetMarketRegimeAsync(ct);
        return Results.Ok(info);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to calculate market regime");
    }
});

// 3. Search / Autocomplete
app.MapGet("/api/search", (string? q, IStockDataService stockService) =>
{
    var results = stockService.SearchSymbols(q ?? string.Empty);
    return Results.Ok(results);
});

// 4. Indian Market Status
app.MapGet("/api/market-status", () =>
{
    var istZone = TimeZoneInfo.FindSystemTimeZoneById("India Standard Time");
    var nowIst = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, istZone);
    
    // NSE trading hours: Mon-Fri 09:15 to 15:30 IST
    bool isWeekday = nowIst.DayOfWeek >= DayOfWeek.Monday && nowIst.DayOfWeek <= DayOfWeek.Friday;
    var marketOpen = new TimeSpan(9, 15, 0);
    var marketClose = new TimeSpan(15, 30, 0);
    bool isOpen = isWeekday && nowIst.TimeOfDay >= marketOpen && nowIst.TimeOfDay <= marketClose;

    return Results.Ok(new
    {
        Exchange = "NSE / BSE India",
        CurrentIstTime = nowIst.ToString("dd MMM yyyy, hh:mm:ss tt"),
        IsOpen = isOpen,
        Status = isOpen ? "MARKET OPEN (LIVE)" : "MARKET CLOSED",
        NextSession = isWeekday && nowIst.TimeOfDay < marketOpen ? "Opens Today at 09:15 AM IST" : "Regular Session: 09:15 - 15:30 IST"
    });
});

app.Run();
