using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface IStockIntelligenceService
{
    Task<StockIntelligenceReport> GetStockIntelligenceAsync(
        string symbol,
        string? companyName = null,
        bool forceRefresh = false,
        CancellationToken ct = default,
        bool allowGemini = false);

    Task<GeminiStockVerdictInfo> AnalyzeStockWithGeminiAsync(
        StockAnalysisResponse analysis,
        bool forceRefresh = false,
        CancellationToken ct = default);

    GeminiStockVerdictInfo BuildOnDemandGeminiVerdict(string symbol, string? marketRegime = null);
    StockIntelligenceReport? TryGetCached(string symbol);
    GeminiStockVerdictInfo? TryGetCachedGeminiVerdict(string symbol, string? marketRegime = null);
    void InvalidateCache();
}

public sealed class FinancialMetricsInput
{
    public string LatestPeriod { get; set; } = string.Empty;
    public string DataSource { get; set; } = "Yahoo Finance Fundamentals";
    public decimal? LatestQuarterlyRevenue { get; set; }
    public decimal? PriorYearQuarterlyRevenue { get; set; }
    public decimal? LatestQuarterlyNetIncome { get; set; }
    public decimal? PriorYearQuarterlyNetIncome { get; set; }
    public decimal? LatestQuarterlyOperatingIncome { get; set; }
    public decimal? LatestAnnualRevenue { get; set; }
    public decimal? PriorAnnualRevenue { get; set; }
    public decimal? LatestAnnualNetIncome { get; set; }
    public decimal? PriorAnnualNetIncome { get; set; }
    public decimal? TotalDebt { get; set; }
    public decimal? StockholdersEquity { get; set; }
    public decimal? OperatingCashFlow { get; set; }
    public decimal? TrailingPe { get; set; }
    public decimal? RocePct { get; set; }
    public decimal? RoePct { get; set; }
    public int RecentLossQuartersCount { get; set; }
    public int RecentQuartersChecked { get; set; }
    public bool IsFinancialInstitution { get; set; }
}

/// <summary>
/// Multi-source stock intelligence engine:
/// 1. News Trend: Scours fresh (<=14d) Google News India RSS + Yahoo Finance News, strictly drops stale
///    headlines (>21d), and analyzes true shareholder meaning using Google Gemini AI (when configured)
///    with a context-aware Indian equity fallback scorer.
/// 2. Recent Financials: Multi-source pipeline using Screener.in (Consolidated -> Standalone) as primary
///    Indian filings source + Yahoo Finance Fundamentals Timeseries as automatic fallback/gap-filler,
///    grading stocks cleanly into Excellent / Good / Bad / Pathetic.
/// </summary>
public class StockIntelligenceService : IStockIntelligenceService
{
    private readonly Func<HttpClient> _httpClientAccessor;
    private readonly IAppSettingsService? _appSettings;
    private readonly ILogger<StockIntelligenceService> _logger;
    private readonly string? _cacheDir;
    private readonly SemaphoreSlim _fetchGate = new(6);
    private readonly SemaphoreSlim _screenerGate = new(2);
    private readonly SemaphoreSlim _geminiGate = new(4);
    private readonly ConcurrentDictionary<string, CachedIntelligenceEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedVerdictEntry> _verdictCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(12); // Max twice per day (12h window)
    private const int MaxLiveFetchesPerStockPerDay = 2;
    private const int PrimaryFreshDays = 14;
    private const int MaxAllowedNewsDays = 21;

    private sealed class CachedIntelligenceEntry
    {
        public StockIntelligenceReport Report { get; set; } = new();
        public DateTime CachedAtUtc { get; set; }
        public string LastRefreshDateIst { get; set; } = string.Empty;
        public int RefreshesToday { get; set; }
    }

    private sealed class CachedVerdictEntry
    {
        public GeminiStockVerdictInfo Verdict { get; set; } = new();
        public DateTime CachedAtUtc { get; set; }
        public string LastRefreshDateIst { get; set; } = string.Empty;
        public int RefreshesToday { get; set; }
    }

    private static readonly (string Phrase, int Weight)[] StrongPositivePhrases =
    {
        ("blockbuster", 44), ("record profit", 44), ("record revenue", 40), ("record high", 36),
        ("all-time high", 38), ("all time high", 38), ("mega order", 42), ("bags order", 38),
        ("wins order", 38), ("wins contract", 36), ("order worth", 34), ("profit surges", 42),
        ("profit jumps", 40), ("profit doubles", 46), ("profit triples", 48), ("net profit up", 32),
        ("beats estimates", 38), ("tops estimates", 38), ("beats expectations", 38),
        ("bonus issue", 36), ("share buyback", 38), ("buyback", 32), ("special dividend", 34),
        ("upgrades to buy", 40), ("strong buy", 36), ("stellar results", 42), ("bumper", 38),
        ("usfda approval", 44), ("sebi approval", 38), ("regulatory approval", 34),
        ("multibagger", 34), ("robust growth", 32), ("breakout rally", 34), ("massive order", 42),
        ("highest ever", 38), ("debt free", 36), ("debt-free", 36), ("promoters buy", 34),
        ("promoter buys", 34), ("promoters hike stake", 34)
    };

    private static readonly (string Phrase, int Weight)[] ModeratePositivePhrases =
    {
        ("surges", 22), ("surge", 20), ("rallies", 22), ("rally", 20), ("jumps", 20),
        ("soars", 24), ("zooms", 22), ("rebounds", 20), ("rebound", 18), ("gains", 16), ("rises", 14), ("climbs", 16),
        ("outperform", 22), ("upgrade", 24), ("target raised", 26), ("hikes target", 26),
        ("raises target", 26), ("target price set", 16), ("bullish", 20), ("expansion", 18), ("partnership", 18),
        ("joint venture", 18), ("strategic deal", 22), ("acquisition", 14), ("contract", 14),
        ("strong demand", 22), ("margin expansion", 24), ("higher profit", 22), ("revenue rises", 20),
        ("revenue grows", 20), ("upbeat", 20), ("buy rating", 24), ("accumulate", 18),
        ("raises stake", 22), ("new launch", 16), ("debt reduction", 22), ("turnaround", 24),
        ("beats", 18), ("growth", 12), ("positive", 12), ("dividend", 14), ("order win", 28)
    };

    private static readonly (string Phrase, int Weight)[] StrongNegativePhrases =
    {
        ("fraud", -55), ("scam", -55), ("sebi ban", -52), ("ed raid", -52), ("cbi probe", -50),
        ("insolvency", -52), ("bankruptcy", -55), ("defaults", -50), ("defaulted", -50),
        ("auditor resigns", -52), ("cfo resigns", -44), ("ceo resigns", -40), ("md resigns", -42),
        ("whistleblower", -46), ("accounting irregularity", -52), ("profit plunges", -44),
        ("profit crashes", -46), ("profit tumbles", -42), ("profit slumps", -40),
        ("net loss widens", -46), ("slips into loss", -44), ("swings to loss", -44),
        ("plummets", -40), ("collapses", -44), ("crashes", -42), ("tanks", -38),
        ("plant shutdown", -44), ("factory fire", -40), ("major fire", -40),
        ("usfda warning", -46), ("import alert", -48), ("downgrades to sell", -42),
        ("regulatory ban", -48), ("rbi restriction", -46), ("rbi ban", -48),
        ("massive fine", -42), ("criminal case", -48), ("arrested", -50)
    };

    private static readonly (string Phrase, int Weight)[] ModerateNegativePhrases =
    {
        ("falls", -16), ("drops", -16), ("slips", -16), ("declines", -16), ("sinks", -22),
        ("slumps", -24), ("plunges", -28), ("tumbles", -26), ("weak results", -28), ("weak", -14),
        ("misses estimates", -30), ("misses expectations", -30), ("below estimates", -26),
        ("disappoints", -24), ("downgrade", -26), ("cuts target", -26), ("target cut", -26),
        ("fair value cut", -22), ("growth assumptions ease", -18),
        ("bearish", -22), ("sell rating", -26), ("margin pressure", -22), ("slowdown", -20),
        ("headwinds", -18), ("probe", -24), ("investigation", -26), ("penalty", -22),
        ("fine", -18), ("lawsuit", -22), ("litigation", -20), ("net loss", -28),
        ("loss widens", -30), ("debt concern", -24), ("layoffs", -22), ("cuts guidance", -28),
        ("lower profit", -24), ("profit falls", -26), ("profit drops", -26), ("profit dips", -20),
        ("revenue falls", -22), ("revenue drops", -22), ("52-week low", -26), ("underperform", -22),
        ("reduce rating", -22), ("sebi notice", -26), ("tax demand", -22), ("recall", -24),
        ("delay", -14), ("misses", -20), ("crash", -28), ("loss", -14)
    };

    private static readonly Regex NegationBeforePositiveRegex = new(
        @"\b(no|not|fails? to|unable to|missed|misses|without|lack of|denies|denied)\s+\w*\s*(growth|profit|rally|gain|surge|beat|approval|buyback|dividend|deal|order)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex ScreenerRatioItemRegex = new(
        @"<li[^>]*>.*?<span class=""name"">\s*(?<name>[^<]+?)\s*</span>.*?<span class=""number"">(?<val>[^<]+)</span>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public StockIntelligenceService(
        IHttpClientFactory httpClientFactory,
        IAppSettingsService appSettings,
        IHostEnvironment environment,
        ILogger<StockIntelligenceService> logger)
    {
        _httpClientAccessor = () => httpClientFactory.CreateClient("MarketData");
        _appSettings = appSettings;
        _logger = logger;
        _cacheDir = Path.Combine(environment.ContentRootPath, "data", "intelligence_cache");
        Directory.CreateDirectory(_cacheDir);
    }

    public static StockIntelligenceService WithHttpClient(
        HttpClient httpClient,
        ILogger<StockIntelligenceService> logger,
        IAppSettingsService? appSettings = null,
        string? cacheDir = null)
        => new(() => httpClient, appSettings, cacheDir, logger);

    private StockIntelligenceService(Func<HttpClient> accessor, IAppSettingsService? appSettings, string? cacheDir, ILogger<StockIntelligenceService> logger)
    {
        _httpClientAccessor = accessor;
        _appSettings = appSettings;
        _cacheDir = cacheDir;
        _logger = logger;
        if (!string.IsNullOrWhiteSpace(_cacheDir))
        {
            Directory.CreateDirectory(_cacheDir);
        }
    }

    public StockIntelligenceReport? TryGetCached(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return null;
        var entry = GetCachedEntry(symbol);
        if (entry != null && !ShouldRefreshEntry(entry, forceRefresh: false, allowGemini: false))
        {
            return entry.Report;
        }
        return null;
    }

    public void InvalidateCache()
    {
        // Note: We keep persistent disk cache & daily quota counters intact so dashboard cache clears
        // never violate the max 2-times-per-day news/Gemini budget. Only clear in-memory mirror.
        _cache.Clear();
        _verdictCache.Clear();
    }

