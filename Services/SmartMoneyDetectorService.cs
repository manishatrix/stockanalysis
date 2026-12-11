using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface ISmartMoneyDetectorService
{
    SmartMoneyAnalysis Analyze(
        List<StockQuote> quotes,
        List<StockQuote>? benchmarkNiftyQuotes = null,
        SmartMoneyGaGenome? genome = null,
        IReadOnlyList<DeliveryBarRecord>? deliverySeries = null,
        IReadOnlyList<InstitutionalDealRecord>? deals = null,
        IReadOnlyList<ShareholdingQuarterRecord>? shareholdingHistory = null);
}

/// <summary>
/// Causal Institutional Footprint, Z-Score Microstructure, 3-State Bayesian/HMM Updater,
/// Kaplan-Meier Survival Analysis and Distribution Risk engine.
/// </summary>
public class SmartMoneyDetectorService : ISmartMoneyDetectorService
{
    public readonly struct BarFeature
    {
        public readonly DateTime Date;
        public readonly double Open;
        public readonly double High;
        public readonly double Low;
        public readonly double Close;
        public readonly long Volume;
        public readonly double AvgVol20;
        public readonly double RelVol;
        public readonly double Clv;
        public readonly double LowerWick;
        public readonly double UpperWick;
        public readonly double DailyRetPct;
        public readonly double Ema20;
        public readonly double Ema50;
        public readonly double High20Prior;
        public readonly double DistFrom250dHighPct;
        public readonly double NiftyRegimePct;
        public readonly double ObvSlope;
        public readonly double UpDownVolRatio;
        public readonly double RsVsNiftyPct;
        public readonly double AbsorptionScore;
        public readonly double AccumBarScore;
        public readonly double DistBarScore;

        // Per-stock Z-score normalized & external NSE institutional features (Section 5)
        public readonly double RelVolZScore;
        public readonly double EffectiveInstVol;
        public readonly double EffectiveInstVolZScore;
        public readonly double ChurnRatio;
        public readonly double AmihudImpactZScore;
        public readonly double Cmf20;
        public readonly double DownDayRsPct;
        public readonly double? DeliveryPct;
        public readonly double? DeliveryPctZScore;
        public readonly double? DeliveryQtySurgeRatio;
        public readonly bool HasRecentBulkBlockBuy;
        public readonly bool HasRecentBulkBlockSell;
        public readonly double MedianDailyTurnoverCr;
        public readonly double PriorPublishedInstQoQDelta;

        // Deep Multi-Week Pre-Announcement Sequence & Bhavcopy Order-Size Features (24-feature engine)
        public readonly double? AvgTicketSizeZScore;      // z-score of (Turnover / NumTrades) vs 80D baseline
        public readonly double AvgTicketSizeTrend10v40;   // 10D avg ticket size / 40D avg ticket size
        public readonly double DeliveryTrend5v40;         // 5D avg Deliv% - 40D avg Deliv%
        public readonly double DeliveryTrend10v40;        // 10D avg Deliv% - 40D avg Deliv%
        public readonly double CumDeliverySurge5d;        // 5D cumulative DelivQty / (5 * SMA40)
        public readonly double CumDeliverySurge15d;       // 15D cumulative DelivQty / (15 * SMA40)
        public readonly double DeliveryPriceDivergence15d;// High 15D cumulative delivery while price stays tight (-5%..+5%)
        public readonly double RangeCompressionRatio;     // ATR(5) / ATR(20) VCP coiling
        public readonly double AmihudAbsorption10d;       // 10D mean (-AmihudImpactZScore)
        public readonly double Cmf40;                     // 40D Chaikin Money Flow
        public readonly double ClvMean5d;                 // 5D average Close Location Value
        public readonly double AccumDaysCount15d;         // Count of constructive high-CLV/high-deliv sessions in last 15D
        public readonly double DownDayWinRate20d;         // Fraction of Nifty red days in last 20D where stock beat Nifty
        public readonly double RsSlope5v20;               // Accelerating relative strength (5D RS - 20D/4 RS)
        public readonly double PriorDrawdown60d;          // Drawdown % from trailing 60D high

        // Pre-Breakout Quiet Accumulation Structural & Cross-Sectional Context (30-feature engine)
        public readonly bool IsStage2Uptrend;             // Close > SMA200 && SMA50 > SMA200
        public readonly double ExtFromSma20Pct;           // (Close/SMA20 - 1)*100: [-5%, +6%] = quiet unextended base
        public readonly double Rs60dVsNiftyPct;           // 60D stock excess return vs Nifty 50
        public readonly double SectorRs60dPct;            // Strictly causal 60D Sector RS vs Nifty 50
        public readonly bool HasPriorPublishedShareholding;// True when causal PIT SEBI filing exists <= bar date
        public readonly double? PriorPublishedPromoterQoQDelta; // Causal PIT Promoter QoQ delta (flags dumping < -1%)

        public BarFeature(
            DateTime date, double open, double high, double low, double close, long volume,
            double avgVol20, double relVol, double clv, double lowerWick, double upperWick,
            double dailyRetPct, double ema20, double ema50, double high20Prior,
            double distFrom250dHighPct, double niftyRegimePct, double obvSlope,
            double upDownVolRatio, double rsVsNiftyPct, double absorptionScore,
            double accumBarScore, double distBarScore,
            double relVolZScore = 0.0, double amihudImpactZScore = 0.0, double cmf20 = 0.0,
            double downDayRsPct = 0.0, double? deliveryPct = null, double? deliveryPctZScore = null,
            double? deliveryQtySurgeRatio = null, bool hasRecentBulkBlockBuy = false,
            bool hasRecentBulkBlockSell = false, double medianDailyTurnoverCr = 20.0,
            double priorPublishedInstQoQDelta = 0.0,
            double effectiveInstVol = 1.0, double effectiveInstVolZScore = 0.0, double churnRatio = 0.0,
            double? avgTicketSizeZScore = null, double avgTicketSizeTrend10v40 = 1.0,
            double deliveryTrend5v40 = 0.0, double deliveryTrend10v40 = 0.0,
            double cumDeliverySurge5d = 1.0, double cumDeliverySurge15d = 1.0,
            double deliveryPriceDivergence15d = 0.0, double rangeCompressionRatio = 1.0,
            double amihudAbsorption10d = 0.0, double cmf40 = 0.0, double clvMean5d = 0.5,
            double accumDaysCount15d = 0.0, double downDayWinRate20d = 0.5,
            double rsSlope5v20 = 0.0, double priorDrawdown60d = 0.0,
            bool isStage2Uptrend = false, double extFromSma20Pct = 0.0,
            double rs60dVsNiftyPct = 0.0, double sectorRs60dPct = 0.0,
            bool hasPriorPublishedShareholding = false, double? priorPublishedPromoterQoQDelta = null)
        {
            Date = date;
            Open = open;
            High = high;
            Low = low;
            Close = close;
            Volume = volume;
            AvgVol20 = avgVol20;
            RelVol = relVol;
            Clv = clv;
            LowerWick = lowerWick;
            UpperWick = upperWick;
            DailyRetPct = dailyRetPct;
            Ema20 = ema20;
            Ema50 = ema50;
            High20Prior = high20Prior;
            DistFrom250dHighPct = distFrom250dHighPct;
            NiftyRegimePct = niftyRegimePct;
            ObvSlope = obvSlope;
            UpDownVolRatio = upDownVolRatio;
            RsVsNiftyPct = rsVsNiftyPct;
            AbsorptionScore = absorptionScore;
            AccumBarScore = accumBarScore;
            DistBarScore = distBarScore;
            RelVolZScore = relVolZScore;
            EffectiveInstVol = effectiveInstVol;
            EffectiveInstVolZScore = effectiveInstVolZScore;
            ChurnRatio = churnRatio;
            AmihudImpactZScore = amihudImpactZScore;
            Cmf20 = cmf20;
            DownDayRsPct = downDayRsPct;
            DeliveryPct = deliveryPct;
            DeliveryPctZScore = deliveryPctZScore;
            DeliveryQtySurgeRatio = deliveryQtySurgeRatio;
            HasRecentBulkBlockBuy = hasRecentBulkBlockBuy;
            HasRecentBulkBlockSell = hasRecentBulkBlockSell;
            MedianDailyTurnoverCr = medianDailyTurnoverCr;
            PriorPublishedInstQoQDelta = priorPublishedInstQoQDelta;
            AvgTicketSizeZScore = avgTicketSizeZScore;
            AvgTicketSizeTrend10v40 = avgTicketSizeTrend10v40;
            DeliveryTrend5v40 = deliveryTrend5v40;
            DeliveryTrend10v40 = deliveryTrend10v40;
            CumDeliverySurge5d = cumDeliverySurge5d;
            CumDeliverySurge15d = cumDeliverySurge15d;
            DeliveryPriceDivergence15d = deliveryPriceDivergence15d;
            RangeCompressionRatio = rangeCompressionRatio;
            AmihudAbsorption10d = amihudAbsorption10d;
            Cmf40 = cmf40;
            ClvMean5d = clvMean5d;
            AccumDaysCount15d = accumDaysCount15d;
            DownDayWinRate20d = downDayWinRate20d;
            RsSlope5v20 = rsSlope5v20;
            PriorDrawdown60d = priorDrawdown60d;
            IsStage2Uptrend = isStage2Uptrend;
            ExtFromSma20Pct = extFromSma20Pct;
            Rs60dVsNiftyPct = rs60dVsNiftyPct;
            SectorRs60dPct = sectorRs60dPct;
            HasPriorPublishedShareholding = hasPriorPublishedShareholding;
            PriorPublishedPromoterQoQDelta = priorPublishedPromoterQoQDelta;
        }
    }

    public readonly struct HistoricalEpisode
    {
        public readonly int Day0Idx;
        public readonly int TriggerIdx;
        public readonly int EndIdx;
        public readonly int DurationDays;
        public readonly bool Censored;
        public readonly double EntryExtensionPct;
        public readonly double Forward5dReturnPct;
        public readonly double Forward10dReturnPct;
        public readonly bool PositiveFollowThrough;
        public readonly bool TrueBullishContinuation;

        public HistoricalEpisode(
            int day0Idx, int triggerIdx, int endIdx, int durationDays, bool censored,
            double entryExtensionPct, double forward5dReturnPct, double forward10dReturnPct,
            bool positiveFollowThrough, bool trueBullishContinuation)
        {
            Day0Idx = day0Idx;
            TriggerIdx = triggerIdx;
            EndIdx = endIdx;
            DurationDays = durationDays;
            Censored = censored;
            EntryExtensionPct = entryExtensionPct;
            Forward5dReturnPct = forward5dReturnPct;
            Forward10dReturnPct = forward10dReturnPct;
            PositiveFollowThrough = positiveFollowThrough;
            TrueBullishContinuation = trueBullishContinuation;
        }
    }

    public SmartMoneyAnalysis Analyze(
        List<StockQuote> quotes,
        List<StockQuote>? benchmarkNiftyQuotes = null,
        SmartMoneyGaGenome? genome = null,
        IReadOnlyList<DeliveryBarRecord>? deliverySeries = null,
        IReadOnlyList<InstitutionalDealRecord>? deals = null,
        IReadOnlyList<ShareholdingQuarterRecord>? shareholdingHistory = null)
        => AnalyzeSeries(quotes, benchmarkNiftyQuotes, genome, deliverySeries, deals, shareholdingHistory);

