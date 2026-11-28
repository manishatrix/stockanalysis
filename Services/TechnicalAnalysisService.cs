using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public class TechnicalAnalysisService : ITechnicalAnalysisService
{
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

        // 2. RSI (14)
        indicators.Rsi14 = CalculateRsi(closes, 14);

        // 3. MACD (12, 26, 9)
        var macd = CalculateMacd(closes);
        indicators.MacdLine = macd.MacdLine;
        indicators.MacdSignal = macd.SignalLine;
        indicators.MacdHistogram = macd.Histogram;

        // 4. ATR (14)
        indicators.Atr14 = CalculateAtr(quotes, 14);

        // 5. Volume Analysis (20-day SMA & Ratio)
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

    public TradeSignal GenerateSwingSignal(List<StockQuote> quotes, TechnicalIndicators ind, decimal currentPrice, decimal high52w, decimal low52w, string marketRegime = "bullish")
    {
        marketRegime = (marketRegime ?? "bullish").ToLowerInvariant();
        var signal = new TradeSignal
        {
            TradingStyle = "Swing Trading (3 - 15 Days)",
            TimeHorizon = "3 to 15 Trading Days",
            SuggestedEntry = currentPrice,
            MarketRegime = marketRegime
        };

        decimal atr = ind.Atr14 ?? (currentPrice * 0.025m);
        if (atr < currentPrice * 0.012m) atr = currentPrice * 0.02m;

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

        // -------------------------------------------------------------
        // REGIME 1: SIDEWAYS / CHOPPY / RANGE-BOUND MARKET ENGINE
        // Strategy: Mean Reversion / Bollinger Bands Fade / Support Reversal
        // -------------------------------------------------------------
        if (marketRegime == "sideways")
        {
            signal.RegimeStrategyApplied = "Bollinger Band & Support Mean Reversion";
            
            // In sideways markets, tight target at 20 EMA or Upper Range (3-5%), tight SL below support
            decimal sidewaysSl = Math.Min(support * 0.982m, currentPrice - (1.1m * atr));
            signal.StopLoss = Math.Round(sidewaysSl, 2);
            decimal riskPerShare = currentPrice - signal.StopLoss;
            signal.StopLossPercent = Math.Round((riskPerShare / currentPrice) * 100m, 2);

            // Target 1: Middle Bollinger Band (20 EMA) or 3.5%
            decimal target1 = Math.Max(currentPrice + (riskPerShare * 1.6m), bbMiddle);
            // Target 2: Upper Bollinger Band / Resistance
            decimal target2 = Math.Max(target1 * 1.03m, bbUpper);

            signal.Target1 = Math.Round(target1, 2);
            signal.Target2 = Math.Round(target2, 2);
            signal.Target1Percent = Math.Round(((signal.Target1 - currentPrice) / currentPrice) * 100m, 2);
            signal.Target2Percent = Math.Round(((signal.Target2 - currentPrice) / currentPrice) * 100m, 2);

            decimal reward = signal.Target1 - currentPrice;
            signal.RiskRewardRatio = riskPerShare > 0 ? Math.Round(reward / riskPerShare, 2) : 1.6m;

            signal.EntryZoneText = $"₹{Math.Round(currentPrice * 0.995m, 1)} - ₹{Math.Round(currentPrice * 1.005m, 1)}";
            signal.TrailingStopGuideline = "Range Market Rule: Book 70% at Target 1 (20 EMA); do NOT hold for breakout. Trail SL to cost.";
            signal.ExecutionAdvice = "Buy exclusively on pullbacks near range support / Lower Bollinger Band. Avoid breakout buys.";
            signal.PositionSizingGuideline = "Moderate capital: 8-10% allocation per trade. Strict 1% portfolio risk.";

            bool isNearSupport = currentPrice <= (support * 1.025m) || currentPrice <= (bbLower * 1.02m);
            bool isRsiOversoldRange = rsi >= 32m && rsi <= 45m;
            bool isNearResistance = currentPrice >= (resistance * 0.985m) || currentPrice >= (bbUpper * 0.985m);

            signal.Checklist["Price near Support / Lower Band"] = isNearSupport;
            signal.Checklist["RSI in Oversold Range Rebound (32-45)"] = isRsiOversoldRange;
            signal.Checklist["Avoided High-Risk Breakout Chase"] = !isNearResistance;
            signal.Checklist["Quick Risk-to-Reward (RRR >= 1.5)"] = signal.RiskRewardRatio >= 1.5m;

            if (isNearSupport && isRsiOversoldRange)
            {
                signal.Action = "BUY";
                signal.RiskGrade = "A (Range Rebound)";
                signal.SetupType = "Support & Lower Bollinger Band Fade";
                signal.ConfidenceScore = 80;
                signal.WinProbabilityPercent = 74;
                signal.Rationales.Add($"Sideways Advantage: Stock is testing confirmed 20-day Support (₹{support:N2}) and Lower Bollinger Band (₹{bbLower:N2}).");
                signal.Rationales.Add($"RSI at {rsi:N1} indicates short-term exhaustion, offering ideal mean-reversion risk-to-reward.");
                signal.Rationales.Add($"Disciplined Target: Aiming for 20 EMA mean reversion at ₹{signal.Target1:N2} (+{signal.Target1Percent}%); avoiding false breakout traps.");
            }
            else if (isNearResistance)
            {
                signal.Action = "SELL / TAKE PROFIT";
                signal.RiskGrade = "C (Range Ceiling)";
                signal.SetupType = "Upper Band Resistance Exhaustion";
                signal.ConfidenceScore = 78;
                signal.WinProbabilityPercent = 35;
                signal.Rationales.Add($"Stock is trading near upper range resistance (₹{resistance:N2}) and Upper Bollinger Band.");
                signal.Rationales.Add("High probability of false breakout and range rejection in sideways market. Take profits or avoid buying.");
            }
            else
            {
                signal.Action = "HOLD / NEUTRAL";
                signal.RiskGrade = "B (Middle of Range)";
                signal.SetupType = "No-Man's Land Range Chop";
                signal.ConfidenceScore = 50;
                signal.WinProbabilityPercent = 50;
                signal.Rationales.Add("Stock is fluctuating in the middle of its range. Risk/Reward is poor here; wait for a test of support.");
            }

            decimal pWinS = (decimal)signal.WinProbabilityPercent / 100m;
            signal.ExpectedValue = Math.Round((pWinS * signal.Target1Percent) - ((1m - pWinS) * signal.StopLossPercent), 2);
            return signal;
        }

        // -------------------------------------------------------------
        // REGIME 2: BEARISH / CORRECTION MARKET ENGINE
        // Strategy: Capital Preservation, Extreme Washout Capitulation, Defensive Rotation
        // -------------------------------------------------------------
        if (marketRegime == "bearish")
        {
            signal.RegimeStrategyApplied = "Capital Preservation & Extreme Capitulation Snapback";

            bool isExtremeOversold = rsi < 28m && currentPrice <= (bbLower * 1.01m);
            bool isDefensiveRelativeLeader = currentPrice > ema200 && currentPrice > ema50 && ind.DistanceFrom52WHighPct <= 10m;

            if (isDefensiveRelativeLeader)
            {
                // Defensive Outperformer (e.g. FMCG/Pharma holding up while market falls)
                signal.StopLoss = Math.Round(currentPrice - (1.2m * atr), 2);
                signal.StopLossPercent = Math.Round(((currentPrice - signal.StopLoss) / currentPrice) * 100m, 2);
                signal.Target1 = Math.Round(currentPrice + ((currentPrice - signal.StopLoss) * 1.8m), 2);
                signal.Target2 = Math.Round(currentPrice + ((currentPrice - signal.StopLoss) * 2.8m), 2);
                signal.Target1Percent = Math.Round(((signal.Target1 - currentPrice) / currentPrice) * 100m, 2);
                signal.Target2Percent = Math.Round(((signal.Target2 - currentPrice) / currentPrice) * 100m, 2);
                signal.RiskRewardRatio = 1.8m;

                signal.Action = "ACCUMULATE";
                signal.RiskGrade = "A (Inverse Relative Strength)";
                signal.SetupType = "Bear Market Outperformer / Relative Strength Leader";
                signal.ConfidenceScore = 78;
                signal.WinProbabilityPercent = 70;
                signal.TrailingStopGuideline = "Trail stop aggressively with 20 EMA. Market tide is against you.";
                signal.PositionSizingGuideline = "Reduced defensive size: 6-8% allocation. Keep 70% in cash.";
                signal.Rationales.Add("Exceptional Relative Strength: Stock holds above 200 EMA and is near 52W high while broader market corrects.");
                signal.Rationales.Add("These relative strength leaders typically surge hardest once the general market bottoms.");
            }
            else if (isExtremeOversold)
            {
                // Extreme Capitulation Washout (2-3 day tactical bounce)
                signal.StopLoss = Math.Round(currentPrice * 0.965m, 2); // Tight 3.5% stop
                signal.StopLossPercent = 3.5m;
                signal.Target1 = Math.Round(currentPrice * 1.06m, 2); // Quick +6% dead cat bounce to 20 EMA
                signal.Target2 = Math.Round(currentPrice * 1.09m, 2);
                signal.Target1Percent = 6.0m;
                signal.Target2Percent = 9.0m;
                signal.RiskRewardRatio = 1.7m;

                signal.Action = "BUY (TACTICAL BOUNCE)";
                signal.RiskGrade = "B+ (High Beta Snapback)";
                signal.SetupType = "Climax Washout Capitulation Snapback";
                signal.ConfidenceScore = 72;
                signal.WinProbabilityPercent = 66;
                signal.TrailingStopGuideline = "Strict 48-hour time stop. Exit at 20 EMA; do not turn a bounce trade into a long-term hope.";
                signal.PositionSizingGuideline = "Small tactical position: 5% portfolio allocation maximum.";
                signal.Rationales.Add($"Extreme oversold panic: RSI at {rsi:N1} (< 28) with price piercing below lower Bollinger Band.");
                signal.Rationales.Add("High statistical probability of a sharp 2-3 session relief snapback to mean (20 EMA).");
            }
            else
            {
                // 85% of stocks in a bear market: STRICT CASH / AVOID
                signal.StopLoss = Math.Round(currentPrice * 0.95m, 2);
                signal.StopLossPercent = 5.0m;
                signal.Target1 = Math.Round(currentPrice * 1.05m, 2);
                signal.Target2 = Math.Round(currentPrice * 1.10m, 2);
                signal.Target1Percent = 5.0m;
                signal.Target2Percent = 10.0m;
                signal.RiskRewardRatio = 1.0m;

                signal.Action = "STRICT CASH / AVOID";
                signal.RiskGrade = "D (Bear Market Risk)";
                signal.SetupType = "Capital Preservation Mode";
                signal.ConfidenceScore = 88;
                signal.WinProbabilityPercent = 30;
                signal.TrailingStopGuideline = "No active long position. Preserve 100% of trading capital.";
                signal.PositionSizingGuideline = "Zero equity exposure. Best trade in a bear market is holding cash.";
                signal.Rationales.Add("Broader market is in a confirmed correction. 3 out of 4 equities decline in tandem with the index.");
                signal.Rationales.Add("Trading firm rule (Paul Tudor Jones / Stan Weinstein): Capital preservation is paramount. Wait for market breadth recovery.");
            }

            decimal pWinB = (decimal)signal.WinProbabilityPercent / 100m;
            signal.ExpectedValue = Math.Round((pWinB * signal.Target1Percent) - ((1m - pWinB) * signal.StopLossPercent), 2);
            return signal;
        }

        // -------------------------------------------------------------
        // REGIME 3: BULL MARKET ENGINE (Minervini SEPA & Weinstein Stage 2)
        // -------------------------------------------------------------
        signal.RegimeStrategyApplied = "Mark Minervini SEPA & Weinstein Stage-2 Trend";

        decimal suggestedSl = Math.Min(currentPrice - (1.35m * atr), support * 0.992m);
        if (currentPrice - suggestedSl > currentPrice * 0.055m)
        {
            suggestedSl = currentPrice * 0.948m;
        }
        else if (currentPrice - suggestedSl < currentPrice * 0.022m)
        {
            suggestedSl = currentPrice * 0.978m;
        }

        signal.StopLoss = Math.Round(suggestedSl, 2);
        decimal risk = currentPrice - signal.StopLoss;
        signal.StopLossPercent = Math.Round((risk / currentPrice) * 100m, 2);

        decimal potT1 = Math.Max(currentPrice + (risk * 1.7m), resistance);
        decimal potT2 = currentPrice + (risk * 2.9m);

        signal.Target1 = Math.Round(potT1, 2);
        signal.Target2 = Math.Round(potT2, 2);
        signal.Target1Percent = Math.Round(((signal.Target1 - currentPrice) / currentPrice) * 100m, 2);
        signal.Target2Percent = Math.Round(((signal.Target2 - currentPrice) / currentPrice) * 100m, 2);

        decimal rew = signal.Target1 - currentPrice;
        signal.RiskRewardRatio = risk > 0 ? Math.Round(rew / risk, 2) : 1.7m;

        signal.EntryZoneText = $"₹{Math.Round(currentPrice * 0.995m, 1)} - ₹{Math.Round(currentPrice * 1.006m, 1)}";
        signal.TrailingStopGuideline = "Lock 50% at Target 1; immediately move SL to Breakeven (Cost). Trail balance with 20 EMA.";
        signal.ExecutionAdvice = "Execute with Limit Order at or near entry zone. Avoid chasing gap-ups > 2%.";
        signal.PositionSizingGuideline = "Risk strictly 1.0% to 1.5% of total portfolio. Max capital: 12-15%.";

        bool isTrendBullish = currentPrice >= ema20 && ema20 >= ema50;
        bool isAbove200Ema = currentPrice >= ema200;
        bool isRsiSweetSpot = rsi >= 48m && rsi <= 68m;
        bool isRsiOverbought = rsi > 70m;
        bool isRsiOversold = rsi < 36m;
        bool isVolumeSurging = volRatio >= 1.35m;
        bool isRrrAcceptable = signal.RiskRewardRatio >= 1.7m;

        if (volRatio >= 1.8m)
            signal.InstitutionalVolumeStatus = "Heavy Institutional Accumulation 🔥";
        else if (volRatio >= 1.3m)
            signal.InstitutionalVolumeStatus = "Above-Average Participation 📈";
        else if (volRatio <= 0.7m)
            signal.InstitutionalVolumeStatus = "Low Volume Drift (Low Conviction) ⚠️";
        else
            signal.InstitutionalVolumeStatus = "Normal Volume Activity";

        signal.MinerviniTrendPassed = ind.MinerviniTrendPassed;

        signal.Checklist["Minervini Trend Template (Leader Structure)"] = ind.MinerviniTrendPassed;
        signal.Checklist["Short-Term Trend (Price > 20 EMA > 50 EMA)"] = isTrendBullish;
        signal.Checklist["Momentum Sweet Spot (RSI 48 - 68)"] = isRsiSweetSpot;
        signal.Checklist["Institutional Volume Spike (Ratio >= 1.3x)"] = isVolumeSurging;
        signal.Checklist["Risk/Reward Ratio (RRR >= 1.7)"] = isRrrAcceptable;

        int winProb = 48;
        if (isTrendBullish) winProb += 9;
        if (isAbove200Ema) winProb += 7;
        if (ind.MinerviniTrendPassed) winProb += 6;
        if (isVolumeSurging) winProb += 7;
        if (isRsiSweetSpot) winProb += 5;
        if (isRsiOverbought) winProb -= 12;
        if (!isAbove200Ema) winProb -= 14;

        signal.WinProbabilityPercent = Math.Clamp(winProb, 28, 82);
        decimal pWin = (decimal)signal.WinProbabilityPercent / 100m;
        signal.ExpectedValue = Math.Round((pWin * signal.Target1Percent) - ((1m - pWin) * signal.StopLossPercent), 2);

        if (isTrendBullish && isAbove200Ema && isVolumeSurging && isRsiSweetSpot && isRrrAcceptable && ind.MinerviniTrendPassed)
        {
            signal.Action = "STRONG BUY";
            signal.RiskGrade = "A+ (Prime Setup)";
            signal.SetupType = "Institutional SEPA Breakout + Volume Surge";
            signal.ConfidenceScore = 88;
            signal.Rationales.Add($"Meets Mark Minervini's SEPA Trend Template: Stock within {ind.DistanceFrom52WHighPct}% of 52W high with strong momentum.");
            signal.Rationales.Add($"Institutional Footprint: {volRatio:N1}x volume surge confirms smart money accumulation.");
            signal.Rationales.Add($"Favorable Risk-to-Reward of 1 : {signal.RiskRewardRatio:N1} with Target 1 at ₹{signal.Target1:N2} (+{signal.Target1Percent}%).");
        }
        else if (isTrendBullish && isAbove200Ema && Math.Abs(currentPrice - ema20) / currentPrice <= 0.025m && rsi >= 45m && rsi <= 64m)
        {
            signal.Action = "BUY";
            signal.RiskGrade = "A (High Probability)";
            signal.SetupType = "20 EMA Mean-Reversion Pullback Rebound";
            signal.ConfidenceScore = 80;
            signal.Rationales.Add($"Classic Larry Connors Pullback: Stock retested rising 20 EMA (₹{ema20:N2}) with healthy support.");
            signal.Rationales.Add($"Tight downside risk: Capped at {signal.StopLossPercent}% (SL ₹{signal.StopLoss:N2}).");
        }
        else if (isRsiOverbought)
        {
            signal.Action = "HOLD / NEUTRAL";
            signal.RiskGrade = "C (Overextended)";
            signal.SetupType = "Overbought Exhaustion / Do Not Chase";
            signal.ConfidenceScore = 65;
            signal.Rationales.Add($"RSI is overbought at {rsi:N1}. Avoid buying at current peak levels; await pullback.");
        }
        else if (!isAbove200Ema && currentPrice < ema50)
        {
            signal.Action = "SELL / AVOID";
            signal.RiskGrade = "D (Stage-4 Decline)";
            signal.SetupType = "Stan Weinstein Stage-4 Downtrend";
            signal.ConfidenceScore = 82;
            signal.Rationales.Add($"Stock trading in structural downtrend below 200 EMA (₹{ema200:N2}). Avoid long positions.");
        }
        else
        {
            signal.Action = "HOLD / NEUTRAL";
            signal.RiskGrade = "B (No High-Edge Setup)";
            signal.SetupType = "Range Consolidation / Chop";
            signal.ConfidenceScore = 55;
            signal.Rationales.Add("Price consolidating without volume confirmation. Wait for clean breakout.");
        }

        return signal;
    }

    public TradeSignal GeneratePositionalSignal(List<StockQuote> quotes, TechnicalIndicators ind, decimal currentPrice, decimal high52w, decimal low52w, string marketRegime = "bullish")
    {
        marketRegime = (marketRegime ?? "bullish").ToLowerInvariant();
        var signal = new TradeSignal
        {
            TradingStyle = "Positional Trading (3 - 8 Weeks)",
            TimeHorizon = "3 to 8 Weeks",
            SuggestedEntry = currentPrice,
            MarketRegime = marketRegime
        };

        decimal atr = ind.Atr14 ?? (currentPrice * 0.03m);
        decimal ema50 = ind.Ema50 ?? (currentPrice * 0.96m);
        decimal ema200 = ind.Ema200 ?? (currentPrice * 0.90m);
        decimal rsi = ind.Rsi14 ?? 50m;
        decimal volRatio = ind.VolumeRatio;
        decimal support = ind.SupportLevel > 0 ? ind.SupportLevel : currentPrice * 0.93m;
        decimal resistance = ind.ResistanceLevel > 0 ? ind.ResistanceLevel : currentPrice * 1.08m;

        decimal suggestedSl = Math.Min(ema50 * 0.975m, support - (0.8m * atr));
        if (currentPrice - suggestedSl > currentPrice * 0.082m)
        {
            suggestedSl = currentPrice * 0.925m;
        }
        else if (currentPrice - suggestedSl < currentPrice * 0.038m)
        {
            suggestedSl = currentPrice * 0.96m;
        }

        signal.StopLoss = Math.Round(suggestedSl, 2);
        decimal risk = currentPrice - signal.StopLoss;
        signal.StopLossPercent = Math.Round((risk / currentPrice) * 100m, 2);

        decimal potT1 = currentPrice + (risk * 2.3m);
        decimal potT2 = currentPrice + (risk * 4.0m);

        signal.Target1 = Math.Round(potT1, 2);
        signal.Target2 = Math.Round(potT2, 2);
        signal.Target1Percent = Math.Round(((signal.Target1 - currentPrice) / currentPrice) * 100m, 2);
        signal.Target2Percent = Math.Round(((signal.Target2 - currentPrice) / currentPrice) * 100m, 2);

        decimal rew = signal.Target1 - currentPrice;
        signal.RiskRewardRatio = risk > 0 ? Math.Round(rew / risk, 2) : 2.3m;

        signal.EntryZoneText = $"₹{Math.Round(currentPrice * 0.99m, 1)} - ₹{Math.Round(currentPrice * 1.01m, 1)}";
        signal.TrailingStopGuideline = "Trail positional stop loss to the rising 50 EMA on weekly closing basis.";
        signal.ExecutionAdvice = "Scale in using 2-3 installments: 50% at entry, 50% on breakout confirmation.";
        signal.PositionSizingGuideline = "Allocate 15-20% of positional portfolio with strict 1.5% maximum total risk.";

        bool isGoldenAlignment = currentPrice > ema50 && ema50 > ema200;
        bool isAbove50Ema = currentPrice >= ema50;
        bool isRsiPositionalHealthy = rsi >= 50m && rsi <= 72m;
        bool isVolumeSustained = volRatio >= 1.2m;
        bool isRrrPositionalGood = signal.RiskRewardRatio >= 1.8m;

        signal.InstitutionalVolumeStatus = volRatio >= 1.4m ? "Institutional Accumulation 🔥" : "Moderate Institutional Participation";
        signal.MinerviniTrendPassed = ind.MinerviniTrendPassed;

        signal.Checklist["Weinstein Stage-2 Alignment (Price > 50 EMA > 200 EMA)"] = isGoldenAlignment;
        signal.Checklist["Minervini Trend Template (Leader Stock)"] = ind.MinerviniTrendPassed;
        signal.Checklist["Structural Momentum (RSI > 50 Regime)"] = isRsiPositionalHealthy;
        signal.Checklist["Sustained Institutional Volume"] = isVolumeSustained;
        signal.Checklist["Positional Risk/Reward (RRR >= 1.8)"] = isRrrPositionalGood;

        int winProb = 46;
        if (isGoldenAlignment) winProb += 14;
        if (ind.MinerviniTrendPassed) winProb += 10;
        if (isRsiPositionalHealthy) winProb += 5;
        if (isVolumeSustained) winProb += 6;
        if (currentPrice < ema200) winProb -= 18;

        signal.WinProbabilityPercent = Math.Clamp(winProb, 25, 84);
        decimal pWin = (decimal)signal.WinProbabilityPercent / 100m;
        signal.ExpectedValue = Math.Round((pWin * signal.Target1Percent) - ((1m - pWin) * signal.StopLossPercent), 2);

        if (marketRegime == "sideways")
        {
            signal.RegimeStrategyApplied = "Range-Bound Positional Base Strategy";
            bool isNearRangeSupport = currentPrice <= support * 1.04m || currentPrice <= ema50 * 1.015m;
            bool isNearRangeResistance = currentPrice >= resistance * 0.985m;
            bool isRangeRsiHealthy = rsi >= 35m && rsi <= 58m;

            signal.Checklist["Price near Range Support"] = isNearRangeSupport;
            signal.Checklist["Avoided Positional Entry near Range Resistance"] = !isNearRangeResistance;
            signal.Checklist["RSI in Range Accumulation Zone"] = isRangeRsiHealthy;
            signal.TrailingStopGuideline = "Range-market rule: trail below positional support and take partial profits near range resistance.";
            signal.ExecutionAdvice = "Build positional exposure only near range support; avoid chasing breakouts until the market regime improves.";
            signal.PositionSizingGuideline = "Reduced range-market allocation: 5-8% per position with strict 1% portfolio risk.";

            if (isNearRangeResistance)
            {
                signal.Action = "SELL / TAKE PROFIT";
                signal.RiskGrade = "C (Range Resistance)";
                signal.SetupType = "Positional Range-Ceiling Exit";
                signal.ConfidenceScore = 72;
                signal.WinProbabilityPercent = 40;
                signal.Rationales.Add($"Price is near positional range resistance (₹{resistance:N2}); avoid adding exposure into the range ceiling.");
            }
            else if (isNearRangeSupport && isRangeRsiHealthy)
            {
                signal.Action = "ACCUMULATE";
                signal.RiskGrade = "B+ (Range Support Retest)";
                signal.SetupType = "Positional Range-Support Retest";
                signal.ConfidenceScore = 70;
                signal.WinProbabilityPercent = 64;
                signal.Rationales.Add($"Price is testing positional support (₹{support:N2}) with RSI at {rsi:N1}; scale in cautiously rather than chasing a breakout.");
            }
            else
            {
                signal.Action = "HOLD / NEUTRAL";
                signal.RiskGrade = "B (Range Consolidation)";
                signal.SetupType = "Positional Range Consolidation";
                signal.ConfidenceScore = 55;
                signal.WinProbabilityPercent = 50;
                signal.Rationales.Add("No high-edge positional setup in the current range; wait for support or a confirmed market-regime change.");
            }

            pWin = (decimal)signal.WinProbabilityPercent / 100m;
            signal.ExpectedValue = Math.Round((pWin * signal.Target1Percent) - ((1m - pWin) * signal.StopLossPercent), 2);
            return signal;
        }

        if (marketRegime == "bearish")
        {
            signal.RegimeStrategyApplied = "Capital Preservation & Defensive Rotation";
            signal.Action = "STRICT CASH / AVOID";
            signal.RiskGrade = "D (Bear Market)";
            signal.SetupType = "Positional Capital Preservation";
            signal.ConfidenceScore = 90;
            signal.WinProbabilityPercent = 25;
            signal.Rationales.Add("Do NOT build new positional holdings in a confirmed market correction. Hold cash.");
            pWin = (decimal)signal.WinProbabilityPercent / 100m;
            signal.ExpectedValue = Math.Round((pWin * signal.Target1Percent) - ((1m - pWin) * signal.StopLossPercent), 2);
        }
        else if (isGoldenAlignment && ind.MinerviniTrendPassed && isRsiPositionalHealthy && isVolumeSustained)
        {
            signal.Action = "STRONG BUY";
            signal.RiskGrade = "A+ (Prime Positional Leader)";
            signal.SetupType = "Weinstein Stage-2 Positional Trend Expansion";
            signal.ConfidenceScore = 90;
            signal.Rationales.Add($"Confirmed Stage-2 markup above rising 50 EMA (₹{ema50:N2}) and 200 EMA (₹{ema200:N2}).");
            signal.Rationales.Add($"Minervini Leader Check: Trading within {ind.DistanceFrom52WHighPct}% of 52-week high.");
        }
        else if (isAbove50Ema && Math.Abs(currentPrice - ema50) / currentPrice <= 0.04m && isGoldenAlignment)
        {
            signal.Action = "ACCUMULATE";
            signal.RiskGrade = "A (Base Re-test)";
            signal.SetupType = "50 EMA Positional Support Retest";
            signal.ConfidenceScore = 82;
            signal.Rationales.Add($"Price pulling back to primary positional baseline at 50-day EMA (₹{ema50:N2}).");
        }
        else if (currentPrice < ema50 && currentPrice < ema200)
        {
            signal.Action = "SELL / AVOID";
            signal.RiskGrade = "D (Stage-4 Capitulation)";
            signal.SetupType = "Stage-4 Positional Downtrend";
            signal.ConfidenceScore = 85;
            signal.Rationales.Add("Stock in prolonged Stage-4 decline below both 50 EMA and 200 EMA. Avoid positional longs.");
        }
        else
        {
            signal.Action = "HOLD / NEUTRAL";
            signal.RiskGrade = "B (Base Building)";
            signal.SetupType = "Multi-Week Base Formation";
            signal.ConfidenceScore = 60;
            signal.Rationales.Add("Stock consolidating in a base. Await breakout before building positional size.");
        }

        return signal;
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
