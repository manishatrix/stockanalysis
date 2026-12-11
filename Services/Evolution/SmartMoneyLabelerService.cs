using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

/// <summary>
/// Strictly causal, publication-date keyed external-anchor labeler (Section 3 & Section 8).
/// Produces 3 independent labels per candidate trading day t (using strictly t+1..t+N data):
///   1. External Bulk/Block Deal Confirmation (Strong anchor: long-horizon institutional net buy within next 15 sessions)
///   2. External NSE Delivery Institutional Surge Confirmation (Moderate-Strong anchor: delivery qty >= 1.6x & delivery % >= +8pp in next 10 sessions)
///   3. Market-Adjusted & Cost-Adjusted Forward Return (Weak outcome anchor: excess return vs Nifty net of STT/brokerage/slippage/impact >= +2.0% without -5% breach)
/// </summary>
public static class SmartMoneyLabelerService
{
    public readonly struct BarLabels
    {
        public readonly bool? ShareholdingInstIncreased;  // Label S (STRONG): Next-quarter SEBI XBRL FII+DII holding increased >= +0.40% QoQ
        public readonly double? NextQuarterInstDeltaPct;  // Actual next-quarter FII+DII QoQ delta %
        public readonly bool? DealAnchorConfirmed;        // Label A (STRONG): Long-horizon Bulk/Block buy in [t+1..t+15]
        public readonly bool? DeliverySurgeConfirmed;     // Label B (MOD-STRONG): External NSE delivery surge in [t+1..t+10]
        public readonly bool ForwardExcessConfirmed;      // Label C (WEAK/OUTCOME): Market- & cost-adjusted 10D return >= +2.0% without -5.5% breach
        public readonly double NetCostAdjForward10dPct;   // (Stock10dRet - Nifty10dRet) - LiquidityCostPct
        public readonly double GrossForward10dPct;        // Raw 10D return %
        public readonly double RoundTripCostPct;          // Applied NSE STT + brokerage + slippage + impact cost %
        public readonly bool? PostAccumBreakout60dConfirmed; // Label P60 (PRIMARY TRADING): Quiet Accum -> +12% breakout before -8% stop within [t+1..t+60] & beats EW Nifty 500 net
        public readonly double? NetCostAdjForward60dPct;     // (Stock60dRet - Nifty60dRet) - LiquidityCostPct
        public readonly double? NetVsEwNifty500Forward60dPct;// (Stock60dRet - EwNifty500_60dRet) - LiquidityCostPct (zero small-cap bias!)
        public readonly bool? Breakout60dHit;                // Hits +12% gross before -8% stop in [t+1..t+60]

        public BarLabels(
            bool? shareholdingInstIncreased,
            double? nextQuarterInstDeltaPct,
            bool? dealAnchorConfirmed,
            bool? deliverySurgeConfirmed,
            bool forwardExcessConfirmed,
            double netCostAdjForward10dPct,
            double grossForward10dPct,
            double roundTripCostPct,
            bool? postAccumBreakout60dConfirmed = null,
            double? netCostAdjForward60dPct = null,
            double? netVsEwNifty500Forward60dPct = null,
            bool? breakout60dHit = null)
        {
            ShareholdingInstIncreased = shareholdingInstIncreased;
            NextQuarterInstDeltaPct = nextQuarterInstDeltaPct;
            DealAnchorConfirmed = dealAnchorConfirmed;
            DeliverySurgeConfirmed = deliverySurgeConfirmed;
            ForwardExcessConfirmed = forwardExcessConfirmed;
            NetCostAdjForward10dPct = netCostAdjForward10dPct;
            GrossForward10dPct = grossForward10dPct;
            RoundTripCostPct = roundTripCostPct;
            PostAccumBreakout60dConfirmed = postAccumBreakout60dConfirmed;
            NetCostAdjForward60dPct = netCostAdjForward60dPct;
            NetVsEwNifty500Forward60dPct = netVsEwNifty500Forward60dPct;
            Breakout60dHit = breakout60dHit;
        }
    }