    public static SmartMoneyAnalysis AnalyzeSeries(
        List<StockQuote> quotes,
        List<StockQuote>? benchmarkNiftyQuotes = null,
        SmartMoneyGaGenome? genome = null,
        IReadOnlyList<DeliveryBarRecord>? deliverySeries = null,
        IReadOnlyList<InstitutionalDealRecord>? deals = null,
        IReadOnlyList<ShareholdingQuarterRecord>? shareholdingHistory = null,
        IReadOnlyDictionary<DateTime, double>? sectorRs60ByDate = null)
    {
        var result = new SmartMoneyAnalysis();
        if (quotes == null || quotes.Count < 30)
        {
            result.Summary = "Insufficient historical bars (need >= 30 sessions) for institutional footprint and survival analysis.";
            return result;
        }

        var g = genome ?? new SmartMoneyGaGenome();
        var features = ComputeCausalFeatures(quotes, benchmarkNiftyQuotes, g, out bool hasBenchmark, deliverySeries, deals, shareholdingHistory, sectorRs60ByDate);
        int n = features.Length;
        int lastIdx = n - 1;

        var episodes = DetectCausalEpisodes(features, g, out int activeDay0Idx, out int activeWeakStreak, out int activeSessionsInEpisode);

        // Split strictly historical completed episodes (no overlap with current bar)
        var completedEpisodes = new List<HistoricalEpisode>(episodes.Count);
        foreach (var ep in episodes)
        {
            if (!ep.Censored && ep.EndIdx < lastIdx)
                completedEpisodes.Add(ep);
        }

        var cur = features[lastIdx];

        // Count strong accumulation sessions in last 30 trading days (+20d expanded persistence window)
        int accumSessions10 = 0;
        int start30 = Math.Max(0, lastIdx - 29);
        for (int i = start30; i <= lastIdx; i++)
        {
            if (features[i].AccumBarScore >= 52 && features[i].DistBarScore < 54)
                accumSessions10++;
        }

        // Compute rolling 3-bar smoothed Accumulation & Distribution scores so a single quiet day doesn't whipsaw score to 0
        double smoothAccum = cur.AccumBarScore;
        double smoothDist = cur.DistBarScore;
        if (lastIdx >= 2)
        {
            smoothAccum = 0.50 * cur.AccumBarScore + 0.30 * features[lastIdx - 1].AccumBarScore + 0.20 * features[lastIdx - 2].AccumBarScore;
            smoothDist = 0.55 * cur.DistBarScore + 0.30 * features[lastIdx - 1].DistBarScore + 0.15 * features[lastIdx - 2].DistBarScore;
        }

        // Consistency boost if multi-session accumulation is underway
        if (activeDay0Idx >= 0)
        {
            smoothAccum = Math.Min(100.0, smoothAccum + Math.Min(14.0, accumSessions10 * 2.2));
        }

        int accumScore = Math.Clamp((int)Math.Round(smoothAccum), 0, 100);
        int distScore = Math.Clamp((int)Math.Round(smoothDist), 0, 100);

        // Distribution Risk level
        string distRisk = distScore >= 64 ? "High"
            : distScore >= 44 ? "Moderate"
            : "Low";

        bool hasActiveEpisode = activeDay0Idx >= 0;
        int ageDays = hasActiveEpisode ? (lastIdx - activeDay0Idx) : 0;
        double priceChangeSinceDay0 = hasActiveEpisode && features[activeDay0Idx].Close > 0
            ? (cur.Close - features[activeDay0Idx].Close) / features[activeDay0Idx].Close * 100.0
            : 0.0;

        // Empirical Kaplan-Meier Survival Analysis (Section 5) + Calibrated Bullish Continuation (+20d extended 45D horizon)
        double[] kmSurvival = ComputeKaplanMeierSurvival(completedEpisodes, maxDays: 45);

        int p1, p3, p5, p10;
        double expectedRemaining;

        if (hasActiveEpisode)
        {
            int clampedAge = Math.Clamp(ageDays, 0, 35);
            double sAtT = Math.Max(0.05, kmSurvival[clampedAge]);
            double kmBase5d = Math.Clamp(kmSurvival[Math.Min(kmSurvival.Length - 1, clampedAge + 5)] / sAtT, 0.05, 0.95);

            double rawLogit = ComputeContinuationLogit(
                cur, accumScore, distScore, accumSessions10, ageDays, priceChangeSinceDay0, kmBase5d, g, hasBenchmark);
            double calP5 = ApplyPlattCalibration(rawLogit, g);

            double equivHazard = Math.Clamp(
                Math.Log(Math.Clamp(calP5, 0.04, 0.95)) / Math.Log(Math.Clamp(kmBase5d, 0.05, 0.94)),
                0.35, 3.20);

            double CondProb(int k)
            {
                int target = Math.Min(kmSurvival.Length - 1, clampedAge + k);
                double baseCond = Math.Clamp(kmSurvival[target] / sAtT, 0.02, 0.99);
                return Math.Clamp(Math.Pow(baseCond, equivHazard), 0.03, 0.95);
            }

            p1 = (int)Math.Round(CondProb(1) * 100.0);
            p3 = Math.Min(p1, (int)Math.Round(CondProb(3) * 100.0));
            p5 = Math.Min(p3, (int)Math.Round(calP5 * 100.0));
            p10 = Math.Min(p5, (int)Math.Round(CondProb(10) * 100.0));

            expectedRemaining = 0.0;
            for (int k = 1; k <= 16; k++)
                expectedRemaining += CondProb(k);
            expectedRemaining = Math.Round(expectedRemaining, 1);
        }
        else if (distScore >= 60)
        {
            // Active distribution — very low bullish accumulation continuation probability
            p1 = Math.Clamp(28 - (distScore - 60) / 2, 8, 28);
            p3 = Math.Max(5, p1 - 7);
            p5 = Math.Max(4, p3 - 5);
            p10 = Math.Max(3, p5 - 4);
            expectedRemaining = 0.0;
        }
        else
        {
            // Neutral — probability of forming/sustaining near-term accumulation from current footprints
            double baseInit = Math.Clamp(0.18 + (accumScore - 35.0) * 0.008 - (distScore - 30.0) * 0.005, 0.12, 0.55);
            p1 = (int)Math.Round(baseInit * 100.0);
            p3 = Math.Max(8, (int)Math.Round(baseInit * 0.82 * 100.0));
            p5 = Math.Max(6, (int)Math.Round(baseInit * 0.68 * 100.0));
            p10 = Math.Max(4, (int)Math.Round(baseInit * 0.50 * 100.0));
            expectedRemaining = 0.0;
        }

        // Historical follow-through rate (empirical base rate for this stock)
        int evalEpCount = 0;
        int posFollowCount = 0;
        foreach (var ep in completedEpisodes)
        {
            if (ep.TriggerIdx + 10 < lastIdx)
            {
                evalEpCount++;
                if (ep.PositiveFollowThrough) posFollowCount++;
            }
        }
        // Bayesian shrinkage toward 55% prior with weight 4 so sparse histories don't jump to 0% or 100%
        double empiricalFollowThroughPct = ((posFollowCount + 2.2) / (evalEpCount + 4.0)) * 100.0;

        // Classify 5 Market States (Section 4) + Speculative / Intraday Churn + Neutral
        // During live intraday market hours (before 6 PM IST Bhavcopy publication), cur.DeliveryPct is null;
        // use the latest completed EOD Bhavcopy bar (lastIdx - 1) strictly causally for delivery metrics & churn checks.
        bool usingPrevEodDelivery = !cur.DeliveryPct.HasValue && lastIdx >= 1 && features[lastIdx - 1].DeliveryPct.HasValue;
        var delivRef = usingPrevEodDelivery ? features[lastIdx - 1] : cur;

        // Any high-volume spike (RelVol >= 2.0x) where NSE Delivery collapses (deliv_z < -1.0) is HFT/speculative churn!
        bool isIntradayChurn = (cur.RelVol >= 2.0 && cur.DeliveryPctZScore.HasValue && cur.DeliveryPctZScore.Value < -1.0)
                               || (usingPrevEodDelivery && delivRef.RelVol >= 2.0 && delivRef.DeliveryPctZScore.HasValue && delivRef.DeliveryPctZScore.Value < -1.0);

        string currentPhase;
        string potentialNextPhase;

        if (isIntradayChurn)
        {
            currentPhase = "Speculative / Intraday Churn";
            potentialNextPhase = "High-Volume Churn — Await Delivery Absorption";
            hasActiveEpisode = false;
            expectedRemaining = 0.0;
            p1 = Math.Min(p1, 32);
            p3 = Math.Min(p3, 24);
            p5 = Math.Min(p5, 18);
            p10 = Math.Min(p10, 12);
        }
        else if (distScore >= 62 && distScore > accumScore + 6)
        {
            currentPhase = "Distribution";
            potentialNextPhase = cur.Close < cur.Ema20 ? "Markdown / Breakdown Risk" : "Supply Overhead / Pullback";
        }
        else if (!hasActiveEpisode)
        {
            double minDay0Vol = Math.Max(1.20, g.RelVolThreshold * 0.85);
            bool curHasVolExpansion = cur.RelVol >= minDay0Vol || (cur.DeliveryQtySurgeRatio ?? 0.0) >= 1.50;
            bool prevHadVolExpansion = lastIdx >= 1
                && features[lastIdx - 1].AccumBarScore >= 52
                && (features[lastIdx - 1].RelVol >= minDay0Vol || (features[lastIdx - 1].DeliveryQtySurgeRatio ?? 0.0) >= 1.50);

            if (accumScore >= 54 && distScore < 46 && curHasVolExpansion)
            {
                currentPhase = "Initial Buying";
                potentialNextPhase = "Active Accumulation";
                ageDays = 0;
                activeDay0Idx = lastIdx;
                hasActiveEpisode = true;
                expectedRemaining = Math.Max(expectedRemaining, 4.5);
                p1 = Math.Max(p1, 74);
                p3 = Math.Max(p3, 64);
                p5 = Math.Max(p5, 54);
                p10 = Math.Max(p10, 36);
            }
            else if (accumScore >= 54 && distScore < 46 && prevHadVolExpansion && cur.Clv >= 0.50 && cur.DailyRetPct >= -1.5)
            {
                // Anchor Day 0 strictly to yesterday's actual volume/delivery surge bar; today is Day 1 quiet hold
                currentPhase = "Initial Buying";
                potentialNextPhase = "Active Accumulation";
                ageDays = 1;
                activeDay0Idx = lastIdx - 1;
                hasActiveEpisode = true;
                priceChangeSinceDay0 = features[activeDay0Idx].Close > 0
                    ? (cur.Close - features[activeDay0Idx].Close) / features[activeDay0Idx].Close * 100.0
                    : 0.0;
                expectedRemaining = Math.Max(expectedRemaining, 4.0);
                p1 = Math.Max(p1, 72);
                p3 = Math.Max(p3, 62);
                p5 = Math.Max(p5, 53);
                p10 = Math.Max(p10, 34);
            }
            else
            {
                currentPhase = "Neutral";
                potentialNextPhase = distScore >= 48
                    ? "Watch for Distribution"
                    : (accumScore >= 54 ? "Awaiting Volume / Delivery Expansion" : "Awaiting Accumulation");
            }
        }
        else
        {
            bool isBreakout = cur.Close >= cur.High20Prior * 0.995 || priceChangeSinceDay0 > g.MaxEarlyPriceExtensionPct;
            if (activeWeakStreak >= 1 || distScore >= 50 || accumScore < 44 || expectedRemaining < 1.8)
            {
                currentPhase = "Accumulation Weakening";
                potentialNextPhase = distScore >= 52 ? "Distribution Risk" : "Consolidation / Pause";
            }
            else if (ageDays <= 2 && priceChangeSinceDay0 <= g.MaxEarlyPriceExtensionPct)
            {
                currentPhase = "Initial Buying";
                potentialNextPhase = "Active Accumulation";
            }
            else if (isBreakout && cur.Clv >= 0.55 && cur.RelVol >= 1.12)
            {
                currentPhase = "Breakout After Accumulation";
                potentialNextPhase = expectedRemaining >= 3.0 ? "Trend Continuation" : "Post-Breakout Digestion";
            }
            else
            {
                currentPhase = "Active Accumulation";
                potentialNextPhase = (cur.Close >= cur.High20Prior * 0.96) ? "Breakout Watch" : "Continued Absorption";
            }
        }

        // Calibrated Sustained Trend Probability (0..92%)
        double sustainedRaw;
        if (currentPhase == "Distribution")
        {
            sustainedRaw = Math.Clamp(22.0 - (distScore - 60) * 0.45, 5.0, 26.0);
        }
        else if (hasActiveEpisode)
        {
            sustainedRaw =
                0.42 * p5 +
                0.24 * empiricalFollowThroughPct +
                0.22 * accumScore +
                0.12 * Math.Clamp(50.0 + cur.RsVsNiftyPct * 4.0, 15.0, 90.0) -
                Math.Max(0.0, distScore - 35.0) * 0.45;
            if (currentPhase == "Accumulation Weakening")
                sustainedRaw -= 10.0;
        }
        else
        {
            sustainedRaw =
                0.35 * p5 +
                0.25 * empiricalFollowThroughPct +
                0.25 * accumScore -
                Math.Max(0.0, distScore - 30.0) * 0.40;
        }
        int sustainedTrendProbPct = Math.Clamp((int)Math.Round(sustainedRaw), 5, 92);

        // Early Entry Opportunity flag (Section 6 & 10: young accumulation age + real Day-0 volume/delivery surge + low extension + low dist risk)
        bool day0HadRealSurge = hasActiveEpisode && activeDay0Idx >= 0
            && (features[activeDay0Idx].RelVol >= 1.20 || (features[activeDay0Idx].DeliveryQtySurgeRatio ?? 0.0) >= 1.50);

        bool isEarlyEntry =
            hasActiveEpisode &&
            day0HadRealSurge &&
            (currentPhase == "Initial Buying" || currentPhase == "Active Accumulation") &&
            ageDays <= 5 &&
            expectedRemaining >= 3.2 &&
            priceChangeSinceDay0 <= g.MaxEarlyPriceExtensionPct &&
            p5 >= 50 &&
            distRisk == "Low";

        // Build Day 0 -> Today timeline (up to last 8 sessions of the active episode)
        var timeline = new List<SmartMoneyTimelineEntry>();
        if (hasActiveEpisode && activeDay0Idx >= 0)
        {
            int tlStart = Math.Max(activeDay0Idx, lastIdx - 7);
            for (int i = tlStart; i <= lastIdx; i++)
            {
                var f = features[i];
                int dIdx = i - activeDay0Idx;
                string label;
                if (dIdx == 0)
                {
                    if (f.AbsorptionScore >= 58 && f.RelVol >= 1.15)
                        label = "Day 0: Supply absorption";
                    else if (f.RelVol >= Math.Max(1.30, g.RelVolThreshold * 0.90))
                        label = "Day 0: Unusual volume surge";
                    else if ((f.DeliveryQtySurgeRatio ?? 0.0) >= 1.50)
                        label = $"Day 0: Delivery qty surge ({f.DeliveryQtySurgeRatio!.Value:F1}x)";
                    else if (f.LowerWick >= 0.35 && f.Clv >= 0.60)
                        label = "Day 0: Lower-wick demand recovery";
                    else
                        label = "Day 0: Constructive close (moderate vol)";
                }
                else if (f.DistBarScore >= 56)
                    label = "Warning: Supply / weak close";
                else if (f.AbsorptionScore >= 60 && f.RelVol >= 1.15)
                    label = "Absorption (tight range, high vol)";
                else if (f.Close >= f.High20Prior * 0.995 && f.Clv >= 0.60 && f.RelVol >= 1.15)
                    label = "Breakout confirmation";
                else if (f.AccumBarScore >= 56 && f.RelVol >= 1.15)
                    label = "Continued institutional buying";
                else if (f.RelVol < 1.05 && f.DailyRetPct > -1.5)
                    label = "Quiet pause (low supply)";
                else
                    label = "Monitor follow-through";

                timeline.Add(new SmartMoneyTimelineEntry
                {
                    DayIndex = dIdx,
                    Date = f.Date.ToString("yyyy-MM-dd"),
                    Close = Math.Round((decimal)f.Close, 2),
                    DailyChangePct = Math.Round((decimal)f.DailyRetPct, 2),
                    RelativeVolume = Math.Round((decimal)f.RelVol, 2),
                    CloseLocationValue = Math.Round((decimal)f.Clv, 2),
                    EvidenceLabel = label
                });
            }
        }

        // Evidence & Warning bullet points
        var evidence = new List<string>();
        var warnings = new List<string>();

        if (cur.RelVol >= g.RelVolThreshold)
            evidence.Add($"Volume expansion {cur.RelVol:F2}x vs 20D avg (threshold {g.RelVolThreshold:F2}x)");
        if (cur.Clv >= g.MinClvThreshold)
            evidence.Add($"Strong closing demand — CLV {cur.Clv:F2} (closed in top {(int)Math.Round((1.0 - cur.Clv) * 100 == 0 ? 1 : cur.Clv * 100)}% of daily range)");
        if (cur.AbsorptionScore >= 55)
            evidence.Add($"Supply absorption footprint ({(int)Math.Round(cur.AbsorptionScore)}/100): high volume with contained price move");
        if (cur.LowerWick >= 0.30)
            evidence.Add($"Lower-wick intraday dip buying ({cur.LowerWick * 100:F0}% wick recovery)");
        if (cur.UpDownVolRatio >= g.MinUpDownVolRatio)
            evidence.Add($"10D Up/Down Volume Ratio {cur.UpDownVolRatio:F2}x (buyers dominate volume)");
        if (cur.ObvSlope > 0.15)
            evidence.Add($"Rising OBV slope (+{cur.ObvSlope:F2}x norm vol/day) confirms persistent inflow");
        if (cur.Cmf20 >= 0.10)
            evidence.Add($"Positive 20D Chaikin Money Flow (CMF {cur.Cmf20:+0.00;-0.00})");
        if (cur.AmihudImpactZScore <= -0.5 && cur.RelVolZScore >= 0.5)
            evidence.Add($"Low Amihud price-impact absorption (impact z={cur.AmihudImpactZScore:F1}, vol z={cur.RelVolZScore:+0.0;-0.0})");
        if (hasBenchmark && cur.RsVsNiftyPct >= 1.5)
            evidence.Add($"Outperforming Nifty 50 by +{cur.RsVsNiftyPct:F1}% over {g.RsLookback}D");
        if (hasBenchmark && cur.DownDayRsPct >= 0.6)
            evidence.Add($"Resilient on Nifty down-days (down-day RS +{cur.DownDayRsPct:F1}%)");
        if (cur.DeliveryPct.HasValue)
        {
            string delivZTxt = cur.DeliveryPctZScore.HasValue ? $", z={cur.DeliveryPctZScore.Value:+0.0;-0.0}" : "";
            string delivQtyTxt = cur.DeliveryQtySurgeRatio.HasValue ? $", {cur.DeliveryQtySurgeRatio.Value:F2}x 20D qty" : "";
            if ((cur.DeliveryPctZScore ?? 0) >= 0.8 || (cur.DeliveryQtySurgeRatio ?? 0) >= 1.35)
                evidence.Add($"NSE Bhavcopy Delivery {cur.DeliveryPct.Value:F1}%{delivZTxt}{delivQtyTxt}");
        }
        string bulkBlockSummary = string.Empty;
        if (deals != null && deals.Count > 0)
        {
            DateTime latestDate = cur.Date.Date;
            var recentDeals = deals
                .Where(d => d.PublicationDate.Date <= latestDate && d.PublicationDate.Date >= latestDate.AddDays(-12))
                .OrderByDescending(d => d.PublicationDate)
                .ToList();
            if (recentDeals.Count > 0)
            {
                var topDeal = recentDeals[0];
                string tag = topDeal.IsLongHorizonInstitution ? "Long-horizon inst." : topDeal.DealType;
                bulkBlockSummary = $"{topDeal.DealType} {topDeal.Side} ({topDeal.PublicationDate:dd-MMM}): {topDeal.ClientName} ({topDeal.Quantity:N0} sh @ ₹{topDeal.Price:N1})";
                if (topDeal.Side == "BUY")
                    evidence.Add($"{tag} {topDeal.DealType} BUY: {topDeal.ClientName} ({topDeal.Quantity:N0} sh)");
                else
                    warnings.Add($"{tag} {topDeal.DealType} SELL: {topDeal.ClientName} ({topDeal.Quantity:N0} sh)");
            }
        }
        if (accumSessions10 >= g.MinAccumSessions)
            evidence.Add($"{accumSessions10} of last 30 sessions show accumulation-consistent footprints");

        // Strictly causal latest published SEBI XBRL quarterly shareholding (PublicationDate <= today)
        var latestShp = Evolution.SmartMoneyLabelerService.GetLatestPublishedShareholding(shareholdingHistory, cur.Date);
        if (latestShp != null)
        {
            string fiiDiiPart = latestShp.FiiPct.HasValue || latestShp.DiiPct.HasValue
                ? $" (FII {latestShp.FiiPct ?? 0m:F1}% + DII {latestShp.DiiPct ?? 0m:F1}%)"
                : "";
            string qoqPart = latestShp.InstQoQDeltaPct.HasValue
                ? $", QoQ {latestShp.InstQoQDeltaPct.Value:+0.00;-0.00;0.00}%"
                : "";
            if ((latestShp.InstQoQDeltaPct ?? 0m) >= 0.40m)
                evidence.Add($"SEBI Filing {latestShp.Period} (pub {latestShp.PublicationDate:dd-MMM-yy}): Inst {latestShp.InstitutionalPct:F1}%{fiiDiiPart}{qoqPart}");
            else if (latestShp.InstQoQDeltaPct.HasValue && latestShp.InstQoQDeltaPct.Value <= -0.50m)
                warnings.Add($"SEBI Filing {latestShp.Period} (pub {latestShp.PublicationDate:dd-MMM-yy}): Inst stake fell {latestShp.InstQoQDeltaPct.Value:F2}% QoQ (now {latestShp.InstitutionalPct:F1}%)");
        }

        // 3-State Bayesian / HMM Posterior (None / Accumulating / Distributing)
        var (pNone, pAccum, pDist, uncertaintyWidth) = ComputeBayesianStatePosterior(features, lastIdx, ageDays, hasActiveEpisode);

        // Wilson 95% confidence interval around calibrated 5D continuation probability
        int probSampleN = Math.Max(evalEpCount, completedEpisodes.Count);
        int effectiveN = Math.Max(6, probSampleN);
        var (ciLow, ciHigh) = ComputeWilsonInterval(p5 / 100.0, effectiveN);
        string probFormatted = probSampleN > 0
            ? $"{p5}% [{ciLow}%–{ciHigh}%], n={probSampleN}"
            : $"{p5}% [{ciLow}%–{ciHigh}%] (prior-anchored, sparse history)";

        string headlineLabel = currentPhase switch
        {
            "Speculative / Intraday Churn" => "Speculative / Intraday Churn (Low Delivery)",
            "Initial Buying" => "Pattern consistent with early accumulation",
            "Active Accumulation" => "Pattern consistent with accumulation",
            "Breakout After Accumulation" => "Breakout consistent with prior accumulation",
            "Accumulation Weakening" => "Weakening accumulation pattern",
            "Distribution" => "Pattern consistent with distribution",
            _ => "No clear institutional pattern"
        };

        string liqBucket = Evolution.SmartMoneyLabelerService.ClassifyLiquidityBucket(cur.MedianDailyTurnoverCr);

        if (isIntradayChurn)
            warnings.Add($"SPECULATIVE / INTRADAY CHURN: {delivRef.RelVol:F2}x volume but NSE Delivery collapsed to {delivRef.DeliveryPct ?? 0:F1}% (z={delivRef.DeliveryPctZScore ?? 0:F1}, ChurnRatio={delivRef.ChurnRatio:+0.0}) — excluded from institutional accumulation");
        else if (delivRef.ChurnRatio >= 2.0 && delivRef.DeliveryPctZScore.HasValue)
            warnings.Add($"Intraday-to-delivery divergence (ChurnRatio {delivRef.ChurnRatio:+0.0}): total volume outpaced delivery ({delivRef.DeliveryPct ?? 0:F1}%, z={delivRef.DeliveryPctZScore.Value:F1})");
        if (distRisk == "High")
            warnings.Add($"HIGH DISTRIBUTION RISK ({distScore}/100): heavy-volume weak closes / overhead supply detected — avoid chasing longs");
        else if (distRisk == "Moderate")
            warnings.Add($"Moderate distribution pressure ({distScore}/100): monitor for high-volume rejections near highs");
        if (cur.RelVol >= 1.25 && cur.Clv <= 0.35)
            warnings.Add($"Churning bar: {cur.RelVol:F2}x volume closed near session low (CLV {cur.Clv:F2})");
        if (cur.UpDownVolRatio < 0.85)
            warnings.Add($"Down-day volume dominates (Up/Down Vol {cur.UpDownVolRatio:F2}x)");
        if (hasActiveEpisode && priceChangeSinceDay0 > g.MaxEarlyPriceExtensionPct * 1.4)
            warnings.Add($"Late-stage extension: already +{priceChangeSinceDay0:F1}% above Day 0 — avoid buying extended candles");
        if (hasActiveEpisode && expectedRemaining < 2.2)
            warnings.Add($"Short expected remaining accumulation life (~{expectedRemaining:F1}D left after Day {ageDays})");

        string summary = currentPhase switch
        {
            "Speculative / Intraday Churn" => $"{headlineLabel}: {delivRef.RelVol:F2}x total volume but NSE Delivery dropped to {delivRef.DeliveryPct ?? 0:F1}% (z={delivRef.DeliveryPctZScore ?? 0:F1}, ChurnRatio {delivRef.ChurnRatio:+0.0}, EffInstVol {delivRef.EffectiveInstVol:F2}x) — intraday/HFT speculation, excluded from accumulation watchlist.",
            "Distribution" => $"{headlineLabel} (Bayesian Dist {pDist}%, score {distScore}/100) — overhead selling/churning risk is {distRisk}; avoid fresh longs.",
            "Initial Buying" => $"{headlineLabel} (Day {ageDays}, {priceChangeSinceDay0:+0.0;-0.0;0.0}% from Day 0) · 5D continuation {probFormatted} · Bayesian Accum {pAccum}% (±{uncertaintyWidth}% Day-0 uncertainty).",
            "Active Accumulation" => $"{headlineLabel} (Day {ageDays}, ~{expectedRemaining:F1}d est. remaining) · 5D continuation {probFormatted} · Bayesian Accum {pAccum}%.",
            "Breakout After Accumulation" => $"{headlineLabel} ({activeSessionsInEpisode} sessions) · 5D continuation {probFormatted} · sustained trend {sustainedTrendProbPct}%.",
            "Accumulation Weakening" => $"{headlineLabel} on Day {ageDays} (~{expectedRemaining:F1}d left, Dist Risk {distRisk}) — tighten stops or wait for renewed volume.",
            _ => $"{headlineLabel} (Bayesian None {pNone}%, Accum {pAccum}%, Dist {pDist}%) — await volume + delivery/CLV confirmation."
        };

        result.AccumulationScore = accumScore;
        result.DistributionScore = distScore;
        result.CurrentPhase = currentPhase;
        result.PotentialNextPhase = potentialNextPhase;
        result.DistributionRisk = distRisk;
        result.IsEarlyEntryOpportunity = isEarlyEntry;
        result.AccumulationStartDate = hasActiveEpisode && activeDay0Idx >= 0 ? features[activeDay0Idx].Date : null;
        result.AccumulationAgeDays = ageDays;
        result.PriceChangeSinceDay0Pct = Math.Round((decimal)priceChangeSinceDay0, 2);
        result.ExpectedRemainingDays = (decimal)expectedRemaining;
        result.ContinuationProb1dPct = p1;
        result.ContinuationProb3dPct = p3;
        result.ContinuationProb5dPct = p5;
        result.ContinuationProb10dPct = p10;
        result.SustainedTrendProbPct = sustainedTrendProbPct;
        result.HistoricalEpisodesAnalyzed = completedEpisodes.Count;
        result.HistoricalPositiveFollowThroughPct = Math.Round((decimal)empiricalFollowThroughPct, 1);
        result.RelativeVolume = Math.Round((decimal)cur.RelVol, 2);
        result.CloseLocationValue = Math.Round((decimal)cur.Clv, 2);
        result.LowerWickRecoveryRatio = Math.Round((decimal)cur.LowerWick, 2);
        result.UpDownVolumeRatio10d = Math.Round((decimal)cur.UpDownVolRatio, 2);
        result.ObvSlope10d = Math.Round((decimal)cur.ObvSlope, 2);
        result.RelativeStrength10dPct = Math.Round((decimal)cur.RsVsNiftyPct, 2);
        result.AbsorptionScore = Math.Clamp((int)Math.Round(cur.AbsorptionScore), 0, 100);
        result.AccumulationSessionsLast10 = accumSessions10;
        result.DeliveryProxyNote = delivRef.DeliveryPct.HasValue
            ? (usingPrevEodDelivery
                ? $"Latest EOD NSE Delivery ({delivRef.Date:dd-MMM}: {delivRef.DeliveryPct.Value:F1}%) · Live session pending 6 PM Bhavcopy"
                : $"Live NSE Bhavcopy Delivery ({delivRef.DeliveryPct.Value:F1}%) + Z-Score Microstructure")
            : (hasBenchmark ? "OHLCV Absorption Proxy + Nifty RS (sync NSE Bhavcopy for Delivery %)" : "OHLCV Absorption Proxy");
        result.HeadlineLabel = headlineLabel;
        result.ProbCiLowPct = ciLow;
        result.ProbCiHighPct = ciHigh;
        result.ProbSampleSize = probSampleN;
        result.ProbFormattedSummary = probFormatted;
        result.BayesianNonePct = pNone;
        result.BayesianAccumulatingPct = pAccum;
        result.BayesianDistributingPct = pDist;
        result.BayesianUncertaintyWidthPct = uncertaintyWidth;
        // Peak Delivery Qty surge over last 3 trading sessions
        double? maxDelivQty3d = null;
        for (int k = Math.Max(0, lastIdx - 2); k <= lastIdx; k++)
        {
            if (features[k].DeliveryQtySurgeRatio.HasValue)
                maxDelivQty3d = Math.Max(maxDelivQty3d ?? 0.0, features[k].DeliveryQtySurgeRatio!.Value);
        }

        result.LiquidityBucket = liqBucket;
        result.MedianDailyTurnoverCr = Math.Round((decimal)cur.MedianDailyTurnoverCr, 1);
        result.RelVolZScore = Math.Round((decimal)cur.RelVolZScore, 2);
        result.EffectiveInstVol = Math.Round((decimal)delivRef.EffectiveInstVol, 2);
        result.EffectiveInstVolZScore = Math.Round((decimal)delivRef.EffectiveInstVolZScore, 2);
        result.ChurnRatio = Math.Round((decimal)delivRef.ChurnRatio, 2);
        result.IsIntradayChurnFlagged = isIntradayChurn;
        result.AmihudImpactZScore = Math.Round((decimal)cur.AmihudImpactZScore, 2);
        result.Cmf20 = Math.Round((decimal)cur.Cmf20, 3);
        result.DownDayRsPct = Math.Round((decimal)cur.DownDayRsPct, 2);
        result.DeliveryPct = delivRef.DeliveryPct.HasValue ? Math.Round((decimal)delivRef.DeliveryPct.Value, 1) : null;
        result.DeliveryPctZScore = delivRef.DeliveryPctZScore.HasValue ? Math.Round((decimal)delivRef.DeliveryPctZScore.Value, 2) : null;
        result.DeliveryQtySurgeRatio = delivRef.DeliveryQtySurgeRatio.HasValue ? Math.Round((decimal)delivRef.DeliveryQtySurgeRatio.Value, 2) : null;
        result.MaxDeliveryQtySurge3d = maxDelivQty3d.HasValue ? Math.Round((decimal)maxDelivQty3d.Value, 2) : null;
        result.AvgTicketSizeZScore = delivRef.AvgTicketSizeZScore.HasValue ? Math.Round((decimal)delivRef.AvgTicketSizeZScore.Value, 2) : null;
        result.DeliveryTrend10v40 = delivRef.DeliveryPct.HasValue ? Math.Round((decimal)delivRef.DeliveryTrend10v40, 1) : null;
        result.CumDeliverySurge15d = delivRef.DeliveryPct.HasValue ? Math.Round((decimal)delivRef.CumDeliverySurge15d, 2) : null;
        result.RangeCompressionRatio = Math.Round((decimal)cur.RangeCompressionRatio, 2);
        result.MatchedDiscoveredPatterns = Evolution.SmartMoneyPatternDiscoveryEngine.MatchLivePatterns(delivRef, cur);
        if (result.AvgTicketSizeZScore.HasValue && result.AvgTicketSizeZScore.Value >= 0.8m)
            evidence.Add($"Large institutional order ticket size (Avg ₹/Trade z={result.AvgTicketSizeZScore.Value:+0.0;-0.0}, 10v40D {delivRef.AvgTicketSizeTrend10v40:F2}x)");
        if (result.CumDeliverySurge15d.HasValue && result.CumDeliverySurge15d.Value >= 1.30m)
            evidence.Add($"15D cumulative delivery surge {result.CumDeliverySurge15d.Value:F2}x vs 40D avg (10v40D Deliv% {delivRef.DeliveryTrend10v40:+0.0;-0.0}pp)");
        if (cur.RangeCompressionRatio <= 0.78 && (delivRef.CumDeliverySurge15d >= 1.15 || delivRef.DeliveryTrend10v40 >= 3.0))
            evidence.Add($"Stealth VCP volatility coil (ATR5/20 {cur.RangeCompressionRatio:F2}) while delivery accumulates");
        result.HasRecentBulkBlockBuy = cur.HasRecentBulkBlockBuy;
        result.HasRecentBulkBlockSell = cur.HasRecentBulkBlockSell;
        result.BulkBlockSummary = bulkBlockSummary;
        if (latestShp != null)
        {
            result.LatestShareholdingPeriod = latestShp.Period;
            result.LatestShareholdingPubDate = latestShp.PublicationDate.ToString("yyyy-MM-dd");
            result.LatestFiiPct = latestShp.FiiPct;
            result.LatestDiiPct = latestShp.DiiPct;
            result.LatestInstitutionalPct = latestShp.InstitutionalPct;
            result.LatestInstQoQDeltaPct = latestShp.InstQoQDeltaPct;
            result.LatestPromoterPct = latestShp.PromoterPct;
            result.LatestPromoterQoQDeltaPct = latestShp.PromoterQoQDeltaPct;
        }
        result.IsStage2Uptrend = cur.IsStage2Uptrend;
        result.ExtFromSma20Pct = Math.Round((decimal)cur.ExtFromSma20Pct, 2);
        result.Rs60dVsNiftyPct = Math.Round((decimal)cur.Rs60dVsNiftyPct, 2);
        result.SectorRs60dPct = Math.Round((decimal)cur.SectorRs60dPct, 2);

        bool isDistribBias = result.CurrentPhase == "Distribution" || result.DistributionRisk == "High" || result.DistributionScore > result.AccumulationScore + 8;
        var wyckoff = ClassifyWyckoffState(quotes, features, isDistribBias);
        result.WyckoffPhase = wyckoff.Phase;
        result.WyckoffActionState = wyckoff.ActionState;
        result.WyckoffActionLabel = wyckoff.ActionLabel;
        result.WyckoffRuleReason = wyckoff.RuleReason;
        result.WyckoffKeyLevel = wyckoff.KeyLevel;

        result.RecentTimeline = timeline;
        result.EvidencePoints = evidence;
        result.WarningPoints = warnings;
        result.Summary = summary;

        return result;
    }