    public GeminiStockVerdictInfo? TryGetCachedGeminiVerdict(string symbol, string? marketRegime = null)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return null;
        string normRegime = string.IsNullOrWhiteSpace(marketRegime) ? "any" : marketRegime.Trim().ToLowerInvariant();
        if (normRegime != "any")
        {
            var exact = GetCachedVerdictEntry(symbol, normRegime);
            if (exact?.Verdict != null && exact.Verdict.AnalyzedByGemini)
            {
                return exact.Verdict;
            }
        }

        // Fall back to any recent cached verdict for this symbol across regimes
        var inMem = _verdictCache.Values
            .Where(v => v.Verdict.AnalyzedByGemini && v.Verdict.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(v => v.CachedAtUtc)
            .FirstOrDefault();
        if (inMem != null) return inMem.Verdict;

        if (!string.IsNullOrWhiteSpace(_cacheDir) && Directory.Exists(_cacheDir))
        {
            string safeSym = Regex.Replace(symbol.ToUpperInvariant(), @"[^A-Z0-9]+", "_").Trim('_');
            try
            {
                var latestFile = Directory.GetFiles(_cacheDir, $"verdict_{safeSym}_*.json")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (latestFile != null)
                {
                    using var fs = new FileStream(latestFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(fs);
                    var loaded = JsonSerializer.Deserialize<CachedVerdictEntry>(reader.ReadToEnd());
                    if (loaded?.Verdict != null && loaded.Verdict.AnalyzedByGemini)
                    {
                        string key = BuildVerdictCacheKey(symbol, loaded.Verdict.MarketRegime);
                        _verdictCache[key] = loaded;
                        return loaded.Verdict;
                    }
                }
            }
            catch
            {
                // Ignore unreadable cache file
            }
        }

        return null;
    }

    public GeminiStockVerdictInfo BuildOnDemandGeminiVerdict(string symbol, string? marketRegime = null)
    {
        string regime = string.IsNullOrWhiteSpace(marketRegime)
            ? "weak_bullish"
            : marketRegime.Trim().ToLowerInvariant();
        bool hasKey = _appSettings?.HasGeminiApiKey() ?? false;
        if (!hasKey)
        {
            return new GeminiStockVerdictInfo
            {
                Symbol = symbol,
                MarketRegime = regime,
                OverallRating = "Not Configured",
                SwingEntryRating = "Not Configured",
                PositionalEntryRating = "Not Configured",
                PreferredStyle = "None",
                AnalyzedByGemini = false,
                Summary = "Click '✨ Setup Gemini AI' in the top bar and paste your Google Gemini API key, then click '✨ Gemini Analysis' on any stock."
            };
        }

        return new GeminiStockVerdictInfo
        {
            Symbol = symbol,
            MarketRegime = regime,
            OverallRating = "On Demand",
            SwingEntryRating = "--",
            PositionalEntryRating = "--",
            PreferredStyle = "None",
            AnalyzedByGemini = false,
            Summary = "On-demand mode: click '✨ Gemini Analysis' to evaluate this stock's technicals, fresh news, and recent financials with Gemini AI."
        };
    }

    public async Task<GeminiStockVerdictInfo> AnalyzeStockWithGeminiAsync(
        StockAnalysisResponse analysis,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        string symbol = analysis.Symbol;
        string regime = string.IsNullOrWhiteSpace(analysis.DetectedMarketRegime)
            ? "weak_bullish"
            : analysis.DetectedMarketRegime.Trim().ToLowerInvariant();

        var apiKey = _appSettings?.GetGeminiApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return BuildOnDemandGeminiVerdict(symbol, regime);
        }

        var existing = GetCachedVerdictEntry(symbol, regime);
        if (!forceRefresh && existing != null && !ShouldRefreshVerdictEntry(existing))
        {
            return existing.Verdict;
        }

        await _geminiGate.WaitAsync(ct);
        try
        {
            existing = GetCachedVerdictEntry(symbol, regime);
            if (!forceRefresh && existing != null && !ShouldRefreshVerdictEntry(existing))
            {
                return existing.Verdict;
            }

            string preferredModel = _appSettings!.GetGeminiModel();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(18));

            var prompt = BuildGeminiHolisticStockPrompt(analysis);
            var (aiJsonText, usedModel, lastError) = await SendGeminiGenerateContentAsync(
                prompt,
                temperature: 0.15,
                apiKey,
                preferredModel,
                symbol,
                timeoutCts.Token);

            if (string.IsNullOrWhiteSpace(aiJsonText))
            {
                return existing?.Verdict ?? BuildUnavailableGeminiVerdict(symbol, regime, lastError ?? "Gemini returned no candidate response.");
            }

            var parsed = TryParseGeminiStockVerdict(aiJsonText, symbol, regime, usedModel);

            if (parsed == null)
            {
                return existing?.Verdict ?? BuildUnavailableGeminiVerdict(symbol, regime, "Could not parse Gemini JSON verdict.");
            }

            string todayIst = GetTodayIstKey();
            int prevCount = (existing != null && existing.LastRefreshDateIst == todayIst) ? existing.RefreshesToday : 0;
            var newEntry = new CachedVerdictEntry
            {
                Verdict = parsed,
                CachedAtUtc = DateTime.UtcNow,
                LastRefreshDateIst = todayIst,
                RefreshesToday = prevCount + 1
            };

            _verdictCache[BuildVerdictCacheKey(symbol, regime)] = newEntry;
            await SaveCachedVerdictToDiskAsync(symbol, regime, newEntry, ct);
            return parsed;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Gemini holistic stock verdict failed for {Symbol}", symbol);
            return existing?.Verdict ?? BuildUnavailableGeminiVerdict(symbol, regime, "Gemini request timed out or failed; retry later.");
        }
        finally
        {
            _geminiGate.Release();
        }
    }

    private static string BuildGeminiHolisticStockPrompt(StockAnalysisResponse a)
    {
        var ind = a.Indicators;
        var sw = a.SwingSignal;
        var pos = a.PositionalSignal;
        var news = a.NewsSentiment;
        var fin = a.RecentFinancials;
        var algo = a.AlgoConfirmation;

        var sb = new StringBuilder();
        sb.AppendLine($"You are an independent, senior Indian NSE/BSE equity research analyst and swing/positional trader.");
        sb.AppendLine($"Evaluate {a.CompanyName} ({a.Symbol}, Sector: {a.Sector}, Segment: {a.MarketCategory}) using ALL data below — technicals, fresh news, recent financials, and backtest evidence — and form your OWN independent judgment on whether right now is an Excellent, Good, Cautious, or Bad entry for Swing (3-15 days) and Positional (3-8 weeks) trading.");
        sb.AppendLine();
        sb.AppendLine("== PRICE & TECHNICALS ==");
        sb.AppendLine($"Price: ₹{a.CurrentPrice:N2} ({a.ChangePercent:+0.00;-0.00}%) | 52W Low-High: ₹{a.FiftyTwoWeekLow:N2} - ₹{a.FiftyTwoWeekHigh:N2} | Volume: {a.Volume:N0} ({ind.VolumeRatio:N2}x 20D avg)");
        var macdCross = ind.MacdCrossover;
        string macdCrossText = macdCross != null && !string.IsNullOrWhiteSpace(macdCross.State)
            ? $" | MACD Cross: {macdCross.State} ({macdCross.SustainabilityVerdict}, {macdCross.SustainabilityScore}/100)"
            : string.Empty;
        sb.AppendLine($"Market Regime: {a.DetectedMarketRegime} | Trend/Stage: {ind.OverallTrend} | RSI(14): {ind.Rsi14?.ToString("N1") ?? "--"} | MFI(14): {ind.Mfi14?.ToString("N1") ?? "--"} | ADX(14): {ind.Adx14?.ToString("N1") ?? "--"} (+DI {ind.PlusDi14?.ToString("N1") ?? "--"} / -DI {ind.MinusDi14?.ToString("N1") ?? "--"}) | OBV: {ind.ObvTrend} | MACD Hist: {ind.MacdHistogram?.ToString("N2") ?? "--"}{macdCrossText}");
        sb.AppendLine($"EMA20: ₹{ind.Ema20?.ToString("N1") ?? "--"} | EMA50: ₹{ind.Ema50?.ToString("N1") ?? "--"} | EMA200: ₹{ind.Ema200?.ToString("N1") ?? "--"} | 20D VWAP: ₹{ind.Vwap20?.ToString("N1") ?? "--"} | Anti-Trap: {ind.EntryTrap?.TrapRisk ?? "Safe"} | VCP Squeeze={ind.IsVcpSqueeze} (ATR5/20={ind.VcpContractionRatio?.ToString("N2") ?? "--"}) | VDU Pullback={ind.IsVolumeDryUpPullback} | ATR(14): ₹{ind.Atr14?.ToString("N1") ?? "--"} ({ind.AtrPercent?.ToString("N1") ?? "--"}%) | Support: ₹{ind.SupportLevel:N1} | Resistance: ₹{ind.ResistanceLevel:N1}");
        if (ind.SmartMoney != null)
        {
            var sm = ind.SmartMoney;
            sb.AppendLine($"Smart Money Detector: Phase={sm.CurrentPhase} | Accum={sm.AccumulationScore}/100 | DistRisk={sm.DistributionRisk} ({sm.DistributionScore}/100) | Age=Day {sm.AccumulationAgeDays} | EstRemaining={sm.ExpectedRemainingDays:F1}d | 5D Continuation={sm.ContinuationProb5dPct}% | SustainedTrendProb={sm.SustainedTrendProbPct}% | Absorption={sm.AbsorptionScore}/100 | EarlyEntry={sm.IsEarlyEntryOpportunity}");
        }
        sb.AppendLine($"Swing Model: {sw.Action} | Quality {sw.QualityScore.TotalScore}/100 | Ideal Entry ₹{sw.EntryZone.IdealEntry:N1} | No-Chase ₹{sw.EntryZone.NoChasePrice:N1} (Extended={sw.EntryZone.IsExtendedAboveNoChase}) | SL ₹{sw.StopLoss:N1} (-{sw.StopLossPercent:N1}%) | T1 ₹{sw.Target1:N1} | RRR 1:{sw.RiskRewardRatio:N1} | MTF {sw.MultiTimeframe?.AlignedCount ?? 0}/{sw.MultiTimeframe?.TotalCount ?? 3}");
        sb.AppendLine($"Positional Model: {pos.Action} | Quality {pos.QualityScore.TotalScore}/100 | Ideal Entry ₹{pos.EntryZone.IdealEntry:N1} | No-Chase ₹{pos.EntryZone.NoChasePrice:N1} (Extended={pos.EntryZone.IsExtendedAboveNoChase}) | SL ₹{pos.StopLoss:N1} (-{pos.StopLossPercent:N1}%) | T1 ₹{pos.Target1:N1} | RRR 1:{pos.RiskRewardRatio:N1} | MTF {pos.MultiTimeframe?.AlignedCount ?? 0}/{pos.MultiTimeframe?.TotalCount ?? 3}");
        if (algo != null)
        {
            sb.AppendLine($"Evolution 5Y Backtest: {algo.ApprovalStatus} (Approved={algo.BacktestedAlgoApproved}, Unseen Win Prob={algo.ConfirmationProbability}%, Full Ret={algo.FullSampleReturnPct:+0.0;-0.0}%, ActiveNow={algo.EntryTriggeredNow})");
        }
        sb.AppendLine();
        sb.AppendLine("== FRESH INTERNET NEWS (LAST 14 DAYS) ==");
        if (news != null)
        {
            sb.AppendLine($"News Rating: {news.Rating} (Score {news.SentimentScore}, Trending={news.IsTrending}) · {news.Summary}");
            foreach (var h in news.Headlines.Take(5))
            {
                sb.AppendLine($"- [{h.PublishedAtUtc?.ToString("dd MMM") ?? "Recent"} | {h.Source}] {h.Title}");
            }
        }
        else
        {
            sb.AppendLine("No fresh news data available.");
        }
        sb.AppendLine();
        sb.AppendLine("== RECENT FINANCIALS ==");
        if (fin != null && fin.Rating != "Unavailable")
        {
            sb.AppendLine($"Financials Rating: {fin.Rating} ({fin.FinancialScore}/100, Period: {fin.LatestPeriod}, Source: {fin.DataSource}) · {fin.Summary}");
            if (fin.Highlights.Count > 0) sb.AppendLine($"Highlights: {string.Join("; ", fin.Highlights)}");
        }
        else
        {
            sb.AppendLine("Recent financial filings unavailable.");
        }
        sb.AppendLine();
        sb.AppendLine("Rating scale (use EXACT strings):");
        sb.AppendLine("- 'Excellent': High-conviction entry — strong technical structure + favorable entry zone (not overextended) + supportive financials and no negative news red flags.");
        sb.AppendLine("- 'Good': Solid setup with minor trade-offs (e.g. moderate pullback or mixed secondary signal) that still offers favorable risk/reward.");
        sb.AppendLine("- 'Cautious': Mixed or extended setup — wait for pullback, clearer trend confirmation, or watch elevated risk/weak financials/mixed news.");
        sb.AppendLine("- 'Bad': Poor entry right now — weak/bearish trend, overextended chase risk, bad/extremely bad news, or bad/pathetic financials.");
        sb.AppendLine();
        sb.AppendLine("Return STRICT JSON with exact keys:");
        sb.AppendLine(@"{""overallRating"":""Excellent|Good|Cautious|Bad"",""swingEntryRating"":""Excellent|Good|Cautious|Bad"",""positionalEntryRating"":""Excellent|Good|Cautious|Bad"",""preferredStyle"":""Swing|Positional|Both|Avoid"",""confidenceScore"":0,""summary"":""2-3 sharp sentences explaining your combined technical + news + financial judgment."",""bullishPoints"":[""point 1"",""point 2""],""riskFactors"":[""risk 1"",""risk 2""]}");
        return sb.ToString();
    }

    public static GeminiStockVerdictInfo? TryParseGeminiStockVerdict(
        string aiJsonText,
        string symbol,
        string marketRegime,
        string model)
    {
        try
        {
            string cleaned = aiJsonText.Trim();
            if (cleaned.StartsWith("```", StringComparison.Ordinal))
            {
                int firstNl = cleaned.IndexOf('\n');
                int lastFence = cleaned.LastIndexOf("```", StringComparison.Ordinal);
                if (firstNl > 0 && lastFence > firstNl)
                {
                    cleaned = cleaned[(firstNl + 1)..lastFence].Trim();
                }
            }

            using var doc = JsonDocument.Parse(cleaned);
            var root = doc.RootElement;

            string overall = NormalizeGeminiEntryRating(GetJsonString(root, "overallRating"));
            string swing = NormalizeGeminiEntryRating(GetJsonString(root, "swingEntryRating"), overall);
            string positional = NormalizeGeminiEntryRating(GetJsonString(root, "positionalEntryRating"), overall);
            string prefRaw = GetJsonString(root, "preferredStyle");
            string preferred = NormalizePreferredStyle(prefRaw, swing, positional);

            int conf = root.TryGetProperty("confidenceScore", out var cProp) && cProp.ValueKind == JsonValueKind.Number
                ? Math.Clamp(cProp.GetInt32(), 5, 99)
                : 65;

            string summary = GetJsonString(root, "summary");
            var bullish = GetJsonStringList(root, "bullishPoints", 3);
            var risks = GetJsonStringList(root, "riskFactors", 3);

            return new GeminiStockVerdictInfo
            {
                Symbol = symbol,
                MarketRegime = marketRegime,
                OverallRating = overall,
                SwingEntryRating = swing,
                PositionalEntryRating = positional,
                PreferredStyle = preferred,
                ConfidenceScore = conf,
                Summary = string.IsNullOrWhiteSpace(summary)
                    ? $"Gemini rates {symbol} as {overall} overall (Swing: {swing}, Positional: {positional})."
                    : summary,
                BullishPoints = bullish,
                RiskFactors = risks,
                AnalyzedByGemini = true,
                ModelUsed = model,
                AnalyzedAtUtc = DateTime.UtcNow
            };
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeGeminiEntryRating(string? raw, string fallback = "Cautious")
    {
        string lower = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (lower.Contains("excellent")) return "Excellent";
        if (lower.Contains("good")) return "Good";
        if (lower.Contains("cautious") || lower.Contains("caution") || lower.Contains("neutral") || lower.Contains("wait")) return "Cautious";
        if (lower.Contains("bad") || lower.Contains("avoid") || lower.Contains("poor")) return "Bad";
        return fallback;
    }

    private static string NormalizePreferredStyle(string? raw, string swing, string positional)
    {
        string lower = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (lower.Contains("both")) return "Both";
        if (lower.Contains("swing")) return "Swing";
        if (lower.Contains("positional")) return "Positional";
        if (lower.Contains("avoid") || lower.Contains("none")) return "Avoid";

        bool swOk = swing is "Excellent" or "Good";
        bool posOk = positional is "Excellent" or "Good";
        if (swOk && posOk) return "Both";
        if (swOk) return "Swing";
        if (posOk) return "Positional";
        return "Avoid";
    }

    private static string GetJsonString(JsonElement root, string prop)
        => root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? string.Empty).Trim() : string.Empty;

    private static List<string> GetJsonStringList(JsonElement root, string prop, int maxItems)
    {
        var list = new List<string>();
        if (root.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
                    if (list.Count >= maxItems) break;
                }
            }
        }
        return list;
    }

    private static GeminiStockVerdictInfo BuildUnavailableGeminiVerdict(string symbol, string regime, string reason) => new()
    {
        Symbol = symbol,
        MarketRegime = regime,
        OverallRating = "Unavailable",
        SwingEntryRating = "Unavailable",
        PositionalEntryRating = "Unavailable",
        PreferredStyle = "None",
        AnalyzedByGemini = false,
        Summary = reason
    };

    private bool ShouldRefreshVerdictEntry(CachedVerdictEntry entry)
    {
        string todayIst = GetTodayIstKey();
        int refreshesToday = entry.LastRefreshDateIst == todayIst ? entry.RefreshesToday : 0;
        if (refreshesToday >= MaxLiveFetchesPerStockPerDay) return false;
        if (!entry.Verdict.AnalyzedByGemini) return true;
        return (DateTime.UtcNow - entry.CachedAtUtc) >= CacheTtl;
    }

    private static string BuildVerdictCacheKey(string symbol, string regime)
        => $"{symbol.Trim().ToUpperInvariant()}__{regime.Trim().ToLowerInvariant()}";

    private string GetVerdictDiskCachePath(string symbol, string regime)
    {
        string safeSym = Regex.Replace(symbol.ToUpperInvariant(), @"[^A-Z0-9]+", "_").Trim('_');
        string safeReg = Regex.Replace(regime.ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
        return Path.Combine(_cacheDir!, $"verdict_{safeSym}_{safeReg}.json");
    }

    private CachedVerdictEntry? GetCachedVerdictEntry(string symbol, string regime)
    {
        string key = BuildVerdictCacheKey(symbol, regime);
        if (_verdictCache.TryGetValue(key, out var mem)) return mem;
        if (string.IsNullOrWhiteSpace(_cacheDir)) return null;

        try
        {
            string path = GetVerdictDiskCachePath(symbol, regime);
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            var loaded = JsonSerializer.Deserialize<CachedVerdictEntry>(reader.ReadToEnd());
            if (loaded?.Verdict != null)
            {
                _verdictCache[key] = loaded;
                return loaded;
            }
        }
        catch
        {
            // Ignore unreadable cache file
        }
        return null;
    }

    private async Task SaveCachedVerdictToDiskAsync(string symbol, string regime, CachedVerdictEntry entry, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_cacheDir)) return;
        try
        {
            Directory.CreateDirectory(_cacheDir);
            string path = GetVerdictDiskCachePath(symbol, regime);
            string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            string json = JsonSerializer.Serialize(entry);
            await File.WriteAllTextAsync(tmp, json, ct);
            try
            {
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                await File.WriteAllTextAsync(path, json, ct);
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not persist Gemini verdict cache for {Symbol}", symbol);
        }
    }

    public async Task<StockIntelligenceReport> GetStockIntelligenceAsync(
        string symbol,
        string? companyName = null,
        bool forceRefresh = false,
        CancellationToken ct = default,
        bool allowGemini = false)
    {
        var existing = GetCachedEntry(symbol);
        if (existing != null && !ShouldRefreshEntry(existing, forceRefresh, allowGemini))
        {
            return existing.Report;
        }

        await _fetchGate.WaitAsync(ct);
        try
        {
            existing = GetCachedEntry(symbol);
            if (existing != null && !ShouldRefreshEntry(existing, forceRefresh, allowGemini))
            {
                return existing.Report;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(14));

            var newsTask = FetchNewsSentimentAsync(symbol, companyName, allowGemini, timeoutCts.Token);
            var finTask = FetchFinancialHealthMultiSourceAsync(symbol, timeoutCts.Token);
            await Task.WhenAll(newsTask, finTask);

            var report = new StockIntelligenceReport
            {
                Symbol = symbol,
                NewsSentiment = await newsTask,
                RecentFinancials = await finTask
            };

            string todayIst = GetTodayIstKey();
            int prevCount = (existing != null && existing.LastRefreshDateIst == todayIst)
                ? existing.RefreshesToday
                : 0;

            var newEntry = new CachedIntelligenceEntry
            {
                Report = report,
                CachedAtUtc = DateTime.UtcNow,
                LastRefreshDateIst = todayIst,
                RefreshesToday = prevCount + 1
            };

            _cache[symbol] = newEntry;
            await SaveCachedEntryToDiskAsync(symbol, newEntry, ct);
            return report;
        }
        finally
        {
            _fetchGate.Release();
        }
    }

    private bool ShouldRefreshEntry(CachedIntelligenceEntry entry, bool forceRefresh, bool allowGemini)
    {
        string todayIst = GetTodayIstKey();
        int refreshesToday = entry.LastRefreshDateIst == todayIst ? entry.RefreshesToday : 0;

        // Hard cap: NEVER fetch news or call Gemini more than twice per IST day per stock
        if (refreshesToday >= MaxLiveFetchesPerStockPerDay)
        {
            return false;
        }

        // Only upgrade heuristic news with Gemini AI when explicitly requested by user click
        if (allowGemini &&
            (_appSettings?.HasGeminiApiKey() ?? false) &&
            entry.Report.NewsSentiment != null &&
            !entry.Report.NewsSentiment.AnalyzedByAi &&
            entry.Report.NewsSentiment.Headlines.Count > 0)
        {
            return true;
        }

        // Self-heal partial Yahoo fallback caches (e.g. NBFC had Net Income from Yahoo but missed Revenue after a brief Screener 429)
        var fin = entry.Report.RecentFinancials;
        if (fin != null &&
            !string.Equals(fin.Rating, "Unavailable", StringComparison.OrdinalIgnoreCase) &&
            fin.DataSource.Contains("Yahoo", StringComparison.OrdinalIgnoreCase) &&
            !fin.LatestQuarterlyRevenueCr.HasValue &&
            fin.LatestQuarterlyNetIncomeCr.HasValue)
        {
            return true;
        }

        // Within the 12-hour window, reuse cached result even on Refresh Rankings to protect quota/cost
        if ((DateTime.UtcNow - entry.CachedAtUtc) < CacheTtl)
        {
            return false;
        }

        return true;
    }

    private CachedIntelligenceEntry? GetCachedEntry(string symbol)
    {
        if (_cache.TryGetValue(symbol, out var mem)) return mem;
        if (string.IsNullOrWhiteSpace(_cacheDir)) return null;

        try
        {
            string path = GetDiskCachePath(symbol);
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            string json = reader.ReadToEnd();
            var loaded = JsonSerializer.Deserialize<CachedIntelligenceEntry>(json);
            if (loaded?.Report != null)
            {
                _cache[symbol] = loaded;
                return loaded;
            }
        }
        catch
        {
            // Ignore unreadable cache file
        }
        return null;
    }

    private async Task SaveCachedEntryToDiskAsync(string symbol, CachedIntelligenceEntry entry, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_cacheDir)) return;
        try
        {
            Directory.CreateDirectory(_cacheDir);
            string path = GetDiskCachePath(symbol);
            string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            string json = JsonSerializer.Serialize(entry);
            await File.WriteAllTextAsync(tmp, json, ct);
            try
            {
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                await File.WriteAllTextAsync(path, json, ct);
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not persist intelligence cache for {Symbol}", symbol);
        }
    }

    private string GetDiskCachePath(string symbol)
    {
        string safe = Regex.Replace(symbol.ToUpperInvariant(), @"[^A-Z0-9]+", "_").Trim('_');
        return Path.Combine(_cacheDir!, $"{safe}.json");
    }

    private static string GetTodayIstKey() => YahooFinanceMarketDataProvider.GetIstNow().ToString("yyyy-MM-dd");

    // ==================== 1. FRESH NEWS SCOURING + GEMINI AI ANALYSIS ====================

    private async Task<StockNewsSentimentInfo> FetchNewsSentimentAsync(string symbol, string? companyName, bool allowGemini, CancellationToken ct)
    {
        var googleTask = TryFetchGoogleNewsRssAsync(symbol, companyName, ct);
        var yahooTask = TryFetchYahooNewsAsync(symbol, ct);
        await Task.WhenAll(googleTask, yahooTask);

        var combined = new List<StockNewsHeadline>();
        combined.AddRange(await yahooTask);
        combined.AddRange(await googleTask);

        var freshPool = FilterToFreshRelevantHeadlines(symbol, companyName, combined, DateTime.UtcNow);

        if (freshPool.Count == 0)
        {
            return new StockNewsSentimentInfo
            {
                Symbol = symbol,
                Rating = "Neutral",
                SentimentScore = 0,
                IsTrending = false,
                AnalyzedByAi = false,
                DataSource = "Google News + Yahoo Finance (Last 21d)",
                Summary = "No fresh stock-specific news found in the last 21 days (stale older articles excluded).",
                FetchedAtUtc = DateTime.UtcNow
            };
        }

        // ONLY invoke Google Gemini AI when explicitly requested by user action (prevents HTTP 429 rate limits)
        var geminiKey = allowGemini ? _appSettings?.GetGeminiApiKey() : null;
        if (!string.IsNullOrWhiteSpace(geminiKey))
        {
            var aiResult = await TryAnalyzeNewsWithGeminiAsync(symbol, companyName, freshPool, geminiKey, _appSettings!.GetGeminiModel(), ct);
            if (aiResult != null)
            {
                return aiResult;
            }
        }

        var heuristic = ClassifyNewsSentiment(symbol, freshPool);
        heuristic.AnalyzedByAi = false;
        heuristic.DataSource = "Google News + Yahoo (14d · Heuristic)";
        return heuristic;
    }

    public static List<StockNewsHeadline> FilterToFreshRelevantHeadlines(
        string symbol,
        string? companyName,
        IEnumerable<StockNewsHeadline> rawHeadlines,
        DateTime nowUtc)
    {
        // 1. Deduplicate by normalized title prefix
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduped = new List<StockNewsHeadline>();
        foreach (var h in rawHeadlines.OrderByDescending(x => x.PublishedAtUtc ?? DateTime.MinValue))
        {
            if (string.IsNullOrWhiteSpace(h.Title)) continue;
            string norm = Regex.Replace(h.Title.ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
            if (string.IsNullOrWhiteSpace(norm)) continue;
            string key = norm.Length > 48 ? norm[..48] : norm;
            if (seen.Add(key))
            {
                deduped.Add(h);
            }
        }

        // 2. Strictly exclude old news (> MaxAllowedNewsDays = 21 days), preferring <= 14 days
        var within14d = deduped
            .Where(h => h.PublishedAtUtc.HasValue && (nowUtc - h.PublishedAtUtc.Value).TotalDays <= PrimaryFreshDays)
            .ToList();
        var fresh = within14d.Count > 0
            ? within14d
            : deduped
                .Where(h => h.PublishedAtUtc.HasValue && (nowUtc - h.PublishedAtUtc.Value).TotalDays <= MaxAllowedNewsDays)
                .ToList();

        if (fresh.Count == 0) return fresh;

        // 3. Prefer headlines explicitly mentioning the ticker or company name
        string ticker = symbol.Replace(".NS", "", StringComparison.OrdinalIgnoreCase)
            .Replace(".BO", "", StringComparison.OrdinalIgnoreCase);
        string cleanName = CleanCompanyNameForQuery(companyName);
        string firstWord = cleanName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? ticker;

        var relevant = fresh.Where(h =>
            h.Title.Contains(ticker, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(cleanName) && h.Title.Contains(cleanName, StringComparison.OrdinalIgnoreCase)) ||
            (firstWord.Length >= 4 && h.Title.Contains(firstWord, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var finalPool = relevant.Count >= 1 ? relevant : fresh;
        return finalPool.Take(10).ToList();
    }

    private async Task<StockNewsSentimentInfo?> TryAnalyzeNewsWithGeminiAsync(
        string symbol,
        string? companyName,
        List<StockNewsHeadline> headlines,
        string apiKey,
        string model,
        CancellationToken ct)
    {
        await _geminiGate.WaitAsync(ct);
        try
        {
            string displayCompany = string.IsNullOrWhiteSpace(companyName) ? symbol : $"{companyName} ({symbol})";
            var sb = new StringBuilder();
            sb.AppendLine($"You are an expert Indian NSE/BSE equity research analyst. Analyze the REAL financial and shareholder meaning of these recent headlines (last 14 days) for {displayCompany}.");
            sb.AppendLine("Do NOT just match surface keywords — judge actual business/price impact:");
            sb.AppendLine("- 'Extremely Good News' (score 55..100): blockbuster earnings beat, major order win, regulatory/USFDA approval, share buyback/bonus, strong promoter buying, major analyst upgrade.");
            sb.AppendLine("- 'Good News' (score 15..54): steady growth, expansion, healthy rebound, positive broker note, contract/partnership.");
            sb.AppendLine("- 'Neutral' (score -14..14): routine market wrap, mixed signals, minor profit booking after a rally, or unrelated mention.");
            sb.AppendLine("- 'Bad News' (score -54..-15): earnings miss, margin pressure, target/fair-value cut, slowdown, tax/regulatory notice.");
            sb.AppendLine("- 'Extremely Bad News' (score -100..-55): fraud/scam, SEBI/RBI ban, ED/CBI raid, auditor resignation, default, profit collapse, major operational crisis.");
            sb.AppendLine();
            sb.AppendLine("Return STRICT JSON with exact keys:");
            sb.AppendLine(@"{""rating"":""Extremely Good News|Good News|Neutral|Bad News|Extremely Bad News"",""sentimentScore"":0,""isTrending"":false,""summary"":""1-2 concise sentences explaining why."",""headlineLabels"":[""Positive|Negative|Neutral""]}");
            sb.AppendLine();
            sb.AppendLine("Headlines (newest first):");
            for (int i = 0; i < headlines.Count; i++)
            {
                string dt = headlines[i].PublishedAtUtc?.ToString("dd MMM yyyy") ?? "Recent";
                sb.AppendLine($"{i + 1}. [{dt} | {headlines[i].Source}] {headlines[i].Title}");
            }

            var (aiJsonText, usedModel, _) = await SendGeminiGenerateContentAsync(
                sb.ToString(),
                temperature: 0.1,
                apiKey,
                model,
                symbol,
                ct);

            if (string.IsNullOrWhiteSpace(aiJsonText)) return null;

            return TryParseGeminiNewsAnalysis(aiJsonText, symbol, headlines, usedModel);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Gemini news analysis failed for {Symbol}; using local fallback.", symbol);
            return null;
        }
        finally
        {
            _geminiGate.Release();
        }
    }

    private static readonly string[] GeminiFallbackModels =
    {
        "gemini-3-flash-preview",
        "gemini-3.1-flash-lite",
        "gemini-flash-latest"
    };

    private async Task<(string? Text, string ModelUsed, string? ErrorMessage)> SendGeminiGenerateContentAsync(
        string prompt,
        double temperature,
        string apiKey,
        string preferredModel,
        string symbol,
        CancellationToken ct)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(preferredModel))
        {
            candidates.Add(preferredModel.Trim());
        }
        foreach (var fb in GeminiFallbackModels)
        {
            if (!candidates.Contains(fb, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(fb);
            }
        }

        string serializedBody = JsonSerializer.Serialize(new
        {
            contents = new[]
            {
                new { parts = new[] { new { text = prompt } } }
            },
            generationConfig = new
            {
                temperature,
                responseMimeType = "application/json"
            }
        });

        string? lastError = null;
        int rateLimitHits = 0;
        foreach (var candidateModel in candidates)
        {
            string url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(candidateModel)}:generateContent?key={Uri.EscapeDataString(apiKey)}";
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(serializedBody, Encoding.UTF8, "application/json")
            };

            using var resp = await _httpClientAccessor().SendAsync(req, ct);
            int statusCode = (int)resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
            {
                lastError = statusCode == 429
                    ? "Gemini rate limit reached (HTTP 429). Please wait 30–60 seconds and click '✨ Gemini Analysis' again."
                    : $"Gemini API ({candidateModel}) returned HTTP {statusCode}.";
                _logger.LogWarning("Gemini API returned HTTP {Status} for {Symbol} on model {Model}", statusCode, symbol, candidateModel);
                if (statusCode == 429)
                {
                    rateLimitHits++;
                    // Try at most one alternate flash-lite model on 429, then stop immediately to avoid piling onto rate limits
                    if (rateLimitHits >= 2)
                    {
                        return (null, candidateModel, lastError);
                    }
                    continue;
                }
                if (statusCode is 404 or 503 or 500)
                {
                    continue;
                }
                return (null, candidateModel, lastError);
            }

            string respJson = await resp.Content.ReadAsStringAsync(ct);
            using var outerDoc = JsonDocument.Parse(respJson);
            if (!outerDoc.RootElement.TryGetProperty("candidates", out var cands) || cands.GetArrayLength() == 0)
            {
                lastError = $"Gemini ({candidateModel}) returned no candidate response.";
                continue;
            }

            if (cands[0].TryGetProperty("content", out var contentEl) &&
                contentEl.TryGetProperty("parts", out var partsEl) &&
                partsEl.GetArrayLength() > 0 &&
                partsEl[0].TryGetProperty("text", out var textEl))
            {
                string? aiJsonText = textEl.GetString();
                if (!string.IsNullOrWhiteSpace(aiJsonText))
                {
                    return (aiJsonText, candidateModel, null);
                }
            }

            lastError = $"Gemini ({candidateModel}) returned empty text.";
        }

        return (null, preferredModel, lastError ?? "Gemini request failed.");
    }

    public static StockNewsSentimentInfo? TryParseGeminiNewsAnalysis(
        string aiJsonText,
        string symbol,
        List<StockNewsHeadline> headlines,
        string model)
    {
        try
        {
            // Strip optional markdown code fences if present
            string cleaned = aiJsonText.Trim();
            if (cleaned.StartsWith("```", StringComparison.Ordinal))
            {
                int firstNl = cleaned.IndexOf('\n');
                int lastFence = cleaned.LastIndexOf("```", StringComparison.Ordinal);
                if (firstNl > 0 && lastFence > firstNl)
                {
                    cleaned = cleaned[(firstNl + 1)..lastFence].Trim();
                }
            }

            using var doc = JsonDocument.Parse(cleaned);
            var root = doc.RootElement;

            string rawRating = root.TryGetProperty("rating", out var rProp) && rProp.ValueKind == JsonValueKind.String
                ? rProp.GetString() ?? "Neutral"
                : "Neutral";

            int score = root.TryGetProperty("sentimentScore", out var sProp) && sProp.ValueKind == JsonValueKind.Number
                ? Math.Clamp(sProp.GetInt32(), -100, 100)
                : 0;

            string rating = NormalizeNewsRating(rawRating, score);
            string summary = root.TryGetProperty("summary", out var sumProp) && sumProp.ValueKind == JsonValueKind.String
                ? sumProp.GetString() ?? ""
                : "";

            var now = DateTime.UtcNow;
            int recent7d = headlines.Count(h => h.PublishedAtUtc.HasValue && (now - h.PublishedAtUtc.Value).TotalDays <= 7.0);
            bool aiTrending = root.TryGetProperty("isTrending", out var trProp) && trProp.ValueKind == JsonValueKind.True;
            bool isTrending = aiTrending || recent7d >= 3 || (recent7d >= 2 && Math.Abs(score) >= 40);

            if (root.TryGetProperty("headlineLabels", out var labelsProp) && labelsProp.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (var lblEl in labelsProp.EnumerateArray())
                {
                    if (idx >= headlines.Count) break;
                    string lbl = lblEl.GetString() ?? "Neutral";
                    headlines[idx].SentimentLabel = lbl.Equals("Positive", StringComparison.OrdinalIgnoreCase)
                        ? "Positive"
                        : lbl.Equals("Negative", StringComparison.OrdinalIgnoreCase)
                            ? "Negative"
                            : "Neutral";
                    idx++;
                }
            }

            int pos = headlines.Count(h => h.SentimentLabel == "Positive");
            int neg = headlines.Count(h => h.SentimentLabel == "Negative");
            int neu = headlines.Count - pos - neg;

            return new StockNewsSentimentInfo
            {
                Symbol = symbol,
                Rating = rating,
                SentimentScore = score,
                IsTrending = isTrending,
                RecentHeadlines7d = recent7d,
                TotalHeadlines = headlines.Count,
                PositiveCount = pos,
                NegativeCount = neg,
                NeutralCount = neu,
                AnalyzedByAi = true,
                DataSource = $"Gemini AI ({model}) · Fresh 14d News",
                Summary = string.IsNullOrWhiteSpace(summary)
                    ? $"Gemini AI analyzed {headlines.Count} recent headlines ({pos} positive, {neg} negative): {rating}."
                    : summary,
                FetchedAtUtc = DateTime.UtcNow,
                Headlines = headlines.Take(6).ToList()
            };
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeNewsRating(string raw, int score)
    {
        string lower = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (lower.Contains("extremely good")) return "Extremely Good News";
        if (lower.Contains("extremely bad")) return "Extremely Bad News";
        if (lower.Contains("good")) return "Good News";
        if (lower.Contains("bad")) return "Bad News";
        if (lower.Contains("neutral")) return "Neutral";

        return score >= 50 ? "Extremely Good News"
            : score >= 12 ? "Good News"
            : score <= -50 ? "Extremely Bad News"
            : score <= -12 ? "Bad News"
            : "Neutral";
    }

    private async Task<List<StockNewsHeadline>> TryFetchGoogleNewsRssAsync(string symbol, string? companyName, CancellationToken ct)
    {
        var results = new List<StockNewsHeadline>();
        try
        {
            string ticker = symbol.Replace(".NS", "", StringComparison.OrdinalIgnoreCase)
                .Replace(".BO", "", StringComparison.OrdinalIgnoreCase);
            string cleanName = CleanCompanyNameForQuery(companyName);
            string query = !string.IsNullOrWhiteSpace(cleanName) && !cleanName.Equals(ticker, StringComparison.OrdinalIgnoreCase)
                ? $"(\"{cleanName}\" OR {ticker}) stock share India when:14d"
                : $"{ticker} NSE stock share India when:14d";

            string url = $"https://news.google.com/rss/search?q={Uri.EscapeDataString(query)}&hl=en-IN&gl=IN&ceid=IN:en";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");

            using var resp = await _httpClientAccessor().SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return results;

            string xmlStr = await resp.Content.ReadAsStringAsync(ct);
            var doc = XDocument.Parse(xmlStr);
            foreach (var item in doc.Descendants("item").Take(15))
            {
                string rawTitle = item.Element("title")?.Value?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(rawTitle)) continue;

                string source = item.Element("source")?.Value?.Trim() ?? "Google News";
                string title = rawTitle;
                int dashIdx = rawTitle.LastIndexOf(" - ", StringComparison.Ordinal);
                if (dashIdx > 10)
                {
                    if (string.IsNullOrWhiteSpace(source) || source == "Google News")
                    {
                        source = rawTitle[(dashIdx + 3)..].Trim();
                    }
                    title = rawTitle[..dashIdx].Trim();
                }

                string link = item.Element("link")?.Value?.Trim() ?? string.Empty;
                DateTime? pubUtc = null;
                string pubRaw = item.Element("pubDate")?.Value?.Trim() ?? string.Empty;
                if (DateTimeOffset.TryParse(pubRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                {
                    pubUtc = dto.UtcDateTime;
                }

                var (score, label) = ScoreHeadline(title);
                results.Add(new StockNewsHeadline
                {
                    Title = title,
                    Source = source,
                    Url = link,
                    PublishedAtUtc = pubUtc,
                    HeadlineScore = score,
                    SentimentLabel = label
                });
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Google News RSS fetch failed for {Symbol}", symbol);
        }

        return results;
    }

    private async Task<List<StockNewsHeadline>> TryFetchYahooNewsAsync(string symbol, CancellationToken ct)
    {
        var results = new List<StockNewsHeadline>();
        try
        {
            string url = $"https://query1.finance.yahoo.com/v1/finance/search?q={Uri.EscapeDataString(symbol)}&quotesCount=1&newsCount=10";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            req.Headers.Add("Accept", "application/json");

            using var resp = await _httpClientAccessor().SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return results;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("news", out var newsArr) || newsArr.ValueKind != JsonValueKind.Array)
            {
                return results;
            }

            foreach (var item in newsArr.EnumerateArray())
            {
                string title = item.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(title)) continue;

                string publisher = item.TryGetProperty("publisher", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "Yahoo Finance" : "Yahoo Finance";
                string link = item.TryGetProperty("link", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? string.Empty : string.Empty;
                DateTime? pubUtc = null;
                if (item.TryGetProperty("providerPublishTime", out var ts) && ts.ValueKind == JsonValueKind.Number)
                {
                    pubUtc = DateTimeOffset.FromUnixTimeSeconds(ts.GetInt64()).UtcDateTime;
                }

                var (score, label) = ScoreHeadline(title);
                results.Add(new StockNewsHeadline
                {
                    Title = title,
                    Source = publisher,
                    Url = link,
                    PublishedAtUtc = pubUtc,
                    HeadlineScore = score,
                    SentimentLabel = label
                });
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Yahoo News fetch failed for {Symbol}", symbol);
        }

        return results;
    }

    public static (int Score, string Label) ScoreHeadline(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return (0, "Neutral");
        string lower = title.ToLowerInvariant();
        int strongPos = 0;
        int modPos = 0;
        int strongNeg = 0;
        int modNeg = 0;

        foreach (var (phrase, weight) in StrongPositivePhrases)
        {
            if (lower.Contains(phrase, StringComparison.Ordinal))
                strongPos += weight;
        }
        foreach (var (phrase, weight) in ModeratePositivePhrases)
        {
            if (ContainsWholePhrase(lower, phrase))
                modPos += weight;
        }
        foreach (var (phrase, weight) in StrongNegativePhrases)
        {
            if (lower.Contains(phrase, StringComparison.Ordinal))
                strongNeg += weight;
        }
        foreach (var (phrase, weight) in ModerateNegativePhrases)
        {
            if (ContainsWholePhrase(lower, phrase))
                modNeg += weight;
        }

        int posTotal = strongPos + Math.Min(34, modPos);
        int negTotal = strongNeg + Math.Max(-34, modNeg);
        int score = posTotal + negTotal;

        if (NegationBeforePositiveRegex.IsMatch(lower) && score > 0)
        {
            score = -Math.Max(20, score);
        }

        score = Math.Clamp(score, -100, 100);
        string label = score >= 12 ? "Positive" : score <= -12 ? "Negative" : "Neutral";
        return (score, label);
    }

    public static StockNewsSentimentInfo ClassifyNewsSentiment(string symbol, IReadOnlyList<StockNewsHeadline> headlines)
    {
        if (headlines == null || headlines.Count == 0)
        {
            return new StockNewsSentimentInfo
            {
                Symbol = symbol,
                Rating = "Neutral",
                SentimentScore = 0,
                IsTrending = false,
                Summary = "No recent stock-specific news headlines detected in the last 14–21 days."
            };
        }

        var now = DateTime.UtcNow;
        double weightedSum = 0;
        double totalWeight = 0;
        int recent7d = 0;
        int pos = 0;
        int neg = 0;
        int neu = 0;

        foreach (var h in headlines)
        {
            int sc = h.HeadlineScore;
            string lbl = h.SentimentLabel;
            if (sc == 0 && lbl == "Neutral")
            {
                (sc, lbl) = ScoreHeadline(h.Title);
                h.HeadlineScore = sc;
                h.SentimentLabel = lbl;
            }

            if (lbl == "Positive") pos++;
            else if (lbl == "Negative") neg++;
            else neu++;

            double ageDays = h.PublishedAtUtc.HasValue ? Math.Max(0, (now - h.PublishedAtUtc.Value).TotalDays) : 7.0;
            if (ageDays <= 7.0) recent7d++;

            double recencyWeight = ageDays <= 2.0 ? 1.7
                : ageDays <= 7.0 ? 1.3
                : 0.9;

            double intensityWeight = sc == 0 ? 0.35 : 1.0;
            double w = recencyWeight * intensityWeight;
            weightedSum += sc * w;
            totalWeight += w;
        }

        int finalScore = totalWeight > 0
            ? Math.Clamp((int)Math.Round(weightedSum / totalWeight), -100, 100)
            : 0;

        if (pos >= 3 && neg == 0 && finalScore >= 36) finalScore = Math.Min(100, finalScore + 14);
        if (neg >= 3 && pos == 0 && finalScore <= -36) finalScore = Math.Max(-100, finalScore - 14);

        string rating = finalScore >= 50 ? "Extremely Good News"
            : finalScore >= 12 ? "Good News"
            : finalScore <= -50 ? "Extremely Bad News"
            : finalScore <= -12 ? "Bad News"
            : "Neutral";

        bool isTrending = recent7d >= 3 || (recent7d >= 2 && Math.Abs(finalScore) >= 35);
        string trendPrefix = isTrending ? $"Trending ({recent7d} headlines in 7d)" : $"{headlines.Count} fresh headlines (14d)";
        string summary = $"{trendPrefix}: {pos} positive, {neg} negative, {neu} neutral · Verdict: {rating}.";

        return new StockNewsSentimentInfo
        {
            Symbol = symbol,
            Rating = rating,
            SentimentScore = finalScore,
            IsTrending = isTrending,
            RecentHeadlines7d = recent7d,
            TotalHeadlines = headlines.Count,
            PositiveCount = pos,
            NegativeCount = neg,
            NeutralCount = neu,
            Summary = summary,
            FetchedAtUtc = DateTime.UtcNow,
            Headlines = headlines.Take(6).ToList()
        };
    }

    // ==================== 2. MULTI-SOURCE RECENT FINANCIALS (SCREENER.IN + YAHOO) ====================

    private async Task<StockFinancialHealthInfo> FetchFinancialHealthMultiSourceAsync(string symbol, CancellationToken ct)
    {
        // Primary: Screener.in (near-100% NSE/BSE coverage with latest Indian quarterly filings)
        var screenerInput = await TryFetchScreenerFinancialsAsync(symbol, ct);
        if (screenerInput != null && HasCoreFinancialData(screenerInput))
        {
            // If Screener missed operating cash flow or P/E, we still have complete Screener data;
            // evaluate directly for speed without unnecessary extra Yahoo calls!
            return EvaluateFinancialHealth(symbol, screenerInput);
        }

        // Secondary fallback: Yahoo Finance Fundamentals Timeseries
        var yahooInput = await TryFetchYahooFinancialsAsync(symbol, ct);
        if (yahooInput != null && HasCoreFinancialData(yahooInput))
        {
            return EvaluateFinancialHealth(symbol, yahooInput);
        }

        return BuildUnavailableFinancials(symbol);
    }

    private static bool HasCoreFinancialData(FinancialMetricsInput input)
    {
        return input.LatestQuarterlyRevenue.HasValue || input.LatestQuarterlyNetIncome.HasValue ||
               input.LatestAnnualRevenue.HasValue || input.LatestAnnualNetIncome.HasValue;
    }

    private async Task<FinancialMetricsInput?> TryFetchScreenerFinancialsAsync(string symbol, CancellationToken ct)
    {
        string ticker = symbol.Replace(".NS", "", StringComparison.OrdinalIgnoreCase)
            .Replace(".BO", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
        if (string.IsNullOrWhiteSpace(ticker) || ticker.StartsWith("^")) return null;

        await _screenerGate.WaitAsync(ct);
        try
        {
            string[] urls =
            {
                $"https://www.screener.in/company/{Uri.EscapeDataString(ticker)}/consolidated/",
                $"https://www.screener.in/company/{Uri.EscapeDataString(ticker)}/"
            };

            for (int u = 0; u < urls.Length; u++)
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, urls[u]);
                        req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                        req.Headers.Add("Accept", "text/html,application/xhtml+xml");

                        using var resp = await _httpClientAccessor().SendAsync(req, ct);
                        if ((int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500)
                        {
                            if (attempt == 0) { await Task.Delay(800, ct); continue; }
                            break;
                        }
                        if (!resp.IsSuccessStatusCode) break;

                        string html = await resp.Content.ReadAsStringAsync(ct);
                        var parsed = ParseScreenerHtml(html, u == 0 ? "Screener.in (Consolidated)" : "Screener.in (Standalone)");
                        if (parsed != null && HasCoreFinancialData(parsed))
                        {
                            return parsed;
                        }
                        break;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        _logger.LogDebug(ex, "Screener.in fetch attempt {Attempt} failed for {Symbol}", attempt + 1, symbol);
                        if (attempt == 0) await Task.Delay(500, ct);
                    }
                }
            }
        }
        finally
        {
            _screenerGate.Release();
        }

        return null;
    }

    public static FinancialMetricsInput? ParseScreenerHtml(string html, string sourceLabel = "Screener.in")
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        var input = new FinancialMetricsInput { DataSource = sourceLabel };

        // 1. Top Ratios (Stock P/E, ROCE, ROE)
        var topMatch = Regex.Match(html, @"<ul id=""top-ratios"">(.*?)</ul>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (topMatch.Success)
        {
            foreach (Match m in ScreenerRatioItemRegex.Matches(topMatch.Groups[1].Value))
            {
                string name = WebUtility.HtmlDecode(m.Groups["name"].Value).Trim();
                decimal? val = TryParseIndianDecimal(m.Groups["val"].Value);
                if (!val.HasValue) continue;

                if (name.Equals("Stock P/E", StringComparison.OrdinalIgnoreCase)) input.TrailingPe = Math.Round(val.Value, 1);
                else if (name.Equals("ROCE", StringComparison.OrdinalIgnoreCase)) input.RocePct = Math.Round(val.Value, 1);
                else if (name.Equals("ROE", StringComparison.OrdinalIgnoreCase)) input.RoePct = Math.Round(val.Value, 1);
            }
        }

        // 2. Quarterly Results table (values in ₹ Crores -> multiply by 10,000,000 to normalize to ₹ INR)
        var (qDates, qRows) = ParseScreenerTable(html, "quarters");
        if (qDates.Count > 0 && qRows.Count > 0)
        {
            input.LatestPeriod = qDates[^1];

            var salesRow = FindScreenerRow(qRows, "Sales", "Revenue", "Interest Earned");
            if (salesRow != null && salesRow.Count > 0)
            {
                input.LatestQuarterlyRevenue = salesRow[^1] * 10_000_000m;
                if (salesRow.Count >= 5) input.PriorYearQuarterlyRevenue = salesRow[^5] * 10_000_000m;
                else if (salesRow.Count >= 2) input.PriorYearQuarterlyRevenue = salesRow[0] * 10_000_000m;
            }

            var opRow = FindScreenerRow(qRows, "Operating Profit", "Financing Profit");
            if (opRow != null && opRow.Count > 0)
            {
                input.LatestQuarterlyOperatingIncome = opRow[^1] * 10_000_000m;
            }

            // Banks & NBFCs use Financing Profit / Interest Earned / Gross NPA rows on Screener.in
            if (FindScreenerRow(qRows, "Financing Profit", "Financing Margin", "Interest Earned", "Gross NPA", "Net NPA") != null)
            {
                input.IsFinancialInstitution = true;
            }

            var netRow = FindScreenerRow(qRows, "Net Profit");
            if (netRow != null && netRow.Count > 0)
            {
                input.LatestQuarterlyNetIncome = netRow[^1] * 10_000_000m;
                if (netRow.Count >= 5) input.PriorYearQuarterlyNetIncome = netRow[^5] * 10_000_000m;
                else if (netRow.Count >= 2) input.PriorYearQuarterlyNetIncome = netRow[0] * 10_000_000m;

                var recent4 = netRow.TakeLast(4).ToList();
                input.RecentQuartersChecked = recent4.Count;
                input.RecentLossQuartersCount = recent4.Count(v => v <= 0m);
            }
        }

        // 3. Profit & Loss annual fallback if quarterly missing
        var (plDates, plRows) = ParseScreenerTable(html, "profit-loss");
        if (plRows.Count > 0)
        {
            // Exclude TTM column if present when looking for annual YoY
            bool hasTtm = plDates.Count > 0 && plDates[^1].Equals("TTM", StringComparison.OrdinalIgnoreCase);
            int annualEndOffset = hasTtm ? 1 : 0;

            var aSales = FindScreenerRow(plRows, "Sales", "Revenue");
            if (aSales != null && aSales.Count > annualEndOffset)
            {
                int idx = aSales.Count - 1 - annualEndOffset;
                input.LatestAnnualRevenue = aSales[idx] * 10_000_000m;
                if (idx >= 1) input.PriorAnnualRevenue = aSales[idx - 1] * 10_000_000m;
            }

            var aNet = FindScreenerRow(plRows, "Net Profit");
            if (aNet != null && aNet.Count > annualEndOffset)
            {
                int idx = aNet.Count - 1 - annualEndOffset;
                input.LatestAnnualNetIncome = aNet[idx] * 10_000_000m;
                if (idx >= 1) input.PriorAnnualNetIncome = aNet[idx - 1] * 10_000_000m;
            }
        }

        // 4. Balance Sheet (Borrowings + Equity Capital + Reserves)
        var (_, bsRows) = ParseScreenerTable(html, "balance-sheet");
        if (bsRows.Count > 0)
        {
            var borrowings = FindScreenerRow(bsRows, "Borrowings");
            var eqCap = FindScreenerRow(bsRows, "Equity Capital");
            var reserves = FindScreenerRow(bsRows, "Reserves");

            if (borrowings != null && borrowings.Count > 0)
                input.TotalDebt = borrowings[^1] * 10_000_000m;

            decimal equityCr = 0m;
            bool hasEquity = false;
            if (eqCap != null && eqCap.Count > 0) { equityCr += eqCap[^1]; hasEquity = true; }
            if (reserves != null && reserves.Count > 0) { equityCr += reserves[^1]; hasEquity = true; }
            if (hasEquity) input.StockholdersEquity = equityCr * 10_000_000m;
        }

        // 5. Cash Flow (Cash from Operating Activity)
        var (_, cfRows) = ParseScreenerTable(html, "cash-flow");
        if (cfRows.Count > 0)
        {
            var ocf = FindScreenerRow(cfRows, "Cash from Operating Activity");
            if (ocf != null && ocf.Count > 0)
            {
                input.OperatingCashFlow = ocf[^1] * 10_000_000m;
            }
        }

        return HasCoreFinancialData(input) ? input : null;
    }

    private static (List<string> Headers, Dictionary<string, List<decimal>> Rows) ParseScreenerTable(string html, string sectionId)
    {
        var headers = new List<string>();
        var rows = new Dictionary<string, List<decimal>>(StringComparer.OrdinalIgnoreCase);

        var secMatch = Regex.Match(
            html,
            $@"<section id=""{Regex.Escape(sectionId)}"".*?<table.*?>(.*?)</table>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (!secMatch.Success) return (headers, rows);

        string tableHtml = secMatch.Groups[1].Value;

        // Parse header dates
        var theadMatch = Regex.Match(tableHtml, @"<thead>(.*?)</thead>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (theadMatch.Success)
        {
            var thMatches = Regex.Matches(theadMatch.Groups[1].Value, @"<th[^>]*>(.*?)</th>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            for (int i = 1; i < thMatches.Count; i++)
            {
                string col = CleanHtmlText(thMatches[i].Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(col)) headers.Add(col);
            }
        }

        // Parse body rows
        var tbodyMatch = Regex.Match(tableHtml, @"<tbody>(.*?)</tbody>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (!tbodyMatch.Success) return (headers, rows);

        foreach (Match tr in Regex.Matches(tbodyMatch.Groups[1].Value, @"<tr[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var tdMatches = Regex.Matches(tr.Groups[1].Value, @"<td[^>]*>(.*?)</td>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (tdMatches.Count < 2) continue;

            string label = CleanHtmlText(tdMatches[0].Groups[1].Value).TrimEnd('+', ' ');
            if (string.IsNullOrWhiteSpace(label)) continue;

            var vals = new List<decimal>();
            for (int i = 1; i < tdMatches.Count; i++)
            {
                var parsed = TryParseIndianDecimal(CleanHtmlText(tdMatches[i].Groups[1].Value));
                if (parsed.HasValue) vals.Add(parsed.Value);
            }

            if (vals.Count > 0 && !rows.ContainsKey(label))
            {
                rows[label] = vals;
            }
        }

        return (headers, rows);
    }

    private static List<decimal>? FindScreenerRow(Dictionary<string, List<decimal>> rows, params string[] candidates)
    {
        foreach (var c in candidates)
        {
            if (rows.TryGetValue(c, out var exact)) return exact;
        }
        foreach (var c in candidates)
        {
            var match = rows.FirstOrDefault(kv => kv.Key.StartsWith(c, StringComparison.OrdinalIgnoreCase));
            if (match.Value != null) return match.Value;
        }
        return null;
    }

    private static string CleanHtmlText(string raw)
    {
        string noTags = HtmlTagRegex.Replace(raw, " ");
        string decoded = WebUtility.HtmlDecode(noTags).Replace('\u00A0', ' ');
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }

    private static decimal? TryParseIndianDecimal(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string cleaned = raw.Replace(",", "").Replace("%", "").Replace("₹", "").Trim();
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned == "-" || cleaned == "--") return null;
        return decimal.TryParse(cleaned, NumberStyles.Any, CultureInfo.InvariantCulture, out var val) ? val : null;
    }

    private async Task<FinancialMetricsInput?> TryFetchYahooFinancialsAsync(string symbol, CancellationToken ct)
    {
        try
        {
            long p2 = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds();
            long p1 = DateTimeOffset.UtcNow.AddYears(-3).ToUnixTimeSeconds();
            const string types =
                "quarterlyTotalRevenue,quarterlyNetIncome,quarterlyOperatingIncome," +
                "annualTotalRevenue,annualNetIncome,annualOperatingCashFlow," +
                "quarterlyTotalDebt,quarterlyStockholdersEquity,annualTotalDebt,annualStockholdersEquity,trailingPeRatio";

            string url = $"https://query1.finance.yahoo.com/ws/fundamentals-timeseries/v1/finance/timeseries/{Uri.EscapeDataString(symbol)}?type={types}&period1={p1}&period2={p2}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            req.Headers.Add("Accept", "application/json");

            using var resp = await _httpClientAccessor().SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("timeseries", out var ts) ||
                !ts.TryGetProperty("result", out var results) ||
                results.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var seriesMap = new Dictionary<string, List<(string Date, decimal Value)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in results.EnumerateArray())
            {
                if (!item.TryGetProperty("meta", out var meta) ||
                    !meta.TryGetProperty("type", out var typeArr) ||
                    typeArr.GetArrayLength() == 0)
                {
                    continue;
                }

                string metricName = typeArr[0].GetString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(metricName) ||
                    !item.TryGetProperty(metricName, out var arr) ||
                    arr.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var pts = new List<(string Date, decimal Value)>();
                foreach (var entry in arr.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    string asOf = entry.TryGetProperty("asOfDate", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
                    if (entry.TryGetProperty("reportedValue", out var rv) &&
                        rv.ValueKind == JsonValueKind.Object &&
                        rv.TryGetProperty("raw", out var raw) &&
                        raw.ValueKind == JsonValueKind.Number)
                    {
                        pts.Add((asOf, raw.GetDecimal()));
                    }
                }

                if (pts.Count > 0)
                {
                    seriesMap[metricName] = pts.OrderBy(p => p.Date, StringComparer.Ordinal).ToList();
                }
            }

            if (seriesMap.Count == 0) return null;

            var input = new FinancialMetricsInput { DataSource = "Yahoo Finance Fundamentals" };

            if (seriesMap.TryGetValue("quarterlyTotalRevenue", out var qRev) && qRev.Count > 0)
            {
                input.LatestPeriod = qRev[^1].Date;
                input.LatestQuarterlyRevenue = qRev[^1].Value;
                if (qRev.Count >= 5) input.PriorYearQuarterlyRevenue = qRev[^5].Value;
                else if (qRev.Count >= 2) input.PriorYearQuarterlyRevenue = qRev[0].Value;
            }

            if (seriesMap.TryGetValue("quarterlyNetIncome", out var qNi) && qNi.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(input.LatestPeriod)) input.LatestPeriod = qNi[^1].Date;
                input.LatestQuarterlyNetIncome = qNi[^1].Value;
                if (qNi.Count >= 5) input.PriorYearQuarterlyNetIncome = qNi[^5].Value;
                else if (qNi.Count >= 2) input.PriorYearQuarterlyNetIncome = qNi[0].Value;

                var recent4 = qNi.TakeLast(4).ToList();
                input.RecentQuartersChecked = recent4.Count;
                input.RecentLossQuartersCount = recent4.Count(p => p.Value <= 0m);
            }

            if (seriesMap.TryGetValue("quarterlyOperatingIncome", out var qOp) && qOp.Count > 0)
                input.LatestQuarterlyOperatingIncome = qOp[^1].Value;

            if (seriesMap.TryGetValue("annualTotalRevenue", out var aRev) && aRev.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(input.LatestPeriod)) input.LatestPeriod = aRev[^1].Date;
                input.LatestAnnualRevenue = aRev[^1].Value;
                if (aRev.Count >= 2) input.PriorAnnualRevenue = aRev[^2].Value;
            }

            if (seriesMap.TryGetValue("annualNetIncome", out var aNi) && aNi.Count > 0)
            {
                input.LatestAnnualNetIncome = aNi[^1].Value;
                if (aNi.Count >= 2) input.PriorAnnualNetIncome = aNi[^2].Value;
            }

            if (seriesMap.TryGetValue("quarterlyTotalDebt", out var qDebt) && qDebt.Count > 0)
                input.TotalDebt = qDebt[^1].Value;
            else if (seriesMap.TryGetValue("annualTotalDebt", out var aDebt) && aDebt.Count > 0)
                input.TotalDebt = aDebt[^1].Value;

            if (seriesMap.TryGetValue("quarterlyStockholdersEquity", out var qEq) && qEq.Count > 0)
                input.StockholdersEquity = qEq[^1].Value;
            else if (seriesMap.TryGetValue("annualStockholdersEquity", out var aEq) && aEq.Count > 0)
                input.StockholdersEquity = aEq[^1].Value;

            if (seriesMap.TryGetValue("annualOperatingCashFlow", out var aOcf) && aOcf.Count > 0)
                input.OperatingCashFlow = aOcf[^1].Value;

            if (seriesMap.TryGetValue("trailingPeRatio", out var pe) && pe.Count > 0)
                input.TrailingPe = Math.Round(pe[^1].Value, 1);

            return input;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Yahoo fundamentals fetch failed for {Symbol}", symbol);
            return null;
        }
    }

    public static StockFinancialHealthInfo EvaluateFinancialHealth(string symbol, FinancialMetricsInput input)
    {
        if (!HasCoreFinancialData(input))
        {
            return BuildUnavailableFinancials(symbol);
        }

        decimal? revGrowthPct = ComputeGrowthPct(input.LatestQuarterlyRevenue, input.PriorYearQuarterlyRevenue)
                                ?? ComputeGrowthPct(input.LatestAnnualRevenue, input.PriorAnnualRevenue);

        decimal? profitGrowthPct = ComputeGrowthPct(input.LatestQuarterlyNetIncome, input.PriorYearQuarterlyNetIncome)
                                   ?? ComputeGrowthPct(input.LatestAnnualNetIncome, input.PriorAnnualNetIncome);

        decimal? revForMargin = input.LatestQuarterlyRevenue ?? input.LatestAnnualRevenue;
        decimal? niForMargin = input.LatestQuarterlyNetIncome ?? input.LatestAnnualNetIncome;
        decimal? netMarginPct = (revForMargin.HasValue && revForMargin.Value > 0 && niForMargin.HasValue)
            ? Math.Round(niForMargin.Value / revForMargin.Value * 100m, 1)
            : null;

        decimal? opMarginPct = (input.LatestQuarterlyRevenue.HasValue && input.LatestQuarterlyRevenue.Value > 0 && input.LatestQuarterlyOperatingIncome.HasValue)
            ? Math.Round(input.LatestQuarterlyOperatingIncome.Value / input.LatestQuarterlyRevenue.Value * 100m, 1)
            : null;

        decimal? debtToEquity = (input.TotalDebt.HasValue && input.StockholdersEquity.HasValue && input.StockholdersEquity.Value > 0)
            ? Math.Round(input.TotalDebt.Value / input.StockholdersEquity.Value, 2)
            : null;

        int score = 50;
        var highlights = new List<string>();

        if (revGrowthPct.HasValue)
        {
            decimal rg = revGrowthPct.Value;
            if (rg >= 20m) { score += 16; highlights.Add($"Strong revenue expansion (+{rg:N1}% YoY)"); }
            else if (rg >= 10m) { score += 11; highlights.Add($"Healthy revenue growth (+{rg:N1}% YoY)"); }
            else if (rg >= 3m) { score += 5; highlights.Add($"Steady revenue growth (+{rg:N1}% YoY)"); }
            else if (rg <= -15m) { score -= 14; highlights.Add($"Sharp revenue contraction ({rg:N1}% YoY)"); }
            else if (rg < 0m) { score -= 6; highlights.Add($"Declining revenue ({rg:N1}% YoY)"); }
        }

        bool isLossMaking = niForMargin.HasValue && niForMargin.Value <= 0m;
        if (isLossMaking)
        {
            score -= 26;
            highlights.Add($"Loss-making recent period (Net Margin {netMarginPct?.ToString("N1") ?? "--"}%)");
        }
        else if (profitGrowthPct.HasValue)
        {
            decimal pg = profitGrowthPct.Value;
            if (pg >= 25m) { score += 18; highlights.Add($"Surging net profit (+{pg:N1}% YoY)"); }
            else if (pg >= 12m) { score += 12; highlights.Add($"Solid profit growth (+{pg:N1}% YoY)"); }
            else if (pg >= 2m) { score += 5; highlights.Add($"Positive profit growth (+{pg:N1}% YoY)"); }
            else if (pg <= -40m) { score -= 16; highlights.Add($"Severe earnings drop ({pg:N1}% YoY)"); }
            else if (pg <= -10m) { score -= 10; highlights.Add($"Weakening earnings ({pg:N1}% YoY)"); }
        }

        if (netMarginPct.HasValue)
        {
            decimal nm = netMarginPct.Value;
            if (nm >= 15m) { score += 11; highlights.Add($"High net profit margin ({nm:N1}%)"); }
            else if (nm >= 8m) { score += 6; }
            else if (nm < 0m) { score -= 12; }
            else if (nm < 3m) { score -= 5; highlights.Add($"Thin net margin ({nm:N1}%)"); }
        }

        if (input.RecentQuartersChecked >= 3)
        {
            if (input.RecentLossQuartersCount == 0) score += 8;
            else if (input.RecentLossQuartersCount >= 2)
            {
                score -= 16;
                highlights.Add($"Reported losses in {input.RecentLossQuartersCount} of last {input.RecentQuartersChecked} quarters");
            }
            else score -= 6;
        }

        bool isLender = input.IsFinancialInstitution || LooksLikeFinancialInstitution(symbol);

        if (isLender && opMarginPct.HasValue && opMarginPct.Value >= 15m)
        {
            score += 5;
            highlights.Add($"Strong financing margin ({opMarginPct.Value:N1}%)");
        }

        if (input.StockholdersEquity.HasValue && input.StockholdersEquity.Value <= 0m)
        {
            score -= 18;
            highlights.Add("Negative shareholder equity (balance sheet distress)");
        }
        else if (debtToEquity.HasValue)
        {
            if (isLender)
            {
                // For Banks & NBFCs, borrowed funds are lending inventory (D/E 3x–9x is normal); only flag extreme distress
                if (debtToEquity.Value > 12.0m) { score -= 10; highlights.Add($"Very high lending leverage (D/E {debtToEquity.Value:N2})"); }
                else if (debtToEquity.Value <= 6.0m) { score += 3; highlights.Add($"Healthy NBFC/Bank leverage (D/E {debtToEquity.Value:N2})"); }
            }
            else
            {
                if (debtToEquity.Value <= 0.35m) { score += 7; highlights.Add($"Low leverage (D/E {debtToEquity.Value:N2})"); }
                else if (debtToEquity.Value <= 1.0m) { score += 2; }
                else if (debtToEquity.Value >= 2.5m) { score -= 14; highlights.Add($"Heavy debt load (D/E {debtToEquity.Value:N2})"); }
                else if (debtToEquity.Value >= 1.5m) { score -= 5; highlights.Add($"Elevated leverage (D/E {debtToEquity.Value:N2})"); }
            }
        }

        if (input.OperatingCashFlow.HasValue)
        {
            if (isLender)
            {
                // Under Ind AS, NBFC/Bank loan disbursements are booked as operating cash outflows (negative OCF = loan-book growth)
            }
            else if (input.OperatingCashFlow.Value > 0m) score += 5;
            else
            {
                score -= 10;
                highlights.Add("Negative operating cash flow");
            }
        }

        if (isLender)
        {
            if (input.RoePct.HasValue)
            {
                if (input.RoePct.Value >= 15m) { score += 6; highlights.Add($"Strong lender ROE ({input.RoePct.Value:N1}%)"); }
                else if (input.RoePct.Value >= 10m) { score += 3; }
                else if (input.RoePct.Value < 0m) { score -= 8; }
            }
        }
        else if (input.RocePct.HasValue)
        {
            if (input.RocePct.Value >= 20m) { score += 5; highlights.Add($"High capital efficiency (ROCE {input.RocePct.Value:N1}%)"); }
            else if (input.RocePct.Value < 6m) { score -= 6; }
        }

        score = Math.Clamp(score, 0, 100);

        string rating = score >= 78 ? "Excellent"
            : score >= 55 ? "Good"
            : score >= 35 ? "Bad"
            : "Pathetic";

        var summaryParts = new List<string>();
        if (revGrowthPct.HasValue) summaryParts.Add($"Rev {(revGrowthPct.Value >= 0 ? "+" : "")}{revGrowthPct.Value:N1}% YoY");
        if (profitGrowthPct.HasValue) summaryParts.Add($"Profit {(profitGrowthPct.Value >= 0 ? "+" : "")}{profitGrowthPct.Value:N1}% YoY");
        if (netMarginPct.HasValue) summaryParts.Add($"Net Margin {netMarginPct.Value:N1}%");
        if (input.RocePct.HasValue) summaryParts.Add($"ROCE {input.RocePct.Value:N1}%");
        if (debtToEquity.HasValue) summaryParts.Add($"D/E {debtToEquity.Value:N2}");
        if (input.TrailingPe.HasValue && input.TrailingPe.Value > 0) summaryParts.Add($"P/E {input.TrailingPe.Value:N1}");

        return new StockFinancialHealthInfo
        {
            Symbol = symbol,
            Rating = rating,
            FinancialScore = score,
            LatestPeriod = input.LatestPeriod,
            LatestQuarterlyRevenueCr = input.LatestQuarterlyRevenue.HasValue ? Math.Round(input.LatestQuarterlyRevenue.Value / 10_000_000m, 1) : null,
            LatestQuarterlyNetIncomeCr = input.LatestQuarterlyNetIncome.HasValue ? Math.Round(input.LatestQuarterlyNetIncome.Value / 10_000_000m, 1) : null,
            RevenueGrowthYoYPct = revGrowthPct,
            ProfitGrowthYoYPct = profitGrowthPct,
            NetProfitMarginPct = netMarginPct,
            OperatingMarginPct = opMarginPct,
            DebtToEquity = debtToEquity,
            TrailingPe = input.TrailingPe,
            RocePct = input.RocePct,
            RoePct = input.RoePct,
            OperatingCashFlowCr = input.OperatingCashFlow.HasValue ? Math.Round(input.OperatingCashFlow.Value / 10_000_000m, 1) : null,
            Summary = summaryParts.Count > 0 ? string.Join(" · ", summaryParts) : $"Recent financials rated {rating} ({score}/100).",
            Highlights = highlights.Take(4).ToList(),
            DataSource = input.DataSource,
            FetchedAtUtc = DateTime.UtcNow
        };
    }

    private static bool LooksLikeFinancialInstitution(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return false;
        string s = symbol.Replace(".NS", "", StringComparison.OrdinalIgnoreCase)
            .Replace(".BO", "", StringComparison.OrdinalIgnoreCase)
            .ToUpperInvariant();
        return s.Contains("BANK") || s.Contains("FIN") || s.Contains("NBFC") || s.Contains("HOUSING")
            || s is "POONAWALLA" or "BAJFINANCE" or "BAJAJFINSV" or "CHOLAFIN" or "SHRIRAMFIN"
                or "MUTHOOTFIN" or "MANAPPURAM" or "LICHSGFIN" or "PNBHOUSING" or "AAVAS"
                or "APTUS" or "HOMEFIRST" or "CANFINHOME" or "CGCL" or "CREDITACC" or "IIFL"
                or "LTF" or "M&MFIN" or "SBFC" or "SUNDARMFIN" or "PFC" or "RECLTD" or "IRFC"
                or "HUDCO" or "IREDA" or "ABCAPITAL" or "JIOFIN" or "JMFINANCIL" or "MOTILALOFS"
                or "360ONE" or "NUVAMA" or "ANGELONE" or "HDFCBANK" or "ICICIBANK" or "KOTAKBANK"
                or "AXISBANK" or "SBIN" or "INDUSINDBK" or "BANKBARODA" or "PNB" or "CANBK"
                or "UNIONBANK" or "INDIANB" or "BANKINDIA" or "MAHABANK" or "CENTRALBK" or "IOB"
                or "UCOBANK" or "IDFCFIRSTB" or "FEDERALBNK" or "RBLBANK" or "AUBANK" or "BANDHANBNK"
                or "KARURVYSYA" or "CUB" or "YESBANK" or "IDBI";
    }

    private static decimal? ComputeGrowthPct(decimal? latest, decimal? prior)
    {
        if (!latest.HasValue || !prior.HasValue || prior.Value == 0m) return null;
        decimal denom = Math.Abs(prior.Value);
        decimal pct = ((latest.Value - prior.Value) / denom) * 100m;
        return Math.Round(Math.Clamp(pct, -300m, 500m), 1);
    }

    private static bool ContainsWholePhrase(string text, string phrase)
    {
        int idx = 0;
        while ((idx = text.IndexOf(phrase, idx, StringComparison.Ordinal)) >= 0)
        {
            bool startOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            int endIdx = idx + phrase.Length;
            bool endOk = endIdx >= text.Length || !char.IsLetterOrDigit(text[endIdx]);
            if (startOk && endOk) return true;
            idx += phrase.Length;
        }
        return false;
    }

    private static string CleanCompanyNameForQuery(string? companyName)
    {
        if (string.IsNullOrWhiteSpace(companyName)) return string.Empty;
        string cleaned = Regex.Replace(companyName, @"\b(Limited|Ltd\.?|India|Industries|Corporation|Corp\.?|Company|Co\.?|Enterprises|Holdings)\b", "", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\([^)]*\)", "");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        return cleaned.Length >= 3 ? cleaned : companyName.Trim();
    }

    private static StockFinancialHealthInfo BuildUnavailableFinancials(string symbol) => new()
    {
        Symbol = symbol,
        Rating = "Unavailable",
        FinancialScore = 0,
        Summary = "Recent financial statement data unavailable across Screener.in and Yahoo Finance.",
        DataSource = "Screener.in + Yahoo Finance",
        FetchedAtUtc = DateTime.UtcNow
    };
}