    /// <summary>
    /// Strictly causal lookup: returns the latest SEBI shareholding filing whose PublicationDate <= asOfDate.
    /// Zero look-ahead bias (never sees a quarter before its actual SEBI submission_date).
    /// </summary>
    public static ShareholdingQuarterRecord? GetLatestPublishedShareholding(
        IReadOnlyList<ShareholdingQuarterRecord>? history,
        DateTime asOfDate)
    {
        if (history == null || history.Count == 0) return null;
        ShareholdingQuarterRecord? latest = null;
        DateTime dt = asOfDate.Date;
        for (int i = 0; i < history.Count; i++)
        {
            if (history[i].PublicationDate.Date <= dt)
            {
                if (latest == null || history[i].QuarterEndDate >= latest.QuarterEndDate)
                    latest = history[i];
            }
        }
        return latest;
    }

    /// <summary>
    /// Realistic NSE round-trip transaction cost + market impact by liquidity tier (Section 8).
    /// Includes NSE STT (0.20% delivery round-trip), exchange/SEBI/stamp/GST (~0.08%),
    /// brokerage (~0.02%), and liquidity-tiered slippage/impact.
    /// </summary>
    public static double EstimateRoundTripCostPct(string liquidityBucket) => liquidityBucket switch
    {
        "Large/Liquid" => 0.38,   // >= Rs 50 Cr/day median turnover
        "Mid Liquidity" => 0.58,  // Rs 10-50 Cr/day median turnover
        _ => 0.95                 // < Rs 10 Cr/day small/illiquid impact
    };

    public static string ClassifyLiquidityBucket(double medianDailyTurnoverCr)
    {
        if (medianDailyTurnoverCr >= 50.0) return "Large/Liquid";
        if (medianDailyTurnoverCr >= 10.0) return "Mid Liquidity";
        return "Small/Illiquid";
    }