    /// <summary>
    /// Strictly causal Wyckoff Accumulation &amp; Distribution Schematic Classifier:
    /// Identifies actionable BUYING POINTS (Phase C Spring/Shakeout, Phase D SOS Breakout, Phase D LPS Pullback)
    /// vs Base-Building (Phase A/B), and actionable SELLING POINTS (Phase C UTAD Upthrust Trap,
    /// Phase D SOW Breakdown, Phase D LPSY Weak Bounce) vs Early Distribution (Phase A/B).
    /// </summary>
    public static (string Phase, string ActionState, string ActionLabel, string RuleReason, decimal KeyLevel) ClassifyWyckoffState(
        IReadOnlyList<StockQuote> quotes,
        BarFeature[] features,
        bool isDistributionBias)
    {
        int n = quotes.Count;
        if (n < 35 || features.Length != n)
            return ("Neutral", "NEUTRAL", "Neutral", "Insufficient bars for Wyckoff range analysis", 0m);

        var last = quotes[n - 1];
        var cur = features[n - 1];
        decimal close = last.Close;
        if (close <= 0m) return ("Neutral", "NEUTRAL", "Neutral", "Invalid close", 0m);

        // Prior 40-bar trading range (strictly excluding the last 5 bars so Spring / UTAD / SOS / SOW can be detected cleanly!)
        int rangeEnd = n - 6;
        int rangeStart = Math.Max(0, rangeEnd - 39);
        decimal rangeHigh = decimal.MinValue;
        decimal rangeLow = decimal.MaxValue;
        for (int i = rangeStart; i <= rangeEnd; i++)
        {
            if (quotes[i].High > rangeHigh) rangeHigh = quotes[i].High;
            if (quotes[i].Low > 0m && quotes[i].Low < rangeLow) rangeLow = quotes[i].Low;
        }
        if (rangeHigh <= 0m || rangeLow <= 0m || rangeLow >= decimal.MaxValue)
            return ("Neutral", "NEUTRAL", "Neutral", "No valid trading range", 0m);

        decimal rangeMid = (rangeHigh + rangeLow) / 2m;
        decimal recent5Low = decimal.MaxValue;
        decimal recent5High = decimal.MinValue;
        double maxRecent5RelVol = 0;
        for (int i = n - 5; i < n; i++)
        {
            if (quotes[i].Low > 0m && quotes[i].Low < recent5Low) recent5Low = quotes[i].Low;
            if (quotes[i].High > recent5High) recent5High = quotes[i].High;
            if (features[i].RelVol > maxRecent5RelVol) maxRecent5RelVol = features[i].RelVol;
        }

        // Trailing 15-bar high & low for LPS / LPSY pullbacks
        decimal recent15High = decimal.MinValue;
        decimal recent15Low = decimal.MaxValue;
        for (int i = Math.Max(0, n - 15); i < n; i++)
        {
            if (quotes[i].High > recent15High) recent15High = quotes[i].High;
            if (quotes[i].Low > 0m && quotes[i].Low < recent15Low) recent15Low = quotes[i].Low;
        }

        double relVol = cur.RelVol;
        double clv = cur.Clv;
        double extSma20 = cur.ExtFromSma20Pct;
        double distPctFromHigh = (double)((close - rangeHigh) / rangeHigh * 100m);
        double distPctFromLow = (double)((close - rangeLow) / rangeLow * 100m);

        // ==================== WYCKOFF DISTRIBUTION SCHEMATIC (SELLING POINTS) ====================
        if (isDistributionBias)
        {
            // 1. Phase C — UTAD (Upthrust After Distribution): poked above 40D resistance in last 5 bars, rejected back below on weak CLV/volume
            if (recent5High > rangeHigh * 1.002m && close < rangeHigh && clv <= 0.42 && maxRecent5RelVol >= 1.25)
            {
                return (
                    "Phase C — UTAD Trap",
                    "SELL_POINT",
                    "🔴 SELLING POINT (UTAD)",
                    $"Upthrust trap: poked above 40D ceiling ₹{rangeHigh:F1}, failed back below (CLV {clv:F2}, {maxRecent5RelVol:F1}x vol)",
                    Math.Round(rangeHigh, 2));
            }

            // 2. Phase D — SOW (Sign of Weakness Breakdown): broke below 40D support floor or cracked SMA20/50 on heavy volume & weak close
            if ((close < rangeLow * 0.998m || (extSma20 <= -2.5 && !cur.IsStage2Uptrend)) && (relVol >= 1.15 || maxRecent5RelVol >= 1.35) && clv <= 0.42)
            {
                string reason = close < rangeLow
                    ? $"Sign of Weakness: broke below 40D floor ₹{rangeLow:F1} ({distPctFromLow:F1}%) on {relVol:F1}x vol, CLV {clv:F2}"
                    : $"Sign of Weakness: breakdown below 20-DMA ({extSma20:F1}%) on {relVol:F1}x vol, weak CLV {clv:F2}";
                return (
                    "Phase D — SOW Breakdown",
                    "SELL_POINT",
                    "🔴 SELLING POINT (SOW)",
                    reason,
                    Math.Round(rangeLow, 2));
            }

            // 3. Phase D — LPSY (Last Point of Supply): weak bounce below broken SMA20 / range midpoint on lighter volume or upper-wick rejection
            if (extSma20 < 0.5 && close < rangeMid && (relVol <= 1.05 || clv <= 0.45))
            {
                return (
                    "Phase D — LPSY Weak Bounce",
                    "SELL_POINT",
                    "🔴 SELLING POINT (LPSY)",
                    $"Last Point of Supply: failing below midpoint ₹{rangeMid:F1} & 20-DMA ({extSma20:+0.0;-0.0}%) — exit before markdown",
                    Math.Round(rangeMid, 2));
            }

            // 4. Phase A — Buying Climax Exhaustion: parabolic extension + heavy churn
            if (extSma20 >= 9.0 && maxRecent5RelVol >= 1.8 && clv <= 0.45)
            {
                return (
                    "Phase A — Buying Climax",
                    "REDUCE_WARN",
                    "🟠 DISTRIB — BOOK/TRIM",
                    $"Buying Climax exhaustion (+{extSma20:F1}% above 20-DMA, {maxRecent5RelVol:F1}x climax vol, CLV {clv:F2})",
                    Math.Round(rangeHigh, 2));
            }

            // 5. Phase B — Top Churn / Institutional Offloading inside upper range
            return (
                "Phase B — Top Distribution",
                "REDUCE_WARN",
                "🟠 DISTRIB — TIGHTEN SL",
                $"Supply building near range ceiling ₹{rangeHigh:F1} (watch breakdown below ₹{rangeLow:F1})",
                Math.Round(rangeLow, 2));
        }

        // ==================== WYCKOFF ACCUMULATION SCHEMATIC (BUYING POINTS) ====================
        // 1. Phase C — Spring / Shakeout: briefly undercut 40D support floor in last 5 bars & snapped back above support with strong close/absorption
        if (recent5Low < rangeLow * 0.998m && close > rangeLow && clv >= 0.55)
        {
            return (
                "Phase C — Spring Shakeout",
                "BUY_POINT",
                "🟢 BUYING POINT (SPRING)",
                $"Spring shakeout: undercut 40D floor ₹{rangeLow:F1} (low ₹{recent5Low:F1}) & recovered strongly (CLV {clv:F2}, {relVol:F1}x vol)",
                Math.Round(rangeLow, 2));
        }

        // 2. Phase D — SOS / Pivot Hold above 40D ceiling (never fall through to "BUY > ceiling" when close >= ceiling!)
        if (close >= rangeHigh * 0.995m)
        {
            if (distPctFromHigh <= 2.5 && extSma20 <= 5.2 && (relVol >= 1.15 || maxRecent5RelVol >= 1.35) && clv >= 0.55)
            {
                return (
                    "Phase D — SOS Breakout",
                    "BUY_POINT",
                    "🟢 BUYING POINT (SOS)",
                    $"Sign of Strength breakout right in pivot zone ₹{rangeHigh:F1} ({distPctFromHigh:+0.0;-0.0}%) on {Math.Max(relVol, maxRecent5RelVol):F1}x vol, CLV {clv:F2}",
                    Math.Round(rangeHigh, 2));
            }

            if (distPctFromHigh <= 2.5 && extSma20 <= 4.2 && relVol <= 1.15 && clv >= 0.40)
            {
                return (
                    "Phase D — LPS Pivot Hold",
                    "BUY_POINT",
                    "🟢 BUYING POINT (LPS HOLD)",
                    $"Holding cleanly above broken 40D ceiling ₹{rangeHigh:F1} ({distPctFromHigh:+0.0;-0.0}%) on calm {relVol:F2}x vol — low-risk pivot entry",
                    Math.Round(rangeHigh, 2));
            }

            decimal lpsTop = Math.Round(rangeHigh * 1.02m, 1);
            return (
                "Phase D — SOS Extended (Await LPS)",
                "WATCH_PULLBACK",
                "🟡 SOS EXTENDED — WAIT FOR LPS",
                $"Above 40D ceiling ₹{rangeHigh:F1} ({distPctFromHigh:+0.0;-0.0}%, 20-DMA {extSma20:+0.0;-0.0}%) — avoid chasing; buy LPS pullback near ₹{rangeHigh:F1}–₹{lpsTop:F1}",
                Math.Round(rangeHigh, 2));
        }

        // 3. Phase D — LPS (Last Point of Support Pullback): already broke strictly ABOVE the 40D ceiling (SOS)
        //    in the last 15 bars and is now pulling back gently on lighter volume to hold the broken ceiling / 20-DMA
        double pullbackFrom15High = recent15High > 0m ? (double)((close - recent15High) / recent15High * 100m) : 0.0;
        if (cur.IsStage2Uptrend && recent15High > rangeHigh * 1.005m && close >= rangeHigh * 0.98m && extSma20 >= -1.5 && extSma20 <= 4.5 && pullbackFrom15High <= -0.8 && pullbackFrom15High >= -6.0 && relVol <= 0.98 && clv >= 0.45)
        {
            return (
                "Phase D — LPS Pullback",
                "BUY_POINT",
                "🟢 BUYING POINT (LPS)",
                $"Last Point of Support: calm {pullbackFrom15High:F1}% pullback on lighter {relVol:F2}x vol holding 20-DMA (pivot ₹{rangeHigh:F1})",
                Math.Round(rangeHigh, 2));
        }

        // 4. Phase C — Secondary Test / Quiet Support Dry-Up (right on 20-DMA support on low supply volume with institutional delivery/RS)
        bool hasSupplyDryUp = relVol <= 0.85 || (relVol <= 1.05 && (cur.DeliveryTrend10v40 >= 2.5 || cur.CumDeliverySurge15d >= 1.15));
        if (cur.IsStage2Uptrend && extSma20 >= -2.5 && extSma20 <= 1.5 && close > rangeLow * 1.02m && hasSupplyDryUp && clv >= 0.35)
        {
            return (
                "Phase C — Quiet Support Test",
                "BUY_POINT",
                "🟢 BUYING POINT (TEST)",
                $"Supply dry-up test right at 20-DMA support ({extSma20:+0.0;-0.0}%, {relVol:F2}x calm vol) — early base entry before ₹{rangeHigh:F1} breakout",
                Math.Round(rangeHigh, 2));
        }

        // 5. Phase B — Quiet Base Absorption (still coiling inside trading range; watch for Spring/SOS trigger)
        if (extSma20 >= -6.0 && extSma20 <= 6.0 && close >= rangeLow)
        {
            return (
                "Phase B — Quiet Base",
                "WATCH_BASE",
                "🟡 ACCUMULATING (WATCH)",
                $"Sideways absorption inside ₹{rangeLow:F1}–₹{rangeHigh:F1} base — BUY trigger on SOS breakout > ₹{rangeHigh:F1} or Spring",
                Math.Round(rangeHigh, 2));
        }

        // 5. Phase A — Selling Climax / Early Stopping Action (still early below trend)
        return (
            "Phase A — Base Forming",
            "WATCH_BASE",
            "🔵 EARLY BASE (WAIT)",
            $"Early demand absorbing supply near ₹{rangeLow:F1} — wait for Phase C Spring or Phase D breakout > ₹{rangeHigh:F1}",
            Math.Round(rangeHigh, 2));
    }

