using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface ISmartMoneyDetectorService
{
    SmartMoneyAnalysis Analyze(
        List<StockQuote> quotes,
        List<StockQuote>? benchmarkNiftyQuotes = null,
        SmartMoneyGaGenome? genome = null);
}

/// <summary>
/// Causal Smart Money Early Detection, Microstructure Footprint, Kaplan-Meier Survival Analysis
/// and Distribution Risk engine (implementing smartmoneyearlydetector.txt Sections 3–8).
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

        public BarFeature(
            DateTime date, double open, double high, double low, double close, long volume,
            double avgVol20, double relVol, double clv, double lowerWick, double upperWick,
            double dailyRetPct, double ema20, double ema50, double high20Prior,
            double distFrom250dHighPct, double niftyRegimePct, double obvSlope,
            double upDownVolRatio, double rsVsNiftyPct, double absorptionScore,
            double accumBarScore, double distBarScore)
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
        SmartMoneyGaGenome? genome = null)
        => AnalyzeSeries(quotes, benchmarkNiftyQuotes, genome);

    public static SmartMoneyAnalysis AnalyzeSeries(
        List<StockQuote> quotes,
        List<StockQuote>? benchmarkNiftyQuotes = null,
        SmartMoneyGaGenome? genome = null)
    {
        var result = new SmartMoneyAnalysis();
        if (quotes == null || quotes.Count < 30)
        {
            result.Summary = "Insufficient historical bars (need >= 30 sessions) for Smart Money footprint and survival analysis.";
            return result;
        }

        var g = genome ?? new SmartMoneyGaGenome();
        var features = ComputeCausalFeatures(quotes, benchmarkNiftyQuotes, g, out bool hasBenchmark);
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

        // Count strong accumulation sessions in last 10 trading days
        int accumSessions10 = 0;
        int start10 = Math.Max(0, lastIdx - 9);
        for (int i = start10; i <= lastIdx; i++)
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

        // Empirical Kaplan-Meier Survival Analysis (Section 5) + Calibrated Bullish Continuation
        double[] kmSurvival = ComputeKaplanMeierSurvival(completedEpisodes, maxDays: 25);

        int p1, p3, p5, p10;
        double expectedRemaining;

        if (hasActiveEpisode)
        {
            int clampedAge = Math.Clamp(ageDays, 0, 20);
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

        // Classify 5 Market States (Section 4) + Neutral
        string currentPhase;
        string potentialNextPhase;

        if (distScore >= 62 && distScore > accumScore + 6)
        {
            currentPhase = "Distribution";
            potentialNextPhase = cur.Close < cur.Ema20 ? "Markdown / Breakdown Risk" : "Supply Overhead / Pullback";
        }
        else if (!hasActiveEpisode)
        {
            if (accumScore >= 54 && distScore < 46)
            {
                currentPhase = "Initial Buying";
                potentialNextPhase = "Active Accumulation";
                ageDays = 0;
                activeDay0Idx = lastIdx;
                hasActiveEpisode = true;
                expectedRemaining = Math.Max(expectedRemaining, 4.5);
                p1 = Math.Max(p1, 74);
                p3 = Math.Max(p3, 62);
                p5 = Math.Max(p5, 52);
                p10 = Math.Max(p10, 34);
            }
            else
            {
                currentPhase = "Neutral";
                potentialNextPhase = distScore >= 48 ? "Watch for Distribution" : "Awaiting Accumulation";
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

        // Early Entry Opportunity flag (Section 6 & 10: young accumulation age + long remaining life + low extension + low dist risk)
        bool isEarlyEntry =
            hasActiveEpisode &&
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
                    label = f.AbsorptionScore >= 58 ? "Day 0: Supply absorption" : "Day 0: Unusual volume surge";
                else if (f.DistBarScore >= 56)
                    label = "Warning: Supply / weak close";
                else if (f.AbsorptionScore >= 60)
                    label = "Absorption (tight range, high vol)";
                else if (f.Close >= f.High20Prior * 0.995 && f.Clv >= 0.60)
                    label = "Breakout confirmation";
                else if (f.AccumBarScore >= 56)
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
        if (hasBenchmark && cur.RsVsNiftyPct >= 1.5)
            evidence.Add($"Outperforming Nifty 50 by +{cur.RsVsNiftyPct:F1}% over {g.RsLookback}D");
        if (accumSessions10 >= g.MinAccumSessions)
            evidence.Add($"{accumSessions10} of last 10 sessions show institutional accumulation footprints");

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
            "Distribution" => $"Distribution footprint detected ({distScore}/100) — institutional selling/churning risk is {distRisk}; avoid fresh entries.",
            "Initial Buying" => $"Early Smart Money footprints started ~Day {ageDays} ({priceChangeSinceDay0:+0.0;-0.0;0.0}% from Day 0) with ~{expectedRemaining:F1}d est. remaining life and {p5}% 5D continuation probability.",
            "Active Accumulation" => $"Active institutional accumulation (Day {ageDays}, ~{expectedRemaining:F1}d remaining, {p5}% 5D continuation, {sustainedTrendProbPct}% sustained trend probability).",
            "Breakout After Accumulation" => $"Breakout backed by {activeSessionsInEpisode} accumulation sessions (5D continuation {p5}%, sustained trend {sustainedTrendProbPct}%).",
            "Accumulation Weakening" => $"Accumulation losing steam on Day {ageDays} (~{expectedRemaining:F1}d left, Dist Risk {distRisk}) — tighten risk or await renewed volume.",
            _ => $"No active institutional accumulation episode (Accum {accumScore}/100, Dist {distScore}/100) — await volume + CLV confirmation."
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
        result.DeliveryProxyNote = hasBenchmark
            ? "OHLCV Absorption Proxy + Nifty RS (NSE delivery % optional)"
            : "OHLCV Absorption Proxy (no benchmark RS / NSE delivery % optional)";
        result.RecentTimeline = timeline;
        result.EvidencePoints = evidence;
        result.WarningPoints = warnings;
        result.Summary = summary;

        return result;
    }

    /// <summary>
    /// Computes strictly causal per-bar microstructure & footprint features for the entire price series.
    /// Shared by both live per-stock analysis and the 4-Model Smart Money GA.
    /// </summary>
    public static BarFeature[] ComputeCausalFeatures(
        List<StockQuote> quotes,
        List<StockQuote>? benchmarkNiftyQuotes,
        SmartMoneyGaGenome g,
        out bool hasBenchmark)
    {
        int n = quotes.Count;
        var features = new BarFeature[n];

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

        double ema20 = (double)quotes[0].Close;
        double ema50 = (double)quotes[0].Close;
        double k20 = 2.0 / 21.0;
        double k50 = 2.0 / 51.0;

        int obvLb = Math.Clamp(g.ObvLookback, 5, 15);
        int rsLb = Math.Clamp(g.RsLookback, 5, 20);
        int udLb = Math.Max(10, g.AccumWindow);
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

            // Trailing 20 prior bars avg volume (excluding current bar so spike doesn't dilute itself)
            double avgVol20 = vol;
            if (i > 0)
            {
                int vStart = Math.Max(0, i - 20);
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

            features[i] = new BarFeature(
                q.Date, open, high, low, close, vol, avgVol20, relVol, clv, lowerWick, upperWick,
                dailyRetPct, ema20, ema50, high20Prior, distFrom250dHighPct, niftyRegimePct,
                obvSlope, upDownVolRatio, rsVsNifty, absorption, accumScore, distScore);
        }

        return features;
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
        int win = Math.Clamp(g.AccumWindow, 3, 10);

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