    /// <summary>
    /// Computes all 3 independent labels at bar index t using ONLY future bars t+1..t+15 and
    /// external NSE archives strictly keyed by PublicationDate > quotes[t].Date.
    /// </summary>
    public static BarLabels ComputeLabelsAtBar(
        IReadOnlyList<StockQuote> quotes,
        int t,
        IReadOnlyDictionary<DateTime, int>? niftyIndexByDate,
        IReadOnlyList<StockQuote>? niftyQuotes,
        IReadOnlyDictionary<DateTime, DeliveryBarRecord>? deliveryByDate,
        IReadOnlyList<InstitutionalDealRecord>? deals,
        string liquidityBucket,
        IReadOnlyList<ShareholdingQuarterRecord>? shareholdingHistory = null,
        IReadOnlyDictionary<DateTime, double>? ewNifty500Fwd60ByDate = null)
    {
        int n = quotes.Count;
        double costPct = EstimateRoundTripCostPct(liquidityBucket);

        if (t < 0 || t + 10 >= n || quotes[t].Close <= 0m)
        {
            return new BarLabels(null, null, null, null, false, 0.0, 0.0, costPct);
        }

        DateTime barDate = quotes[t].Date.Date;
        double entryClose = (double)quotes[t].Close;
        double fwd10Close = (double)quotes[t + 10].Close;
        double gross10dPct = ((fwd10Close - entryClose) / entryClose) * 100.0;

        // Check max adverse excursion over next 10 sessions (prevent rewarding wild whipsaws)
        double minLow10 = double.MaxValue;
        for (int k = t + 1; k <= t + 10; k++)
        {
            double lo = (double)quotes[k].Low;
            if (lo < minLow10) minLow10 = lo;
        }
        double maxAdversePct = ((minLow10 - entryClose) / entryClose) * 100.0;

        // Nifty 10D return over the exact same calendar window for market-adjusted excess return
        double nifty10dPct = 0.0;
        if (niftyIndexByDate != null && niftyQuotes != null
            && niftyIndexByDate.TryGetValue(barDate, out int nt)
            && nt + 10 < niftyQuotes.Count
            && niftyQuotes[nt].Close > 0m)
        {
            nifty10dPct = (((double)niftyQuotes[nt + 10].Close - (double)niftyQuotes[nt].Close)
                / (double)niftyQuotes[nt].Close) * 100.0;
        }

        double netMarketAdj10dPct = (gross10dPct - nifty10dPct) - costPct;
        bool forwardExcessConfirmed = netMarketAdj10dPct >= 2.0 && maxAdversePct > -5.5;

        // Label B: External NSE Delivery Institutional Surge over [t+1..t+30] (+20d expanded pre-announcement window)
        bool? deliveryConfirmed = null;
        if (deliveryByDate != null && deliveryByDate.Count >= 15)
        {
            // Compute causal 40-day baseline delivery avg strictly BEFORE or AT bar t (+20d expanded)
            double sumDelivQty = 0.0;
            double sumDelivPct = 0.0;
            int priorCnt = 0;
            for (int k = Math.Max(0, t - 40); k <= t; k++)
            {
                if (deliveryByDate.TryGetValue(quotes[k].Date.Date, out var dRec) && dRec.PublicationDate <= barDate)
                {
                    sumDelivQty += dRec.DeliveryQty;
                    sumDelivPct += (double)dRec.DeliveryPct;
                    priorCnt++;
                }
            }

            if (priorCnt >= 8)
            {
                double avgDelivQty = sumDelivQty / priorCnt;
                double avgDelivPct = sumDelivPct / priorCnt;
                int fwdDelivDaysPresent = 0;
                int surgeDays = 0;
                for (int k = t + 1; k <= Math.Min(n - 1, t + 30); k++)
                {
                    if (deliveryByDate.TryGetValue(quotes[k].Date.Date, out var fwdRec))
                    {
                        fwdDelivDaysPresent++;
                        bool qtySurge = avgDelivQty > 0 && fwdRec.DeliveryQty >= avgDelivQty * 1.55;
                        bool pctSurge = (double)fwdRec.DeliveryPct >= avgDelivPct + 7.5;
                        bool greenOrStrong = quotes[k].Close >= quotes[k - 1].Close * 0.995m;
                        if (qtySurge && pctSurge && greenOrStrong)
                        {
                            surgeDays++;
                        }
                    }
                }

                if (fwdDelivDaysPresent >= 8)
                {
                    deliveryConfirmed = surgeDays >= 3 && (gross10dPct - nifty10dPct) > 0.0;
                }
            }
        }

        // Label A: External NSE Bulk/Block Deal by Long-Horizon Institution published in [t+1..t+35] (+20d expanded pre-announcement window)
        bool? dealConfirmed = null;
        if (deals != null && deals.Count > 0)
        {
            DateTime endWindowDate = quotes[Math.Min(n - 1, t + 35)].Date.Date;
            DateTime earliestDealDate = deals[0].PublicationDate.Date;
            DateTime latestDealDate = deals[^1].PublicationDate.Date;

            long instNetQty = 0;
            bool anyDealInWindow = false;
            foreach (var deal in deals)
            {
                if (deal.PublicationDate.Date > barDate && deal.PublicationDate.Date <= endWindowDate)
                {
                    if (deal.IsLongHorizonInstitution || deal.DealType == "BLOCK")
                    {
                        anyDealInWindow = true;
                        instNetQty += deal.Side == "BUY" ? deal.Quantity : -deal.Quantity;
                    }
                }
            }

            if (anyDealInWindow)
            {
                dealConfirmed = instNetQty > 0;
            }
            else if (barDate >= earliestDealDate.AddDays(-5) && endWindowDate <= latestDealDate.AddDays(2))
            {
                // Archive covered the full forward window and no institutional net-buy deal occurred
                dealConfirmed = false;
            }
        }

        // Label S (STRONG EXTERNAL ANCHOR + STRICTLY NON-OVERLAPPING FUTURE [t+1..t+7] DELIVERY ALIGNMENT):
        // Positive y = 1 ONLY when BOTH hold (when Bhavcopy covers t+1..t+7):
        //   1. Next-quarter SEBI XBRL FII+DII holding increases >= +0.40% QoQ, AND
        //   2. Strictly FUTURE cumulative delivery quantity Sum(DelivQty, t+1..t+7) >= 1.30x trailing 40-day baseline.
        // Starts strictly at k = t + 1 so today's feature DelivQty[t] NEVER overlaps with the label!
        bool? shpInstIncreased = null;
        double? nextQtrInstDelta = null;
        if (shareholdingHistory != null && shareholdingHistory.Count >= 2)
        {
            // Check strictly FUTURE 7-day cumulative delivery surge [t+1..t+7] (zero overlap with bar t!)
            bool? concurrent7dDelivOk = null;
            if (deliveryByDate != null && deliveryByDate.Count >= 15)
            {
                double priorDqSum = 0.0;
                int priorDqCnt = 0;
                for (int k = Math.Max(0, t - 40); k < t; k++)
                {
                    if (deliveryByDate.TryGetValue(quotes[k].Date.Date, out var pRec) && pRec.PublicationDate <= barDate)
                    {
                        priorDqSum += pRec.DeliveryQty;
                        priorDqCnt++;
                    }
                }
                if (priorDqCnt >= 8)
                {
                    double sma40DelivQty = priorDqSum / priorDqCnt;
                    double fwdDelivSum = 0.0;
                    int fwdCnt = 0;
                    for (int k = t + 1; k <= Math.Min(n - 1, t + 7); k++)
                    {
                        if (deliveryByDate.TryGetValue(quotes[k].Date.Date, out var fRec))
                        {
                            fwdDelivSum += fRec.DeliveryQty;
                            fwdCnt++;
                        }
                    }
                    if (fwdCnt >= 4 && sma40DelivQty > 0)
                    {
                        concurrent7dDelivOk = fwdDelivSum >= 1.30 * (fwdCnt * sma40DelivQty);
                    }
                }
            }

            for (int i = 1; i < shareholdingHistory.Count; i++)
            {
                var q = shareholdingHistory[i];
                var prev = shareholdingHistory[i - 1];
                // barDate falls strictly inside this filing's accumulation quarter (prev.QuarterEndDate, q.QuarterEndDate]
                if (barDate > prev.QuarterEndDate.Date
                    && barDate <= q.QuarterEndDate.Date
                    && (q.QuarterEndDate - prev.QuarterEndDate).TotalDays <= 135
                    && q.InstQoQDeltaPct.HasValue)
                {
                    nextQtrInstDelta = (double)q.InstQoQDeltaPct.Value;
                    bool fiiDiiIncreased = q.InstQoQDeltaPct.Value >= 0.40m;
                    // Require concurrent 7D delivery confirmation whenever Bhavcopy delivery data covers this window!
                    shpInstIncreased = concurrent7dDelivOk.HasValue
                        ? (fiiDiiIncreased && concurrent7dDelivOk.Value)
                        : fiiDiiIncreased;
                    break;
                }
            }
        }

        // Label P60 (POST-ACCUMULATION BREAKOUT HORIZON [t+1..t+60]):
        // Measures whether buying quiet accumulation actually breaks out (+12% gross before -8% base stop)
        // AND outperforms Equal-Weight Nifty 500 net of NSE transaction & impact costs over 60 trading days!
        bool? postAccumBo60Confirmed = null;
        double? netCostAdj60dPct = null;
        double? netVsEw60dPct = null;
        bool? bo60Hit = null;
        if (t + 60 < n && entryClose > 0)
        {
            double fwd60Close = (double)quotes[t + 60].Close;
            double gross60dPct = ((fwd60Close - entryClose) / entryClose) * 100.0;

            double nifty60dPct = 0.0;
            if (niftyIndexByDate != null && niftyQuotes != null
                && niftyIndexByDate.TryGetValue(barDate, out int nt60)
                && nt60 + 60 < niftyQuotes.Count
                && niftyQuotes[nt60].Close > 0m)
            {
                nifty60dPct = (((double)niftyQuotes[nt60 + 60].Close - (double)niftyQuotes[nt60].Close)
                    / (double)niftyQuotes[nt60].Close) * 100.0;
            }
            netCostAdj60dPct = (gross60dPct - nifty60dPct) - costPct;

            double ew60Bench = (ewNifty500Fwd60ByDate != null && ewNifty500Fwd60ByDate.TryGetValue(barDate, out var ewVal))
                ? ewVal
                : nifty60dPct;
            netVsEw60dPct = (gross60dPct - ew60Bench) - costPct;

            bool hitTargetFirst = false;
            for (int k = t + 1; k <= t + 60; k++)
            {
                double stopDd = (((double)quotes[k].Low - entryClose) / entryClose) * 100.0;
                if (stopDd <= -8.0) break;
                double gain = (((double)quotes[k].Close - entryClose) / entryClose) * 100.0;
                if (gain >= 12.0)
                {
                    hitTargetFirst = true;
                    break;
                }
            }
            bo60Hit = hitTargetFirst;
            // True post-accumulation breakout winner: hits +12% before -8% stop AND finishes ahead of Equal-Weight Nifty 500 net of costs
            postAccumBo60Confirmed = hitTargetFirst && netVsEw60dPct.Value > 0.0;
        }

        return new BarLabels(
            shpInstIncreased, nextQtrInstDelta,
            dealConfirmed, deliveryConfirmed, forwardExcessConfirmed,
            netMarketAdj10dPct, gross10dPct, costPct,
            postAccumBo60Confirmed, netCostAdj60dPct, netVsEw60dPct, bo60Hit);
    }
}