    /// <summary>
    /// Exact 95% Wilson score confidence interval around a probability estimate p with sample size n.
    /// </summary>
    public static (int LowPct, int HighPct) ComputeWilsonInterval(double p, int n)
    {
        p = Math.Clamp(p, 0.01, 0.99);
        if (n <= 0) return (Math.Max(1, (int)Math.Round((p - 0.25) * 100)), Math.Min(99, (int)Math.Round((p + 0.25) * 100)));
        const double z = 1.96;
        double z2 = z * z;
        double denom = 1.0 + z2 / n;
        double center = (p + z2 / (2.0 * n)) / denom;
        double half = (z * Math.Sqrt((p * (1.0 - p) + z2 / (4.0 * n)) / n)) / denom;
        int lo = Math.Clamp((int)Math.Round((center - half) * 100.0), 1, 98);
        int hi = Math.Clamp((int)Math.Round((center + half) * 100.0), lo + 1, 99);
        return (lo, hi);
    }

    /// <summary>
    /// 3-state causal Bayesian / HMM forward filter over trailing 45 bars (+20d expanded):
    /// States = { None, Accumulating, Distributing }.
    /// Uncertainty starts wide on Day 0 and narrows monotonically as confirming sessions arrive.
    /// </summary>
    public static (int PNone, int PAccum, int PDist, int UncertaintyWidthPct) ComputeBayesianStatePosterior(
        BarFeature[] features,
        int lastIdx,
        int ageDays,
        bool hasActiveEpisode)
    {
        double pN = 0.76, pA = 0.12, pD = 0.12;
        int start = Math.Max(0, lastIdx - 44);
        int confirmCount = 0;

        for (int i = start; i <= lastIdx; i++)
        {
            var f = features[i];

            // 1. Transition step (sticky Markov states)
            double predN = 0.86 * pN + 0.16 * pA + 0.16 * pD;
            double predA = 0.08 * pN + 0.80 * pA + 0.04 * pD;
            double predD = 0.06 * pN + 0.04 * pA + 0.80 * pD;

            // 2. Observation log-likelihoods strictly from PRE-ANNOUNCEMENT microstructure + NSE delivery (zero post-announcement boosts)
            double churnPenalty = Math.Max(0.0, f.ChurnRatio - 1.5) * 0.45;
            double delivQtyBonus = f.DeliveryQtySurgeRatio.HasValue && f.DeliveryQtySurgeRatio.Value >= 1.40
                ? Math.Min(0.75, Math.Log(f.DeliveryQtySurgeRatio.Value) * 0.65)
                : 0.0;
            double accumEvidence =
                0.35 * Math.Clamp(f.EffectiveInstVolZScore, -1.5, 2.5) +
                0.30 * Math.Clamp(-f.AmihudImpactZScore, -1.5, 2.0) +
                0.70 * Math.Clamp(f.Cmf20 * 3.0, -1.2, 1.5) +
                0.65 * (f.Clv - 0.50) +
                0.20 * Math.Clamp(f.DownDayRsPct / 1.5, -1.0, 1.5) +
                (f.DeliveryPctZScore.HasValue ? 0.45 * Math.Clamp(f.DeliveryPctZScore.Value, -2.5, 2.5) : 0.0) +
                delivQtyBonus -
                churnPenalty;

            double distEvidence =
                0.35 * Math.Clamp(f.RelVolZScore, -1.5, 2.5) * (f.Clv < 0.42 ? 1.2 : -0.3) +
                0.80 * (0.45 - f.Clv) +
                0.65 * Math.Clamp(-f.Cmf20 * 3.0, -1.0, 1.5) +
                0.30 * (f.DistBarScore >= 56 ? 1.4 : -0.3);

            double likN = Math.Exp(-0.18 * (Math.Abs(accumEvidence) + Math.Abs(distEvidence)));
            double likA = Math.Exp(Math.Clamp(accumEvidence * 0.65 - Math.Max(0, distEvidence) * 0.45, -2.8, 2.8));
            double likD = Math.Exp(Math.Clamp(distEvidence * 0.65 - Math.Max(0, accumEvidence) * 0.45, -2.8, 2.8));

            double unN = predN * likN;
            double unA = predA * likA;
            double unD = predD * likD;
            double sum = unN + unA + unD + 1e-12;
            pN = unN / sum;
            pA = unA / sum;
            pD = unD / sum;

            if (i >= lastIdx - 5 && accumEvidence >= 0.55) confirmCount++;
        }

        int iN = Math.Clamp((int)Math.Round(pN * 100.0), 1, 98);
        int iA = Math.Clamp((int)Math.Round(pA * 100.0), 1, 98);
        int iD = Math.Clamp(100 - iN - iA, 1, 98);
        if (iN + iA + iD != 100) iN = Math.Max(1, 100 - iA - iD);

        // Day-0 uncertainty starts wide (~30-34%) and narrows with consecutive confirming days
        int effAge = hasActiveEpisode ? ageDays : 0;
        int uncertainty = Math.Clamp((int)Math.Round(34.0 / Math.Sqrt(1.0 + effAge * 0.65 + confirmCount * 0.55)), 9, 34);
        return (iN, iA, iD, uncertainty);
    }

