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

        // Calculate Swing Entry Zone (Ideal, Acceptable Range, Breakout, Pullback, No-Chase)
        signal.EntryZone = BuildSwingEntryZone(currentPrice, ema20, support, resistance, bbLower, atr, marketRegime);
        signal.SuggestedEntry = signal.EntryZone.IdealEntry;
        signal.EntryZoneText = $"₹{signal.EntryZone.AcceptableRangeMin:N2} - ₹{signal.EntryZone.AcceptableRangeMax:N2}";

        // Section 5A Refinement: Calculate TRUE structural stop without artificially tightening it
        decimal structuralSl = marketRegime == "sideways"
            ? Math.Min(support * 0.985m, currentPrice - (1.15m * atr))
            : Math.Min(currentPrice - (1.4m * atr), support * 0.992m);

        structuralSl = Math.Max(0.5m, Math.Round(structuralSl, 2));
        signal.StructuralStopLoss = structuralSl;
        signal.StopLoss = structuralSl;

        decimal entryRef = signal.SuggestedEntry > 0 ? signal.SuggestedEntry : currentPrice;
        decimal risk = Math.Max(0.01m, entryRef - signal.StopLoss);
        signal.StopLossPercent = Math.Round((risk / entryRef) * 100m, 2);

        if (signal.StopLossPercent > MaxSwingStopRiskPct)
        {
            signal.ExceedsMaxRiskLimit = true;
            signal.RiskWarning = $"Structural stop implies {signal.StopLossPercent:N1}% risk (> {MaxSwingStopRiskPct:N1}% limit). Resize quantity via position sizing or await a pullback closer to support — stop is NOT artificially tightened.";
        }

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

            signal.Checklist["Price near Support / Lower Band"] = isNearSupport;
            signal.Checklist["RSI in Oversold Range Rebound (30-47)"] = isRsiOversoldRange;
            signal.Checklist["Within No-Chase Price Zone"] = !signal.EntryZone.IsExtendedAboveNoChase;
            signal.Checklist["Structural Stop Within 5.5% Risk"] = !signal.ExceedsMaxRiskLimit;
            signal.Checklist["Risk/Reward Ratio (RRR >= 1.5)"] = (signal.Target1 - entryRef) / risk >= 1.5m;

            if (isNearSupport && isRsiOversoldRange && !signal.ExceedsMaxRiskLimit)
            {
                signal.Action = "BUY";
                signal.RiskGrade = "A (Range Rebound)";
                signal.SetupType = "Support & Lower Bollinger Band Fade";
                signal.WinProbabilityPercent = 72;
                signal.Rationales.Add($"Sideways Advantage: Testing 20D Support (₹{support:N2}) / Lower Bollinger Band (₹{bbLower:N2}).");
                signal.Rationales.Add($"RSI at {rsi:N1} signals short-term mean-reversion upside toward 20 EMA (₹{bbMiddle:N2}).");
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
                signal.SetupType = "Bear Market Outperformer";
                signal.WinProbabilityPercent = 66;
                signal.TrailingStopGuideline = "Trail stop tightly under 20 EMA; market tide is bearish.";
                signal.ExecutionAdvice = "Scale in small tranches only on pullbacks; keep majority capital in cash.";
                signal.PositionSizingGuideline = "Half-size defensive risk (0.5% portfolio risk max).";
                signal.Rationales.Add("Relative Strength Leader holding above 50 & 200 EMA while Nifty corrects.");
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
            }

            signal.Checklist["Relative Strength Leader or Extreme Washout"] = isDefensiveRelativeLeader || isExtremeOversold;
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
            bool isRsiSweetSpot = rsi >= 48m && rsi <= 68m;
            bool isRsiOverbought = rsi > 70m;
            bool isVolumeSurging = volRatio >= 1.35m;
            decimal projectedRrr = risk > 0 ? Math.Round((signal.Target1 - entryRef) / risk, 2) : 1.6m;
            bool isRrrAcceptable = projectedRrr >= 1.6m;

            signal.Checklist["Minervini Trend Template (Leader Structure)"] = ind.MinerviniTrendPassed;
            signal.Checklist["Short-Term Trend (Price > 20 EMA > 50 EMA)"] = isTrendBullish;
            signal.Checklist["Momentum Sweet Spot (RSI 48 - 68)"] = isRsiSweetSpot;
            signal.Checklist["Institutional Volume Spike (>= 1.35x)"] = isVolumeSurging;
            signal.Checklist["Within No-Chase Zone & Structural Stop <= 5.5%"] = !signal.EntryZone.IsExtendedAboveNoChase && !signal.ExceedsMaxRiskLimit;
            signal.Checklist["Risk/Reward Ratio (RRR >= 1.6)"] = isRrrAcceptable;

            int winProb = isWeakBull ? 45 : 48;
            if (isTrendBullish) winProb += 9;
            if (isAbove200Ema) winProb += 7;
            if (ind.MinerviniTrendPassed) winProb += 6;
            if (isVolumeSurging) winProb += 7;
            if (isRsiSweetSpot) winProb += 5;
            if (isRsiOverbought) winProb -= 12;
            if (!isAbove200Ema) winProb -= 14;
            signal.WinProbabilityPercent = Math.Clamp(winProb, 28, 82);

            bool pullbackTrigger = isTrendBullish && isAbove200Ema && Math.Abs(currentPrice - ema20) / currentPrice <= 0.03m && rsi >= 44m && rsi <= 64m;
            bool breakoutTrigger = isTrendBullish && isAbove200Ema && isVolumeSurging && isRsiSweetSpot && isRrrAcceptable && ind.MinerviniTrendPassed;

            if (signal.EntryZone.IsExtendedAboveNoChase || isRsiOverbought)
            {
                signal.Action = "HOLD / NEUTRAL";
                signal.RiskGrade = "C (Overextended)";
                signal.SetupType = "Extended Above No-Chase Price — Await Pullback";
                signal.Rationales.Add($"Current price ₹{currentPrice:N2} is extended beyond No-Chase threshold ₹{signal.EntryZone.NoChasePrice:N2} (RSI {rsi:N1}).");
                signal.Rationales.Add($"Wait for pullback toward Ideal Entry ₹{signal.EntryZone.PullbackEntry:N2} to keep risk controlled.");
            }
            else if (breakoutTrigger && !signal.ExceedsMaxRiskLimit && !isWeakBull)
            {
                signal.Action = "STRONG BUY";
                signal.RiskGrade = "A+ (Prime Setup)";
                signal.SetupType = "Institutional SEPA Breakout + Volume Surge";
                signal.Rationales.Add($"Meets Minervini SEPA Trend Template within {ind.DistanceFrom52WHighPct}% of 52W high.");
                signal.Rationales.Add($"Volume surge ({volRatio:N1}x) confirms institutional participation.");
            }
            else if ((breakoutTrigger || pullbackTrigger) && !signal.ExceedsMaxRiskLimit)
            {
                signal.Action = "BUY";
                signal.RiskGrade = isWeakBull ? "B+ (Selective Bull)" : "A (High Probability)";
                signal.SetupType = breakoutTrigger ? "Selective Trend Breakout" : "20 EMA Pullback Rebound";
                signal.Rationales.Add($"Price respecting rising 20 EMA (₹{ema20:N2}) with structural stop at ₹{signal.StopLoss:N2} ({signal.StopLossPercent:N1}% risk).");
            }
            else if ((breakoutTrigger || pullbackTrigger) && signal.ExceedsMaxRiskLimit)
            {
                signal.Action = "ACCUMULATE";
                signal.RiskGrade = "B (Wide Structural Stop)";
                signal.SetupType = "Valid Trend — Resize Position for Wide Stop";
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
                signal.SetupType = "Range Consolidation / Await Trigger";
                signal.Rationales.Add($"Consolidating without breakout confirmation. Watch Breakout Entry ₹{signal.EntryZone.BreakoutEntry:N2} or Pullback ₹{signal.EntryZone.PullbackEntry:N2}.");
            }
        }

        FinalizeSignalMetrics(signal, entryRef, risk);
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

        // Positional Entry Zone
        signal.EntryZone = BuildPositionalEntryZone(currentPrice, ema50, multiWeekSupport, multiWeekResistance, atr, marketRegime);
        signal.SuggestedEntry = signal.EntryZone.IdealEntry;
        signal.EntryZoneText = $"₹{signal.EntryZone.AcceptableRangeMin:N2} - ₹{signal.EntryZone.AcceptableRangeMax:N2}";

        // Structural Positional Stop: below 50 EMA or multi-week support - 1.0 ATR (no artificial tightening!)
        decimal structuralSl = Math.Min(ema50 * 0.975m, Math.Max(multiWeekSupport, support) - (1.0m * atr));
        structuralSl = Math.Max(0.5m, Math.Round(structuralSl, 2));
        signal.StructuralStopLoss = structuralSl;
        signal.StopLoss = structuralSl;

        decimal entryRef = signal.SuggestedEntry > 0 ? signal.SuggestedEntry : currentPrice;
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

        bool isGoldenAlignment = currentPrice > ema50 && ema50 > ema200;
        bool isAbove50Ema = currentPrice >= ema50;
        bool isRsiPositionalHealthy = rsi >= 50m && rsi <= 72m;
        bool isVolumeSustained = volRatio >= 1.2m;
        decimal projectedRrr = risk > 0 ? Math.Round((signal.Target1 - entryRef) / risk, 2) : 2.0m;
        bool isRrrPositionalGood = projectedRrr >= 1.8m;

        signal.Checklist["Weinstein Stage-2 Alignment (Price > 50 EMA > 200 EMA)"] = isGoldenAlignment;
        signal.Checklist["Minervini Trend Template (Leader Stock)"] = ind.MinerviniTrendPassed;
        signal.Checklist["Structural Momentum (RSI 50-72)"] = isRsiPositionalHealthy;
        signal.Checklist["Sustained Participation (Vol >= 1.2x)"] = isVolumeSustained;
        signal.Checklist["Within No-Chase Zone & Stop <= 10%"] = !signal.EntryZone.IsExtendedAboveNoChase && !signal.ExceedsMaxRiskLimit;
        signal.Checklist["Positional Risk/Reward (RRR >= 1.8)"] = isRrrPositionalGood;

        int winProb = marketRegime == "weak_bullish" ? 44 : 46;
        if (isGoldenAlignment) winProb += 14;
        if (ind.MinerviniTrendPassed) winProb += 10;
        if (isRsiPositionalHealthy) winProb += 5;
        if (isVolumeSustained) winProb += 6;
        if (currentPrice < ema200) winProb -= 18;
        signal.WinProbabilityPercent = Math.Clamp(winProb, 25, 84);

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
            else if (isNearRangeSupport && isRangeRsiHealthy && !signal.ExceedsMaxRiskLimit)
            {
                signal.Action = "ACCUMULATE";
                signal.RiskGrade = "B+ (Range Support Retest)";
                signal.SetupType = "Positional Range-Support Accumulation";
                signal.WinProbabilityPercent = 64;
                signal.Rationales.Add($"Testing multi-week support (₹{support:N2}) with healthy RSI ({rsi:N1}); accumulate near base.");
            }
            else
            {
                signal.Action = "HOLD / NEUTRAL";
                signal.RiskGrade = "B (Range Consolidation)";
                signal.SetupType = "Positional Range Consolidation";
                signal.WinProbabilityPercent = 50;
                signal.Rationales.Add("Consolidating mid-range; await support retest or regime upgrade.");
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
        }
        else
        {
            bool isWeakBull = marketRegime == "weak_bullish";
            signal.RegimeStrategyApplied = isWeakBull
                ? "Selective Stage-2 Leaders (Reduced Aggression)"
                : "Stage-2 Structural Trend Following";

            if (signal.EntryZone.IsExtendedAboveNoChase)
            {
                signal.Action = "HOLD / NEUTRAL";
                signal.RiskGrade = "C (Extended From Base)";
                signal.SetupType = "Extended Above No-Chase — Await 50 EMA Retest";
                signal.Rationales.Add($"Extended above No-Chase ₹{signal.EntryZone.NoChasePrice:N2}; wait for pullback near ₹{signal.EntryZone.PullbackEntry:N2}.");
            }
            else if (isGoldenAlignment && ind.MinerviniTrendPassed && isRsiPositionalHealthy && isVolumeSustained && !signal.ExceedsMaxRiskLimit && !isWeakBull)
            {
                signal.Action = "STRONG BUY";
                signal.RiskGrade = "A+ (Prime Positional Leader)";
                signal.SetupType = "Weinstein Stage-2 Positional Expansion";
                signal.Rationales.Add($"Confirmed Stage-2 alignment above rising 50 EMA (₹{ema50:N2}) and 200 EMA (₹{ema200:N2}).");
                signal.Rationales.Add($"Targets calibrated to historical resistance & ATR projection (T1 ₹{signal.Target1:N2}, T2 ₹{signal.Target2:N2}).");
            }
            else if (isAbove50Ema && Math.Abs(currentPrice - ema50) / currentPrice <= 0.045m && isGoldenAlignment && !signal.ExceedsMaxRiskLimit)
            {
                signal.Action = "ACCUMULATE";
                signal.RiskGrade = isWeakBull ? "B+ (Selective Accumulation)" : "A (Base Re-test)";
                signal.SetupType = "50 EMA Positional Support Retest";
                signal.Rationales.Add($"Pulling back to primary 50 EMA support (₹{ema50:N2}) inside Stage-2 uptrend.");
            }
            else if (isGoldenAlignment && isAbove50Ema && !signal.ExceedsMaxRiskLimit)
            {
                signal.Action = isWeakBull ? "ACCUMULATE" : "BUY";
                signal.RiskGrade = "B+ (Trend Continuation)";
                signal.SetupType = "Positional Stage-2 Trend Continuation";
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
                signal.SetupType = "Multi-Week Base Formation";
                signal.Rationales.Add("Constructing multi-week base; await confirmed breakout above ₹" + $"{signal.EntryZone.BreakoutEntry:N2}.");
            }
        }

        FinalizeSignalMetrics(signal, entryRef, risk);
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

        // 1. Trend Strength (0-25)
        int trendScore = 0;
        if (isSwing)
        {
            if (currentPrice > ema20) trendScore += 7;
            if (ema20 > ema50) trendScore += 6;
            if (currentPrice > ema200) trendScore += 6;
            if (ind.MinerviniTrendPassed) trendScore += 6;
        }
        else
        {
            if (currentPrice > ema50) trendScore += 7;
            if (ema50 > ema200) trendScore += 7;
            if (currentPrice > ema200) trendScore += 5;
            if (ind.MinerviniTrendPassed) trendScore += 6;
        }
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
        if (macdLine > macdSig) momentumScore += 4;
        if (macdHist > 0) momentumScore += 4;
        momentumScore = Math.Clamp(momentumScore, 0, 20);

        // 3. Volume Confirmation (0-15)
        int volumeScore = ind.VolumeRatio switch
        {
            >= 1.8m => 15,
            >= 1.35m => 13,
            >= 1.10m => 9,
            >= 0.85m => 6,
            _ => 3
        };

        // 4. Price Action & Support (0-15)
        int priceActionScore = 5;
        if (!signal.EntryZone.IsExtendedAboveNoChase) priceActionScore += 5;
        decimal distFromSupportPct = ind.SupportLevel > 0 ? ((currentPrice - ind.SupportLevel) / ind.SupportLevel) * 100m : 5m;
        if (distFromSupportPct >= 0m && distFromSupportPct <= 4.5m) priceActionScore += 5;
        else if (ind.DistanceFrom52WHighPct <= 12m && currentPrice > ema20) priceActionScore += 4;
        else if (distFromSupportPct <= 8m) priceActionScore += 2;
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
                new() { Name = "Trend Strength", Score = trendScore, MaxScore = 25, Detail = ind.OverallTrend },
                new() { Name = "Momentum Strength", Score = momentumScore, MaxScore = 20, Detail = $"RSI {rsi:N1}, MACD Hist {macdHist:N2}" },
                new() { Name = "Volume Confirmation", Score = volumeScore, MaxScore = 15, Detail = $"{ind.VolumeRatio:N2}x 20D avg" },
                new() { Name = "Price Action & Support", Score = priceActionScore, MaxScore = 15, Detail = signal.EntryZone.EntryStatus },
                new() { Name = "Risk / Reward Quality", Score = rrScore, MaxScore = 15, Detail = $"RRR 1:{signal.RiskRewardRatio:N1} · SL {signal.StopLossPercent:N1}%" },
                new() { Name = "Market Regime Alignment", Score = regimeScore, MaxScore = 10, Detail = $"{marketRegime.Replace('_', ' ').ToUpperInvariant()}" }
            }
        };
    }

    private static EntryZone BuildSwingEntryZone(
        decimal currentPrice,
        decimal ema20,
        decimal support,
        decimal resistance,
        decimal bbLower,
        decimal atr,
        string marketRegime)
    {
        decimal pullbackEntry = marketRegime == "sideways"
            ? Math.Round(Math.Max(support * 1.005m, bbLower * 1.005m), 2)
            : Math.Round(Math.Max(ema20, support * 1.01m), 2);

        if (pullbackEntry > currentPrice * 1.01m)
        {
            pullbackEntry = Math.Round(currentPrice * 0.985m, 2);
        }

        decimal breakoutEntry = Math.Round(resistance * 1.003m, 2);
        decimal idealEntry = marketRegime == "sideways"
            ? Math.Round(Math.Min(currentPrice, pullbackEntry * 1.005m), 2)
            : Math.Round(currentPrice <= ema20 * 1.025m ? currentPrice : pullbackEntry, 2);

        decimal rangeMin = Math.Round(idealEntry * 0.992m, 2);
        decimal rangeMax = Math.Round(idealEntry * 1.008m, 2);
        decimal noChase = Math.Round(Math.Max(rangeMax, Math.Min(idealEntry + (0.9m * atr), idealEntry * 1.025m)), 2);

        bool isExtended = currentPrice > noChase;
        string status = isExtended
            ? "Extended — Do Not Chase"
            : currentPrice >= breakoutEntry * 0.995m
                ? "Breakout Trigger Zone"
                : currentPrice <= pullbackEntry * 1.015m
                    ? "Pullback Value Zone"
                    : "In Acceptable Entry Zone";

        return new EntryZone
        {
            IdealEntry = idealEntry,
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
        decimal multiWeekSupport,
        decimal multiWeekResistance,
        decimal atr,
        string marketRegime)
    {
        decimal pullbackEntry = Math.Round(Math.Max(ema50, multiWeekSupport * 1.015m), 2);
        if (pullbackEntry > currentPrice * 1.01m)
        {
            pullbackEntry = Math.Round(currentPrice * 0.975m, 2);
        }

        decimal breakoutEntry = Math.Round(multiWeekResistance * 1.004m, 2);
        decimal idealEntry = marketRegime == "sideways"
            ? pullbackEntry
            : Math.Round(currentPrice <= ema50 * 1.04m ? currentPrice : pullbackEntry, 2);

        decimal rangeMin = Math.Round(idealEntry * 0.985m, 2);
        decimal rangeMax = Math.Round(idealEntry * 1.015m, 2);
        decimal noChase = Math.Round(Math.Max(rangeMax, Math.Min(idealEntry + (1.2m * atr), idealEntry * 1.04m)), 2);

        bool isExtended = currentPrice > noChase;
        string status = isExtended
            ? "Extended — Do Not Chase"
            : currentPrice >= breakoutEntry * 0.995m
                ? "Breakout Trigger Zone"
                : currentPrice <= pullbackEntry * 1.02m
                    ? "Pullback Accumulation Zone"
                    : "In Acceptable Entry Zone";

        return new EntryZone
        {
            IdealEntry = idealEntry,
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

    private static (decimal MacdLine, decimal SignalLine, decimal Histogram) CalculateMacd(List<decimal> values)
    {
        if (values.Count < 35)
        {
            return (0m, 0m, 0m);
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

        var macdSeries = new List<decimal>();
        for (int i = 26; i < values.Count; i++)
        {
            fastEma = (values[i] - fastEma) * kFast + fastEma;
            slowEma = (values[i] - slowEma) * kSlow + slowEma;
            macdSeries.Add(fastEma - slowEma);
        }

        if (macdSeries.Count < 9)
        {
            decimal lastM = macdSeries.LastOrDefault();
            return (Math.Round(lastM, 2), Math.Round(lastM, 2), 0m);
        }

        decimal signal = macdSeries.Take(9).Average();
        for (int i = 9; i < macdSeries.Count; i++)
        {
            signal = (macdSeries[i] - signal) * kSignal + signal;
        }

        decimal currentMacd = macdSeries.Last();
        decimal hist = currentMacd - signal;

        return (Math.Round(currentMacd, 2), Math.Round(signal, 2), Math.Round(hist, 2));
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

    #endregion
}
