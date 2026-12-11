using System.Globalization;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public class TechnicalAnalysisService : ITechnicalAnalysisService
{
    private const decimal MaxSwingStopRiskPct = 5.5m;
    private const decimal MaxPositionalStopRiskPct = 10.0m;

    public string NormalizeRegime(string? marketRegime)
    {
        return (marketRegime ?? "strong_bullish").Trim().ToLowerInvariant() switch
        {
            "strong_bullish" or "strong-bullish" or "bullish" => "strong_bullish",
            "weak_bullish" or "weak-bullish" => "weak_bullish",
            "sideways" or "chop" => "sideways",
            "bearish" or "bear" => "bearish",
            _ => "strong_bullish"
        };
    }

    public TechnicalIndicators CalculateIndicators(List<StockQuote> quotes, decimal currentPrice, long currentVolume, decimal high52w, decimal low52w)
    {
        var indicators = new TechnicalIndicators();

        if (quotes == null || quotes.Count < 20)
        {
            return indicators;
        }

        var closes = quotes.Select(q => q.Close).ToList();
        var highs = quotes.Select(q => q.High).ToList();
        var lows = quotes.Select(q => q.Low).ToList();
        var volumes = quotes.Select(q => q.Volume).ToList();

        // 1. Moving Averages (EMA 20, 50, 200)
        indicators.Ema20 = CalculateEma(closes, 20);
        indicators.Ema50 = quotes.Count >= 50 ? CalculateEma(closes, 50) : null;
        indicators.Ema200 = quotes.Count >= 200 ? CalculateEma(closes, 200) : (quotes.Count >= 100 ? CalculateEma(closes, 100) : null);

        // 2. RSI (14) - Wilder Smoothing
        indicators.Rsi14 = CalculateRsi(closes, 14);

        // 3. MACD (12, 26, 9)
        var macd = CalculateMacd(closes);
        indicators.MacdLine = macd.MacdLine;
        indicators.MacdSignal = macd.SignalLine;
        indicators.MacdHistogram = macd.Histogram;

        // 4. ATR (14)
        indicators.Atr14 = CalculateAtr(quotes, 14);

        // 5. Volume Analysis (exact integer-truncated 20-day mean volume)
        var last20Volumes = volumes.Skip(Math.Max(0, volumes.Count - 20)).ToList();
        indicators.AvgVolume20 = last20Volumes.Count > 0 ? (long)last20Volumes.Average() : currentVolume;
        indicators.VolumeRatio = indicators.AvgVolume20 > 0
            ? Math.Round((decimal)currentVolume / indicators.AvgVolume20, 2)
            : 1.0m;

        // 6. Support & Resistance (Swing Highs & Lows of last 20 sessions)
        var recent20Highs = highs.Skip(Math.Max(0, highs.Count - 20)).ToList();
        var recent20Lows = lows.Skip(Math.Max(0, lows.Count - 20)).ToList();
        indicators.ResistanceLevel = recent20Highs.Count > 0 ? recent20Highs.Max() : currentPrice * 1.05m;
        indicators.SupportLevel = recent20Lows.Count > 0 ? recent20Lows.Min() : currentPrice * 0.95m;
        indicators.BreakoutVolumeConfirmed = indicators.VolumeRatio >= 1.35m && currentPrice >= indicators.ResistanceLevel * 0.985m;

        // 7. Bollinger Bands (20, 2)
        var bb = CalculateBollingerBands(closes, 20, 2);
        indicators.BollingerUpper = bb.Upper;
        indicators.BollingerMiddle = bb.Middle;
        indicators.BollingerLower = bb.Lower;

        // 8. 52-Week Range Metrics
        if (high52w > 0)
        {
            indicators.DistanceFrom52WHighPct = Math.Round(((high52w - currentPrice) / high52w) * 100m, 1);
        }
        if (low52w > 0)
        {
            indicators.DistanceFrom52WLowPct = Math.Round(((currentPrice - low52w) / low52w) * 100m, 1);
        }

        // 9. Mark Minervini Trend Template Check (SEPA criteria)
        bool rule1 = indicators.Ema50.HasValue && indicators.Ema200.HasValue && currentPrice > indicators.Ema50 && currentPrice > indicators.Ema200;
        bool rule2 = indicators.Ema50.HasValue && indicators.Ema200.HasValue && indicators.Ema50 > indicators.Ema200;
        bool rule3 = indicators.DistanceFrom52WHighPct <= 25m;
        bool rule4 = indicators.DistanceFrom52WLowPct >= 25m;
        indicators.MinerviniTrendPassed = rule1 && rule2 && rule3 && rule4;

        // Stan Weinstein Stage Analysis
        if (indicators.Ema20.HasValue && indicators.Ema50.HasValue)
        {
            if (currentPrice > indicators.Ema20 && indicators.Ema20 > indicators.Ema50)
            {
                indicators.OverallTrend = (indicators.Ema200.HasValue && indicators.Ema50 > indicators.Ema200)
                    ? "Stage 2: Strong Advancing Uptrend"
                    : "Stage 2: Short-Term Markup";
            }
            else if (currentPrice < indicators.Ema20 && indicators.Ema20 < indicators.Ema50)
            {
                indicators.OverallTrend = (indicators.Ema200.HasValue && currentPrice < indicators.Ema200)
                    ? "Stage 4: Severe Decline / Capitulation"
                    : "Stage 4: Corrective Pullback";
            }
            else
            {
                indicators.OverallTrend = "Stage 1/3: Range Consolidation";
            }
        }

        // 10. MACD Line Crossover & Sustainability vs. Temporary (Whipsaw) Classifier
        indicators.MacdCrossover = EvaluateMacdCrossoverSustainability(quotes, indicators, macd, currentPrice);

        // 11. Institutional Anti-Trap Indicators: ADX(14)/DI, Rolling 20D VWAP, MFI(14), OBV Trend & Divergence
        var adxRes = CalculateAdx(quotes, 14);
        indicators.Adx14 = adxRes.Adx;
        indicators.PlusDi14 = adxRes.PlusDi;
        indicators.MinusDi14 = adxRes.MinusDi;
        indicators.Vwap20 = CalculateRollingVwap(quotes, 20);
        indicators.Mfi14 = CalculateMfi(quotes, 14);
        indicators.ObvTrend = CalculateObvTrend(quotes);
        if (indicators.Ema20.HasValue && indicators.Ema20.Value > 0m)
        {
            indicators.ExtensionFromEma20Pct = Math.Round(((currentPrice - indicators.Ema20.Value) / indicators.Ema20.Value) * 100m, 2);
        }
        if (indicators.Atr14.HasValue && currentPrice > 0m)
        {
            indicators.AtrPercent = Math.Round((indicators.Atr14.Value / currentPrice) * 100m, 2);
        }

        // 11B. Minervini Volatility Contraction Pattern (VCP) & O'Neil Volume Dry-Up (VDU) Pullback
        var (vcpRatio, isVcpSqueeze, isVduPullback) = EvaluateVcpAndVolumeDryUp(quotes, indicators, currentPrice);
        indicators.VcpContractionRatio = vcpRatio;
        indicators.IsVcpSqueeze = isVcpSqueeze;
        indicators.IsVolumeDryUpPullback = isVduPullback;

        // 12. Anti-Trap Entry Guardrail (ATR-Normalized Top-Buying Trap vs Falling Knife Trap vs Safe Entry Zone)
        indicators.EntryTrap = EvaluateEntryTrap(quotes, indicators, currentPrice);

        // 13. Smart Money Early Detection, Microstructure Footprints & Kaplan-Meier Survival Analysis
        indicators.SmartMoney = SmartMoneyDetectorService.AnalyzeSeries(quotes);

        return indicators;
    }

    public TradeSignal GenerateSwingSignal(
        List<StockQuote> quotes,
        TechnicalIndicators ind,
        decimal currentPrice,
        decimal high52w,
        decimal low52w,
        string marketRegime = "strong_bullish",
        List<StockQuote>? intradayQuotes = null)
    {
        marketRegime = NormalizeRegime(marketRegime);
        var signal = new TradeSignal
        {
            TradingStyle = "Swing Trading (3 - 15 Days)",
            TimeHorizon = "3 to 15 Trading Days",
            SuggestedEntry = Math.Round(currentPrice, 2),
            MarketRegime = marketRegime
        };

        decimal atr = ind.Atr14 ?? (currentPrice * 0.025m);
        if (atr <= 0m) atr = currentPrice * 0.02m;

        decimal ema20 = ind.Ema20 ?? currentPrice;
        decimal ema50 = ind.Ema50 ?? (currentPrice * 0.98m);
        decimal ema200 = ind.Ema200 ?? (currentPrice * 0.92m);
        decimal rsi = ind.Rsi14 ?? 50m;
        decimal volRatio = ind.VolumeRatio;
        decimal support = ind.SupportLevel > 0 ? ind.SupportLevel : currentPrice * 0.96m;
        decimal resistance = ind.ResistanceLevel > 0 ? ind.ResistanceLevel : currentPrice * 1.05m;
        decimal bbLower = ind.BollingerLower ?? (currentPrice * 0.95m);
        decimal bbUpper = ind.BollingerUpper ?? (currentPrice * 1.05m);
        decimal bbMiddle = ind.BollingerMiddle ?? ema20;

        signal.InstitutionalVolumeStatus = ClassifyVolumeStatus(volRatio);
        signal.MinerviniTrendPassed = ind.MinerviniTrendPassed;

        // Calculate Swing Entry Zone (Best Entry, Acceptable Range, Breakout, Pullback, No-Chase)
        signal.EntryZone = BuildSwingEntryZone(currentPrice, ema20, ema50, support, resistance, bbLower, atr, marketRegime, ind);
        signal.SuggestedEntry = signal.EntryZone.IdealEntry;
        signal.EntryZoneText = $"₹{signal.EntryZone.AcceptableRangeMin:N2} - ₹{signal.EntryZone.AcceptableRangeMax:N2}";

        // Section 5A Refinement: Calculate TRUE structural stop without artificially tightening it.
        // In an advancing Stage-2 uptrend, anchor structural support to the recent 8-session swing low / rising 20 EMA
        // rather than a stale 20-day basement low that sits 10%+ below price.
        decimal entryRef = signal.SuggestedEntry > 0 ? signal.SuggestedEntry : currentPrice;
        decimal recentSwingLow = quotes.Count >= 8
            ? quotes.Skip(quotes.Count - 8).Min(q => q.Low)
            : support;
        bool isAdvancingUptrend = marketRegime != "sideways" && currentPrice >= ema20 && ema20 >= ema50;
        decimal activeSwingSupport = isAdvancingUptrend
            ? Math.Max(support, Math.Min(recentSwingLow, ema20))
            : support;

        decimal structuralSl = marketRegime == "sideways"
            ? Math.Min(support * 0.985m, Math.Min(currentPrice, entryRef) - (1.15m * atr))
            : Math.Min(Math.Min(currentPrice, entryRef) - (1.4m * atr), activeSwingSupport * 0.992m);

        structuralSl = Math.Max(0.5m, Math.Round(structuralSl, 2));
        if (structuralSl >= entryRef)
        {
            structuralSl = Math.Max(0.5m, Math.Round(entryRef - (1.2m * atr), 2));
        }
        signal.StructuralStopLoss = structuralSl;
        signal.StopLoss = structuralSl;

        decimal risk = Math.Max(0.01m, entryRef - signal.StopLoss);
        signal.StopLossPercent = Math.Round((risk / entryRef) * 100m, 2);

        if (signal.StopLossPercent > MaxSwingStopRiskPct)
        {
            signal.ExceedsMaxRiskLimit = true;
            signal.RiskWarning = $"Structural stop implies {signal.StopLossPercent:N1}% risk (> {MaxSwingStopRiskPct:N1}% limit). Resize quantity via position sizing or await a pullback closer to support — stop is NOT artificially tightened.";
        }

        var macdInfo = ind.MacdCrossover ?? new MacdCrossoverInfo();
        var trapInfo = ind.EntryTrap ?? new EntryTrapAnalysis();
        var sm = ind.SmartMoney ?? new SmartMoneyAnalysis();
        bool isSmDistributionBlocked = sm.CurrentPhase == "Distribution" && sm.DistributionRisk == "High" && sm.DistributionScore >= 64;
        bool isSmBullishSupport = sm.IsEarlyEntryOpportunity
            || ((sm.CurrentPhase is "Initial Buying" or "Active Accumulation" or "Breakout After Accumulation") && sm.DistributionRisk == "Low" && sm.SustainedTrendProbPct >= 55);
        decimal adx = ind.Adx14 ?? 20m;
        decimal plusDi = ind.PlusDi14 ?? 20m;
        decimal minusDi = ind.MinusDi14 ?? 20m;
        decimal mfi = ind.Mfi14 ?? 50m;
        bool isFlowHealthy = mfi <= 76m && ind.ObvTrend is not ("Bearish Divergence" or "Distribution");
        bool isDirectionalHealthy = adx >= 18m && plusDi >= minusDi;
        bool isMacdBullishSustained = macdInfo.IsLikelyToSustain && (macdInfo.IsBullishCrossover || macdInfo.State == "Bullish Continuation");
        bool isFreshSustainedMacdCross = macdInfo.IsBullishCrossover && macdInfo.IsLikelyToSustain;
        bool isTemporaryMacdCross = macdInfo.IsBullishCrossover && macdInfo.IsLikelyTemporary;
        bool isUnconfirmedMacdCross = macdInfo.IsBullishCrossover && macdInfo.SustainabilityVerdict == "Needs Confirmation";

        // Compute Targets based on regime
        if (marketRegime == "sideways")
        {
            signal.RegimeStrategyApplied = "Bollinger Band & Support Mean Reversion";
            decimal target1 = Math.Max(entryRef + (risk * 1.6m), bbMiddle);
            decimal target2 = Math.Max(target1 * 1.025m, Math.Min(bbUpper, resistance));
            if (target2 <= target1) target2 = target1 + (risk * 0.9m);

            signal.Target1 = Math.Round(target1, 2);
            signal.Target2 = Math.Round(target2, 2);
            signal.TrailingStopGuideline = "Range Market Rule: Book 70% at Target 1 (20 EMA); trail stop to breakeven. Avoid holding for breakouts.";
            signal.ExecutionAdvice = signal.EntryZone.IsExtendedAboveNoChase
                ? $"Price extended above No-Chase ₹{signal.EntryZone.NoChasePrice:N2}. Wait for pullback toward ₹{signal.EntryZone.PullbackEntry:N2}."
                : "Buy near range support / Lower Bollinger Band with limit orders.";
            signal.PositionSizingGuideline = "Moderate capital: strict 0.75%-1.0% portfolio risk per trade.";

            bool isNearSupport = currentPrice <= (support * 1.03m) || currentPrice <= (bbLower * 1.025m);
            bool isRsiOversoldRange = rsi >= 30m && rsi <= 47m;
            bool isNearResistance = currentPrice >= (resistance * 0.985m) || currentPrice >= (bbUpper * 0.985m);
            bool isSidewaysMacdTurn = isFreshSustainedMacdCross || (macdInfo.IsBullishCrossover && macdInfo.IsHistogramExpanding && !macdInfo.IsLikelyTemporary && rsi <= 58m);

            signal.Checklist["Price near Support / Lower Band"] = isNearSupport;
            signal.Checklist["RSI in Oversold Range Rebound (30-47)"] = isRsiOversoldRange;
            signal.Checklist["MACD Bullish Crossover (Sustained)"] = isMacdBullishSustained || isSidewaysMacdTurn;
            signal.Checklist["Within No-Chase Price Zone"] = !signal.EntryZone.IsExtendedAboveNoChase;
            signal.Checklist["Structural Stop Within 5.5% Risk"] = !signal.ExceedsMaxRiskLimit;
            signal.Checklist["Risk/Reward Ratio (RRR >= 1.5)"] = (signal.Target1 - entryRef) / risk >= 1.5m;

            if (isNearSupport && (isRsiOversoldRange || isSidewaysMacdTurn) && !isNearResistance && !signal.ExceedsMaxRiskLimit)
            {
                signal.Action = "BUY";
                signal.RiskGrade = isFreshSustainedMacdCross ? "A (Range Rebound + MACD Cross)" : "A (Range Rebound)";
                signal.SetupType = isSidewaysMacdTurn && !isRsiOversoldRange
                    ? "Range Support + Sustained MACD Crossover"
                    : "Support & Lower Bollinger Band Fade";
                signal.WinProbabilityPercent = isFreshSustainedMacdCross ? 75 : 72;
                signal.Rationales.Add($"Sideways Advantage: Testing 20D Support (₹{support:N2}) / Lower Bollinger Band (₹{bbLower:N2}).");
                if (isRsiOversoldRange)
                {
                    signal.Rationales.Add($"RSI at {rsi:N1} signals short-term mean-reversion upside toward 20 EMA (₹{bbMiddle:N2}).");
                }
                if (isSidewaysMacdTurn)
                {
                    signal.Rationales.Add(macdInfo.Summary);
                }
            }
            else if (isNearResistance)
            {
                signal.Action = "SELL / TAKE PROFIT";
                signal.RiskGrade = "C (Range Ceiling)";
                signal.SetupType = "Upper Band Resistance Exhaustion";
                signal.WinProbabilityPercent = 35;
                signal.Rationales.Add($"Trading near upper range ceiling (₹{resistance:N2}) / Upper Band. High risk of range rejection.");
            }
            else
            {
                signal.Action = "HOLD / NEUTRAL";
                signal.RiskGrade = "B (Middle of Range)";
                signal.SetupType = "Range Consolidation Chop";
                signal.WinProbabilityPercent = 50;
                signal.Rationales.Add($"Mid-range chop; ideal pullback entry sits near ₹{signal.EntryZone.PullbackEntry:N2}.");
            }

            if (isTemporaryMacdCross)
            {
                signal.Rationales.Add($"⚠️ {macdInfo.Summary} Do not chase mid-range MACD whipsaws.");
            }
            else if (isUnconfirmedMacdCross && !isSidewaysMacdTurn)
            {
                signal.Rationales.Add($"⏳ {macdInfo.Summary}");
            }
        }
        else if (marketRegime == "bearish")
        {
            signal.RegimeStrategyApplied = "Capital Preservation & Capitulation Snapback";
            bool isExtremeOversold = rsi < 28m && currentPrice <= (bbLower * 1.015m);
            bool isDefensiveRelativeLeader = currentPrice > ema200 && currentPrice > ema50 && ind.DistanceFrom52WHighPct <= 10m;

            if (isDefensiveRelativeLeader)
            {
                signal.Target1 = Math.Round(entryRef + (risk * 1.8m), 2);
                signal.Target2 = Math.Round(entryRef + (risk * 2.8m), 2);
                signal.Action = signal.ExceedsMaxRiskLimit ? "HOLD / NEUTRAL" : "ACCUMULATE";
                signal.RiskGrade = "A (Relative Strength Leader)";
                signal.SetupType = isFreshSustainedMacdCross
                    ? "Bear Market Leader + Sustained MACD Crossover"
                    : "Bear Market Outperformer";
                signal.WinProbabilityPercent = isFreshSustainedMacdCross ? 70 : 66;
                signal.TrailingStopGuideline = "Trail stop tightly under 20 EMA; market tide is bearish.";
                signal.ExecutionAdvice = "Scale in small tranches only on pullbacks; keep majority capital in cash.";
                signal.PositionSizingGuideline = "Half-size defensive risk (0.5% portfolio risk max).";
                signal.Rationales.Add("Relative Strength Leader holding above 50 & 200 EMA while Nifty corrects.");
                if (isFreshSustainedMacdCross)
                {
                    signal.Rationales.Add(macdInfo.Summary);
                }
            }
            else if (isExtremeOversold)
            {
                signal.Target1 = Math.Round(Math.Max(entryRef * 1.055m, ema20), 2);
                signal.Target2 = Math.Round(signal.Target1 * 1.03m, 2);
                signal.Action = "BUY (TACTICAL BOUNCE)";
                signal.RiskGrade = "B+ (Capitulation Snapback)";
                signal.SetupType = "Climax Washout Mean Reversion";
                signal.WinProbabilityPercent = 62;
                signal.TrailingStopGuideline = "Strict 48-72h time stop. Exit at 20 EMA.";
                signal.ExecutionAdvice = "Tactical relief bounce only; do not average down if stop triggers.";
                signal.PositionSizingGuideline = "Tactical size: 0.5% risk maximum.";
                signal.Rationales.Add($"Extreme panic RSI ({rsi:N1}) below Lower Bollinger Band; tactical bounce setup.");
            }
            else
            {
                signal.Target1 = Math.Round(entryRef + (risk * 1.6m), 2);
                signal.Target2 = Math.Round(entryRef + (risk * 2.5m), 2);
                signal.Action = "STRICT CASH / AVOID";
                signal.RiskGrade = "D (Bear Market Risk)";
                signal.SetupType = "Capital Preservation Mode";
                signal.WinProbabilityPercent = 30;
                signal.TrailingStopGuideline = "No active long position. Preserve cash.";
                signal.ExecutionAdvice = "Wait for Nifty 50 & market breadth recovery before initiating new swing longs.";
                signal.PositionSizingGuideline = "0% new swing exposure recommended.";
                signal.Rationales.Add("Bearish macro regime drags ~75% of equities lower; cash preservation prioritized.");
                if (macdInfo.IsBullishCrossover)
                {
                    signal.Rationales.Add($"⚠️ Bearish-regime MACD crossover ({macdInfo.SustainabilityVerdict}, {macdInfo.SustainabilityScore}/100) carries high dead-cat bounce risk — stay in cash.");
                }
            }

            signal.Checklist["Relative Strength Leader or Extreme Washout"] = isDefensiveRelativeLeader || isExtremeOversold;
            signal.Checklist["MACD Bullish Crossover (Sustained)"] = isMacdBullishSustained;
            signal.Checklist["Above 200 EMA Structural Support"] = currentPrice > ema200;
            signal.Checklist["Structural Stop Within 5.5% Risk"] = !signal.ExceedsMaxRiskLimit;
        }
        else
        {
            // STRONG BULLISH or WEAK BULLISH
            bool isWeakBull = marketRegime == "weak_bullish";
            signal.RegimeStrategyApplied = isWeakBull
                ? "Selective Pullback & Relative Strength Swing"
                : "Mark Minervini SEPA & Weinstein Stage-2 Trend";

            decimal t1Multiplier = isWeakBull ? 1.6m : 1.75m;
            decimal t2Multiplier = isWeakBull ? 2.5m : 2.9m;

            decimal potT1 = Math.Max(entryRef + (risk * t1Multiplier), resistance);
            decimal potT2 = Math.Max(potT1 + (risk * 0.9m), entryRef + (risk * t2Multiplier));

            signal.Target1 = Math.Round(potT1, 2);
            signal.Target2 = Math.Round(potT2, 2);
            signal.TrailingStopGuideline = isWeakBull
                ? "Book 60% at Target 1 and trail remaining with 20 EMA due to mixed breadth."
                : "Lock 50% at Target 1; move SL to breakeven and trail balance with 20 EMA.";
            signal.ExecutionAdvice = signal.EntryZone.IsExtendedAboveNoChase
                ? $"Extended above No-Chase ₹{signal.EntryZone.NoChasePrice:N2}. Place limit buy near Pullback Entry ₹{signal.EntryZone.PullbackEntry:N2} rather than chasing."
                : "Execute with Limit Order inside the Acceptable Entry Zone.";
            signal.PositionSizingGuideline = isWeakBull
                ? "Selective sizing: 0.75%-1.0% portfolio risk per trade."
                : "Standard sizing: 1.0% portfolio risk per trade (max 15% capital allocation).";

            bool isTrendBullish = currentPrice >= ema20 && ema20 >= ema50;
            bool isAbove200Ema = currentPrice >= ema200;
            bool isRsiSweetSpot = rsi >= 48m && rsi <= 72m;
            bool isRsiOverbought = rsi >= 75m || (rsi >= 70m && mfi >= 82m);
            bool isVolumeSurging = volRatio >= 1.35m;
            decimal projectedRrr = risk > 0 ? Math.Round((signal.Target1 - entryRef) / risk, 2) : 1.6m;
            bool isRrrAcceptable = projectedRrr >= 1.6m;

            signal.Checklist["Minervini Trend Template (Leader Structure)"] = ind.MinerviniTrendPassed;
            signal.Checklist["Short-Term Trend (Price > 20 EMA > 50 EMA)"] = isTrendBullish;
            signal.Checklist["MACD Bullish Crossover (Sustained)"] = isMacdBullishSustained;
            signal.Checklist["Anti-Trap Guardrail (No Top-Chase / Falling Knife)"] = !trapInfo.IsTopBuyingTrap && !trapInfo.IsFallingKnifeTrap;
            signal.Checklist["Trend Strength & Money Flow (ADX >= 18, OBV/MFI)"] = isDirectionalHealthy && isFlowHealthy;
            signal.Checklist["Smart Money Footprint (Accumulation / Low Dist Risk)"] = !isSmDistributionBlocked && sm.DistributionRisk != "High" && (isSmBullishSupport || sm.AccumulationScore >= 50);
            signal.Checklist["Momentum Sweet Spot (RSI 48 - 72)"] = isRsiSweetSpot;
            signal.Checklist["Institutional Volume Spike (>= 1.35x)"] = isVolumeSurging;
            signal.Checklist["Within No-Chase Zone & Structural Stop <= 5.5%"] = !signal.EntryZone.IsExtendedAboveNoChase && !signal.ExceedsMaxRiskLimit;
            signal.Checklist["Risk/Reward Ratio (RRR >= 1.6)"] = isRrrAcceptable;

            int winProb = isWeakBull ? 45 : 48;
            if (isTrendBullish) winProb += 9;
            if (isAbove200Ema) winProb += 7;
            if (ind.MinerviniTrendPassed) winProb += 6;
            if (isVolumeSurging) winProb += 7;
            if (isRsiSweetSpot) winProb += 5;
            if (isFreshSustainedMacdCross) winProb += 7;
            else if (isMacdBullishSustained) winProb += 4;
            else if (isTemporaryMacdCross) winProb -= 6;
            else if (macdInfo.IsBearishCrossover) winProb -= 8;
            if (isDirectionalHealthy && isFlowHealthy) winProb += 4;
            if (sm.IsEarlyEntryOpportunity) winProb += 6;
            else if (isSmBullishSupport) winProb += 4;
            else if (isSmDistributionBlocked) winProb -= 14;
            else if (sm.DistributionRisk == "Moderate") winProb -= 4;
            if (trapInfo.IsTopBuyingTrap) winProb -= 12;
            if (trapInfo.IsFallingKnifeTrap) winProb -= 16;
            if (isRsiOverbought) winProb -= 12;
            if (!isAbove200Ema) winProb -= 14;
            signal.WinProbabilityPercent = Math.Clamp(winProb, 24, 86);

            bool pullbackTrigger = isTrendBullish && isAbove200Ema && Math.Abs(currentPrice - ema20) / currentPrice <= 0.035m && rsi >= 44m && rsi <= 68m;
            bool vcpOrVduTrigger = isTrendBullish && isAbove200Ema && (ind.IsVcpSqueeze || ind.IsVolumeDryUpPullback) && isRrrAcceptable && isFlowHealthy && !isRsiOverbought;
            bool leaderMomentumTrigger = isTrendBullish && isAbove200Ema && ind.MinerviniTrendPassed && isDirectionalHealthy && isFlowHealthy && !isRsiOverbought && isRrrAcceptable && (isMacdBullishSustained || isSmBullishSupport);
            bool breakoutTrigger = isTrendBullish && isAbove200Ema && isVolumeSurging && isRsiSweetSpot && isRrrAcceptable && ind.MinerviniTrendPassed;
            bool macdSustainedBuyTrigger = isFreshSustainedMacdCross && isAbove200Ema && currentPrice >= ema20 && !isRsiOverbought && isRrrAcceptable;

            if (trapInfo.IsFallingKnifeTrap)
            {
                signal.Action = "SELL / AVOID";
                signal.RiskGrade = "D (Falling Knife Trap)";
                signal.SetupType = "Falling Knife Blocked — Await Reclaim Above EMA 20";
                signal.Rationales.Add(trapInfo.Summary);
                signal.Rationales.Add($"Suggested Best Entry (Reclaim Trigger): ₹{signal.SuggestedEntry:N2} — wait for sellers to exhaust before buying.");
            }
            else if (signal.EntryZone.IsExtendedAboveNoChase || isRsiOverbought || trapInfo.IsTopBuyingTrap)
            {
                signal.Action = "HOLD / NEUTRAL";
                signal.RiskGrade = trapInfo.IsTopBuyingTrap ? "C (Top-Buying Trap)" : isRsiOverbought ? "C (Overheated RSI/MFI)" : "C (Overextended)";
                signal.SetupType = trapInfo.IsTopBuyingTrap
                    ? "Top-Buying Trap Blocked — Wait for Pullback"
                    : isRsiOverbought
                        ? "Overheated Momentum (RSI/MFI) — Await Cooling"
                        : "Extended Above No-Chase Price — Await Pullback";
                if (trapInfo.IsTopBuyingTrap)
                {
                    signal.Rationales.Add(trapInfo.Summary);
                }
                else if (isRsiOverbought)
                {
                    signal.Rationales.Add($"Short-term momentum is overheated (RSI {rsi:N1}, MFI {mfi:N1}) — wait for cooling before entry.");
                }
                else
                {
                    signal.Rationales.Add($"Current price ₹{currentPrice:N2} is extended beyond No-Chase threshold ₹{signal.EntryZone.NoChasePrice:N2} (RSI {rsi:N1}).");
                }
                signal.Rationales.Add($"Suggested Best Entry (Limit Pullback): ₹{signal.SuggestedEntry:N2} ({signal.EntryZone.BestEntryReason}).");
            }
            else if ((breakoutTrigger || (vcpOrVduTrigger && ind.MinerviniTrendPassed && isDirectionalHealthy) || (leaderMomentumTrigger && (isVolumeSurging || sm.IsEarlyEntryOpportunity || adx >= 25m)) || (macdSustainedBuyTrigger && isTrendBullish && isVolumeSurging && ind.MinerviniTrendPassed)) && !signal.ExceedsMaxRiskLimit && !isWeakBull)
            {
                signal.Action = "STRONG BUY";
                signal.RiskGrade = "A+ (Prime Setup)";
                signal.SetupType = vcpOrVduTrigger && !breakoutTrigger
                    ? (ind.IsVcpSqueeze ? "Minervini VCP Volatility Squeeze Coiling Entry" : "O'Neil Volume Dry-Up (VDU) Pullback Entry")
                    : (isFreshSustainedMacdCross
                        ? "Institutional SEPA Breakout + Sustained MACD Crossover"
                        : (leaderMomentumTrigger && !breakoutTrigger
                            ? "Stage-2 Institutional Leader Trend Continuation"
                            : "Institutional SEPA Breakout + Volume Surge"));
                signal.Rationales.Add($"Meets Minervini SEPA Trend Template within {ind.DistanceFrom52WHighPct}% of 52W high.");
                if (ind.IsVcpSqueeze)
                    signal.Rationales.Add($"Volatility Contraction Squeeze (ATR5/ATR20 = {ind.VcpContractionRatio:N2}) — tight institutional base before expansion.");
                if (ind.IsVolumeDryUpPullback)
                    signal.Rationales.Add("Volume Dry-Up (VDU) on pullback near 20 EMA — institutional holders are not selling.");
                if (isVolumeSurging)
                    signal.Rationales.Add($"Volume surge ({volRatio:N1}x) confirms institutional participation.");
                if (isFreshSustainedMacdCross)
                {
                    signal.Rationales.Add(macdInfo.Summary);
                }
            }
            else if ((breakoutTrigger || vcpOrVduTrigger || leaderMomentumTrigger || pullbackTrigger || macdSustainedBuyTrigger) && !signal.ExceedsMaxRiskLimit)
            {
                signal.Action = "BUY";
                signal.RiskGrade = isWeakBull ? "B+ (Selective Bull)" : "A (High Probability)";
                signal.SetupType = breakoutTrigger
                    ? (isFreshSustainedMacdCross ? "Selective Breakout + Sustained MACD Cross" : "Selective Trend Breakout")
                    : (vcpOrVduTrigger
                        ? (ind.IsVcpSqueeze ? "VCP Volatility Squeeze Base Entry" : "Volume Dry-Up (VDU) 20 EMA Pullback")
                        : (leaderMomentumTrigger && !pullbackTrigger
                            ? "Stage-2 Institutional Leader Continuation"
                            : (macdSustainedBuyTrigger && !pullbackTrigger
                                ? "Sustained MACD Bullish Crossover Buy"
                                : (isFreshSustainedMacdCross ? "20 EMA Pullback + Sustained MACD Cross" : "20 EMA Pullback Rebound"))));

                if (ind.IsVcpSqueeze)
                    signal.Rationales.Add($"Volatility Contraction Squeeze (ATR5/ATR20 = {ind.VcpContractionRatio:N2}) enables tight structural stop.");
                if (ind.IsVolumeDryUpPullback)
                    signal.Rationales.Add("Orderly Volume Dry-Up (VDU) pullback to 20 EMA confirms low selling pressure.");
                if (macdSustainedBuyTrigger)
                {
                    signal.Rationales.Add(macdInfo.Summary);
                }
                signal.Rationales.Add($"Price respecting rising 20 EMA (₹{ema20:N2}) with structural stop at ₹{signal.StopLoss:N2} ({signal.StopLossPercent:N1}% risk).");
            }
            else if ((breakoutTrigger || vcpOrVduTrigger || leaderMomentumTrigger || pullbackTrigger || macdSustainedBuyTrigger) && signal.ExceedsMaxRiskLimit)
            {
                signal.Action = "ACCUMULATE";
                signal.RiskGrade = "B (Wide Structural Stop)";
                signal.SetupType = macdSustainedBuyTrigger
                    ? "Sustained MACD Crossover — Resize for Wide Stop"
                    : "Valid Trend — Resize Position for Wide Stop";
                if (macdSustainedBuyTrigger)
                {
                    signal.Rationales.Add(macdInfo.Summary);
                }
                signal.Rationales.Add(signal.RiskWarning);
            }
            else if (!isAbove200Ema && currentPrice < ema50)
            {
                signal.Action = "SELL / AVOID";
                signal.RiskGrade = "D (Stage-4 Decline)";
                signal.SetupType = "Stan Weinstein Stage-4 Downtrend";
                signal.Rationales.Add($"Trading below 50 EMA (₹{ema50:N2}) and 200 EMA (₹{ema200:N2}). Avoid longs.");
            }
            else
            {
                signal.Action = "HOLD / NEUTRAL";
                signal.RiskGrade = "B (No High-Edge Setup)";
                signal.SetupType = isTemporaryMacdCross
                    ? "Temporary MACD Crossover — Await Confirmation"
                    : "Range Consolidation / Await Trigger";
                signal.Rationales.Add($"Consolidating without breakout confirmation. Watch Breakout Entry ₹{signal.EntryZone.BreakoutEntry:N2} or Pullback ₹{signal.EntryZone.PullbackEntry:N2}.");
            }

            if (isTemporaryMacdCross)
            {
                signal.Rationales.Add($"⚠️ {macdInfo.Summary} Do not buy on MACD crossover alone — wait for volume & histogram follow-through.");
            }
            else if (isUnconfirmedMacdCross)
            {
                signal.Rationales.Add($"⏳ {macdInfo.Summary}");
            }
            else if (macdInfo.IsBearishCrossover)
            {
                signal.Rationales.Add($"⚠️ {macdInfo.Summary}");
            }
            if (isSmDistributionBlocked && signal.Action is "STRONG BUY" or "BUY" or "ACCUMULATE")
            {
                signal.Action = currentPrice < ema20 ? "SELL / AVOID" : "HOLD / NEUTRAL";
                signal.RiskGrade = "C (Smart Money Distribution)";
                signal.SetupType = "Institutional Distribution Blocked — Await Supply Exhaustion";
                signal.Rationales.Insert(0, $"🏦 Smart Money Guardrail: {sm.Summary}");
            }
            else if (sm.IsEarlyEntryOpportunity)
            {
                signal.Rationales.Add($"🏦 Early Smart Money Entry: {sm.CurrentPhase} (Day {sm.AccumulationAgeDays}, ~{sm.ExpectedRemainingDays:F1}d est. remaining, {sm.ContinuationProb5dPct}% 5D continuation, {sm.SustainedTrendProbPct}% sustained trend prob).");
            }
            else if (isSmBullishSupport)
            {
                signal.Rationales.Add($"🏦 Smart Money Support: {sm.CurrentPhase} (Score {sm.AccumulationScore}/100, {sm.SustainedTrendProbPct}% sustained trend prob).");
            }
            else if (isSmDistributionBlocked)
            {
                signal.Rationales.Add($"⚠️ Smart Money Distribution Warning ({sm.DistributionScore}/100): {sm.Summary}");
            }
        }

        FinalizeSignalMetrics(signal, entryRef, risk);
        ApplyEmpiricalProbabilityAndCapitalGuardrails(quotes, ind, signal, entryRef, risk, isSwing: true);
        signal.MultiTimeframe = CalculateMultiTimeframeConfirmation(quotes, intradayQuotes, ind, currentPrice, isSwing: true);
        signal.QualityScore = CalculateTradeQualityScore(ind, signal, currentPrice, marketRegime, isSwing: true);
        signal.ConfidenceScore = signal.QualityScore.TotalScore;

        if (signal.ExceedsMaxRiskLimit && !signal.Rationales.Contains(signal.RiskWarning))
        {
            signal.Rationales.Add(signal.RiskWarning);
        }

        return signal;
    }

    public TradeSignal GeneratePositionalSignal(
        List<StockQuote> quotes,
        TechnicalIndicators ind,
        decimal currentPrice,
        decimal high52w,
        decimal low52w,
        string marketRegime = "strong_bullish")
    {
        marketRegime = NormalizeRegime(marketRegime);
        var signal = new TradeSignal
        {
            TradingStyle = "Positional Trading (3 - 8 Weeks)",
            TimeHorizon = "3 to 8 Weeks",
            SuggestedEntry = Math.Round(currentPrice, 2),
            MarketRegime = marketRegime
        };

        decimal atr = ind.Atr14 ?? (currentPrice * 0.03m);
        if (atr <= 0m) atr = currentPrice * 0.025m;

        decimal ema50 = ind.Ema50 ?? (currentPrice * 0.96m);
        decimal ema200 = ind.Ema200 ?? (currentPrice * 0.90m);
        decimal rsi = ind.Rsi14 ?? 50m;
        decimal volRatio = ind.VolumeRatio;
        decimal support = ind.SupportLevel > 0 ? ind.SupportLevel : currentPrice * 0.93m;
        decimal resistance = ind.ResistanceLevel > 0 ? ind.ResistanceLevel : currentPrice * 1.08m;

        // Multi-week structural support & resistance from last 60 bars if available
        decimal multiWeekSupport = quotes.Count >= 40
            ? quotes.Skip(Math.Max(0, quotes.Count - 60)).Min(q => q.Low)
            : support;
        decimal multiWeekResistance = quotes.Count >= 40
            ? quotes.Skip(Math.Max(0, quotes.Count - 60)).Max(q => q.High)
            : resistance;

        signal.InstitutionalVolumeStatus = volRatio >= 1.4m ? "Institutional Accumulation 🔥" : ClassifyVolumeStatus(volRatio);
        signal.MinerviniTrendPassed = ind.MinerviniTrendPassed;

        // Positional Entry Zone (Best Entry anchored to 50 EMA / 20D VWAP / Reclaim)
        signal.EntryZone = BuildPositionalEntryZone(currentPrice, ema50, ema200, multiWeekSupport, multiWeekResistance, atr, marketRegime, ind);
        signal.SuggestedEntry = signal.EntryZone.IdealEntry;
        signal.EntryZoneText = $"₹{signal.EntryZone.AcceptableRangeMin:N2} - ₹{signal.EntryZone.AcceptableRangeMax:N2}";

        // Structural Positional Stop: below 50 EMA or multi-week support - 1.0 ATR (no artificial tightening!)
        decimal entryRef = signal.SuggestedEntry > 0 ? signal.SuggestedEntry : currentPrice;
        decimal structuralSl = Math.Min(ema50 * 0.975m, Math.Max(multiWeekSupport, support) - (1.0m * atr));
        structuralSl = Math.Max(0.5m, Math.Round(structuralSl, 2));
        if (structuralSl >= entryRef)
        {
            structuralSl = Math.Max(0.5m, Math.Round(entryRef - (1.8m * atr), 2));
        }
        signal.StructuralStopLoss = structuralSl;
        signal.StopLoss = structuralSl;

        decimal risk = Math.Max(0.01m, entryRef - signal.StopLoss);
        signal.StopLossPercent = Math.Round((risk / entryRef) * 100m, 2);

        if (signal.StopLossPercent > MaxPositionalStopRiskPct)
        {
            signal.ExceedsMaxRiskLimit = true;
            signal.RiskWarning = $"Positional structural stop implies {signal.StopLossPercent:N1}% risk (> {MaxPositionalStopRiskPct:N1}% limit). Scale in at Pullback Entry ₹{signal.EntryZone.PullbackEntry:N2} or reduce share size.";
        }

        // Section 5B Refinement: Dynamic Positional Targets using historical resistance, 52W high, ATR projection & trend strength
        decimal trendBonus = ind.MinerviniTrendPassed ? 1.15m : 1.0m;
        decimal atrHorizonProj1 = entryRef + (4.5m * atr * trendBonus);
        decimal atrHorizonProj2 = entryRef + (8.0m * atr * trendBonus);
        decimal rrrTarget1 = entryRef + (risk * 2.1m);
        decimal rrrTarget2 = entryRef + (risk * 3.6m);
        decimal resistanceTarget = Math.Max(multiWeekResistance, high52w > entryRef * 1.04m ? high52w : entryRef * 1.12m);

        decimal potT1 = Math.Max(rrrTarget1, Math.Min(atrHorizonProj1, resistanceTarget));
        decimal potT2 = Math.Max(potT1 + (risk * 1.2m), Math.Max(atrHorizonProj2, rrrTarget2));

        signal.Target1 = Math.Round(potT1, 2);
        signal.Target2 = Math.Round(potT2, 2);
        signal.TrailingStopGuideline = "Trail positional stop below rising 50 EMA on weekly closing basis.";
        signal.ExecutionAdvice = signal.EntryZone.IsExtendedAboveNoChase
            ? $"Extended above No-Chase ₹{signal.EntryZone.NoChasePrice:N2}. Wait for pullback toward 50 EMA / ₹{signal.EntryZone.PullbackEntry:N2}."
            : "Scale in 2 tranches: 50% in Entry Zone, 50% on Breakout confirmation.";
        signal.PositionSizingGuideline = "Allocate 12-18% max capital; cap positional risk at 1.0%-1.5% of total equity.";

        var macdInfo = ind.MacdCrossover ?? new MacdCrossoverInfo();
        var trapInfo = ind.EntryTrap ?? new EntryTrapAnalysis();
        var sm = ind.SmartMoney ?? new SmartMoneyAnalysis();
        bool isSmDistributionBlocked = sm.CurrentPhase == "Distribution" && sm.DistributionRisk == "High" && sm.DistributionScore >= 64;
        bool isSmBullishSupport = sm.IsEarlyEntryOpportunity
            || ((sm.CurrentPhase is "Initial Buying" or "Active Accumulation" or "Breakout After Accumulation") && sm.DistributionRisk == "Low" && sm.SustainedTrendProbPct >= 55);
        decimal adx = ind.Adx14 ?? 20m;
        decimal plusDi = ind.PlusDi14 ?? 20m;
        decimal minusDi = ind.MinusDi14 ?? 20m;
        decimal mfi = ind.Mfi14 ?? 50m;
        bool isFlowHealthy = mfi <= 78m && ind.ObvTrend is not ("Bearish Divergence" or "Distribution");
        bool isDirectionalHealthy = adx >= 18m && plusDi >= minusDi;
        bool isMacdBullishSustained = macdInfo.IsLikelyToSustain && (macdInfo.IsBullishCrossover || macdInfo.State == "Bullish Continuation");
        bool isFreshSustainedMacdCross = macdInfo.IsBullishCrossover && macdInfo.IsLikelyToSustain;
        bool isTemporaryMacdCross = macdInfo.IsBullishCrossover && macdInfo.IsLikelyTemporary;
        bool isUnconfirmedMacdCross = macdInfo.IsBullishCrossover && macdInfo.SustainabilityVerdict == "Needs Confirmation";

        bool isGoldenAlignment = currentPrice > ema50 && ema50 > ema200;
        bool isAbove50Ema = currentPrice >= ema50;
        bool isRsiPositionalHealthy = rsi >= 50m && rsi <= 72m;
        bool isVolumeSustained = volRatio >= 1.2m;
        decimal projectedRrr = risk > 0 ? Math.Round((signal.Target1 - entryRef) / risk, 2) : 2.0m;
        bool isRrrPositionalGood = projectedRrr >= 1.8m;

        signal.Checklist["Weinstein Stage-2 Alignment (Price > 50 EMA > 200 EMA)"] = isGoldenAlignment;
        signal.Checklist["Minervini Trend Template (Leader Stock)"] = ind.MinerviniTrendPassed;
        signal.Checklist["MACD Bullish Crossover (Sustained)"] = isMacdBullishSustained;
        signal.Checklist["Anti-Trap Guardrail (No Top-Chase / Falling Knife)"] = !trapInfo.IsTopBuyingTrap && !trapInfo.IsFallingKnifeTrap;
        signal.Checklist["Trend Strength & Money Flow (ADX >= 18, OBV/MFI)"] = isDirectionalHealthy && isFlowHealthy;
        signal.Checklist["Smart Money Footprint (No Institutional Distribution)"] = !isSmDistributionBlocked && sm.DistributionRisk != "High" && (isSmBullishSupport || sm.AccumulationScore >= 50);
        signal.Checklist["Structural Momentum (RSI 50-72)"] = isRsiPositionalHealthy;
        signal.Checklist["Sustained Participation (Vol >= 1.2x)"] = isVolumeSustained;
        signal.Checklist["Within No-Chase Zone & Stop <= 10%"] = !signal.EntryZone.IsExtendedAboveNoChase && !signal.ExceedsMaxRiskLimit;
        signal.Checklist["Positional Risk/Reward (RRR >= 1.8)"] = isRrrPositionalGood;

        int winProb = marketRegime == "weak_bullish" ? 44 : 46;
        if (isGoldenAlignment) winProb += 14;
        if (ind.MinerviniTrendPassed) winProb += 10;
        if (isRsiPositionalHealthy) winProb += 5;
        if (isVolumeSustained) winProb += 6;
        if (isFreshSustainedMacdCross) winProb += 6;
        else if (isMacdBullishSustained) winProb += 3;
        else if (isTemporaryMacdCross) winProb -= 5;
        else if (macdInfo.IsBearishCrossover) winProb -= 6;
        if (isDirectionalHealthy && isFlowHealthy) winProb += 4;
        if (sm.IsEarlyEntryOpportunity) winProb += 6;
        else if (isSmBullishSupport) winProb += 4;
        else if (isSmDistributionBlocked) winProb -= 14;
        else if (sm.DistributionRisk == "Moderate") winProb -= 4;
        if (trapInfo.IsTopBuyingTrap) winProb -= 10;
        if (trapInfo.IsFallingKnifeTrap) winProb -= 15;
        if (currentPrice < ema200) winProb -= 18;
        signal.WinProbabilityPercent = Math.Clamp(winProb, 22, 86);

        if (marketRegime == "sideways")
        {
            signal.RegimeStrategyApplied = "Range-Bound Positional Base Strategy";
            bool isNearRangeSupport = currentPrice <= support * 1.04m || currentPrice <= ema50 * 1.02m;
            bool isNearRangeResistance = currentPrice >= multiWeekResistance * 0.985m;
            bool isRangeRsiHealthy = rsi >= 35m && rsi <= 58m;

            signal.TrailingStopGuideline = "Trail below positional support and book partial profits near range ceiling.";
            signal.PositionSizingGuideline = "Reduced range allocation: 0.75% portfolio risk max.";

            if (isNearRangeResistance)
            {
                signal.Action = "SELL / TAKE PROFIT";
                signal.RiskGrade = "C (Range Resistance)";
                signal.SetupType = "Positional Range-Ceiling Exit";
                signal.WinProbabilityPercent = 40;
                signal.Rationales.Add($"Near multi-week range ceiling (₹{multiWeekResistance:N2}); avoid adding positional exposure.");
            }
            else if (isNearRangeSupport && (isRangeRsiHealthy || isFreshSustainedMacdCross) && !signal.ExceedsMaxRiskLimit)
            {
                signal.Action = "ACCUMULATE";
                signal.RiskGrade = isFreshSustainedMacdCross ? "A- (Support + Sustained MACD Cross)" : "B+ (Range Support Retest)";
                signal.SetupType = isFreshSustainedMacdCross
                    ? "Positional Support + Sustained MACD Crossover"
                    : "Positional Range-Support Accumulation";
                signal.WinProbabilityPercent = isFreshSustainedMacdCross ? 68 : 64;
                signal.Rationales.Add($"Testing multi-week support (₹{support:N2}) with healthy RSI ({rsi:N1}); accumulate near base.");
                if (isFreshSustainedMacdCross)
                {
                    signal.Rationales.Add(macdInfo.Summary);
                }
            }
            else
            {
                signal.Action = "HOLD / NEUTRAL";
                signal.RiskGrade = "B (Range Consolidation)";
                signal.SetupType = "Positional Range Consolidation";
                signal.WinProbabilityPercent = 50;
                signal.Rationales.Add("Consolidating mid-range; await support retest or regime upgrade.");
            }

            if (isTemporaryMacdCross)
            {
                signal.Rationales.Add($"⚠️ {macdInfo.Summary}");
            }
        }
        else if (marketRegime == "bearish")
        {
            signal.RegimeStrategyApplied = "Capital Preservation & Defensive Rotation";
            signal.Action = "STRICT CASH / AVOID";
            signal.RiskGrade = "D (Bear Market)";
            signal.SetupType = "Positional Capital Preservation";
            signal.WinProbabilityPercent = 25;
            signal.PositionSizingGuideline = "Hold cash; do not initiate multi-week longs in confirmed bear regime.";
            signal.Rationales.Add("Bearish macro regime: avoid new multi-week positional exposure until market breadth recovers.");
            if (macdInfo.IsBullishCrossover)
            {
                signal.Rationales.Add($"⚠️ Bearish-regime MACD crossover ({macdInfo.SustainabilityVerdict}) — likely a temporary bear-market bounce.");
            }
        }
        else
        {
            bool isWeakBull = marketRegime == "weak_bullish";
            signal.RegimeStrategyApplied = isWeakBull
                ? "Selective Stage-2 Leaders (Reduced Aggression)"
                : "Stage-2 Structural Trend Following";

            if (trapInfo.IsFallingKnifeTrap)
            {
                signal.Action = "SELL / AVOID";
                signal.RiskGrade = "D (Falling Knife Trap)";
                signal.SetupType = "Falling Knife Blocked — Wait for Base & 50 EMA Reclaim";
                signal.Rationales.Add(trapInfo.Summary);
                signal.Rationales.Add($"Suggested Best Entry (Reclaim): ₹{signal.SuggestedEntry:N2} ({signal.EntryZone.BestEntryReason}).");
            }
            else if (signal.EntryZone.IsExtendedAboveNoChase || trapInfo.IsTopBuyingTrap)
            {
                signal.Action = "HOLD / NEUTRAL";
                signal.RiskGrade = trapInfo.IsTopBuyingTrap ? "C (Top-Buying Trap)" : "C (Extended From Base)";
                signal.SetupType = trapInfo.IsTopBuyingTrap
                    ? "Top-Buying Trap Blocked — Wait for 50 EMA / VWAP Pullback"
                    : "Extended Above No-Chase — Await 50 EMA Retest";
                signal.Rationales.Add(trapInfo.IsTopBuyingTrap
                    ? trapInfo.Summary
                    : $"Extended above No-Chase ₹{signal.EntryZone.NoChasePrice:N2}; wait for pullback near ₹{signal.SuggestedEntry:N2}.");
                signal.Rationales.Add($"Suggested Best Entry (Limit Pullback): ₹{signal.SuggestedEntry:N2} ({signal.EntryZone.BestEntryReason}).");
            }
            else if (isGoldenAlignment && ind.MinerviniTrendPassed && isRsiPositionalHealthy && isVolumeSustained && !signal.ExceedsMaxRiskLimit && !isWeakBull)
            {
                signal.Action = "STRONG BUY";
                signal.RiskGrade = "A+ (Prime Positional Leader)";
                signal.SetupType = isFreshSustainedMacdCross
                    ? "Weinstein Stage-2 Expansion + Sustained MACD Crossover"
                    : "Weinstein Stage-2 Positional Expansion";
                signal.Rationales.Add($"Confirmed Stage-2 alignment above rising 50 EMA (₹{ema50:N2}) and 200 EMA (₹{ema200:N2}).");
                if (isFreshSustainedMacdCross)
                {
                    signal.Rationales.Add(macdInfo.Summary);
                }
                signal.Rationales.Add($"Targets calibrated to historical resistance & ATR projection (T1 ₹{signal.Target1:N2}, T2 ₹{signal.Target2:N2}).");
            }
            else if (isAbove50Ema && Math.Abs(currentPrice - ema50) / currentPrice <= 0.045m && isGoldenAlignment && !signal.ExceedsMaxRiskLimit)
            {
                signal.Action = isFreshSustainedMacdCross && !isWeakBull ? "BUY" : "ACCUMULATE";
                signal.RiskGrade = isWeakBull ? "B+ (Selective Accumulation)" : "A (Base Re-test)";
                signal.SetupType = isFreshSustainedMacdCross
                    ? "50 EMA Support Retest + Sustained MACD Crossover"
                    : "50 EMA Positional Support Retest";
                signal.Rationales.Add($"Pulling back to primary 50 EMA support (₹{ema50:N2}) inside Stage-2 uptrend.");
                if (isFreshSustainedMacdCross)
                {
                    signal.Rationales.Add(macdInfo.Summary);
                }
            }
            else if ((isGoldenAlignment && isAbove50Ema && !signal.ExceedsMaxRiskLimit)
                     || (isFreshSustainedMacdCross && isAbove50Ema && currentPrice > ema200 && !signal.ExceedsMaxRiskLimit))
            {
                signal.Action = isWeakBull ? "ACCUMULATE" : "BUY";
                signal.RiskGrade = isFreshSustainedMacdCross ? "A- (Sustained MACD Cross)" : "B+ (Trend Continuation)";
                signal.SetupType = isFreshSustainedMacdCross
                    ? "Positional Stage-2 Sustained MACD Crossover"
                    : "Positional Stage-2 Trend Continuation";
                if (isFreshSustainedMacdCross)
                {
                    signal.Rationales.Add(macdInfo.Summary);
                }
                signal.Rationales.Add($"Maintaining bullish structure above 50 EMA (₹{ema50:N2}) with dynamic target ₹{signal.Target1:N2}.");
            }
            else if (currentPrice < ema50 && currentPrice < ema200)
            {
                signal.Action = "SELL / AVOID";
                signal.RiskGrade = "D (Stage-4 Capitulation)";
                signal.SetupType = "Stage-4 Positional Downtrend";
                signal.Rationales.Add("Structural downtrend below 50 EMA and 200 EMA. Avoid positional longs.");
            }
            else
            {
                signal.Action = "HOLD / NEUTRAL";
                signal.RiskGrade = "B (Base Building)";
                signal.SetupType = isTemporaryMacdCross
                    ? "Temporary MACD Crossover — Await Base Breakout"
                    : "Multi-Week Base Formation";
                signal.Rationales.Add("Constructing multi-week base; await confirmed breakout above ₹" + $"{signal.EntryZone.BreakoutEntry:N2}.");
            }

            if (isTemporaryMacdCross)
            {
                signal.Rationales.Add($"⚠️ {macdInfo.Summary} Wait for sustained multi-session confirmation before positional entry.");
            }
            else if (isUnconfirmedMacdCross)
            {
                signal.Rationales.Add($"⏳ {macdInfo.Summary}");
            }
            else if (macdInfo.IsBearishCrossover)
            {
                signal.Rationales.Add($"⚠️ {macdInfo.Summary}");
            }
            if (isSmDistributionBlocked && signal.Action is "STRONG BUY" or "BUY" or "ACCUMULATE")
            {
                signal.Action = currentPrice < ema50 ? "SELL / AVOID" : "HOLD / NEUTRAL";
                signal.RiskGrade = "C (Smart Money Distribution)";
                signal.SetupType = "Institutional Distribution Blocked — Await Supply Exhaustion";
                signal.Rationales.Insert(0, $"🏦 Smart Money Guardrail: {sm.Summary}");
            }
            else if (sm.IsEarlyEntryOpportunity)
            {
                signal.Rationales.Add($"🏦 Early Smart Money Entry: {sm.CurrentPhase} (Day {sm.AccumulationAgeDays}, ~{sm.ExpectedRemainingDays:F1}d est. remaining, {sm.ContinuationProb5dPct}% 5D continuation, {sm.SustainedTrendProbPct}% sustained trend prob).");
            }
            else if (isSmBullishSupport)
            {
                signal.Rationales.Add($"🏦 Smart Money Support: {sm.CurrentPhase} (Score {sm.AccumulationScore}/100, {sm.SustainedTrendProbPct}% sustained trend prob).");
            }
            else if (isSmDistributionBlocked)
            {
                signal.Rationales.Add($"⚠️ Smart Money Distribution Warning ({sm.DistributionScore}/100): {sm.Summary}");
            }
        }

        FinalizeSignalMetrics(signal, entryRef, risk);
        ApplyEmpiricalProbabilityAndCapitalGuardrails(quotes, ind, signal, entryRef, risk, isSwing: false);
        signal.MultiTimeframe = CalculateMultiTimeframeConfirmation(quotes, null, ind, currentPrice, isSwing: false);
        signal.QualityScore = CalculateTradeQualityScore(ind, signal, currentPrice, marketRegime, isSwing: false);
        signal.ConfidenceScore = signal.QualityScore.TotalScore;

        if (signal.ExceedsMaxRiskLimit && !signal.Rationales.Contains(signal.RiskWarning))
        {
            signal.Rationales.Add(signal.RiskWarning);
        }

        return signal;
    }

    /// <summary>
    /// 100-Point Trade Quality Scoring Engine:
    /// Trend (25) + Momentum (20) + Volume (15) + Price Action & Support (15) + Risk/Reward (15) + Market Regime Alignment (10)
    /// </summary>
    private static TradeQualityScore CalculateTradeQualityScore(
        TechnicalIndicators ind,
        TradeSignal signal,
        decimal currentPrice,
        string marketRegime,
        bool isSwing)
    {
        decimal ema20 = ind.Ema20 ?? currentPrice;
        decimal ema50 = ind.Ema50 ?? currentPrice;
        decimal ema200 = ind.Ema200 ?? currentPrice;
        decimal rsi = ind.Rsi14 ?? 50m;
        decimal macdHist = ind.MacdHistogram ?? 0m;
        decimal macdLine = ind.MacdLine ?? 0m;
        decimal macdSig = ind.MacdSignal ?? 0m;

        decimal adx = ind.Adx14 ?? 20m;
        decimal plusDi = ind.PlusDi14 ?? 20m;
        decimal minusDi = ind.MinusDi14 ?? 20m;
        decimal mfi = ind.Mfi14 ?? 50m;
        var trap = ind.EntryTrap ?? new EntryTrapAnalysis();

        // 1. Trend Strength (0-25)
        int trendScore = 0;
        if (isSwing)
        {
            if (currentPrice > ema20) trendScore += 6;
            if (ema20 > ema50) trendScore += 5;
            if (currentPrice > ema200) trendScore += 5;
            if (ind.MinerviniTrendPassed) trendScore += 5;
        }
        else
        {
            if (currentPrice > ema50) trendScore += 6;
            if (ema50 > ema200) trendScore += 6;
            if (currentPrice > ema200) trendScore += 5;
            if (ind.MinerviniTrendPassed) trendScore += 4;
        }
        if (adx >= 20m && plusDi > minusDi) trendScore += 4;
        else if (adx >= 16m && plusDi >= minusDi) trendScore += 2;
        else if (minusDi > plusDi && adx >= 22m) trendScore -= 4;
        trendScore = Math.Clamp(trendScore, 0, 25);

        // 2. Momentum Strength (0-20)
        int momentumScore = 0;
        if (marketRegime == "sideways")
        {
            if (rsi >= 32m && rsi <= 48m) momentumScore += 12;
            else if (rsi > 48m && rsi <= 60m) momentumScore += 8;
            else if (rsi > 70m) momentumScore += 2;
            else momentumScore += 5;
        }
        else
        {
            if (rsi >= 50m && rsi <= 66m) momentumScore += 12;
            else if (rsi >= 44m && rsi < 50m) momentumScore += 9;
            else if (rsi > 66m && rsi <= 72m) momentumScore += 7;
            else if (rsi > 72m) momentumScore += 3;
            else momentumScore += 4;
        }
        var macdCross = ind.MacdCrossover ?? new MacdCrossoverInfo();
        if (macdCross.IsBullishCrossover && macdCross.IsLikelyToSustain)
        {
            momentumScore += 8;
        }
        else if (macdCross.IsLikelyToSustain && macdLine > macdSig)
        {
            momentumScore += 7;
        }
        else if (macdCross.IsBullishCrossover && macdCross.IsLikelyTemporary)
        {
            momentumScore += 2;
        }
        else if (macdLine > macdSig && macdHist > 0)
        {
            momentumScore += macdCross.IsHistogramExpanding ? 6 : 5;
        }
        else if (macdLine > macdSig)
        {
            momentumScore += 3;
        }
        momentumScore = Math.Clamp(momentumScore, 0, 20);

        // 3. Volume & Money Flow Confirmation (0-15)
        int volumeScore = ind.VolumeRatio switch
        {
            >= 1.8m => 13,
            >= 1.35m => 11,
            >= 1.10m => 8,
            >= 0.85m => 5,
            _ => 3
        };
        if (ind.ObvTrend is "Accumulation" or "Bullish Divergence") volumeScore += 2;
        else if (ind.ObvTrend is "Bearish Divergence" or "Distribution") volumeScore -= 3;
        if (mfi > 80m) volumeScore -= 2;
        volumeScore = Math.Clamp(volumeScore, 0, 15);

        // 4. Price Action, VWAP & Anti-Trap Safety (0-15)
        int priceActionScore = 5;
        if (!signal.EntryZone.IsExtendedAboveNoChase && !trap.IsTopBuyingTrap && !trap.IsFallingKnifeTrap) priceActionScore += 5;
        decimal distFromSupportPct = ind.SupportLevel > 0 ? ((currentPrice - ind.SupportLevel) / ind.SupportLevel) * 100m : 5m;
        if (distFromSupportPct >= 0m && distFromSupportPct <= 4.5m) priceActionScore += 5;
        else if (ind.DistanceFrom52WHighPct <= 12m && currentPrice > ema20) priceActionScore += 4;
        else if (distFromSupportPct <= 8m) priceActionScore += 2;
        if (trap.IsTopBuyingTrap) priceActionScore -= 5;
        if (trap.IsFallingKnifeTrap) priceActionScore -= 7;
        priceActionScore = Math.Clamp(priceActionScore, 0, 15);

        // 5. Risk/Reward Quality (0-15)
        int rrScore = 0;
        if (signal.RiskRewardRatio >= 2.5m) rrScore += 11;
        else if (signal.RiskRewardRatio >= 1.8m) rrScore += 9;
        else if (signal.RiskRewardRatio >= 1.5m) rrScore += 7;
        else rrScore += 3;

        if (!signal.ExceedsMaxRiskLimit) rrScore += 4;
        rrScore = Math.Clamp(rrScore, 0, 15);

        // 6. Market Regime Alignment (0-10)
        int regimeScore = marketRegime switch
        {
            "strong_bullish" => (signal.Action.Contains("BUY") || signal.Action.Contains("ACCUMULATE")) ? 10 : 6,
            "weak_bullish" => (signal.Action.Contains("BUY") || signal.Action.Contains("ACCUMULATE")) ? 8 : 5,
            "sideways" => signal.Action.Contains("BUY") || signal.Action.Contains("ACCUMULATE") ? 7 : 4,
            "bearish" => signal.Action.Contains("LEADER") || signal.Action.Contains("ACCUMULATE") ? 5 : 2,
            _ => 5
        };
        if (signal.MultiTimeframe != null && signal.MultiTimeframe.AlignedCount < 2)
        {
            regimeScore = Math.Max(1, regimeScore - 2);
        }
        regimeScore = Math.Clamp(regimeScore, 0, 10);

        int total = Math.Clamp(trendScore + momentumScore + volumeScore + priceActionScore + rrScore + regimeScore, 0, 100);
        string rating = total switch
        {
            >= 85 => "Excellent setup",
            >= 75 => "Strong setup",
            >= 65 => "Moderate setup",
            >= 50 => "Weak setup",
            _ => "Avoid"
        };

        return new TradeQualityScore
        {
            TotalScore = total,
            RatingLabel = rating,
            TrendStrength = trendScore,
            MomentumStrength = momentumScore,
            VolumeConfirmation = volumeScore,
            PriceActionAndSupport = priceActionScore,
            RiskRewardQuality = rrScore,
            MarketRegimeAlignment = regimeScore,
            Breakdown = new List<ScoreComponent>
            {
                new() { Name = "Trend Strength", Score = trendScore, MaxScore = 25, Detail = $"{ind.OverallTrend} · ADX {adx:N1} (+DI {plusDi:N0}/-DI {minusDi:N0})" },
                new() { Name = "Momentum Strength", Score = momentumScore, MaxScore = 20, Detail = macdCross.SustainabilityVerdict != "N/A" ? $"RSI {rsi:N1}, MACD {macdCross.State} ({macdCross.SustainabilityVerdict}, {macdCross.SustainabilityScore}%)" : $"RSI {rsi:N1}, MACD {macdCross.State} (Hist {macdHist:N2})" },
                new() { Name = "Volume & Money Flow", Score = volumeScore, MaxScore = 15, Detail = $"{ind.VolumeRatio:N2}x 20D avg · OBV {ind.ObvTrend} · MFI {mfi:N0}" },
                new() { Name = "Price Action & Anti-Trap", Score = priceActionScore, MaxScore = 15, Detail = $"{signal.EntryZone.EntryStatus} · {trap.TrapRisk}" },
                new() { Name = "Risk / Reward Quality", Score = rrScore, MaxScore = 15, Detail = $"RRR 1:{signal.RiskRewardRatio:N1} · SL {signal.StopLossPercent:N1}%" },
                new() { Name = "Market Regime Alignment", Score = regimeScore, MaxScore = 10, Detail = $"{marketRegime.Replace('_', ' ').ToUpperInvariant()}" }
            }
        };
    }

    private static EntryZone BuildSwingEntryZone(
        decimal currentPrice,
        decimal ema20,
        decimal ema50,
        decimal support,
        decimal resistance,
        decimal bbLower,
        decimal atr,
        string marketRegime,
        TechnicalIndicators ind)
    {
        decimal vwap20 = (ind.Vwap20.HasValue && ind.Vwap20.Value > 0m) ? ind.Vwap20.Value : ema20;
        var trap = ind.EntryTrap ?? new EntryTrapAnalysis();
        decimal rsi = ind.Rsi14 ?? 50m;

        // Structural pullback anchor: confluence of rising 20 EMA, 20D VWAP, and 20D support
        decimal fairValueAnchor = Math.Round((ema20 + vwap20) / 2m, 2);
        decimal pullbackEntry = marketRegime == "sideways"
            ? Math.Round(Math.Max(support * 1.005m, bbLower * 1.005m), 2)
            : Math.Round(Math.Max(support * 1.01m, Math.Min(ema20 * 1.005m, fairValueAnchor)), 2);

        if (pullbackEntry > currentPrice * 1.005m)
        {
            pullbackEntry = Math.Round(Math.Max(support * 1.005m, currentPrice - (0.65m * atr)), 2);
        }

        decimal breakoutEntry = Math.Round(resistance * 1.003m, 2);
        decimal idealEntry;
        string bestReason;
        bool isFallingKnifeReclaim = trap.IsFallingKnifeTrap || (currentPrice < ema20 * 0.985m && currentPrice < ema50);

        if (isFallingKnifeReclaim)
        {
            // Do NOT suggest buying a falling knife at LTP — wait for reclaim above 20 EMA / structure
            decimal reclaimLevel = Math.Max(ema20 * 1.005m, Math.Min(resistance * 0.995m, currentPrice * 1.035m));
            idealEntry = Math.Round(reclaimLevel, 2);
            bestReason = $"Await reclaim above EMA 20 (₹{ema20:N2}) — do not catch falling knife";
        }
        else if (marketRegime == "sideways")
        {
            idealEntry = Math.Round(Math.Min(currentPrice, pullbackEntry * 1.005m), 2);
            bestReason = $"Range support / Lower BB limit entry near ₹{pullbackEntry:N2}";
        }
        else if (trap.IsTopBuyingTrap || currentPrice > Math.Max(ema20 * 1.028m, Math.Min(ema20 * 1.055m, ema20 + (1.45m * atr))) || rsi > 71m)
        {
            // Stretched above moving average / VWAP — suggest disciplined pullback entry strictly below LTP
            idealEntry = Math.Round(Math.Min(currentPrice * 0.985m, pullbackEntry), 2);
            bestReason = $"Wait for pullback to 20 EMA / 20D VWAP (₹{pullbackEntry:N2}) — avoid top-buying";
        }
        else if (ind.BreakoutVolumeConfirmed || ind.IsVcpSqueeze)
        {
            idealEntry = Math.Round(Math.Min(currentPrice, Math.Max(pullbackEntry, currentPrice - (0.18m * atr))), 2);
            bestReason = ind.IsVcpSqueeze
                ? $"VCP Squeeze low-risk limit entry near ₹{idealEntry:N2}"
                : $"Volume-confirmed breakout limit near ₹{idealEntry:N2}";
        }
        else
        {
            // Inside healthy value zone: suggest disciplined limit price toward EMA 20 / 20D VWAP rather than chasing market price
            decimal limitValue = Math.Max(pullbackEntry, currentPrice - (0.28m * atr));
            idealEntry = Math.Round(Math.Min(currentPrice, limitValue), 2);
            bestReason = $"Limit entry near 20 EMA (₹{ema20:N2}) / 20D VWAP (₹{vwap20:N2}) value zone";
        }

        decimal rangeMin = Math.Round(idealEntry * 0.992m, 2);
        decimal rangeMax = Math.Round(idealEntry * 1.008m, 2);
        decimal noChase = Math.Round(Math.Max(rangeMax, Math.Min(idealEntry + (1.0m * atr), idealEntry * 1.04m)), 2);

        bool isExtended = !isFallingKnifeReclaim && currentPrice > noChase;
        decimal distPct = idealEntry > 0m ? Math.Round(((currentPrice - idealEntry) / idealEntry) * 100m, 2) : 0m;

        string status = isFallingKnifeReclaim
            ? "Falling Knife — Await Reclaim"
            : (isExtended || trap.IsTopBuyingTrap)
                ? "Extended — Do Not Chase"
                : currentPrice >= breakoutEntry * 0.995m
                    ? "Breakout Trigger Zone"
                    : currentPrice <= pullbackEntry * 1.015m
                        ? "Pullback Value Zone"
                        : "In Acceptable Entry Zone";

        return new EntryZone
        {
            IdealEntry = idealEntry,
            BestEntryPrice = idealEntry,
            DistanceToBestEntryPct = distPct,
            BestEntryReason = bestReason,
            AcceptableRangeMin = rangeMin,
            AcceptableRangeMax = rangeMax,
            BreakoutEntry = breakoutEntry,
            PullbackEntry = pullbackEntry,
            NoChasePrice = noChase,
            IsExtendedAboveNoChase = isExtended,
            EntryStatus = status
        };
    }

    private static EntryZone BuildPositionalEntryZone(
        decimal currentPrice,
        decimal ema50,
        decimal ema200,
        decimal multiWeekSupport,
        decimal multiWeekResistance,
        decimal atr,
        string marketRegime,
        TechnicalIndicators ind)
    {
        decimal vwap20 = (ind.Vwap20.HasValue && ind.Vwap20.Value > 0m) ? ind.Vwap20.Value : ema50;
        var trap = ind.EntryTrap ?? new EntryTrapAnalysis();

        decimal ema20 = (ind.Ema20.HasValue && ind.Ema20.Value > 0m) ? ind.Ema20.Value : vwap20;
        decimal baseAnchor = Math.Max(ema50, Math.Min(ema20, vwap20));
        decimal pullbackEntry = Math.Round(Math.Max(multiWeekSupport * 1.015m, Math.Min(baseAnchor * 1.01m, (ema50 + vwap20) / 2m)), 2);
        if (pullbackEntry > currentPrice * 1.005m)
        {
            pullbackEntry = Math.Round(Math.Max(multiWeekSupport * 1.01m, currentPrice - (0.85m * atr)), 2);
        }

        decimal breakoutEntry = Math.Round(multiWeekResistance * 1.004m, 2);
        decimal idealEntry;
        string bestReason;
        bool isFallingKnifeReclaim = trap.IsFallingKnifeTrap || (currentPrice < ema50 * 0.98m && currentPrice < ema200);
        bool isStretchedFromEmas = currentPrice > ema50 * 1.095m || (ema20 > 0m && currentPrice > ema20 * 1.05m);

        if (isFallingKnifeReclaim)
        {
            idealEntry = Math.Round(Math.Max(ema50 * 1.008m, currentPrice * 1.035m), 2);
            bestReason = $"Await positional base & reclaim above 50 EMA (₹{ema50:N2})";
        }
        else if (marketRegime == "sideways")
        {
            idealEntry = pullbackEntry;
            bestReason = $"Accumulate near multi-week support ₹{pullbackEntry:N2}";
        }
        else if (trap.IsTopBuyingTrap || isStretchedFromEmas)
        {
            idealEntry = Math.Round(Math.Min(currentPrice * 0.98m, pullbackEntry), 2);
            bestReason = $"Wait for pullback toward 20D VWAP / 50 EMA (₹{pullbackEntry:N2})";
        }
        else
        {
            decimal limitValue = Math.Max(pullbackEntry, currentPrice - (0.35m * atr));
            idealEntry = Math.Round(Math.Min(currentPrice, limitValue), 2);
            bestReason = $"Positional limit entry near 20D VWAP (₹{vwap20:N2}) / 50 EMA (₹{ema50:N2})";
        }

        decimal rangeMin = Math.Round(idealEntry * 0.985m, 2);
        decimal rangeMax = Math.Round(idealEntry * 1.015m, 2);
        decimal noChase = Math.Round(Math.Max(rangeMax, Math.Min(idealEntry + (1.4m * atr), idealEntry * 1.055m)), 2);

        bool isExtended = !isFallingKnifeReclaim && currentPrice > noChase;
        decimal distPct = idealEntry > 0m ? Math.Round(((currentPrice - idealEntry) / idealEntry) * 100m, 2) : 0m;

        string status = isFallingKnifeReclaim
            ? "Falling Knife — Await Reclaim"
            : (isExtended || trap.IsTopBuyingTrap)
                ? "Extended — Do Not Chase"
                : currentPrice >= breakoutEntry * 0.995m
                    ? "Breakout Trigger Zone"
                    : currentPrice <= pullbackEntry * 1.02m
                        ? "Pullback Accumulation Zone"
                        : "In Acceptable Entry Zone";

        return new EntryZone
        {
            IdealEntry = idealEntry,
            BestEntryPrice = idealEntry,
            DistanceToBestEntryPct = distPct,
            BestEntryReason = bestReason,
            AcceptableRangeMin = rangeMin,
            AcceptableRangeMax = rangeMax,
            BreakoutEntry = breakoutEntry,
            PullbackEntry = pullbackEntry,
            NoChasePrice = noChase,
            IsExtendedAboveNoChase = isExtended,
            EntryStatus = status
        };
    }

    private static void FinalizeSignalMetrics(TradeSignal signal, decimal entryRef, decimal risk)
    {
        signal.Target1Percent = entryRef > 0 ? Math.Round(((signal.Target1 - entryRef) / entryRef) * 100m, 2) : 0m;
        signal.Target2Percent = entryRef > 0 ? Math.Round(((signal.Target2 - entryRef) / entryRef) * 100m, 2) : 0m;
        decimal reward = signal.Target1 - entryRef;
        signal.RiskRewardRatio = risk > 0 ? Math.Round(Math.Max(0m, reward / risk), 2) : 1.5m;

        decimal pWin = signal.WinProbabilityPercent / 100m;
        signal.ExpectedValue = Math.Round((pWin * signal.Target1Percent) - ((1m - pWin) * signal.StopLossPercent), 2);
    }

    /// <summary>
    /// Replaces raw additive heuristic win-rate estimates with a strictly causal per-stock
    /// Triple-Barrier empirical probability (López de Prado) shrunk via Empirical Bayes toward
    /// the RRR-adjusted Nifty 500 base rate, then enforces capital-preservation EV / RRR / ATR guardrails.
    /// </summary>
    private static void ApplyEmpiricalProbabilityAndCapitalGuardrails(
        List<StockQuote> quotes,
        TechnicalIndicators ind,
        TradeSignal signal,
        decimal entryRef,
        decimal risk,
        bool isSwing)
    {
        var (empiricalPct, sampleCount) = CalculateEmpiricalTripleBarrierProbability(
            quotes, signal.StopLossPercent, signal.Target1Percent, isSwing);

        signal.EmpiricalSetupSampleSize = sampleCount;
        signal.EmpiricalSetupWinRatePct = empiricalPct;

        // Empirical Bayes blend: anchor to Triple-Barrier historical probability, allow bounded +/-10%
        // confluence adjustment from the current structural checklist (never inflates fake 85%+ win rates!)
        decimal heuristicDelta = (signal.WinProbabilityPercent - 54m) * 0.28m;
        decimal confluenceAdj = Math.Clamp(heuristicDelta, -10m, 10m);
        if (ind.IsVcpSqueeze) confluenceAdj += 2.5m;
        if (ind.IsVolumeDryUpPullback) confluenceAdj += 2.0m;

        int calibratedWinProb = Math.Clamp((int)Math.Round(empiricalPct + confluenceAdj), 22, 72);
        signal.WinProbabilityPercent = calibratedWinProb;

        // Recompute Expected Value using the empirically calibrated win probability
        decimal pWin = calibratedWinProb / 100m;
        signal.ExpectedValue = Math.Round((pWin * signal.Target1Percent) - ((1m - pWin) * signal.StopLossPercent), 2);

        if (sampleCount >= 4)
        {
            signal.Rationales.Add($"📊 Triple-Barrier Calibrated Win Est.: {calibratedWinProb}% (stock historical barrier rate {empiricalPct:N1}%, n={sampleCount} prior setups; EV {signal.ExpectedValue:+0.00;-0.00;0.00}%).");
        }

        // Capital-Preservation Guardrail #1: Never issue BUY / STRONG BUY on thin/negative expectancy or poor RRR
        decimal minRrr = isSwing ? 1.45m : 1.75m;
        if (signal.Action is "STRONG BUY" or "BUY" && (signal.ExpectedValue <= 0.15m || signal.RiskRewardRatio < minRrr))
        {
            signal.Action = "HOLD / NEUTRAL";
            signal.RiskGrade = "C (Thin Expectancy / RRR)";
            signal.SetupType = "Capital Preservation — Insufficient EV or Risk/Reward";
            signal.Rationales.Insert(0, $"🛡️ Capital-Preservation Guardrail: Calibrated EV ({signal.ExpectedValue:+0.00;-0.00;0.00}%) or RRR (1:{signal.RiskRewardRatio:N2}) is below safety floor — wait for a tighter pullback entry.");
        }

        // Capital-Preservation Guardrail #2: Cap sizing / aggression on hyper-volatile whip-out stocks (ATR% >= 6.5%)
        if (ind.AtrPercent.HasValue && ind.AtrPercent.Value >= 6.5m && signal.Action is "STRONG BUY" or "BUY")
        {
            if (ind.AtrPercent.Value >= 7.8m)
            {
                signal.Action = "ACCUMULATE";
                signal.RiskGrade = "B (High Volatility — Half Size)";
            }
            else if (signal.Action == "STRONG BUY")
            {
                signal.Action = "BUY";
            }
            signal.PositionSizingGuideline = $"Half-size volatility cap (ATR {ind.AtrPercent:N1}%/day): cap risk at 0.5% of portfolio to avoid stop whip-outs.";
            signal.Rationales.Add($"⚠️ Elevated Daily Volatility (ATR {ind.AtrPercent:N1}%): position size reduced to protect against gap/stop whip-outs.");
        }
    }

    /// <summary>
    /// Strictly causal Triple-Barrier historical simulation on the stock's own prior bars:
    /// checks how often past constructive trend bars hit Target1% before StopLoss% within horizon bars,
    /// then applies Beta-Binomial Empirical Bayes shrinkage (prior weight m = 10) for statistical honesty.
    /// </summary>
    private static (decimal CalibratedWinRatePct, int SampleCount) CalculateEmpiricalTripleBarrierProbability(
        List<StockQuote> quotes,
        decimal stopLossPct,
        decimal target1Pct,
        bool isSwing)
    {
        decimal slFrac = Math.Clamp(stopLossPct / 100m, 0.015m, 0.14m);
        decimal tpFrac = Math.Clamp(target1Pct / 100m, 0.025m, 0.30m);

        // Conservative RRR-aware prior p0: random-walk hit prob sl/(sl+tp) + small positive equity drift (+5%)
        decimal priorProb = Math.Clamp((slFrac / (slFrac + tpFrac)) + 0.05m, 0.34m, 0.52m);
        const decimal priorWeight = 10m;

        int horizon = isSwing ? 15 : 35;
        if (quotes == null || quotes.Count < 65 + horizon)
        {
            return (Math.Round(priorProb * 100m, 1), 0);
        }

        int n = quotes.Count;
        var ema20 = new decimal[n];
        var ema50 = new decimal[n];
        decimal k20 = 2m / 21m;
        decimal k50 = 2m / 51m;
        ema20[0] = quotes[0].Close;
        ema50[0] = quotes[0].Close;
        for (int i = 1; i < n; i++)
        {
            ema20[i] = (quotes[i].Close - ema20[i - 1]) * k20 + ema20[i - 1];
            ema50[i] = (quotes[i].Close - ema50[i - 1]) * k50 + ema50[i - 1];
        }

        int sampleCount = 0;
        decimal weightedWins = 0m;
        int cooldown = Math.Max(6, horizon / 2);
        int lastEvalBar = -cooldown;
        int maxStart = n - horizon - 2; // Strictly prior bars with full realized horizon (zero leakage)

        for (int i = 55; i <= maxStart; i++)
        {
            if (i - lastEvalBar < cooldown) continue;
            decimal entry = quotes[i].Close;
            if (entry <= 0m) continue;

            // Comparable constructive bullish setup (above EMA20 & EMA50, not deeply extended)
            bool setupMatch = isSwing
                ? (entry >= ema20[i] && ema20[i] >= ema50[i] && entry <= ema20[i] * 1.06m)
                : (entry >= ema50[i] && ema20[i] >= ema50[i] * 0.99m && entry <= ema50[i] * 1.10m);

            if (!setupMatch) continue;

            lastEvalBar = i;
            sampleCount++;

            decimal stopPx = entry * (1m - slFrac);
            decimal targetPx = entry * (1m + tpFrac);
            int outcome = 0; // +1 = TP first, -1 = SL first, 0 = time expiry

            for (int k = 1; k <= horizon; k++)
            {
                var bar = quotes[i + k];
                // Conservative: if both stop and target hit in same bar, assume stop hit first
                if (bar.Low <= stopPx)
                {
                    outcome = -1;
                    break;
                }
                if (bar.High >= targetPx)
                {
                    outcome = 1;
                    break;
                }
            }

            if (outcome == 1)
            {
                weightedWins += 1.0m;
            }
            else if (outcome == 0)
            {
                decimal finalRet = (quotes[i + horizon].Close - entry) / entry;
                if (finalRet >= tpFrac * 0.5m) weightedWins += 0.65m;
                else if (finalRet > 0.005m) weightedWins += 0.45m;
            }
        }

        decimal shrunkProb = (weightedWins + (priorWeight * priorProb)) / (sampleCount + priorWeight);
        return (Math.Round(Math.Clamp(shrunkProb * 100m, 24m, 70m), 1), sampleCount);
    }

    /// <summary>
    /// Detects Minervini Volatility Contraction Pattern (VCP: ATR5/ATR20 <= 0.75 in Stage-2 base near 52W highs)
    /// and O'Neil Volume Dry-Up (VDU: low-volume red/pullback sessions near rising 20 EMA).
    /// </summary>
    private static (decimal? VcpRatio, bool IsVcpSqueeze, bool IsVolumeDryUpPullback) EvaluateVcpAndVolumeDryUp(
        List<StockQuote> quotes,
        TechnicalIndicators ind,
        decimal currentPrice)
    {
        if (quotes.Count < 25 || currentPrice <= 0m) return (null, false, false);

        int n = quotes.Count;
        decimal SumTr(int startIdx, int count)
        {
            decimal sum = 0m;
            for (int i = startIdx; i < startIdx + count; i++)
            {
                decimal h = quotes[i].High;
                decimal l = quotes[i].Low;
                decimal pc = quotes[i - 1].Close;
                sum += Math.Max(h - l, Math.Max(Math.Abs(h - pc), Math.Abs(l - pc)));
            }
            return sum / Math.Max(1, count);
        }

        decimal atr5 = SumTr(n - 5, 5);
        decimal atr20 = SumTr(n - 20, 20);
        decimal? vcpRatio = atr20 > 0m ? Math.Round(atr5 / atr20, 2) : null;

        decimal ema20 = ind.Ema20 ?? currentPrice;
        decimal ema50 = ind.Ema50 ?? ema20;
        bool stage2Base = currentPrice >= ema50 && ema20 >= ema50 * 0.99m && currentPrice >= ema20 * 0.97m;
        bool notExtended = ind.ExtensionFromEma20Pct.HasValue && ind.ExtensionFromEma20Pct.Value <= 4.5m;
        bool notDistributing = ind.ObvTrend is not ("Distribution" or "Bearish Divergence");

        bool isVcpSqueeze = vcpRatio.HasValue
            && vcpRatio.Value <= 0.75m
            && stage2Base
            && notExtended
            && ind.DistanceFrom52WHighPct <= 18m
            && notDistributing;

        // Volume Dry-Up (VDU) Pullback: within -1.5%..+3.0% of 20 EMA, red/quiet sessions have < 0.78x 20D avg volume
        bool isVduPullback = false;
        if (stage2Base && ind.AvgVolume20 > 0 && ind.ExtensionFromEma20Pct.HasValue
            && ind.ExtensionFromEma20Pct.Value >= -1.5m && ind.ExtensionFromEma20Pct.Value <= 3.0m
            && notDistributing)
        {
            long downVolSum = 0;
            int downCount = 0;
            for (int i = n - 5; i < n; i++)
            {
                if (quotes[i].Close <= quotes[i - 1].Close)
                {
                    downVolSum += Math.Max(0L, quotes[i].Volume);
                    downCount++;
                }
            }
            if (downCount >= 1)
            {
                decimal avgDownVolRatio = (decimal)(downVolSum / (double)downCount) / ind.AvgVolume20;
                isVduPullback = avgDownVolRatio <= 0.78m;
            }
        }

        return (vcpRatio, isVcpSqueeze, isVduPullback);
    }

    private static MultiTimeframeConfirmation CalculateMultiTimeframeConfirmation(
        List<StockQuote> dailyQuotes,
        List<StockQuote>? intradayQuotes,
        TechnicalIndicators dailyInd,
        decimal currentPrice,
        bool isSwing)
    {
        var list = new List<TimeframeAlignment>();

        // Daily assessment
        string dailyTrend = dailyInd.Ema20.HasValue && dailyInd.Ema50.HasValue
            ? (currentPrice > dailyInd.Ema20 && dailyInd.Ema20 > dailyInd.Ema50 ? "Bullish" : currentPrice < dailyInd.Ema20 && dailyInd.Ema20 < dailyInd.Ema50 ? "Bearish" : "Sideways")
            : "Neutral";

        // Weekly resampled assessment
        var weeklyBars = ResampleWeekly(dailyQuotes);
        var (weeklyTrend, weeklyRsi, weeklySummary) = EvaluateTimeframeSeries(weeklyBars, 10, 20, currentPrice, "Weekly");

        if (isSwing)
        {
            // 4-Hour from intraday 60m quotes if available, else short-term 5-bar price structure
            TimeframeAlignment tf4h;
            if (intradayQuotes != null && intradayQuotes.Count >= 16)
            {
                var fourHourBars = ResampleFourHour(intradayQuotes);
                var (t4h, r4h, s4h) = EvaluateTimeframeSeries(fourHourBars, 10, 20, currentPrice, "4-Hour");
                tf4h = new TimeframeAlignment
                {
                    Timeframe = "4-Hour",
                    Role = "Entry Structure",
                    Trend = t4h,
                    Rsi = r4h,
                    IsAligned = t4h == "Bullish",
                    Summary = s4h
                };
            }
            else
            {
                var recent5 = dailyQuotes.Skip(Math.Max(0, dailyQuotes.Count - 5)).ToList();
                bool shortBull = recent5.Count >= 2 && currentPrice >= recent5[0].Close && currentPrice >= (dailyInd.Ema20 ?? currentPrice);
                tf4h = new TimeframeAlignment
                {
                    Timeframe = "4-Hour (Est.)",
                    Role = "Entry Structure",
                    Trend = shortBull ? "Bullish" : "Sideways",
                    Rsi = dailyInd.Rsi14,
                    IsAligned = shortBull,
                    Summary = shortBull ? "Short-term momentum holding above 5D pivot & 20 EMA." : "Consolidating below short-term swing pivot."
                };
            }

            list.Add(tf4h);
            list.Add(new TimeframeAlignment
            {
                Timeframe = "Daily",
                Role = "Primary Trend",
                Trend = dailyTrend,
                Rsi = dailyInd.Rsi14,
                IsAligned = dailyTrend == "Bullish",
                Summary = $"EMA20 ₹{dailyInd.Ema20:N1} vs EMA50 ₹{dailyInd.Ema50:N1} · RSI {dailyInd.Rsi14:N1}"
            });
            list.Add(new TimeframeAlignment
            {
                Timeframe = "Weekly",
                Role = "Broader Context",
                Trend = weeklyTrend,
                Rsi = weeklyRsi,
                IsAligned = weeklyTrend == "Bullish",
                Summary = weeklySummary
            });
        }
        else
        {
            var monthlyBars = ResampleMonthly(dailyQuotes);
            var (monthlyTrend, monthlyRsi, monthlySummary) = EvaluateTimeframeSeries(monthlyBars, 6, 12, currentPrice, "Monthly");

            list.Add(new TimeframeAlignment
            {
                Timeframe = "Daily",
                Role = "Entry & Exit",
                Trend = dailyTrend,
                Rsi = dailyInd.Rsi14,
                IsAligned = dailyTrend == "Bullish",
                Summary = $"EMA20 ₹{dailyInd.Ema20:N1} vs EMA50 ₹{dailyInd.Ema50:N1}"
            });
            list.Add(new TimeframeAlignment
            {
                Timeframe = "Weekly",
                Role = "Structural Trend",
                Trend = weeklyTrend,
                Rsi = weeklyRsi,
                IsAligned = weeklyTrend == "Bullish",
                Summary = weeklySummary
            });
            list.Add(new TimeframeAlignment
            {
                Timeframe = "Monthly",
                Role = "Long-Term Context",
                Trend = monthlyTrend,
                Rsi = monthlyRsi,
                IsAligned = monthlyTrend == "Bullish",
                Summary = monthlySummary
            });
        }

        int aligned = list.Count(t => t.IsAligned);
        return new MultiTimeframeConfirmation
        {
            Strategy = isSwing ? "Swing" : "Positional",
            AlignedCount = aligned,
            TotalCount = list.Count,
            OverallAlignment = aligned == list.Count ? "Aligned Bullish" : aligned >= 2 ? "Partially Aligned" : "Conflicting",
            Timeframes = list
        };
    }

    private static (string Trend, decimal? Rsi, string Summary) EvaluateTimeframeSeries(
        List<StockQuote> bars,
        int fastPeriod,
        int slowPeriod,
        decimal currentPrice,
        string label)
    {
        if (bars.Count < 6)
        {
            return ("Neutral", null, $"Insufficient {label} history ({bars.Count} bars).");
        }

        var closes = bars.Select(b => b.Close).ToList();
        decimal fast = CalculateEma(closes, Math.Min(fastPeriod, closes.Count));
        decimal slow = CalculateEma(closes, Math.Min(slowPeriod, closes.Count));
        decimal rsi = CalculateRsi(closes, Math.Min(14, Math.Max(3, closes.Count - 1)));

        string trend = currentPrice > fast && fast >= slow
            ? "Bullish"
            : currentPrice < fast && fast <= slow
                ? "Bearish"
                : "Sideways";

        return (trend, rsi, $"{label} EMA{fastPeriod} ₹{fast:N1} / EMA{slowPeriod} ₹{slow:N1} · RSI {rsi:N1}");
    }

    private static List<StockQuote> ResampleWeekly(List<StockQuote> daily)
    {
        var cal = CultureInfo.InvariantCulture.Calendar;
        return daily
            .GroupBy(q => new
            {
                Year = ISOWeek.GetYear(q.Date),
                Week = ISOWeek.GetWeekOfYear(q.Date)
            })
            .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Week)
            .Select(g =>
            {
                var ordered = g.OrderBy(x => x.Date).ToList();
                return new StockQuote
                {
                    Date = ordered[^1].Date,
                    Open = ordered[0].Open,
                    High = ordered.Max(x => x.High),
                    Low = ordered.Min(x => x.Low),
                    Close = ordered[^1].Close,
                    Volume = ordered.Sum(x => x.Volume)
                };
            })
            .ToList();
    }

    private static List<StockQuote> ResampleMonthly(List<StockQuote> daily)
    {
        return daily
            .GroupBy(q => new { q.Date.Year, q.Date.Month })
            .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Month)
            .Select(g =>
            {
                var ordered = g.OrderBy(x => x.Date).ToList();
                return new StockQuote
                {
                    Date = ordered[^1].Date,
                    Open = ordered[0].Open,
                    High = ordered.Max(x => x.High),
                    Low = ordered.Min(x => x.Low),
                    Close = ordered[^1].Close,
                    Volume = ordered.Sum(x => x.Volume)
                };
            })
            .ToList();
    }

    private static List<StockQuote> ResampleFourHour(List<StockQuote> hourly)
    {
        var result = new List<StockQuote>();
        for (int i = 0; i < hourly.Count; i += 4)
        {
            var chunk = hourly.Skip(i).Take(4).ToList();
            if (chunk.Count == 0) continue;
            result.Add(new StockQuote
            {
                Date = chunk[^1].Date,
                Open = chunk[0].Open,
                High = chunk.Max(x => x.High),
                Low = chunk.Min(x => x.Low),
                Close = chunk[^1].Close,
                Volume = chunk.Sum(x => x.Volume)
            });
        }
        return result;
    }

    private static string ClassifyVolumeStatus(decimal volRatio)
    {
        if (volRatio >= 1.8m) return "Heavy Institutional Accumulation 🔥";
        if (volRatio >= 1.3m) return "Above-Average Participation 📈";
        if (volRatio <= 0.7m) return "Low Volume Drift (Low Conviction) ⚠️";
        return "Normal Volume Activity";
    }

    #region Mathematical Indicator Helpers

    private static decimal CalculateEma(List<decimal> values, int period)
    {
        if (values.Count < period)
        {
            return values.LastOrDefault();
        }

        decimal multiplier = 2.0m / (period + 1.0m);
        decimal ema = values.Take(period).Average();

        for (int i = period; i < values.Count; i++)
        {
            ema = (values[i] - ema) * multiplier + ema;
        }

        return Math.Round(ema, 2);
    }

    private static decimal CalculateRsi(List<decimal> values, int period)
    {
        if (values.Count <= period)
        {
            return 50m;
        }

        decimal gains = 0;
        decimal losses = 0;

        for (int i = 1; i <= period; i++)
        {
            decimal diff = values[i] - values[i - 1];
            if (diff > 0) gains += diff;
            else losses += Math.Abs(diff);
        }

        decimal avgGain = gains / period;
        decimal avgLoss = losses / period;

        for (int i = period + 1; i < values.Count; i++)
        {
            decimal diff = values[i] - values[i - 1];
            decimal gain = diff > 0 ? diff : 0;
            decimal loss = diff < 0 ? Math.Abs(diff) : 0;

            avgGain = (avgGain * (period - 1) + gain) / period;
            avgLoss = (avgLoss * (period - 1) + loss) / period;
        }

        if (avgLoss == 0) return 100m;
        decimal rs = avgGain / avgLoss;
        decimal rsi = 100m - (100m / (1m + rs));

        return Math.Round(rsi, 1);
    }

    private readonly record struct MacdComputationResult(
        decimal MacdLine,
        decimal SignalLine,
        decimal Histogram,
        decimal? PrevMacdLine,
        decimal? PrevSignalLine,
        decimal? PrevHistogram,
        decimal? Prev2Histogram,
        int? BarsSinceBullishCrossover,
        int? BarsSinceBearishCrossover,
        bool HasSeries);

    private static MacdComputationResult CalculateMacd(List<decimal> values)
    {
        if (values.Count < 35)
        {
            return new MacdComputationResult(0m, 0m, 0m, null, null, null, null, null, null, false);
        }

        decimal kFast = 2.0m / 13.0m;
        decimal kSlow = 2.0m / 27.0m;
        decimal kSignal = 2.0m / 10.0m;

        decimal fastEma = values.Take(12).Average();
        for (int i = 12; i < 26; i++)
        {
            fastEma = (values[i] - fastEma) * kFast + fastEma;
        }

        decimal slowEma = values.Take(26).Average();

        var macdSeries = new List<decimal>(values.Count - 26);
        for (int i = 26; i < values.Count; i++)
        {
            fastEma = (values[i] - fastEma) * kFast + fastEma;
            slowEma = (values[i] - slowEma) * kSlow + slowEma;
            macdSeries.Add(fastEma - slowEma);
        }

        if (macdSeries.Count < 9)
        {
            decimal lastM = Math.Round(macdSeries.LastOrDefault(), 2);
            return new MacdComputationResult(lastM, lastM, 0m, null, null, null, null, null, null, false);
        }

        // Build aligned (MACD, Signal, Histogram) series starting at index 8 (9-bar SMA seed)
        int alignedCount = macdSeries.Count - 8;
        var alignedMacd = new decimal[alignedCount];
        var alignedSig = new decimal[alignedCount];
        var alignedHist = new decimal[alignedCount];

        decimal signal = macdSeries.Take(9).Average();
        alignedMacd[0] = macdSeries[8];
        alignedSig[0] = signal;
        alignedHist[0] = alignedMacd[0] - alignedSig[0];

        for (int i = 9; i < macdSeries.Count; i++)
        {
            signal = (macdSeries[i] - signal) * kSignal + signal;
            int idx = i - 8;
            alignedMacd[idx] = macdSeries[i];
            alignedSig[idx] = signal;
            alignedHist[idx] = alignedMacd[idx] - alignedSig[idx];
        }

        int last = alignedCount - 1;
        decimal currentMacd = alignedMacd[last];
        decimal currentSig = alignedSig[last];
        decimal currentHist = alignedHist[last];

        decimal? prevMacd = last >= 1 ? Math.Round(alignedMacd[last - 1], 2) : null;
        decimal? prevSig = last >= 1 ? Math.Round(alignedSig[last - 1], 2) : null;
        decimal? prevHist = last >= 1 ? Math.Round(alignedHist[last - 1], 2) : null;
        decimal? prev2Hist = last >= 2 ? Math.Round(alignedHist[last - 2], 2) : null;

        int? barsSinceBullish = null;
        int? barsSinceBearish = null;

        if (currentMacd > currentSig)
        {
            int minIdx = Math.Max(1, last - 10);
            for (int j = last; j >= minIdx; j--)
            {
                if (alignedMacd[j] <= alignedSig[j])
                {
                    break;
                }
                if (alignedMacd[j] > alignedSig[j] && alignedMacd[j - 1] <= alignedSig[j - 1])
                {
                    barsSinceBullish = last - j;
                    break;
                }
            }
        }
        else if (currentMacd < currentSig)
        {
            int minIdx = Math.Max(1, last - 10);
            for (int j = last; j >= minIdx; j--)
            {
                if (alignedMacd[j] >= alignedSig[j])
                {
                    break;
                }
                if (alignedMacd[j] < alignedSig[j] && alignedMacd[j - 1] >= alignedSig[j - 1])
                {
                    barsSinceBearish = last - j;
                    break;
                }
            }
        }

        return new MacdComputationResult(
            Math.Round(currentMacd, 2),
            Math.Round(currentSig, 2),
            Math.Round(currentHist, 2),
            prevMacd,
            prevSig,
            prevHist,
            prev2Hist,
            barsSinceBullish,
            barsSinceBearish,
            true);
    }

    private static MacdCrossoverInfo EvaluateMacdCrossoverSustainability(
        List<StockQuote> quotes,
        TechnicalIndicators ind,
        MacdComputationResult macd,
        decimal currentPrice)
    {
        var info = new MacdCrossoverInfo
        {
            PrevMacdLine = macd.PrevMacdLine,
            PrevMacdSignal = macd.PrevSignalLine,
            PrevMacdHistogram = macd.PrevHistogram,
            IsAboveZeroLine = macd.MacdLine > 0m,
            IsMacdRising = macd.PrevMacdLine.HasValue && macd.MacdLine > macd.PrevMacdLine.Value,
            IsHistogramExpanding = macd.PrevHistogram.HasValue && macd.Histogram > macd.PrevHistogram.Value && macd.Histogram > 0m
        };

        if (!macd.HasSeries)
        {
            info.State = "Neutral";
            info.SustainabilityVerdict = "N/A";
            info.Summary = "Insufficient price history (<35 bars) for MACD crossover sustainability analysis.";
            return info;
        }

        bool isFreshBullishCross = macd.BarsSinceBullishCrossover.HasValue
            && macd.BarsSinceBullishCrossover.Value <= 3
            && macd.MacdLine > macd.SignalLine;
        bool isFreshBearishCross = macd.BarsSinceBearishCrossover.HasValue
            && macd.BarsSinceBearishCrossover.Value <= 3
            && macd.MacdLine < macd.SignalLine;
        bool isBullishSpread = macd.MacdLine > macd.SignalLine && macd.Histogram > 0m;

        info.IsBullishCrossover = isFreshBullishCross;
        info.IsBearishCrossover = isFreshBearishCross;
        info.BarsSinceCrossover = isFreshBullishCross
            ? macd.BarsSinceBullishCrossover
            : (isFreshBearishCross ? macd.BarsSinceBearishCrossover : null);

        if (isFreshBullishCross)
        {
            info.State = "Bullish Crossover";
        }
        else if (isBullishSpread)
        {
            info.State = "Bullish Continuation";
        }
        else if (isFreshBearishCross)
        {
            info.State = "Bearish Crossover";
            info.SustainabilityVerdict = "N/A";
            string age = macd.BarsSinceBearishCrossover == 0 ? "today" : $"{macd.BarsSinceBearishCrossover} bar(s) ago";
            info.WarningFactors.Add($"MACD crossed below Signal line ({age}); downward momentum active.");
            info.Summary = $"Bearish MACD Crossover ({age}): MACD {macd.MacdLine:N2} < Signal {macd.SignalLine:N2} (Hist {macd.Histogram:N2}). Avoid buying until momentum reverses.";
            return info;
        }
        else if (macd.MacdLine < macd.SignalLine)
        {
            info.State = "Bearish";
            info.SustainabilityVerdict = "N/A";
            info.Summary = $"Bearish MACD regime (MACD {macd.MacdLine:N2} below Signal {macd.SignalLine:N2}). No bullish crossover active.";
            return info;
        }
        else
        {
            info.State = "Neutral";
            info.SustainabilityVerdict = "N/A";
            info.Summary = $"MACD flat/neutral near Signal line ({macd.MacdLine:N2} vs {macd.SignalLine:N2}).";
            return info;
        }

        // Evaluate sustainability vs. temporary (whipsaw) probability for Bullish Crossover / Continuation
        decimal atr = (ind.Atr14.HasValue && ind.Atr14.Value > 0m) ? ind.Atr14.Value : Math.Max(0.5m, currentPrice * 0.02m);
        decimal minMeaningfulHist = Math.Max(0.03m, Math.Round(atr * 0.03m, 2));
        decimal microHistThreshold = Math.Max(0.02m, Math.Round(atr * 0.015m, 2));

        decimal rsi = ind.Rsi14 ?? 50m;
        decimal volRatio = ind.VolumeRatio;
        bool above20 = !ind.Ema20.HasValue || currentPrice >= ind.Ema20.Value;
        bool above50 = !ind.Ema50.HasValue || currentPrice >= ind.Ema50.Value;
        bool above200 = !ind.Ema200.HasValue || currentPrice >= ind.Ema200.Value;
        bool emaStackBullish = ind.Ema20.HasValue && ind.Ema50.HasValue && ind.Ema20.Value >= ind.Ema50.Value;

        var lastBar = quotes.Count > 0 ? quotes[^1] : null;
        decimal prevClose = quotes.Count >= 2 ? quotes[^2].Close : (lastBar?.Open ?? currentPrice);
        bool bullishCandle = lastBar == null || lastBar.Close >= lastBar.Open || lastBar.Close > prevClose;
        bool overheadResistanceTrap = ind.ResistanceLevel > 0m
            && currentPrice >= ind.ResistanceLevel * 0.985m
            && currentPrice <= ind.ResistanceLevel * 1.002m
            && volRatio < 1.25m;

        int score = 0;

        // 1. Histogram Acceleration & Separation (max 22)
        bool isHistExpanding = info.IsHistogramExpanding;
        bool isTwoBarAccel = isHistExpanding && macd.Prev2Histogram.HasValue && macd.PrevHistogram.HasValue
            && macd.PrevHistogram.Value >= macd.Prev2Histogram.Value;

        if (isHistExpanding && macd.Histogram >= minMeaningfulHist)
        {
            score += 22;
            info.SupportingFactors.Add(isTwoBarAccel
                ? $"Histogram accelerating steadily ({macd.PrevHistogram:N2} → +{macd.Histogram:N2}) with clean separation"
                : $"Histogram expanding cleanly above signal ({macd.PrevHistogram:N2} → +{macd.Histogram:N2})");
        }
        else if (isHistExpanding)
        {
            score += 14;
            info.SupportingFactors.Add($"Histogram turning positive ({macd.PrevHistogram:N2} → +{macd.Histogram:N2}); separation still building");
        }
        else
        {
            score += 4;
            info.WarningFactors.Add($"Histogram flattening/shrinking ({macd.PrevHistogram:N2} → {macd.Histogram:N2}) — fading follow-through");
        }

        // 2. Zero-Line Regime & MACD Slope (max 20)
        bool isNearZeroRising = macd.MacdLine >= -(atr * 0.35m) && info.IsMacdRising;
        if (info.IsAboveZeroLine && info.IsMacdRising)
        {
            score += 20;
            info.SupportingFactors.Add($"MACD above zero-line ({macd.MacdLine:N2}) and rising — bullish trend continuation");
        }
        else if (info.IsAboveZeroLine)
        {
            score += 14;
            info.SupportingFactors.Add($"MACD holding positive above zero-line ({macd.MacdLine:N2})");
        }
        else if (isNearZeroRising)
        {
            score += 11;
            info.SupportingFactors.Add($"MACD rising toward zero-line ({macd.MacdLine:N2}) — early upside inflection");
        }
        else
        {
            score += 2;
            info.WarningFactors.Add($"MACD deeply below zero-line ({macd.MacdLine:N2}) — higher dead-cat bounce risk");
        }

        // 3. Higher-Trend EMA Alignment (max 20)
        if (above20 && above50 && above200 && emaStackBullish)
        {
            score += 20;
            info.SupportingFactors.Add("Aligned with Stage-2 uptrend (Price > EMA 20 > EMA 50 & > EMA 200)");
        }
        else if (above20 && (above50 || above200))
        {
            score += 13;
            info.SupportingFactors.Add("Price reclaiming key short/medium-term EMAs");
        }
        else if (!above50 && !above200)
        {
            score += 0;
            info.WarningFactors.Add("Counter-trend crossover below EMA 50 & EMA 200 — high whipsaw/head-fake risk");
        }
        else
        {
            score += 6;
            info.WarningFactors.Add("Mixed EMA alignment — broader trend not yet fully supportive");
        }

        // 4. Volume Participation (max 18)
        if (volRatio >= 1.35m)
        {
            score += 18;
            info.SupportingFactors.Add($"Strong volume confirmation ({volRatio:N2}x 20D avg) signals institutional buying");
        }
        else if (volRatio >= 1.10m)
        {
            score += 12;
            info.SupportingFactors.Add($"Above-average volume ({volRatio:N2}x 20D avg) supports crossover");
        }
        else if (volRatio >= 0.90m)
        {
            score += 6;
            info.WarningFactors.Add($"Muted volume ({volRatio:N2}x 20D avg) — lacks strong institutional follow-through");
        }
        else
        {
            score += 0;
            info.WarningFactors.Add($"Weak volume ({volRatio:N2}x 20D avg) — low conviction, temporary crossover risk");
        }

        // 5. RSI Momentum Room (max 10)
        if (rsi >= 48m && rsi <= 68m)
        {
            score += 10;
            info.SupportingFactors.Add($"Healthy RSI ({rsi:N1}) with room before overbought zone");
        }
        else if (rsi >= 42m && rsi < 48m)
        {
            score += 7;
            info.SupportingFactors.Add($"Early RSI turn ({rsi:N1}) emerging from pullback");
        }
        else if (rsi > 70m)
        {
            score += 1;
            info.WarningFactors.Add($"Overbought RSI ({rsi:N1}) — late crossover prone to short-term pullback");
        }
        else
        {
            score += 3;
            info.WarningFactors.Add($"Weak RSI ({rsi:N1}) — momentum has not yet crossed bullish threshold");
        }

        // 6. Price Action & Overhead Resistance Trap (max 10)
        if (bullishCandle && !overheadResistanceTrap)
        {
            score += 10;
            info.SupportingFactors.Add("Bullish price close with room/volume to clear overhead supply");
        }
        else if (bullishCandle && overheadResistanceTrap)
        {
            score += 5;
            info.WarningFactors.Add($"Pressing into resistance ₹{ind.ResistanceLevel:N2} without breakout volume");
        }
        else
        {
            score += 2;
            info.WarningFactors.Add("Latest candle closed weak/red despite MACD cross — watch for rejection");
        }

        info.SustainabilityScore = Math.Clamp(score, 0, 100);

        // Hard Temporary / Whipsaw Override Guardrails
        bool isCounterTrendDowntrend = !above50 && !above200 && !info.IsAboveZeroLine;
        bool isFadingLowVol = !isHistExpanding && volRatio < 1.05m;
        bool isOverboughtExhausted = rsi > 72m && (!isHistExpanding || volRatio < 1.10m);
        bool isMicroLowVolCross = macd.Histogram < microHistThreshold && volRatio < 0.95m;
        bool hardTemporaryFlag = isCounterTrendDowntrend || isFadingLowVol || isOverboughtExhausted || isMicroLowVolCross;

        string crossLabel = isFreshBullishCross
            ? $"Bullish MACD Crossover ({(macd.BarsSinceBullishCrossover == 0 ? "today" : $"{macd.BarsSinceBullishCrossover} bar(s) ago")})"
            : "Bullish MACD Continuation";

        if (info.SustainabilityScore >= 68 && !hardTemporaryFlag && isHistExpanding && above20)
        {
            info.SustainabilityVerdict = "Likely to Sustain";
            info.IsLikelyToSustain = true;
            string topReasons = string.Join("; ", info.SupportingFactors.Take(2));
            info.Summary = $"{crossLabel} — Likely to Sustain ({info.SustainabilityScore}/100): {topReasons}.";
        }
        else if (hardTemporaryFlag || info.SustainabilityScore < 48)
        {
            info.SustainabilityVerdict = "Likely Temporary";
            info.IsLikelyTemporary = true;
            string topWarnings = info.WarningFactors.Count > 0
                ? string.Join("; ", info.WarningFactors.Take(2))
                : "insufficient trend/volume follow-through";
            info.Summary = $"{crossLabel} — Likely Temporary / Whipsaw Risk ({info.SustainabilityScore}/100): {topWarnings}.";
        }
        else
        {
            info.SustainabilityVerdict = "Needs Confirmation";
            string mainCaution = info.WarningFactors.Count > 0
                ? info.WarningFactors[0]
                : "await 1-2 closing sessions of histogram expansion & volume";
            info.Summary = $"{crossLabel} — Needs Confirmation ({info.SustainabilityScore}/100): {mainCaution}.";
        }

        return info;
    }

    private static decimal CalculateAtr(List<StockQuote> quotes, int period)
    {
        if (quotes.Count <= period)
        {
            return quotes.Count > 0 ? (quotes.Last().High - quotes.Last().Low) : 10m;
        }

        var trList = new List<decimal>();
        for (int i = 1; i < quotes.Count; i++)
        {
            decimal h = quotes[i].High;
            decimal l = quotes[i].Low;
            decimal prevC = quotes[i - 1].Close;

            decimal tr = Math.Max(h - l, Math.Max(Math.Abs(h - prevC), Math.Abs(l - prevC)));
            trList.Add(tr);
        }

        decimal atr = trList.Take(period).Average();
        for (int i = period; i < trList.Count; i++)
        {
            atr = (atr * (period - 1) + trList[i]) / period;
        }

        return Math.Round(atr, 2);
    }

    private static (decimal? Upper, decimal? Middle, decimal? Lower) CalculateBollingerBands(List<decimal> values, int period, decimal stdDevMultiplier)
    {
        if (values.Count < period)
        {
            return (null, null, null);
        }

        var lastN = values.Skip(values.Count - period).ToList();
        decimal middle = lastN.Average();

        double sumSquares = lastN.Sum(v => Math.Pow((double)(v - middle), 2));
        decimal stdDev = (decimal)Math.Sqrt(sumSquares / period);

        decimal upper = middle + (stdDevMultiplier * stdDev);
        decimal lower = middle - (stdDevMultiplier * stdDev);

        return (Math.Round(upper, 2), Math.Round(middle, 2), Math.Round(lower, 2));
    }

    private static (decimal? Adx, decimal? PlusDi, decimal? MinusDi) CalculateAdx(List<StockQuote> quotes, int period = 14)
    {
        if (quotes.Count < (period * 2) + 2)
        {
            return (null, null, null);
        }

        int n = quotes.Count;
        var tr = new decimal[n];
        var plusDm = new decimal[n];
        var minusDm = new decimal[n];

        for (int i = 1; i < n; i++)
        {
            decimal h = quotes[i].High;
            decimal l = quotes[i].Low;
            decimal prevH = quotes[i - 1].High;
            decimal prevL = quotes[i - 1].Low;
            decimal prevC = quotes[i - 1].Close;

            tr[i] = Math.Max(h - l, Math.Max(Math.Abs(h - prevC), Math.Abs(l - prevC)));

            decimal upMove = h - prevH;
            decimal downMove = prevL - l;
            plusDm[i] = (upMove > downMove && upMove > 0m) ? upMove : 0m;
            minusDm[i] = (downMove > upMove && downMove > 0m) ? downMove : 0m;
        }

        decimal smoothTr = 0m;
        decimal smoothPlusDm = 0m;
        decimal smoothMinusDm = 0m;
        for (int i = 1; i <= period; i++)
        {
            smoothTr += tr[i];
            smoothPlusDm += plusDm[i];
            smoothMinusDm += minusDm[i];
        }

        var dxList = new List<decimal>();
        decimal lastPlusDi = 0m;
        decimal lastMinusDi = 0m;

        for (int i = period; i < n; i++)
        {
            if (i > period)
            {
                smoothTr = smoothTr - (smoothTr / period) + tr[i];
                smoothPlusDm = smoothPlusDm - (smoothPlusDm / period) + plusDm[i];
                smoothMinusDm = smoothMinusDm - (smoothMinusDm / period) + minusDm[i];
            }

            if (smoothTr > 0m)
            {
                lastPlusDi = (smoothPlusDm / smoothTr) * 100m;
                lastMinusDi = (smoothMinusDm / smoothTr) * 100m;
                decimal diSum = lastPlusDi + lastMinusDi;
                decimal dx = diSum > 0m ? (Math.Abs(lastPlusDi - lastMinusDi) / diSum) * 100m : 0m;
                dxList.Add(dx);
            }
            else
            {
                dxList.Add(0m);
            }
        }

        if (dxList.Count < period)
        {
            return (null, Math.Round(lastPlusDi, 1), Math.Round(lastMinusDi, 1));
        }

        decimal adx = dxList.Take(period).Average();
        for (int i = period; i < dxList.Count; i++)
        {
            adx = ((adx * (period - 1)) + dxList[i]) / period;
        }

        return (Math.Round(adx, 1), Math.Round(lastPlusDi, 1), Math.Round(lastMinusDi, 1));
    }

    private static decimal? CalculateRollingVwap(List<StockQuote> quotes, int period = 20)
    {
        if (quotes.Count == 0) return null;
        var window = quotes.Skip(Math.Max(0, quotes.Count - period)).ToList();
        decimal pvSum = 0m;
        decimal volSum = 0m;

        foreach (var q in window)
        {
            decimal tp = (q.High + q.Low + q.Close) / 3m;
            decimal v = q.Volume > 0 ? q.Volume : 1m;
            pvSum += tp * v;
            volSum += v;
        }

        return volSum > 0m ? Math.Round(pvSum / volSum, 2) : null;
    }

    private static decimal? CalculateMfi(List<StockQuote> quotes, int period = 14)
    {
        if (quotes.Count <= period) return null;

        int start = quotes.Count - period;
        decimal posFlow = 0m;
        decimal negFlow = 0m;

        for (int i = start; i < quotes.Count; i++)
        {
            decimal tp = (quotes[i].High + quotes[i].Low + quotes[i].Close) / 3m;
            decimal prevTp = (quotes[i - 1].High + quotes[i - 1].Low + quotes[i - 1].Close) / 3m;
            decimal rawFlow = tp * Math.Max(1L, quotes[i].Volume);

            if (tp > prevTp) posFlow += rawFlow;
            else if (tp < prevTp) negFlow += rawFlow;
        }

        if (negFlow <= 0m) return posFlow > 0m ? 100m : 50m;
        decimal ratio = posFlow / negFlow;
        decimal mfi = 100m - (100m / (1m + ratio));
        return Math.Round(mfi, 1);
    }

    private static string CalculateObvTrend(List<StockQuote> quotes)
    {
        if (quotes.Count < 22) return "Neutral";

        var obv = new decimal[quotes.Count];
        obv[0] = 0m;
        for (int i = 1; i < quotes.Count; i++)
        {
            if (quotes[i].Close > quotes[i - 1].Close) obv[i] = obv[i - 1] + quotes[i].Volume;
            else if (quotes[i].Close < quotes[i - 1].Close) obv[i] = obv[i - 1] - quotes[i].Volume;
            else obv[i] = obv[i - 1];
        }

        int last = quotes.Count - 1;
        int lookbackStart = Math.Max(0, last - 19);
        int mid = lookbackStart + ((last - lookbackStart) / 2);

        decimal recentPriceHigh = 0m;
        decimal earlierPriceHigh = 0m;
        decimal recentObvMax = decimal.MinValue;
        decimal earlierObvMax = decimal.MinValue;
        decimal recentPriceLow = decimal.MaxValue;
        decimal earlierPriceLow = decimal.MaxValue;
        decimal recentObvMin = decimal.MaxValue;
        decimal earlierObvMin = decimal.MaxValue;

        for (int i = lookbackStart; i <= mid; i++)
        {
            if (quotes[i].Close > earlierPriceHigh) earlierPriceHigh = quotes[i].Close;
            if (quotes[i].Close < earlierPriceLow) earlierPriceLow = quotes[i].Close;
            if (obv[i] > earlierObvMax) earlierObvMax = obv[i];
            if (obv[i] < earlierObvMin) earlierObvMin = obv[i];
        }
        for (int i = mid + 1; i <= last; i++)
        {
            if (quotes[i].Close > recentPriceHigh) recentPriceHigh = quotes[i].Close;
            if (quotes[i].Close < recentPriceLow) recentPriceLow = quotes[i].Close;
            if (obv[i] > recentObvMax) recentObvMax = obv[i];
            if (obv[i] < recentObvMin) recentObvMin = obv[i];
        }

        decimal obvNow = obv[last];
        decimal obv20Ago = obv[lookbackStart];
        decimal avgVol = Math.Max(1m, (decimal)quotes.Skip(lookbackStart).Average(q => (double)Math.Max(1L, q.Volume)));
        decimal obvDeltaBars = (obvNow - obv20Ago) / avgVol;

        // Bearish Divergence: price pushes higher near recent highs while OBV fails to confirm
        if (recentPriceHigh > earlierPriceHigh * 1.01m && recentObvMax < earlierObvMax - (avgVol * 0.6m))
        {
            return "Bearish Divergence";
        }
        // Bullish Divergence: price tests lower lows while OBV makes higher lows (smart accumulation)
        if (recentPriceLow < earlierPriceLow * 0.99m && recentObvMin > earlierObvMin + (avgVol * 0.6m))
        {
            return "Bullish Divergence";
        }

        if (obvDeltaBars >= 1.2m) return "Accumulation";
        if (obvDeltaBars <= -1.2m) return "Distribution";
        return "Neutral";
    }

    private static EntryTrapAnalysis EvaluateEntryTrap(
        List<StockQuote> quotes,
        TechnicalIndicators ind,
        decimal currentPrice)
    {
        var trap = new EntryTrapAnalysis();
        if (quotes.Count < 20 || currentPrice <= 0m)
        {
            trap.Summary = "Insufficient bars for anti-trap evaluation.";
            return trap;
        }

        decimal ema20 = ind.Ema20 ?? currentPrice;
        decimal ema50 = ind.Ema50 ?? ema20;
        decimal ema200 = ind.Ema200 ?? ema50;
        decimal vwap20 = ind.Vwap20 ?? ema20;
        decimal atr = (ind.Atr14.HasValue && ind.Atr14.Value > 0m) ? ind.Atr14.Value : currentPrice * 0.02m;
        decimal rsi = ind.Rsi14 ?? 50m;
        decimal mfi = ind.Mfi14 ?? 50m;
        decimal adx = ind.Adx14 ?? 20m;
        decimal plusDi = ind.PlusDi14 ?? 20m;
        decimal minusDi = ind.MinusDi14 ?? 20m;
        string obvTrend = ind.ObvTrend ?? "Neutral";
        var macdCross = ind.MacdCrossover ?? new MacdCrossoverInfo();

        decimal extEma20Pct = ema20 > 0m ? Math.Round(((currentPrice - ema20) / ema20) * 100m, 2) : 0m;
        decimal extVwap20Pct = vwap20 > 0m ? Math.Round(((currentPrice - vwap20) / vwap20) * 100m, 2) : 0m;
        decimal atrExtAboveEma20 = atr > 0m ? (currentPrice - ema20) / atr : 0m;

        trap.ExtensionFromEma20Pct = extEma20Pct;
        trap.ExtensionFromVwap20Pct = extVwap20Pct;

        // Recent 5-session price momentum & down-streak
        decimal close5Ago = quotes.Count >= 6 ? quotes[^6].Close : quotes[0].Close;
        decimal ret5dPct = close5Ago > 0m ? Math.Round(((currentPrice - close5Ago) / close5Ago) * 100m, 2) : 0m;

        int downStreak = 0;
        for (int i = quotes.Count - 1; i >= Math.Max(1, quotes.Count - 6); i--)
        {
            if (quotes[i].Close < quotes[i - 1].Close) downStreak++;
            else break;
        }

        var last = quotes[^1];
        decimal body = Math.Abs(last.Close - last.Open);
        decimal upperWick = last.High - Math.Max(last.Open, last.Close);
        bool climaxUpperWick = upperWick > Math.Max(body * 2.2m, atr * 0.55m)
            && ind.ResistanceLevel > 0m
            && last.High >= ind.ResistanceLevel * 0.99m
            && ind.VolumeRatio >= 1.4m;

        // --- A. TOP-BUYING TRAP CHECKS (ATR-Normalized Chasing Exhaustion / Bull Trap) ---
        int topSignals = 0;
        if (extEma20Pct >= 8.0m || (atrExtAboveEma20 >= 2.2m && extEma20Pct >= 5.0m))
        {
            topSignals += 2;
            trap.TrapWarnings.Add($"Stretched +{extEma20Pct:N1}% ({atrExtAboveEma20:N1}x ATR) above 20 EMA — high pullback/top-buying risk");
        }
        else if (extEma20Pct >= 5.0m && extVwap20Pct >= 4.0m)
        {
            topSignals += 1;
            trap.TrapWarnings.Add($"Moderately extended +{extEma20Pct:N1}% ({atrExtAboveEma20:N1}x ATR) above 20 EMA & +{extVwap20Pct:N1}% above 20D VWAP");
        }

        if (rsi >= 75m || (mfi >= 82m && rsi >= 70m))
        {
            topSignals += 2;
            trap.TrapWarnings.Add($"Overheated momentum (RSI {rsi:N1}, MFI {mfi:N1}) — prone to buyer exhaustion");
        }
        else if (rsi >= 68m && mfi >= 76m)
        {
            topSignals += 1;
            trap.TrapWarnings.Add($"Elevated RSI ({rsi:N1}) & MFI ({mfi:N1}) near upper range");
        }

        if (obvTrend == "Bearish Divergence" && currentPrice >= ind.ResistanceLevel * 0.975m)
        {
            topSignals += 2;
            trap.TrapWarnings.Add("OBV Bearish Divergence near highs — smart money distributing into rally (bull trap)");
        }

        if (climaxUpperWick)
        {
            topSignals += 2;
            trap.TrapWarnings.Add("Climax upper-wick rejection candle near resistance on heavy volume");
        }

        // --- B. FALLING KNIFE TRAP CHECKS (Strong Downtrend / Freefall) ---
        int knifeSignals = 0;
        bool below20And50 = currentPrice < ema20 && currentPrice < ema50;
        bool below50And200 = currentPrice < ema50 && currentPrice < ema200;

        if (below20And50 && minusDi > plusDi && adx >= 22m)
        {
            knifeSignals += 2;
            trap.TrapWarnings.Add($"Active downward trend control (ADX {adx:N1}, -DI {minusDi:N1} > +DI {plusDi:N1}) below EMA 20 & 50");
        }
        if (ret5dPct <= -6.0m && currentPrice < ema20 && last.Close <= last.Open)
        {
            knifeSignals += 2;
            trap.TrapWarnings.Add($"Sharp 5D selloff ({ret5dPct:N1}%) closing red below 20 EMA — active falling knife");
        }
        if (below50And200 && (downStreak >= 3 || obvTrend == "Distribution"))
        {
            knifeSignals += 2;
            trap.TrapWarnings.Add($"Stage-4 breakdown below EMA 50/200 ({(downStreak >= 3 ? $"{downStreak} consecutive down days" : "OBV Distribution")})");
        }
        if (currentPrice < ema20 && rsi < 38m && minusDi > plusDi + 5m && (ind.MacdHistogram ?? 0m) < 0m)
        {
            knifeSignals += 2;
            trap.TrapWarnings.Add($"Weak momentum breakdown (RSI {rsi:N1}, negative MACD hist, sellers dominating -DI {minusDi:N1})");
        }

        // --- C. CHOPPY / NO-TREND TRAP CHECK ---
        bool isChoppy = adx < 16m && ind.VolumeRatio < 1.0m && !macdCross.IsLikelyToSustain && Math.Abs(extEma20Pct) < 2.2m;

        // --- D. SAFETY CONFIRMATIONS ---
        if (extEma20Pct >= -1.0m && extEma20Pct <= 3.2m)
        {
            trap.SafetyConfirmations.Add($"Disciplined proximity to 20 EMA ({extEma20Pct:+0.0;-0.0}%) — not chasing top");
        }
        if (currentPrice >= vwap20 * 0.99m && extVwap20Pct <= 4.0m)
        {
            trap.SafetyConfirmations.Add($"Anchored near 20D institutional VWAP (₹{vwap20:N2})");
        }
        if (adx >= 18m && plusDi > minusDi)
        {
            trap.SafetyConfirmations.Add($"Buyers in control (ADX {adx:N1}, +DI {plusDi:N1} > -DI {minusDi:N1})");
        }
        if (obvTrend is "Accumulation" or "Bullish Divergence")
        {
            trap.SafetyConfirmations.Add($"Volume flow confirms {obvTrend} (MFI {mfi:N1})");
        }
        if (ind.IsVcpSqueeze)
        {
            trap.SafetyConfirmations.Add($"VCP Volatility Squeeze (ATR5/ATR20 = {ind.VcpContractionRatio:N2}) — tight institutional coil");
        }
        if (ind.IsVolumeDryUpPullback)
        {
            trap.SafetyConfirmations.Add("Volume Dry-Up (VDU) pullback — sellers exhausted near 20 EMA");
        }

        // Final Anti-Trap Verdict
        if (knifeSignals >= 2 && !macdCross.IsLikelyToSustain)
        {
            trap.IsFallingKnifeTrap = true;
            trap.IsSafeToBuy = false;
            trap.TrapRisk = "Falling Knife Trap";
            trap.Summary = $"⚠️ Falling Knife Trap: {trap.TrapWarnings[0]}. Do NOT buy until price stabilizes and reclaims EMA 20 (₹{ema20:N2}).";
        }
        else if (topSignals >= 2)
        {
            trap.IsTopBuyingTrap = true;
            trap.IsSafeToBuy = false;
            trap.TrapRisk = "Top-Buying Trap";
            trap.Summary = $"⚠️ Top-Buying Risk: {trap.TrapWarnings[0]}. Do NOT chase here — wait for pullback near ₹{Math.Round(Math.Min(ema20, vwap20) * 1.005m, 2):N2}.";
        }
        else if (isChoppy)
        {
            trap.IsChoppyTrap = true;
            trap.IsSafeToBuy = false;
            trap.TrapRisk = "Weak/Choppy Trap";
            trap.TrapWarnings.Add($"Low trend strength (ADX {adx:N1} < 16) on muted volume ({ind.VolumeRatio:N2}x) — breakout whipsaw risk");
            trap.Summary = $"⏳ Weak/Choppy Range (ADX {adx:N1}): wait for directional expansion (+DI > -DI & volume surge).";
        }
        else if (trap.TrapWarnings.Count > 0)
        {
            trap.IsSafeToBuy = true;
            trap.TrapRisk = "Caution";
            trap.Summary = $"Caution: {trap.TrapWarnings[0]}. Use disciplined limit order at Best Entry.";
        }
        else
        {
            trap.IsSafeToBuy = true;
            trap.TrapRisk = "Safe Entry Zone";
            trap.Summary = trap.SafetyConfirmations.Count > 0
                ? $"Safe Entry Structure: {string.Join("; ", trap.SafetyConfirmations.Take(2))}."
                : "Clean risk/reward structure without top-chase or falling-knife flags.";
        }

        return trap;
    }

    #endregion
}