    /// <summary>
    /// Computes strictly causal per-bar microstructure & footprint features for the entire price series.
    /// Shared by both live per-stock analysis and the 4-Model Smart Money GA.
    /// </summary>
    public static BarFeature[] ComputeCausalFeatures(
        List<StockQuote> quotes,
        List<StockQuote>? benchmarkNiftyQuotes,
        SmartMoneyGaGenome g,
        out bool hasBenchmark,
        IReadOnlyList<DeliveryBarRecord>? deliverySeries = null,
        IReadOnlyList<InstitutionalDealRecord>? deals = null,
        IReadOnlyList<ShareholdingQuarterRecord>? shareholdingHistory = null,
        IReadOnlyDictionary<DateTime, double>? sectorRs60ByDate = null)
    {
        int n = quotes.Count;
        var features = new BarFeature[n];
        int shpCursor = -1; // Causal pointer into shareholdingHistory sorted by PublicationDate
        List<ShareholdingQuarterRecord>? shpByPub = null;
        if (shareholdingHistory != null && shareholdingHistory.Count > 0)
            shpByPub = shareholdingHistory.OrderBy(r => r.PublicationDate).ToList();

        // Index external NSE Delivery bars strictly by TradeDate (PublicationDate <= barDate)
        Dictionary<DateTime, DeliveryBarRecord>? deliveryByDate = null;
        if (deliverySeries != null && deliverySeries.Count > 0)
        {
            deliveryByDate = new Dictionary<DateTime, DeliveryBarRecord>(deliverySeries.Count);
            foreach (var d in deliverySeries)
                deliveryByDate[d.TradeDate.Date] = d;
        }

        // Build causal aligned Nifty close & causal Nifty EMA50 regime array (latest benchmark date <= quote date)
        double[]? benchClose = null;
        double[]? benchRegimePct = null;
        hasBenchmark = false;
        if (benchmarkNiftyQuotes != null && benchmarkNiftyQuotes.Count >= 30)
        {
            int bCount = benchmarkNiftyQuotes.Count;
            var bEma50 = new double[bCount];
            double bk50 = 2.0 / 51.0;
            bEma50[0] = (double)benchmarkNiftyQuotes[0].Close;
            for (int k = 1; k < bCount; k++)
                bEma50[k] = ((double)benchmarkNiftyQuotes[k].Close - bEma50[k - 1]) * bk50 + bEma50[k - 1];

            benchClose = new double[n];
            benchRegimePct = new double[n];
            int bIdx = 0;
            int matched = 0;
            for (int i = 0; i < n; i++)
            {
                var qDate = quotes[i].Date.Date;
                while (bIdx + 1 < bCount && benchmarkNiftyQuotes[bIdx + 1].Date.Date <= qDate)
                    bIdx++;
                if (benchmarkNiftyQuotes[bIdx].Date.Date <= qDate)
                {
                    double bc = (double)benchmarkNiftyQuotes[bIdx].Close;
                    benchClose[i] = bc;
                    benchRegimePct[i] = bEma50[bIdx] > 0 ? Math.Clamp((bc - bEma50[bIdx]) / bEma50[bIdx] * 100.0, -15.0, 15.0) : 0.0;
                    matched++;
                }
                else
                {
                    benchClose[i] = 0.0;
                    benchRegimePct[i] = 0.0;
                }
            }
            hasBenchmark = matched >= Math.Min(30, n / 2);
        }

        double[] obv = new double[n];
        double[] closes = new double[n];
        double[] highs = new double[n];
        long[] vols = new long[n];
        double[] clvs = new double[n];
        double[] rets = new double[n];
        double[] relVols = new double[n];
        double[] effInstVols = new double[n];
        double[] amihudRaw = new double[n];
        double[] mfvArr = new double[n];
        double[] turnoverCrArr = new double[n];
        double[] delivPctHist = new double[n];
        double[] delivQtyHist = new double[n];
        double[] avgTicketHist = new double[n];
        double[] trueRangeHist = new double[n];
        double[] amihudZHist = new double[n];
        double[] accumBarHist = new double[n];
        bool[] hasDelivHist = new bool[n];
        bool[] hasTicketHist = new bool[n];

        double ema20 = (double)quotes[0].Close;
        double ema50 = (double)quotes[0].Close;
        double k20 = 2.0 / 21.0;
        double k50 = 2.0 / 51.0;

        int obvLb = Math.Clamp(g.ObvLookback, 10, 35);
        int rsLb = Math.Clamp(g.RsLookback, 10, 40);
        int udLb = Math.Max(30, g.AccumWindow);
        double distScale = g.DistributionSensitivity / 0.65; // 1.0 at default 0.65

        for (int i = 0; i < n; i++)
        {
            var q = quotes[i];
            double open = (double)q.Open;
            double high = (double)q.High;
            double low = (double)q.Low;
            double close = (double)q.Close;
            long vol = Math.Max(0L, q.Volume);

            closes[i] = close;
            highs[i] = high;
            vols[i] = vol;

            double range = high - low;
            double clv = range > 1e-9 ? Math.Clamp((close - low) / range, 0.0, 1.0) : 0.5;
            double lowerWick = range > 1e-9 ? Math.Clamp((Math.Min(open, close) - low) / range, 0.0, 1.0) : 0.0;
            double upperWick = range > 1e-9 ? Math.Clamp((high - Math.Max(open, close)) / range, 0.0, 1.0) : 0.0;
            double dailyRetPct = i > 0 && closes[i - 1] > 1e-9
                ? (close - closes[i - 1]) / closes[i - 1] * 100.0
                : 0.0;

            clvs[i] = clv;
            rets[i] = dailyRetPct;

            ema20 = i == 0 ? close : (close - ema20) * k20 + ema20;
            ema50 = i == 0 ? close : (close - ema50) * k50 + ema50;

            if (i == 0)
                obv[i] = 0.0;
            else if (close > closes[i - 1])
                obv[i] = obv[i - 1] + vol;
            else if (close < closes[i - 1])
                obv[i] = obv[i - 1] - vol;
            else
                obv[i] = obv[i - 1];

            // Trailing 40 prior bars avg volume (+20d expanded baseline so multi-week stealth buying doesn't dilute itself)
            double avgVol20 = vol;
            if (i > 0)
            {
                int vStart = Math.Max(0, i - 40);
                double sumV = 0;
                for (int j = vStart; j < i; j++) sumV += vols[j];
                avgVol20 = sumV / (i - vStart);
            }
            double relVol = avgVol20 > 1.0 ? Math.Clamp(vol / avgVol20, 0.0, 10.0) : 1.0;

            // Prior 20-bar high (excluding today for causal breakout check) + causal trailing 250-bar high (52W leadership)
            double high20Prior = high;
            double high250 = high;
            if (i > 0)
            {
                int hStart = Math.Max(0, i - 20);
                double mx = 0;
                for (int j = hStart; j < i; j++)
                    if (highs[j] > mx) mx = highs[j];
                high20Prior = mx > 0 ? mx : high;

                int h250Start = Math.Max(0, i - 250);
                double mx250 = high;
                for (int j = h250Start; j < i; j++)
                    if (highs[j] > mx250) mx250 = highs[j];
                high250 = mx250;
            }
            double distFrom250dHighPct = high250 > 0 ? Math.Clamp((high250 - close) / high250 * 100.0, 0.0, 85.0) : 0.0;
            double niftyRegimePct = (hasBenchmark && benchRegimePct != null) ? benchRegimePct[i] : 0.0;

            // Normalized OBV slope over ObvLookback
            double obvSlope = 0.0;
            if (i >= obvLb && avgVol20 > 1.0)
                obvSlope = Math.Clamp((obv[i] - obv[i - obvLb]) / (avgVol20 * obvLb), -4.0, 4.0);

            // Up/Down Volume Ratio over udLb sessions
            double upVol = 0.0, dnVol = 0.0;
            int udStart = Math.Max(1, i - udLb + 1);
            for (int j = udStart; j <= i; j++)
            {
                if (closes[j] > closes[j - 1] || (rets[j] >= -0.35 && clvs[j] >= 0.65))
                    upVol += vols[j];
                else if (closes[j] < closes[j - 1])
                    dnVol += vols[j];
            }
            double udDenom = Math.Max(dnVol, avgVol20 * 0.35 + 1.0);
            double upDownVolRatio = Math.Clamp(upVol / udDenom, 0.10, 5.0);

            // Relative Strength vs Nifty over RsLookback
            double rsVsNifty = 0.0;
            if (hasBenchmark && benchClose != null && i >= rsLb && closes[i - rsLb] > 0 && benchClose[i] > 0 && benchClose[i - rsLb] > 0)
            {
                double stockRet = (close - closes[i - rsLb]) / closes[i - rsLb] * 100.0;
                double niftyRet = (benchClose[i] - benchClose[i - rsLb]) / benchClose[i - rsLb] * 100.0;
                rsVsNifty = Math.Clamp(stockRet - niftyRet, -40.0, 40.0);
            }

            // Section 3B: Price Impact vs Volume (Absorption Score 0..100)
            // High volume + contained price change (-1.2%..+2.8%) + strong CLV or lower-wick recovery
            double absorption = 0.0;
            if (relVol >= 1.15 && dailyRetPct >= -1.5 && dailyRetPct <= 3.0)
            {
                double volPart = Math.Clamp((relVol - 1.0) / Math.Max(0.4, g.RelVolThreshold - 0.85), 0.0, 1.3) * 36.0;
                double tightness = 1.0 - Math.Clamp(Math.Abs(dailyRetPct - 0.6) / 3.2, 0.0, 1.0);
                double tightPart = tightness * 26.0;
                double clvPart = Math.Clamp((clv - 0.40) / 0.55, 0.0, 1.0) * 26.0;
                double wickPart = Math.Clamp(lowerWick / 0.45, 0.0, 1.0) * 18.0;
                absorption = Math.Clamp(volPart + tightPart + clvPart + wickPart, 0.0, 100.0);
            }
            else if (lowerWick >= 0.35 && clv >= 0.55 && relVol >= 1.0)
            {
                absorption = Math.Clamp(35.0 + lowerWick * 45.0 + (clv - 0.5) * 30.0, 0.0, 80.0);
            }

            // Causal Bar Accumulation Score (0..100)
            double volComp = Math.Clamp((relVol - 0.80) / Math.Max(0.35, g.RelVolThreshold - 0.80), 0.0, 1.35) * 22.0;
            double clvComp = Math.Clamp((clv - 0.35) / Math.Max(0.20, g.MinClvThreshold - 0.35), 0.0, 1.25) * 20.0;
            double absComp = (absorption / 100.0) * 16.0;
            double udComp = Math.Clamp((upDownVolRatio - 0.85) / Math.Max(0.25, g.MinUpDownVolRatio - 0.85), 0.0, 1.25) * 18.0;
            double obvComp = Math.Clamp((obvSlope + 0.15) / 0.65, 0.0, 1.20) * 12.0;
            double rsComp = hasBenchmark
                ? Math.Clamp((rsVsNifty + 1.5) / 6.0, 0.0, 1.20) * 12.0
                : Math.Clamp((clv - 0.45) * 14.0 + (upDownVolRatio - 1.0) * 8.0, 0.0, 12.0);
            double trendBonus = close >= ema20 * 0.99 ? 4.0 : 0.0;
            double accumScore = Math.Clamp(volComp + clvComp + absComp + udComp + obvComp + rsComp + trendBonus, 0.0, 100.0);

            // Penalty if heavy-volume down close
            if (dailyRetPct <= -1.8 && clv < 0.35)
                accumScore *= 0.45;

            // Causal Bar Distribution Score (0..100) — emphasizes EARLY distribution near highs before markdown
            double distRaw = 0.0;
            bool nearRecentHigh = close >= high20Prior * 0.90 || high >= high20Prior * 0.95;
            bool alreadyOversoldCrash = ema20 > 0 && close < ema20 * 0.91;

            if (relVol >= 1.20 && clv <= 0.40)
            {
                double churn = Math.Clamp((relVol - 1.0) * 28.0, 0.0, 42.0) + (0.44 - clv) * 48.0;
                distRaw += nearRecentHigh ? churn * 1.15 : (alreadyOversoldCrash ? churn * 0.65 : churn);
            }
            if (upperWick >= 0.35 && nearRecentHigh && relVol >= 1.10)
                distRaw += upperWick * 42.0;
            if (upDownVolRatio < 0.92)
                distRaw += Math.Clamp((0.92 - upDownVolRatio) * 32.0, 0.0, 22.0);
            if (obvSlope < -0.10)
                distRaw += Math.Clamp((-obvSlope - 0.10) * 26.0, 0.0, 20.0);
            if (close < ema20 && close >= ema20 * 0.94 && dailyRetPct <= -1.2 && relVol >= 1.25)
                distRaw += 20.0;
            if (hasBenchmark && rsVsNifty <= -2.5)
                distRaw += Math.Clamp((-rsVsNifty - 2.5) * 2.5, 0.0, 12.0);

            double distScore = Math.Clamp(distRaw * distScale, 0.0, 100.0);

            // Per-stock causal z-scores (60-day rolling window) + Amihud impact + CMF(20) + Down-day RS + NSE Delivery/Deals
            relVols[i] = relVol;
            double turnoverCr = (close * vol) / 1e7; // Rs Crores
            turnoverCrArr[i] = turnoverCr;
            amihudRaw[i] = Math.Log(1.0 + Math.Abs(dailyRetPct) / Math.Max(0.25, turnoverCr));
            double mfm = range > 1e-9 ? ((close - low) - (high - close)) / range : 0.0;
            mfvArr[i] = mfm * vol;

            double relVolZ = ComputeCausalZScore(relVols, i, 80, relVol);
            double amihudZ = ComputeCausalZScore(amihudRaw, i, 80, amihudRaw[i]);

            // Chaikin Money Flow (40-bar, +20d expanded)
            double sumMfv = 0.0, sumVol20 = 0.0;
            int cmfStart = Math.Max(0, i - 39);
            for (int j = cmfStart; j <= i; j++)
            {
                sumMfv += mfvArr[j];
                sumVol20 += vols[j];
            }
            double cmf20 = sumVol20 > 1.0 ? Math.Clamp(sumMfv / sumVol20, -1.0, 1.0) : 0.0;

            // Median 20-day daily turnover (Rs Cr) for liquidity bucketing
            double medianTurnCr = turnoverCr;
            if (i >= 5)
            {
                int tStart = Math.Max(0, i - 19);
                int tLen = i - tStart + 1;
                var slice = new double[tLen];
                Array.Copy(turnoverCrArr, tStart, slice, 0, tLen);
                Array.Sort(slice);
                medianTurnCr = slice[tLen / 2];
            }

            // Down-day Relative Strength: stock excess return on sessions in last 30 bars (+20d expanded) where Nifty fell <= -0.3%
            double downDayRs = 0.0;
            if (hasBenchmark && benchClose != null && i >= 2)
            {
                double sumDownEx = 0.0;
                int downDays = 0;
                int dStart = Math.Max(1, i - 29);
                for (int j = dStart; j <= i; j++)
                {
                    if (benchClose[j] > 0 && benchClose[j - 1] > 0)
                    {
                        double nRet = (benchClose[j] - benchClose[j - 1]) / benchClose[j - 1] * 100.0;
                        if (nRet <= -0.30)
                        {
                            sumDownEx += (rets[j] - nRet);
                            downDays++;
                        }
                    }
                }
                if (downDays > 0) downDayRs = Math.Clamp(sumDownEx / downDays, -10.0, 10.0);
            }

            // External NSE Bhavcopy Delivery % (60D causal baseline) & Delivery Qty (20D causal baseline)
            // + Delivery-Weighted Volume (EffectiveInstVol) & Intraday-to-Delivery Divergence (ChurnRatio)
            double? delivPct = null;
            double? delivPctZ = null;
            double? delivQtySurge = null;
            double effectiveInstVol = relVol;
            double churnRatio = 0.0;
            if (deliveryByDate != null && deliveryByDate.TryGetValue(q.Date.Date, out var dRec) && dRec.PublicationDate <= q.Date.Date)
            {
                delivPct = (double)dRec.DeliveryPct;
                delivPctHist[i] = delivPct.Value;
                delivQtyHist[i] = dRec.DeliveryQty;
                hasDelivHist[i] = true;

                // Causal 80-day delivery % baseline strictly before bar i (+20d expanded)
                double sumDp60 = 0.0, sumDpSq60 = 0.0;
                int dCnt60 = 0;
                for (int j = Math.Max(0, i - 80); j < i; j++)
                {
                    if (hasDelivHist[j])
                    {
                        sumDp60 += delivPctHist[j];
                        sumDpSq60 += delivPctHist[j] * delivPctHist[j];
                        dCnt60++;
                    }
                }

                // Causal 40-day delivery quantity baseline strictly before bar i (+20d expanded)
                double sumDq20 = 0.0;
                int dCnt20 = 0;
                for (int j = Math.Max(0, i - 40); j < i; j++)
                {
                    if (hasDelivHist[j])
                    {
                        sumDq20 += delivQtyHist[j];
                        dCnt20++;
                    }
                }

                if (dCnt60 >= 5)
                {
                    double meanDp60 = sumDp60 / dCnt60;
                    double varDp60 = Math.Max(4.0, (sumDpSq60 / dCnt60) - meanDp60 * meanDp60);
                    delivPctZ = Math.Clamp((delivPct.Value - meanDp60) / Math.Sqrt(varDp60), -4.5, 4.5);

                    // EffectiveInstVol = RelVol * (Deliv% / SMA60(Deliv%))
                    if (meanDp60 > 1.0)
                        effectiveInstVol = Math.Clamp(relVol * (delivPct.Value / meanDp60), 0.0, 12.0);

                    // ChurnRatio = z(RelVol) - z(Deliv%): > +2.0 directly isolates speculative HFT/intraday churn
                    churnRatio = Math.Clamp(relVolZ - delivPctZ.Value, -6.0, 8.0);
                }

                if (dCnt20 >= 5)
                {
                    double avgDq20 = sumDq20 / dCnt20;
                    if (avgDq20 > 0) delivQtySurge = Math.Clamp(dRec.DeliveryQty / avgDq20, 0.0, 12.0);
                }

                if (delivPctZ.HasValue)
                {
                    // Incorporate real NSE delivery confirmation — AND suppress intraday/HFT churn spikes!
                    if (delivPctZ.Value >= 0.5 && (delivQtySurge ?? 0) >= 1.50 && clv >= 0.50)
                        accumScore = Math.Min(100.0, accumScore + Math.Min(12.0, delivPctZ.Value * 3.5 + 3.0));
                    else if (delivPctZ.Value < -1.0 && relVol >= 1.50)
                        accumScore *= 0.35; // Suppress HFT/speculative churn days from triggering fake Day-0 accumulation!
                    else if (delivPctZ.Value >= 1.0 && clv <= 0.35 && dailyRetPct <= -1.0)
                        distScore = Math.Min(100.0, distScore + 8.0);
                }
            }

            effInstVols[i] = effectiveInstVol;
            double effInstVolZ = ComputeCausalZScore(effInstVols, i, 80, effectiveInstVol);

            // Deep Multi-Week Sequence & Bhavcopy Order Ticket-Size Features (strictly causal <= bar i)
            double tr = i > 0
                ? Math.Max(high - low, Math.Max(Math.Abs(high - closes[i - 1]), Math.Abs(low - closes[i - 1])))
                : (high - low);
            trueRangeHist[i] = tr;
            amihudZHist[i] = amihudZ;
            accumBarHist[i] = accumScore;

            double rangeCompression = 1.0;
            if (i >= 20)
            {
                double atr5 = 0.0, atr20 = 0.0;
                for (int j = i - 4; j <= i; j++) atr5 += trueRangeHist[j];
                for (int j = i - 19; j <= i; j++) atr20 += trueRangeHist[j];
                atr5 /= 5.0;
                atr20 /= 20.0;
                if (atr20 > 1e-9) rangeCompression = Math.Clamp(atr5 / atr20, 0.25, 2.5);
            }

            // 40D Chaikin Money Flow (alongside 20D/40D cmf20)
            double sumMfv40 = 0.0, sumVol40 = 0.0;
            for (int j = Math.Max(0, i - 39); j <= i; j++) { sumMfv40 += mfvArr[j]; sumVol40 += vols[j]; }
            double cmf40 = sumVol40 > 1.0 ? Math.Clamp(sumMfv40 / sumVol40, -1.0, 1.0) : 0.0;

            // 5D average CLV & 10D mean Amihud absorption & 15D accumulation session count
            double clv5Sum = 0.0; int clv5Cnt = 0;
            for (int j = Math.Max(0, i - 4); j <= i; j++) { clv5Sum += clvs[j]; clv5Cnt++; }
            double clvMean5d = clv5Cnt > 0 ? clv5Sum / clv5Cnt : clv;

            double amihud10Sum = 0.0; int amihud10Cnt = 0;
            for (int j = Math.Max(0, i - 9); j <= i; j++) { amihud10Sum += -amihudZHist[j]; amihud10Cnt++; }
            double amihudAbs10d = amihud10Cnt > 0 ? Math.Clamp(amihud10Sum / amihud10Cnt, -3.5, 3.5) : 0.0;

            int accum15Cnt = 0;
            for (int j = Math.Max(0, i - 14); j <= i; j++)
            {
                if (accumBarHist[j] >= 54.0 && clvs[j] >= 0.55) accum15Cnt++;
            }

            // Down-Day Win Rate over last 20 sessions + RS acceleration (5D vs 20D)
            double downDayWinRate20 = 0.5;
            double rsSlope5v20 = 0.0;
            if (hasBenchmark && benchClose != null && i >= 20)
            {
                int ddTot = 0, ddWins = 0;
                for (int j = i - 19; j <= i; j++)
                {
                    if (benchClose[j] > 0 && benchClose[j - 1] > 0)
                    {
                        double nRet = (benchClose[j] - benchClose[j - 1]) / benchClose[j - 1] * 100.0;
                        if (nRet <= -0.30)
                        {
                            ddTot++;
                            if (rets[j] > nRet + 0.15) ddWins++;
                        }
                    }
                }
                if (ddTot >= 2) downDayWinRate20 = (double)ddWins / ddTot;

                if (closes[i - 5] > 0 && benchClose[i - 5] > 0 && closes[i - 20] > 0 && benchClose[i - 20] > 0)
                {
                    double rs5 = ((close - closes[i - 5]) / closes[i - 5] - (benchClose[i] - benchClose[i - 5]) / benchClose[i - 5]) * 100.0;
                    double rs20 = ((close - closes[i - 20]) / closes[i - 20] - (benchClose[i] - benchClose[i - 20]) / benchClose[i - 20]) * 100.0;
                    rsSlope5v20 = Math.Clamp(rs5 - rs20 * 0.25, -15.0, 15.0);
                }
            }

            // Prior 60D Drawdown from trailing 60D high (distinguishes fresh quiet base vs vertical chase)
            double hi60 = high;
            for (int j = Math.Max(0, i - 60); j < i; j++) if (highs[j] > hi60) hi60 = highs[j];
            double priorDd60 = hi60 > 0 ? Math.Clamp((hi60 - close) / hi60 * 100.0, 0.0, 60.0) : 0.0;

            // Bhavcopy Avg Ticket Size (Turnover / NumTrades) + Multi-Week Delivery Trends & Cumulative Delivery Surges
            double? avgTicketZ = null;
            double avgTicketTrend10v40 = 1.0;
            double delivTrend5v40 = 0.0;
            double delivTrend10v40 = 0.0;
            double cumDeliv5d = 1.0;
            double cumDeliv15d = 1.0;
            double delivPriceDiv15d = 0.0;

            if (deliveryByDate != null && deliveryByDate.TryGetValue(q.Date.Date, out var dRec2) && dRec2.PublicationDate <= q.Date.Date)
            {
                if (dRec2.NumTrades > 0 && dRec2.TurnoverLakhs > 0m)
                {
                    double ticketInr = ((double)dRec2.TurnoverLakhs * 100_000.0) / dRec2.NumTrades;
                    avgTicketHist[i] = Math.Log(1.0 + ticketInr);
                    hasTicketHist[i] = true;

                    double sumT = 0.0, sumTSq = 0.0; int cntT = 0;
                    double sumT10 = 0.0; int cntT10 = 0;
                    double sumT40 = 0.0; int cntT40 = 0;
                    for (int j = Math.Max(0, i - 80); j < i; j++)
                    {
                        if (!hasTicketHist[j]) continue;
                        sumT += avgTicketHist[j]; sumTSq += avgTicketHist[j] * avgTicketHist[j]; cntT++;
                        if (j >= i - 40) { sumT40 += avgTicketHist[j]; cntT40++; }
                    }
                    for (int j = Math.Max(0, i - 9); j <= i; j++)
                    {
                        if (hasTicketHist[j]) { sumT10 += avgTicketHist[j]; cntT10++; }
                    }
                    if (cntT >= 8)
                    {
                        double meanT = sumT / cntT;
                        double varT = Math.Max(1e-4, (sumTSq / cntT) - meanT * meanT);
                        avgTicketZ = Math.Clamp((avgTicketHist[i] - meanT) / Math.Sqrt(varT), -4.0, 4.0);
                    }
                    if (cntT10 >= 3 && cntT40 >= 8)
                        avgTicketTrend10v40 = Math.Clamp(Math.Exp((sumT10 / cntT10) - (sumT40 / cntT40)), 0.4, 3.0);
                }

                // Multi-week Delivery % drifts (5v40, 10v40) and Cumulative Delivery Qty Surges (5D, 15D)
                double baseDpSum = 0.0, baseDqSum = 0.0; int baseCnt = 0;
                for (int j = Math.Max(0, i - 55); j < Math.Max(0, i - 14); j++)
                {
                    if (hasDelivHist[j]) { baseDpSum += delivPctHist[j]; baseDqSum += delivQtyHist[j]; baseCnt++; }
                }
                if (baseCnt < 6)
                {
                    baseDpSum = 0.0; baseDqSum = 0.0; baseCnt = 0;
                    for (int j = Math.Max(0, i - 40); j < i; j++)
                    {
                        if (hasDelivHist[j]) { baseDpSum += delivPctHist[j]; baseDqSum += delivQtyHist[j]; baseCnt++; }
                    }
                }
                if (baseCnt >= 5)
                {
                    double baseDp = baseDpSum / baseCnt;
                    double baseDq = baseDqSum / baseCnt;
                    double d5Sum = 0.0, q5Sum = 0.0; int c5 = 0;
                    double d10Sum = 0.0; int c10 = 0;
                    double q15Sum = 0.0; int c15 = 0;
                    for (int j = Math.Max(0, i - 14); j <= i; j++)
                    {
                        if (!hasDelivHist[j]) continue;
                        q15Sum += delivQtyHist[j]; c15++;
                        if (j >= i - 9) { d10Sum += delivPctHist[j]; c10++; }
                        if (j >= i - 4) { d5Sum += delivPctHist[j]; q5Sum += delivQtyHist[j]; c5++; }
                    }
                    if (c5 >= 2)
                    {
                        delivTrend5v40 = Math.Clamp((d5Sum / c5) - baseDp, -35.0, 35.0);
                        if (baseDq > 0) cumDeliv5d = Math.Clamp((q5Sum / c5) / baseDq, 0.2, 8.0);
                    }
                    if (c10 >= 4) delivTrend10v40 = Math.Clamp((d10Sum / c10) - baseDp, -35.0, 35.0);
                    if (c15 >= 5 && baseDq > 0)
                    {
                        cumDeliv15d = Math.Clamp((q15Sum / c15) / baseDq, 0.2, 8.0);
                        double ret15 = (i >= 15 && closes[i - 15] > 0) ? Math.Abs((close - closes[i - 15]) / closes[i - 15] * 100.0) : 5.0;
                        // Stealth Divergence: strong 15D cumulative delivery surge while 15D price move stayed tight/contained!
                        double tightness15 = 1.0 - Math.Clamp(ret15 / 12.0, 0.0, 1.0);
                        delivPriceDiv15d = Math.Clamp((cumDeliv15d - 1.0) * (0.5 + tightness15), -2.0, 6.0);
                    }
                }
            }

            // Read-only UI context: recent published NSE Bulk/Block Deals (strictly <= q.Date).
            // PURE PRE-ANNOUNCEMENT MODE: Never adds points to accumScore or distScore (only future deals are training labels).
            bool hasBulkBlockBuy = false;
            bool hasBulkBlockSell = false;
            if (deals != null && deals.Count > 0)
            {
                DateTime qDt = q.Date.Date;
                DateTime winStart = qDt.AddDays(-7);
                foreach (var deal in deals)
                {
                    if (deal.PublicationDate.Date >= winStart && deal.PublicationDate.Date <= qDt)
                    {
                        if (deal.Side == "BUY" && (deal.IsLongHorizonInstitution || deal.DealType == "BLOCK"))
                            hasBulkBlockBuy = true;
                        else if (deal.Side == "SELL" && (deal.IsLongHorizonInstitution || deal.DealType == "BLOCK"))
                            hasBulkBlockSell = true;
                    }
                }
            }

            // Causal prior published quarterly FII+DII & Promoter QoQ deltas (strictly PublicationDate <= q.Date)
            double priorInstQoQ = 0.0;
            bool hasPriorShp = false;
            double? priorPromQoQ = null;
            if (shpByPub != null)
            {
                DateTime qDt = q.Date.Date;
                while (shpCursor + 1 < shpByPub.Count && shpByPub[shpCursor + 1].PublicationDate.Date <= qDt)
                    shpCursor++;
                if (shpCursor >= 0)
                {
                    if (shpByPub[shpCursor].InstQoQDeltaPct.HasValue)
                    {
                        priorInstQoQ = Math.Clamp((double)shpByPub[shpCursor].InstQoQDeltaPct!.Value, -10.0, 10.0);
                        hasPriorShp = true;
                    }
                    if (shpByPub[shpCursor].PromoterQoQDeltaPct.HasValue)
                        priorPromQoQ = Math.Clamp((double)shpByPub[shpCursor].PromoterQoQDeltaPct!.Value, -15.0, 15.0);
                }
            }

            // Quiet Pre-Breakout Structural Context: Stage-2 trend, extension from SMA20, 60D RS vs Nifty, and causal Sector 60D RS
            double sma20 = close, sma50 = close, sma200 = close;
            {
                int s20 = Math.Max(0, i - 19);
                double sum20 = 0.0;
                for (int j = s20; j <= i; j++) sum20 += closes[j];
                sma20 = sum20 / (i - s20 + 1);

                int s50 = Math.Max(0, i - 49);
                double sum50 = 0.0;
                for (int j = s50; j <= i; j++) sum50 += closes[j];
                sma50 = sum50 / (i - s50 + 1);

                int s200 = Math.Max(0, i - 199);
                double sum200 = 0.0;
                for (int j = s200; j <= i; j++) sum200 += closes[j];
                sma200 = sum200 / (i - s200 + 1);
            }
            bool isStage2 = i >= 50 && close > sma200 && sma50 > sma200;
            double extSma20Pct = sma20 > 1e-9 ? Math.Clamp((close - sma20) / sma20 * 100.0, -30.0, 40.0) : 0.0;

            double rs60d = rsVsNifty;
            if (hasBenchmark && benchClose != null && i >= 60 && closes[i - 60] > 0 && benchClose[i] > 0 && benchClose[i - 60] > 0)
            {
                double st60 = (close - closes[i - 60]) / closes[i - 60] * 100.0;
                double nf60 = (benchClose[i] - benchClose[i - 60]) / benchClose[i - 60] * 100.0;
                rs60d = Math.Clamp(st60 - nf60, -50.0, 60.0);
            }

            double secRs60 = 0.0;
            if (sectorRs60ByDate != null && sectorRs60ByDate.TryGetValue(q.Date.Date, out var sr60))
                secRs60 = Math.Clamp(sr60, -40.0, 40.0);

            features[i] = new BarFeature(
                q.Date, open, high, low, close, vol, avgVol20, relVol, clv, lowerWick, upperWick,
                dailyRetPct, ema20, ema50, high20Prior, distFrom250dHighPct, niftyRegimePct,
                obvSlope, upDownVolRatio, rsVsNifty, absorption, accumScore, distScore,
                relVolZ, amihudZ, cmf20, downDayRs, delivPct, delivPctZ, delivQtySurge,
                hasBulkBlockBuy, hasBulkBlockSell, medianTurnCr, priorInstQoQ,
                effectiveInstVol, effInstVolZ, churnRatio,
                avgTicketZ, avgTicketTrend10v40, delivTrend5v40, delivTrend10v40,
                cumDeliv5d, cumDeliv15d, delivPriceDiv15d, rangeCompression,
                amihudAbs10d, cmf40, clvMean5d, accum15Cnt, downDayWinRate20,
                rsSlope5v20, priorDd60,
                isStage2, extSma20Pct, rs60d, secRs60, hasPriorShp, priorPromQoQ);
        }

        return features;
    }

    private static double ComputeCausalZScore(double[] history, int idx, int lookback, double currentVal)
    {
        if (idx < 8) return 0.0;
        int start = Math.Max(0, idx - lookback);
        int cnt = idx - start; // strictly prior bars
        double sum = 0.0, sumSq = 0.0;
        for (int j = start; j < idx; j++)
        {
            double v = history[j];
            sum += v;
            sumSq += v * v;
        }
        double mean = sum / cnt;
        double variance = Math.Max(1e-6, (sumSq / cnt) - mean * mean);
        return Math.Clamp((currentVal - mean) / Math.Sqrt(variance), -4.0, 4.0);
    }

    /// <summary>
    /// Walks strictly causally through bar features to detect high-conviction accumulation episodes
    /// (Day 0 -> End), enforcing selective institutional footprints and structural end criteria.
    /// </summary>
    public static List<HistoricalEpisode> DetectCausalEpisodes(
        BarFeature[] features,
        SmartMoneyGaGenome g,
        out int activeDay0Idx,
        out int activeWeakStreak,
        out int activeStrongCount)
    {
        var episodes = new List<HistoricalEpisode>();
        activeDay0Idx = -1;
        activeWeakStreak = 0;
        activeStrongCount = 0;

        int n = features.Length;
        if (n < 30) return episodes;

        bool inEpisode = false;
        int day0Idx = -1;
        int triggerIdx = -1;
        double day0Low = 0;
        int weakStreak = 0;
        int daysSinceStrong = 0;
        int strongCount = 0;
        int win = Math.Clamp(g.AccumWindow, 10, 30);

        for (int i = 22; i < n; i++)
        {
            var f = features[i];

            if (!inEpisode)
            {
                // Constructive institutional base & leadership filter (avoid Stage-4 laggards down >25% from 52W high)
                if (f.Ema20 > 0 && f.Close < f.Ema20 * 0.975) continue;
                if (f.Ema50 > 0 && f.Close < f.Ema50 * 0.96) continue;
                if (f.DistFrom250dHighPct > 25.0) continue;

                int wStart = Math.Max(20, i - win + 1);
                int goodInWin = 0;
                for (int j = wStart; j <= i; j++)
                {
                    if (features[j].Clv >= g.MinClvThreshold && features[j].AccumBarScore >= 54 && features[j].DistBarScore < 48)
                        goodInWin++;
                }

                // Selective institutional triggers that strictly respect genome thresholds
                bool strongVolTrigger = f.RelVol >= g.RelVolThreshold
                    && f.Clv >= g.MinClvThreshold
                    && f.UpDownVolRatio >= g.MinUpDownVolRatio
                    && f.AccumBarScore >= 62;

                bool absorptionTrigger = f.AbsorptionScore >= 66
                    && f.RelVol >= Math.Max(1.35, g.RelVolThreshold * 0.82)
                    && f.Clv >= Math.Max(0.58, g.MinClvThreshold * 0.92)
                    && f.UpDownVolRatio >= g.MinUpDownVolRatio * 0.92
                    && f.AccumBarScore >= 60;

                bool multiSessionTrigger = goodInWin >= Math.Max(3, g.MinAccumSessions)
                    && f.UpDownVolRatio >= g.MinUpDownVolRatio
                    && f.RelVol >= Math.Max(1.30, g.RelVolThreshold * 0.80)
                    && f.AccumBarScore >= 60;

                if (f.DistBarScore < 46 && (strongVolTrigger || absorptionTrigger || multiSessionTrigger))
                {
                    int earliest = i;
                    int backLimit = Math.Max(20, i - Math.Min(3, win - 1));
                    for (int b = i - 1; b >= backLimit; b--)
                    {
                        if (features[b].AccumBarScore >= 50 && features[b].Clv >= 0.55 && features[b].DistBarScore < 46)
                            earliest = b;
                        else
                            break;
                    }

                    inEpisode = true;
                    day0Idx = earliest;
                    triggerIdx = i;
                    day0Low = features[earliest].Low;
                    weakStreak = 0;
                    daysSinceStrong = 0;
                    strongCount = (i - earliest) + 1;
                }
            }
            else
            {
                bool isStrong = f.AccumBarScore >= 52 && f.Clv >= 0.52 && f.DistBarScore < 50;
                bool isQuietPause = !isStrong && f.RelVol < 1.15 && f.DailyRetPct > -1.4 && f.Close >= day0Low && f.DistBarScore < 48;
                bool isDeteriorating = f.DistBarScore >= 56
                    || (f.Close < f.Ema20 * 0.985 && f.Clv < 0.45)
                    || (f.Close < day0Low * 0.988)
                    || (f.DailyRetPct <= -1.6 && f.Clv < 0.38);
                bool sharpBreakdown = (f.DistBarScore >= 68 && f.DailyRetPct <= -1.6)
                    || (f.Close < day0Low * 0.975);

                if (isStrong)
                {
                    weakStreak = 0;
                    daysSinceStrong = 0;
                    strongCount++;
                }
                else if (isDeteriorating)
                {
                    weakStreak++;
                    daysSinceStrong++;
                }
                else if (isQuietPause)
                {
                    daysSinceStrong++;
                }
                else
                {
                    daysSinceStrong++;
                    if (f.DailyRetPct <= -1.0) weakStreak++;
                }

                int elapsed = i - day0Idx;
                bool endEpisode = sharpBreakdown
                    || weakStreak >= 2
                    || daysSinceStrong >= 3
                    || elapsed >= 24;

                if (endEpisode)
                {
                    double extPct = features[day0Idx].Close > 0
                        ? (features[triggerIdx].Close - features[day0Idx].Close) / features[day0Idx].Close * 100.0
                        : 0.0;

                    double fwd5 = 0.0;
                    double fwd10 = 0.0;
                    bool posFollow = false;
                    bool trueBullCont = false;
                    if (triggerIdx + 10 < n && features[triggerIdx].Close > 0)
                    {
                        double entryPx = features[triggerIdx].Close;
                        fwd5 = (features[triggerIdx + 5].Close - entryPx) / entryPx * 100.0;
                        fwd10 = (features[triggerIdx + 10].Close - entryPx) / entryPx * 100.0;

                        double maxPx10 = entryPx;
                        double minLow5 = double.MaxValue;
                        for (int k = 1; k <= 10; k++)
                        {
                            if (features[triggerIdx + k].High > maxPx10) maxPx10 = features[triggerIdx + k].High;
                            if (k <= 5 && features[triggerIdx + k].Low < minLow5) minLow5 = features[triggerIdx + k].Low;
                        }
                        double maxGain10 = (maxPx10 - entryPx) / entryPx * 100.0;
                        posFollow = fwd10 >= 1.5 || maxGain10 >= 3.5;

                        // True bullish continuation: holds Day 0 support AND produces real positive follow-through
                        bool heldSupport5d = minLow5 >= day0Low * 0.985;
                        trueBullCont = (heldSupport5d && fwd5 >= 0.8) || (fwd10 >= 2.0 && minLow5 >= day0Low * 0.97);
                    }

                    episodes.Add(new HistoricalEpisode(
                        day0Idx, triggerIdx, i, Math.Max(1, elapsed),
                        censored: false, extPct, fwd5, fwd10, posFollow, trueBullCont));

                    inEpisode = false;
                    day0Idx = -1;
                    triggerIdx = -1;
                    weakStreak = 0;
                    daysSinceStrong = 0;
                    strongCount = 0;
                }
            }
        }

        if (inEpisode && day0Idx >= 0)
        {
            activeDay0Idx = day0Idx;
            activeWeakStreak = weakStreak;
            activeStrongCount = strongCount;

            double extPct = features[day0Idx].Close > 0
                ? (features[triggerIdx].Close - features[day0Idx].Close) / features[day0Idx].Close * 100.0
                : 0.0;
            episodes.Add(new HistoricalEpisode(
                day0Idx, triggerIdx, n - 1, Math.Max(0, (n - 1) - day0Idx),
                censored: true, extPct, 0.0, 0.0, false, false));
        }

        return episodes;
    }

    public static double[] ComputeKaplanMeierSurvival(List<HistoricalEpisode> completedEpisodes, int maxDays = 25)
    {
        int[] priorDurations = { 2, 4, 6, 8, 11 };
        var durations = new List<int>(completedEpisodes.Count + priorDurations.Length);
        foreach (var p in priorDurations) durations.Add(p);
        foreach (var ep in completedEpisodes)
            durations.Add(Math.Clamp(ep.DurationDays, 1, maxDays));

        var survival = new double[maxDays + 1];
        survival[0] = 1.0;

        double s = 1.0;
        for (int d = 1; d <= maxDays; d++)
        {
            int atRisk = 0;
            int events = 0;
            foreach (var dur in durations)
            {
                if (dur >= d) atRisk++;
                if (dur == d) events++;
            }

            if (atRisk > 0)
                s *= (1.0 - (double)events / atRisk);

            survival[d] = Math.Max(0.03, s);
        }

        return survival;
    }

    public const int CalibrationFeatureCount = 7;

    /// <summary>
    /// Extracts 7 standardized, strictly causal features for logistic continuation estimation:
    /// [0] kmLogit, [1] niftyRegime, [2] prox52wHigh, [3] ema20VsEma50,
    /// [4] absorptionTight, [5] rsVsNifty, [6] distAndExtension
    /// </summary>
    public static void ExtractCalibrationFeatures(
        BarFeature cur,
        int distScore,
        double priceChangeSinceDay0Pct,
        double kmBase5d,
        bool hasBenchmark,
        double[] dest)
    {
        double kmP = Math.Clamp(kmBase5d, 0.08, 0.90);
        double kmLogit = Math.Clamp(Math.Log(kmP / (1.0 - kmP)), -2.0, 2.0);
        double niftyRegime = hasBenchmark ? Math.Clamp(cur.NiftyRegimePct / 3.0, -2.5, 2.5) : 0.0;
        // Near 52W high (0%..10% away) => positive; 20%+ below high => negative
        double prox52wHigh = Math.Clamp((10.0 - cur.DistFrom250dHighPct) / 8.0, -2.5, 1.5);
        double ema20VsEma50 = cur.Ema50 > 0
            ? Math.Clamp(((cur.Ema20 - cur.Ema50) / cur.Ema50 * 100.0) / 5.0, -2.0, 2.5)
            : 0.0;
        // Supply absorption quality minus excessive 1-day chase spike
        double absorptionTight = Math.Clamp((cur.AbsorptionScore - 45.0) / 30.0 - Math.Max(0.0, cur.DailyRetPct - 3.5) * 0.25, -2.0, 2.0);
        double rsNorm = hasBenchmark ? Math.Clamp(cur.RsVsNiftyPct / 8.0, -2.0, 2.5) : 0.0;
        double extFromEma20 = cur.Ema20 > 0 ? Math.Max(0.0, (cur.Close - cur.Ema20) / cur.Ema20 * 100.0 - 3.0) : 0.0;
        double distAndExt = Math.Clamp((distScore - 28.0) / 25.0 + extFromEma20 * 0.12 + Math.Max(0.0, priceChangeSinceDay0Pct - 4.0) * 0.12, -1.2, 2.8);

        dest[0] = kmLogit;
        dest[1] = niftyRegime;
        dest[2] = prox52wHigh;
        dest[3] = ema20VsEma50;
        dest[4] = absorptionTight;
        dest[5] = rsNorm;
        dest[6] = distAndExt;
    }

    public static double ComputeContinuationLogit(
        BarFeature cur,
        int accumScore,
        int distScore,
        int accumSessions10,
        int ageDays,
        double priceChangeSinceDay0Pct,
        double kmBase5d,
        SmartMoneyGaGenome g,
        bool hasBenchmark)
    {
        var feats = new double[CalibrationFeatureCount];
        ExtractCalibrationFeatures(cur, distScore, priceChangeSinceDay0Pct, kmBase5d, hasBenchmark, feats);

        var w = (g.CalibrationWeights != null && g.CalibrationWeights.Length == CalibrationFeatureCount)
            ? g.CalibrationWeights
            : new[] { 0.25, 0.45, 0.35, 0.35, 0.30, 0.20, -0.45 };

        double z = 0.0;
        for (int i = 0; i < CalibrationFeatureCount; i++)
            z += w[i] * feats[i];

        if (ageDays >= 6)
            z -= Math.Clamp((ageDays - 5) * 0.10, 0.0, 0.50);

        return Math.Clamp(z, -3.5, 3.5);
    }

    public static double ApplyPlattCalibration(double rawLogit, SmartMoneyGaGenome g)
    {
        double slope = (double.IsFinite(g.CalibrationSlope) && g.CalibrationSlope > 0.15 && g.CalibrationSlope < 4.0)
            ? g.CalibrationSlope : 1.0;
        double intercept = (double.IsFinite(g.CalibrationIntercept) && Math.Abs(g.CalibrationIntercept) < 4.0)
            ? g.CalibrationIntercept : 0.0;
        double x = Math.Clamp(slope * rawLogit + intercept, -4.0, 4.0);
        return Math.Clamp(1.0 / (1.0 + Math.Exp(-x)), 0.10, 0.92);
    }

    public static double ComputeHazardRatio(
        BarFeature cur,
        int accumScore,
        int distScore,
        int accumSessions10,
        double priceChangeSinceDay0Pct,
        SmartMoneyGaGenome g,
        bool hasBenchmark)
    {
        double z = ComputeContinuationLogit(cur, accumScore, distScore, accumSessions10, 1, priceChangeSinceDay0Pct, 0.55, g, hasBenchmark);
        return Math.Clamp(Math.Exp(-0.45 * z), 0.45, 2.25);
    }
}
