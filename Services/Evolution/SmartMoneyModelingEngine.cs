using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

/// <summary>
/// Institutional probability modeling, separate-fold Platt+Isotonic calibration,
/// shallow regularized GBDT challenger, date-clustered significance testing,
/// Precision@Top-K per day, and Shuffled-Label / Permuted-Volume null controls (Sections 6, 7, 8).
/// </summary>
public static class SmartMoneyModelingEngine
{
    public const int FeatureDim = 14;

    /// <summary>
    /// PURE PRE-ANNOUNCEMENT structural monotonicity constraints (ZERO post-announcement deals/filings):
    /// +1 on EffectiveInstVolZ (0), DeliveryPctZ (8), DeliveryQtySurgeLog (9), SectorRs60d (11), Rs60d (13);
    /// -1 on ChurnRatio = z(RelVol) - z(Deliv%) (10).
    /// </summary>
    public static readonly int[] MonotoneConstraints =
    {
        +1, // 0: EffectiveInstVolZScore = z(RelVol * Deliv%/SMA60(Deliv%))
         0, // 1: -AmihudImpactZScore
         0, // 2: Cmf20 * 3
         0, // 3: (Clv - 0.5) * 4
         0, // 4: (UpDownVolRatio - 1.1) * 1.6
         0, // 5: ObvSlope * 2
         0, // 6: DownDayRsPct / 1.5
         0, // 7: RsVsNiftyPct / 4
        +1, // 8: DeliveryPctZScore (80D causal baseline)
        +1, // 9: DeliveryQtySurgeLog = log(DelivQty / SMA40(DelivQty)) * 2
        -1, // 10: ChurnRatio = z(RelVol) - z(Deliv%)
        +1, // 11: Causal Sector 60D RS vs Nifty (/ 8)
         0, // 12: Stage-2 Trend + Quiet Unextended Base (extSMA20 in [-5%, +6%])
        +1  // 13: 60D Stock RS vs Nifty (/ 15)
    };

    public sealed class LabeledSample
    {
        public DateTime Date { get; init; }
        public string Symbol { get; init; } = string.Empty;
        public string LiquidityBucket { get; init; } = "Mid Liquidity";
        public string RegimeBucket { get; init; } = "Bull"; // Bull, Sideways, Bear/Drawdown
        public double[] Features { get; init; } = new double[FeatureDim];
        public double[] DeepFeatures { get; init; } = Array.Empty<double>();
        public SmartMoneyDetectorService.BarFeature RawFeature { get; init; }
        public bool? ShareholdingInstIncreaseLabel { get; init; } // STRONG external SEBI XBRL anchor
        public bool? PostAccumBreakout60dLabel { get; init; }     // PRIMARY TRADING: +12% breakout before -8% stop within 60D & beats EW Nifty 500
        public bool ForwardExcessLabel { get; init; }
        public bool? DeliverySurgeLabel { get; init; }
        public bool? DealAnchorLabel { get; init; }
        public double NetCostAdj10dReturnPct { get; init; }
        public double? NetCostAdj60dReturnPct { get; init; }
        public double? NetVsEwNifty50060dReturnPct { get; init; }
        public bool? Breakout60dHit { get; init; }
    }

    public sealed class LogisticModel
    {
        public double Intercept { get; init; }
        public double[] Weights { get; init; } = new double[FeatureDim];

        public double PredictLogit(double[] x)
        {
            double z = Intercept;
            int m = Math.Min(Weights.Length, x.Length);
            for (int j = 0; j < m; j++) z += Weights[j] * x[j];
            return Math.Clamp(z, -8.0, 8.0);
        }

        public double PredictProb(double[] x) => Sigmoid(PredictLogit(x));
    }

    public sealed class Depth2Tree
    {
        public int RootFeature { get; init; }
        public double RootThreshold { get; init; }
        public int LeftFeature { get; init; }
        public double LeftThreshold { get; init; }
        public int RightFeature { get; init; }
        public double RightThreshold { get; init; }
        public double LeafLL { get; init; }
        public double LeafLR { get; init; }
        public double LeafRL { get; init; }
        public double LeafRR { get; init; }

        public double Predict(double[] x)
        {
            if (x[RootFeature] <= RootThreshold)
                return x[LeftFeature] <= LeftThreshold ? LeafLL : LeafLR;
            return x[RightFeature] <= RightThreshold ? LeafRL : LeafRR;
        }
    }

    public sealed class RegularizedGbdtModel
    {
        public double BaseLogOdds { get; init; }
        public double LearningRate { get; init; } = 0.08;
        public List<Depth2Tree> Trees { get; init; } = new();

        public double PredictLogit(double[] x)
        {
            double z = BaseLogOdds;
            foreach (var t in Trees) z += LearningRate * t.Predict(x);
            return Math.Clamp(z, -8.0, 8.0);
        }

        public double PredictProb(double[] x) => Sigmoid(PredictLogit(x));
    }

    public sealed class Calibrator
    {
        public double PlattA { get; init; } = 1.0;
        public double PlattB { get; init; } = 0.0;
        public double[] IsoBinEdges { get; init; } = Array.Empty<double>();
        public double[] IsoBinProbs { get; init; } = Array.Empty<double>();

        public double CalibrateLogit(double rawLogit)
        {
            double pPlatt = Sigmoid(Math.Clamp(PlattA * rawLogit + PlattB, -6.0, 6.0));
            if (IsoBinEdges.Length == 0 || IsoBinProbs.Length == 0)
                return Math.Clamp(pPlatt, 0.03, 0.94);

            // Find PAVA isotonic bin for rawLogit
            int bin = IsoBinProbs.Length - 1;
            for (int i = 0; i < IsoBinEdges.Length; i++)
            {
                if (rawLogit <= IsoBinEdges[i])
                {
                    bin = i;
                    break;
                }
            }
            double pIso = IsoBinProbs[Math.Clamp(bin, 0, IsoBinProbs.Length - 1)];
            // 50/50 smooth blend of Platt + PAVA isotonic to avoid staircase jumps while respecting monotonicity
            return Math.Clamp(0.50 * pPlatt + 0.50 * pIso, 0.03, 0.94);
        }
    }

    public static double[] ExtractFeatureVector(SmartMoneyDetectorService.BarFeature f)
    {
        double delivQtySurgeLog = f.DeliveryQtySurgeRatio.HasValue
            ? Math.Clamp(Math.Log(Math.Max(0.25, f.DeliveryQtySurgeRatio.Value)) * 2.0, -3.0, 4.0)
            : 0.0;

        double stage2QuietScore = f.IsStage2Uptrend
            ? (f.ExtFromSma20Pct >= -5.0 && f.ExtFromSma20Pct <= 6.0 ? 1.2 : (f.ExtFromSma20Pct > 10.0 ? -0.3 : 0.4))
            : -1.0;

        // PURE PRE-ANNOUNCEMENT FEATURE VECTOR: strictly daily price, volume, absorption, delivery, RS & causal sector RS.
        // Zero already-announced Bulk/Block deals or prior-quarter SEBI filings enter this baseline vector!
        return new[]
        {
            Math.Clamp(f.EffectiveInstVolZScore, -3.5, 3.5),          // 0: Delivery-weighted volume z-score (+1 monotone)
            Math.Clamp(-f.AmihudImpactZScore, -3.5, 3.5),             // 1: Low price impact per Rs volume (absorption)
            Math.Clamp(f.Cmf20 * 3.0, -3.0, 3.0),                     // 2: Chaikin Money Flow
            Math.Clamp((f.Clv - 0.50) * 4.0, -2.5, 2.5),              // 3: Close Location Value
            Math.Clamp((f.UpDownVolRatio - 1.10) * 1.6, -2.5, 3.0),   // 4: Up/Down Volume Ratio
            Math.Clamp(f.ObvSlope * 2.0, -3.0, 3.0),                  // 5: OBV Slope
            Math.Clamp(f.DownDayRsPct / 1.5, -3.0, 3.0),              // 6: Nifty Down-Day RS
            Math.Clamp(f.RsVsNiftyPct / 4.0, -3.0, 3.0),              // 7: Relative Strength vs Nifty
            Math.Clamp(f.DeliveryPctZScore ?? 0.0, -4.0, 4.0),        // 8: Delivery % Z-Score (+1 monotone)
            delivQtySurgeLog,                                         // 9: Delivered Qty Surge log ratio (+1 monotone)
            Math.Clamp(f.ChurnRatio, -4.0, 6.0),                      // 10: Intraday-to-Delivery Divergence (-1 monotone)
            Math.Clamp(f.SectorRs60dPct / 8.0, -3.0, 3.0),            // 11: Causal Sector 60D RS vs Nifty (+1 monotone)
            stage2QuietScore,                                         // 12: Stage-2 Quiet Base vs Chasing/Downtrend
            Math.Clamp(f.Rs60dVsNiftyPct / 15.0, -3.0, 3.0)           // 13: 60D Stock RS vs Nifty (+1 monotone)
        };
    }

    public static string ClassifyRegimeBucket(double niftyRegimePct)
    {
        if (niftyRegimePct >= 2.0) return "Bull (Nifty > +2% above 50EMA)";
        if (niftyRegimePct <= -2.0) return "Bear/Drawdown (Nifty < -2% below 50EMA)";
        return "Sideways / Transition";
    }

    public static LogisticModel FitLogisticRegression(
        IReadOnlyList<double[]> X,
        IReadOnlyList<bool> y,
        double l2Lambda = 6.0)
    {
        int n = X.Count;
        if (n < 15) return new LogisticModel();

        int p = FeatureDim + 1; // [intercept, w0..w9]
        var beta = new double[p];
        double baseRate = Math.Clamp(y.Count(v => v) / (double)n, 0.05, 0.95);
        beta[0] = Math.Log(baseRate / (1.0 - baseRate));

        for (int iter = 0; iter < 14; iter++)
        {
            var grad = new double[p];
            var hess = new double[p, p];

            for (int i = 0; i < n; i++)
            {
                var xi = X[i];
                double z = beta[0];
                for (int j = 0; j < FeatureDim; j++) z += beta[j + 1] * xi[j];
                double prob = Sigmoid(Math.Clamp(z, -10.0, 10.0));
                double diff = (y[i] ? 1.0 : 0.0) - prob;
                double w = Math.Max(1e-4, prob * (1.0 - prob));

                grad[0] += diff;
                hess[0, 0] += w;
                for (int j = 0; j < FeatureDim; j++)
                {
                    double xj = xi[j];
                    grad[j + 1] += diff * xj;
                    hess[0, j + 1] += w * xj;
                    hess[j + 1, 0] += w * xj;
                    for (int k = j; k < FeatureDim; k++)
                    {
                        double hjk = w * xj * xi[k];
                        hess[j + 1, k + 1] += hjk;
                        if (k != j) hess[k + 1, j + 1] += hjk;
                    }
                }
            }

            // L2 regularization (do not penalize intercept heavily)
            hess[0, 0] += 0.25;
            for (int j = 1; j < p; j++)
            {
                grad[j] -= l2Lambda * beta[j];
                hess[j, j] += l2Lambda;
            }

            if (!SolveLinearSystem(hess, grad, out var step)) break;
            double maxStep = 0.0;
            for (int j = 0; j < p; j++)
            {
                double s = Math.Clamp(step[j], -1.2, 1.2);
                beta[j] += s;
                // Enforce sign monotonicity on constrained delivery/churn features
                if (j >= 1)
                {
                    int mc = MonotoneConstraints[j - 1];
                    if (mc > 0 && beta[j] < 0.0) beta[j] = 0.0;
                    else if (mc < 0 && beta[j] > 0.0) beta[j] = 0.0;
                }
                maxStep = Math.Max(maxStep, Math.Abs(s));
            }
            if (maxStep < 1e-4) break;
        }

        var weights = new double[FeatureDim];
        for (int j = 0; j < FeatureDim; j++)
        {
            double w = Math.Clamp(beta[j + 1], -2.5, 2.5);
            if (MonotoneConstraints[j] > 0) w = Math.Max(0.0, w);
            else if (MonotoneConstraints[j] < 0) w = Math.Min(0.0, w);
            weights[j] = w;
        }

        return new LogisticModel { Intercept = Math.Clamp(beta[0], -4.0, 4.0), Weights = weights };
    }

    /// <summary>
    /// Shallow, strongly regularized Gradient Boosted Decision Trees (depth-2 Newton trees with L2 leaf shrinkage).
    /// </summary>
    public static RegularizedGbdtModel FitRegularizedGbdt(
        IReadOnlyList<double[]> X,
        IReadOnlyList<bool> y,
        int numTrees = 18,
        double learningRate = 0.08,
        double l2LeafLambda = 14.0,
        double minChildHessian = 12.0)
    {
        int n = X.Count;
        if (n < 30) return new RegularizedGbdtModel();

        double baseRate = Math.Clamp(y.Count(v => v) / (double)n, 0.05, 0.95);
        double baseLogOdds = Math.Log(baseRate / (1.0 - baseRate));
        var preds = new double[n];
        Array.Fill(preds, baseLogOdds);

        // Precompute 5 quantile split thresholds per feature
        var thresholds = new double[FeatureDim][];
        for (int f = 0; f < FeatureDim; f++)
        {
            var col = new double[n];
            for (int i = 0; i < n; i++) col[i] = X[i][f];
            Array.Sort(col);
            thresholds[f] = new[]
            {
                col[(int)(n * 0.17)],
                col[(int)(n * 0.33)],
                col[(int)(n * 0.50)],
                col[(int)(n * 0.67)],
                col[(int)(n * 0.83)]
            };
        }

        var g = new double[n];
        var h = new double[n];
        var allIdx = Enumerable.Range(0, n).ToArray();
        var trees = new List<Depth2Tree>(numTrees);

        for (int t = 0; t < numTrees; t++)
        {
            for (int i = 0; i < n; i++)
            {
                double p = Sigmoid(Math.Clamp(preds[i], -8.0, 8.0));
                g[i] = p - (y[i] ? 1.0 : 0.0);
                h[i] = Math.Max(1e-4, p * (1.0 - p));
            }

            var (rootF, rootThr, rootGain) = FindBestSplit(
                X, allIdx, g, h, thresholds, l2LeafLambda, minChildHessian,
                minLeafBound: -1.8, maxLeafBound: 1.8);
            if (rootGain <= 1e-4) break;

            var leftIdx = new List<int>(n / 2);
            var rightIdx = new List<int>(n / 2);
            foreach (int idx in allIdx)
            {
                if (X[idx][rootF] <= rootThr) leftIdx.Add(idx);
                else rightIdx.Add(idx);
            }

            // Compute XGBoost/LightGBM monotonic subtree bounds from root split constraint
            double rootWLeft = ComputeLeafWeight(leftIdx, g, h, l2LeafLambda);
            double rootWRight = ComputeLeafWeight(rightIdx, g, h, l2LeafLambda);
            int rootMono = MonotoneConstraints[rootF];
            double midBound = 0.5 * (rootWLeft + rootWRight);

            double leftMin = rootMono < 0 ? midBound : -1.8;
            double leftMax = rootMono > 0 ? midBound : 1.8;
            double rightMin = rootMono > 0 ? midBound : -1.8;
            double rightMax = rootMono < 0 ? midBound : 1.8;

            var (lF, lThr, lGain) = FindBestSplit(X, leftIdx, g, h, thresholds, l2LeafLambda, minChildHessian, leftMin, leftMax);
            var (rF, rThr, rGain) = FindBestSplit(X, rightIdx, g, h, thresholds, l2LeafLambda, minChildHessian, rightMin, rightMax);

            double leafLL, leafLR, leafRL, leafRR;
            if (lGain > 1e-4)
            {
                leafLL = Math.Clamp(ComputeLeafWeight(leftIdx.Where(i => X[i][lF] <= lThr), g, h, l2LeafLambda), leftMin, leftMax);
                leafLR = Math.Clamp(ComputeLeafWeight(leftIdx.Where(i => X[i][lF] > lThr), g, h, l2LeafLambda), leftMin, leftMax);
            }
            else
            {
                double w = Math.Clamp(rootWLeft, leftMin, leftMax);
                leafLL = w;
                leafLR = w;
            }

            if (rGain > 1e-4)
            {
                leafRL = Math.Clamp(ComputeLeafWeight(rightIdx.Where(i => X[i][rF] <= rThr), g, h, l2LeafLambda), rightMin, rightMax);
                leafRR = Math.Clamp(ComputeLeafWeight(rightIdx.Where(i => X[i][rF] > rThr), g, h, l2LeafLambda), rightMin, rightMax);
            }
            else
            {
                double w = Math.Clamp(rootWRight, rightMin, rightMax);
                leafRL = w;
                leafRR = w;
            }

            var tree = new Depth2Tree
            {
                RootFeature = rootF,
                RootThreshold = rootThr,
                LeftFeature = lF,
                LeftThreshold = lThr,
                RightFeature = rF,
                RightThreshold = rThr,
                LeafLL = leafLL,
                LeafLR = leafLR,
                LeafRL = leafRL,
                LeafRR = leafRR
            };
            trees.Add(tree);

            for (int i = 0; i < n; i++)
                preds[i] += learningRate * tree.Predict(X[i]);
        }

        return new RegularizedGbdtModel
        {
            BaseLogOdds = baseLogOdds,
            LearningRate = learningRate,
            Trees = trees
        };
    }

    /// <summary>
    /// Fits Platt scaling + PAVA Isotonic calibration strictly on a dedicated held-out calibration fold (Section 7).
    /// </summary>
    public static Calibrator FitPlattAndIsotonicCalibrator(IReadOnlyList<double> calRawLogits, IReadOnlyList<bool> calY)
    {
        int n = calRawLogits.Count;
        if (n < 12) return new Calibrator();

        // 1. Platt scaling: 2-parameter damped Newton-Raphson on (a * rawLogit + b)
        double a = 1.0, b = 0.0;
        for (int iter = 0; iter < 14; iter++)
        {
            double gA = 0, gB = 0, hAA = 1.0, hBB = 0.5, hAB = 0;
            for (int i = 0; i < n; i++)
            {
                double x = Math.Clamp(calRawLogits[i], -6.0, 6.0);
                double p = Sigmoid(Math.Clamp(a * x + b, -8.0, 8.0));
                double diff = (calY[i] ? 1.0 : 0.0) - p;
                double w = Math.Max(1e-4, p * (1.0 - p));
                gA += diff * x;
                gB += diff;
                hAA += w * x * x;
                hBB += w;
                hAB += w * x;
            }
            gA -= 0.5 * (a - 1.0); // gentle L2 shrinkage toward slope=1
            double det = hAA * hBB - hAB * hAB;
            if (Math.Abs(det) < 1e-10) break;
            double da = (hBB * gA - hAB * gB) / det;
            double db = (-hAB * gA + hAA * gB) / det;
            a = Math.Clamp(a + Math.Clamp(da, -0.8, 0.8), 0.15, 3.0);
            b = Math.Clamp(b + Math.Clamp(db, -0.8, 0.8), -3.0, 3.0);
            if (Math.Abs(da) < 1e-4 && Math.Abs(db) < 1e-4) break;
        }

        // 2. PAVA Monotonic Isotonic Calibration across up to 10 equal-frequency bins
        int numBins = Math.Clamp(n / 18, 3, 10);
        var pairs = new (double Logit, double Y)[n];
        for (int i = 0; i < n; i++) pairs[i] = (calRawLogits[i], calY[i] ? 1.0 : 0.0);
        Array.Sort(pairs, (u, v) => u.Logit.CompareTo(v.Logit));

        var binSum = new double[numBins];
        var binCnt = new int[numBins];
        var binMax = new double[numBins];
        for (int i = 0; i < n; i++)
        {
            int bIdx = Math.Min(numBins - 1, (i * numBins) / n);
            binSum[bIdx] += pairs[i].Y;
            binCnt[bIdx]++;
            binMax[bIdx] = pairs[i].Logit;
        }

        // Pool Adjacent Violators Algorithm (strictly non-decreasing probabilities)
        var blocks = new List<(double Sum, int Cnt, int StartBin, int EndBin)>();
        for (int i = 0; i < numBins; i++)
        {
            blocks.Add((binSum[i], binCnt[i], i, i));
            while (blocks.Count >= 2)
            {
                var last = blocks[^1];
                var prev = blocks[^2];
                double pPrev = prev.Cnt > 0 ? prev.Sum / prev.Cnt : 0.5;
                double pLast = last.Cnt > 0 ? last.Sum / last.Cnt : 0.5;
                if (pPrev > pLast)
                {
                    blocks[^2] = (prev.Sum + last.Sum, prev.Cnt + last.Cnt, prev.StartBin, last.EndBin);
                    blocks.RemoveAt(blocks.Count - 1);
                }
                else break;
            }
        }

        var isoProbs = new double[numBins];
        foreach (var blk in blocks)
        {
            // Light Laplace smoothing around 0.5 prior
            double prob = (blk.Sum + 1.0) / (blk.Cnt + 2.0);
            for (int k = blk.StartBin; k <= blk.EndBin; k++)
                isoProbs[k] = Math.Clamp(prob, 0.03, 0.94);
        }

        return new Calibrator
        {
            PlattA = a,
            PlattB = b,
            IsoBinEdges = binMax,
            IsoBinProbs = isoProbs
        };
    }

    public static SmartMoneyModelMetrics EvaluateOnTestFold(
        string modelName,
        IReadOnlyList<LabeledSample> testSamples,
        IReadOnlyList<double> calibratedProbs,
        Func<LabeledSample, bool> labelSelector)
    {
        int n = testSamples.Count;
        if (n == 0)
            return new SmartMoneyModelMetrics { ModelName = modelName };

        int pos = 0;
        double sumBrier = 0.0;
        for (int i = 0; i < n; i++)
        {
            double y = labelSelector(testSamples[i]) ? 1.0 : 0.0;
            if (y > 0.5) pos++;
            double diff = calibratedProbs[i] - y;
            sumBrier += diff * diff;
        }

        double baseRate = (double)pos / n;
        double brier = sumBrier / n;
        double baseBrier = Math.Max(1e-4, baseRate * (1.0 - baseRate));
        double brierSkillPct = ((baseBrier - brier) / baseBrier) * 100.0;

        // Top-decile precision & Lift over Base Rate
        var idxOrder = Enumerable.Range(0, n).OrderByDescending(i => calibratedProbs[i]).ToArray();
        int topDecileN = Math.Max(5, n / 10);
        int topDecileHits = 0;
        double topDecileNetRetSum = 0.0;
        double topDecileNet60Sum = 0.0; int topDecileNet60Cnt = 0;
        double topDecileEw60Sum = 0.0; int topDecileEw60Cnt = 0;
        int topDecileBo60Hits = 0, topDecileBo60Cnt = 0;
        for (int k = 0; k < Math.Min(topDecileN, n); k++)
        {
            int idx = idxOrder[k];
            if (labelSelector(testSamples[idx])) topDecileHits++;
            topDecileNetRetSum += testSamples[idx].NetCostAdj10dReturnPct;
            if (testSamples[idx].NetCostAdj60dReturnPct.HasValue) { topDecileNet60Sum += testSamples[idx].NetCostAdj60dReturnPct!.Value; topDecileNet60Cnt++; }
            if (testSamples[idx].NetVsEwNifty50060dReturnPct.HasValue) { topDecileEw60Sum += testSamples[idx].NetVsEwNifty50060dReturnPct!.Value; topDecileEw60Cnt++; }
            if (testSamples[idx].Breakout60dHit.HasValue) { if (testSamples[idx].Breakout60dHit!.Value) topDecileBo60Hits++; topDecileBo60Cnt++; }
        }
        int effTopN = Math.Min(topDecileN, n);
        double topDecilePrec = (double)topDecileHits / effTopN;
        double lift = baseRate > 1e-4 ? topDecilePrec / baseRate : 1.0;

        // Precision@Top-5 and Precision@Top-10 per calendar trading day (Section 7)
        int top5Hits = 0, top5Total = 0;
        int top10Hits = 0, top10Total = 0;
        double top5RetSum = 0.0;
        double top5Net60Sum = 0.0; int top5Net60Cnt = 0;
        double top5Ew60Sum = 0.0; int top5Ew60Cnt = 0;
        int top5Bo60Hits = 0, top5Bo60Cnt = 0;

        foreach (var dayGrp in Enumerable.Range(0, n).GroupBy(i => testSamples[i].Date.Date))
        {
            var ranked = dayGrp.OrderByDescending(i => calibratedProbs[i]).ToList();
            int k5 = Math.Min(5, ranked.Count);
            for (int j = 0; j < k5; j++)
            {
                int idx = ranked[j];
                if (labelSelector(testSamples[idx])) top5Hits++;
                top5RetSum += testSamples[idx].NetCostAdj10dReturnPct;
                if (testSamples[idx].NetCostAdj60dReturnPct.HasValue) { top5Net60Sum += testSamples[idx].NetCostAdj60dReturnPct!.Value; top5Net60Cnt++; }
                if (testSamples[idx].NetVsEwNifty50060dReturnPct.HasValue) { top5Ew60Sum += testSamples[idx].NetVsEwNifty50060dReturnPct!.Value; top5Ew60Cnt++; }
                if (testSamples[idx].Breakout60dHit.HasValue) { if (testSamples[idx].Breakout60dHit!.Value) top5Bo60Hits++; top5Bo60Cnt++; }
                top5Total++;
            }
            int k10 = Math.Min(10, ranked.Count);
            for (int j = 0; j < k10; j++)
            {
                if (labelSelector(testSamples[ranked[j]])) top10Hits++;
                top10Total++;
            }
        }

        double net60 = top5Net60Cnt > 0 ? top5Net60Sum / top5Net60Cnt : (topDecileNet60Cnt > 0 ? topDecileNet60Sum / topDecileNet60Cnt : 0.0);
        double ew60 = top5Ew60Cnt > 0 ? top5Ew60Sum / top5Ew60Cnt : (topDecileEw60Cnt > 0 ? topDecileEw60Sum / topDecileEw60Cnt : 0.0);
        double bo60 = top5Bo60Cnt > 0 ? (double)top5Bo60Hits / top5Bo60Cnt * 100.0 : (topDecileBo60Cnt > 0 ? (double)topDecileBo60Hits / topDecileBo60Cnt * 100.0 : 0.0);

        return new SmartMoneyModelMetrics
        {
            ModelName = modelName,
            TestSampleCount = n,
            BaseRatePct = Math.Round((decimal)(baseRate * 100.0), 1),
            BrierScore = Math.Round((decimal)brier, 4),
            BrierSkillVsBaseRatePct = Math.Round((decimal)brierSkillPct, 1),
            TopDecilePrecisionPct = Math.Round((decimal)(topDecilePrec * 100.0), 1),
            LiftOverBaseRate = Math.Round((decimal)lift, 2),
            PrecisionAtTop5PerDayPct = top5Total > 0 ? Math.Round((decimal)((double)top5Hits / top5Total * 100.0), 1) : 0m,
            PrecisionAtTop10PerDayPct = top10Total > 0 ? Math.Round((decimal)((double)top10Hits / top10Total * 100.0), 1) : 0m,
            NetCostAdjAvg10dReturnPct = top5Total > 0
                ? Math.Round((decimal)(top5RetSum / top5Total), 2)
                : Math.Round((decimal)(topDecileNetRetSum / effTopN), 2),
            NetCostAdjAvg60dReturnPct = Math.Round((decimal)net60, 2),
            NetVsEwNifty500Avg60dReturnPct = Math.Round((decimal)ew60, 2),
            Breakout60dHitRatePct = Math.Round((decimal)bo60, 1),
            Top5SampleCount = top5Total,
            Top10SampleCount = top10Total
        };
    }

    /// <summary>
    /// Date-clustered significance test (Section 8): averages net cost-adjusted returns of top-quartile signals
    /// within each unique calendar date so co-moving stocks on the same day count as 1 independent cluster.
    /// </summary>
    public static (int UniqueDates, decimal TStat, decimal PValue) ComputeDateClusteredSignificance(
        IReadOnlyList<LabeledSample> testSamples,
        IReadOnlyList<double> calibratedProbs)
    {
        int n = testSamples.Count;
        if (n < 10) return (0, 0m, 1m);

        var sortedProbs = calibratedProbs.OrderBy(p => p).ToArray();
        double q75 = sortedProbs[(int)(n * 0.75)];

        bool has60d = testSamples.Any(s => s.NetVsEwNifty50060dReturnPct.HasValue || s.NetCostAdj60dReturnPct.HasValue);
        var dayMeans = Enumerable.Range(0, n)
            .Where(i => calibratedProbs[i] >= q75)
            .GroupBy(i => testSamples[i].Date.Date)
            .Select(g => g.Average(i => has60d
                ? (testSamples[i].NetVsEwNifty50060dReturnPct ?? testSamples[i].NetCostAdj60dReturnPct ?? testSamples[i].NetCostAdj10dReturnPct)
                : testSamples[i].NetCostAdj10dReturnPct))
            .ToList();

        int d = dayMeans.Count;
        if (d < 4) return (d, 0m, 1m);

        double mean = dayMeans.Average();
        double varSum = dayMeans.Sum(v => (v - mean) * (v - mean));
        double std = Math.Sqrt(Math.Max(1e-6, varSum / (d - 1)));
        double tStat = mean / (std / Math.Sqrt(d));
        // Normal approximation two-sided p-value (conservative for d >= 10)
        double absT = Math.Abs(tStat);
        double pVal = Math.Clamp(2.0 * (1.0 - NormalCdf(absT)), 0.0001, 1.0);
        return (d, Math.Round((decimal)tStat, 2), Math.Round((decimal)pVal, 4));
    }

    public static List<SmartMoneySegmentBreakdown> ComputeSegmentBreakdown(
        IReadOnlyList<LabeledSample> testSamples,
        IReadOnlyList<double> calibratedProbs,
        Func<LabeledSample, string> segmentSelector,
        Func<LabeledSample, bool> labelSelector)
    {
        var list = new List<SmartMoneySegmentBreakdown>();
        foreach (var grp in Enumerable.Range(0, testSamples.Count).GroupBy(i => segmentSelector(testSamples[i])))
        {
            var idxs = grp.ToList();
            if (idxs.Count < 4) continue;
            int pos = idxs.Count(i => labelSelector(testSamples[i]));
            double baseRate = (double)pos / idxs.Count;

            var top = idxs.OrderByDescending(i => calibratedProbs[i]).Take(Math.Max(3, idxs.Count / 4)).ToList();
            double topPrec = (double)top.Count(i => labelSelector(testSamples[i])) / top.Count;
            double lift = baseRate > 1e-4 ? topPrec / baseRate : 1.0;
            double avgNetRet = top.Average(i => testSamples[i].NetCostAdj10dReturnPct);
            var top60 = top.Where(i => testSamples[i].NetCostAdj60dReturnPct.HasValue).ToList();
            double avgNet60 = top60.Count > 0 ? top60.Average(i => testSamples[i].NetCostAdj60dReturnPct!.Value) : 0.0;
            var topEw60 = top.Where(i => testSamples[i].NetVsEwNifty50060dReturnPct.HasValue).ToList();
            double avgEw60 = topEw60.Count > 0 ? topEw60.Average(i => testSamples[i].NetVsEwNifty50060dReturnPct!.Value) : 0.0;

            list.Add(new SmartMoneySegmentBreakdown
            {
                SegmentName = grp.Key,
                SampleCount = idxs.Count,
                BaseRatePct = Math.Round((decimal)(baseRate * 100.0), 1),
                TopBucketPrecisionPct = Math.Round((decimal)(topPrec * 100.0), 1),
                LiftOverBaseRate = Math.Round((decimal)lift, 2),
                NetCostAdj10dReturnPct = Math.Round((decimal)avgNetRet, 2),
                NetCostAdj60dReturnPct = Math.Round((decimal)avgNet60, 2),
                NetVsEw60dReturnPct = Math.Round((decimal)avgEw60, 2)
            });
        }
        return list.OrderByDescending(x => x.SampleCount).ToList();
    }

    /// <summary>
    /// Runs Shuffled-Label and Permuted-Volume null controls on the exact same train -> calibration -> test split (Section 8).
    /// </summary>
    public static SmartMoneyNullControlReport RunNullControls(
        IReadOnlyList<LabeledSample> trainSamples,
        IReadOnlyList<LabeledSample> calSamples,
        IReadOnlyList<LabeledSample> testSamples,
        SmartMoneyModelMetrics realMetrics,
        Func<LabeledSample, bool> labelSelector)
    {
        if (trainSamples.Count < 25 || calSamples.Count < 15 || testSamples.Count < 15)
        {
            return new SmartMoneyNullControlReport
            {
                RealModelLift = realMetrics.LiftOverBaseRate,
                RealModelBrier = realMetrics.BrierScore,
                PassedNullControls = false,
                Summary = "Insufficient samples for shuffled-label / permuted-volume null controls."
            };
        }

        var rng = new Random(20261207);

        // 1. Shuffled-Label Control: randomly permute training & calibration labels
        var trainX = trainSamples.Select(s => s.Features).ToList();
        var calX = calSamples.Select(s => s.Features).ToList();
        var shufTrainY = trainSamples.Select(labelSelector).OrderBy(_ => rng.Next()).ToList();
        var shufCalY = calSamples.Select(labelSelector).OrderBy(_ => rng.Next()).ToList();

        var shufModel = FitLogisticRegression(trainX, shufTrainY);
        var shufCal = FitPlattAndIsotonicCalibrator(calX.Select(shufModel.PredictLogit).ToList(), shufCalY);
        var shufTestProbs = testSamples.Select(s => shufCal.CalibrateLogit(shufModel.PredictLogit(s.Features))).ToList();
        var shufMetrics = EvaluateOnTestFold("Shuffled-Label Null", testSamples, shufTestProbs, labelSelector);

        // 2. Permuted-Volume Control: permute volume/delivery/churn/flow feature columns across rows (0,1,2,4,5,8,9,10)
        static List<double[]> PermuteVolumeCols(IReadOnlyList<LabeledSample> samples, Random r)
        {
            int m = samples.Count;
            var cloned = samples.Select(s => (double[])s.Features.Clone()).ToList();
            int[] volCols = { 0, 1, 2, 4, 5, 8, 9, 10 };
            foreach (int c in volCols)
            {
                var perm = Enumerable.Range(0, m).OrderBy(_ => r.Next()).ToArray();
                var orig = samples.Select(s => s.Features[c]).ToArray();
                for (int i = 0; i < m; i++) cloned[i][c] = orig[perm[i]];
            }
            return cloned;
        }

        var permTrainX = PermuteVolumeCols(trainSamples, rng);
        var permCalX = PermuteVolumeCols(calSamples, rng);
        var permTestX = PermuteVolumeCols(testSamples, rng);
        var realTrainY = trainSamples.Select(labelSelector).ToList();
        var realCalY = calSamples.Select(labelSelector).ToList();

        var permModel = FitLogisticRegression(permTrainX, realTrainY);
        var permCal = FitPlattAndIsotonicCalibrator(permCalX.Select(permModel.PredictLogit).ToList(), realCalY);
        var permTestProbs = permTestX.Select(x => permCal.CalibrateLogit(permModel.PredictLogit(x))).ToList();
        var permMetrics = EvaluateOnTestFold("Permuted-Volume Null", testSamples, permTestProbs, labelSelector);

        // 3. Single-Feature Autocorrelation Benchmark: Logistic using ONLY DeliveryQtySurge (1D log, col 9)
        // Proves whether the multi-feature model adds genuine value beyond raw 1-day delivery clustering!
        static List<double[]> IsolateSingleCol(IReadOnlyList<LabeledSample> samples, int colIdx)
        {
            var res = new List<double[]>(samples.Count);
            foreach (var s in samples)
            {
                var v = new double[FeatureDim];
                v[colIdx] = s.Features[colIdx];
                res.Add(v);
            }
            return res;
        }
        var oneTrainX = IsolateSingleCol(trainSamples, 9);
        var oneCalX = IsolateSingleCol(calSamples, 9);
        var oneTestX = IsolateSingleCol(testSamples, 9);
        var oneModel = FitLogisticRegression(oneTrainX, realTrainY);
        var oneCal = FitPlattAndIsotonicCalibrator(oneCalX.Select(oneModel.PredictLogit).ToList(), realCalY);
        var oneTestProbs = oneTestX.Select(x => oneCal.CalibrateLogit(oneModel.PredictLogit(x))).ToList();
        var oneMetrics = EvaluateOnTestFold("1-Feature DelivQty Baseline", testSamples, oneTestProbs, labelSelector);

        bool beatsShuffled = realMetrics.LiftOverBaseRate > shufMetrics.LiftOverBaseRate + 0.04m
                             || realMetrics.BrierScore < shufMetrics.BrierScore - 0.002m;
        bool beatsPermuted = realMetrics.LiftOverBaseRate >= permMetrics.LiftOverBaseRate
                             && realMetrics.BrierScore <= permMetrics.BrierScore + 0.004m;
        bool beatsSingleDeliv = realMetrics.LiftOverBaseRate > oneMetrics.LiftOverBaseRate + 0.05m
                                || realMetrics.BrierScore < oneMetrics.BrierScore - 0.0005m;
        bool passed = beatsShuffled && beatsPermuted;

        string singleNote = $"1-Feature DelivQty-Only baseline: {oneMetrics.LiftOverBaseRate:F2}x (P@Top5 {oneMetrics.PrecisionAtTop5PerDayPct:F1}%, Brier {oneMetrics.BrierScore:F4}) -> {(beatsSingleDeliv ? "BEATEN by multi-feature model" : "NOT beaten — mostly delivery clustering")}";
        string summary = passed
            ? $"PASS: Real lift {realMetrics.LiftOverBaseRate:F2}x (Brier {realMetrics.BrierScore:F4}) beats Shuffled-Label ({shufMetrics.LiftOverBaseRate:F2}x) and Permuted-Volume ({permMetrics.LiftOverBaseRate:F2}x) · {singleNote}."
            : $"CAUTION: Real lift {realMetrics.LiftOverBaseRate:F2}x (Brier {realMetrics.BrierScore:F4}) did not decisively beat Shuffled-Label ({shufMetrics.LiftOverBaseRate:F2}x) or Permuted-Volume ({permMetrics.LiftOverBaseRate:F2}x) · {singleNote}.";

        return new SmartMoneyNullControlReport
        {
            RealModelLift = realMetrics.LiftOverBaseRate,
            RealModelBrier = realMetrics.BrierScore,
            ShuffledLabelLift = shufMetrics.LiftOverBaseRate,
            ShuffledLabelBrier = shufMetrics.BrierScore,
            PermutedVolumeLift = permMetrics.LiftOverBaseRate,
            PermutedVolumeBrier = permMetrics.BrierScore,
            SingleDeliveryFeatureLift = oneMetrics.LiftOverBaseRate,
            SingleDeliveryFeatureBrier = oneMetrics.BrierScore,
            SingleDeliveryFeatureP5Pct = oneMetrics.PrecisionAtTop5PerDayPct,
            BeatsSingleDeliveryFeature = beatsSingleDeliv,
            PassedNullControls = passed,
            Summary = summary
        };
    }

    private static (int Feature, double Threshold, double Gain) FindBestSplit(
        IReadOnlyList<double[]> X,
        IReadOnlyList<int> indices,
        double[] g,
        double[] h,
        double[][] thresholds,
        double lambda,
        double minChildH,
        double minLeafBound,
        double maxLeafBound)
    {
        if (indices.Count < 16) return (0, 0.0, 0.0);

        double totalG = 0.0, totalH = 0.0;
        foreach (int i in indices) { totalG += g[i]; totalH += h[i]; }
        double parentScore = (totalG * totalG) / (totalH + lambda);

        int bestF = 0;
        double bestThr = 0.0;
        double bestGain = 0.0;

        for (int f = 0; f < FeatureDim; f++)
        {
            int mono = MonotoneConstraints[f];
            var thrs = thresholds[f];
            for (int t = 0; t < thrs.Length; t++)
            {
                double thr = thrs[t];
                double lg = 0.0, lh = 0.0;
                foreach (int i in indices)
                {
                    if (X[i][f] <= thr) { lg += g[i]; lh += h[i]; }
                }
                double rg = totalG - lg;
                double rh = totalH - lh;
                if (lh < minChildH || rh < minChildH) continue;

                // Enforce monotonic constraint: compute candidate child leaf weights
                double wL = Math.Clamp(-lg / (lh + lambda), minLeafBound, maxLeafBound);
                double wR = Math.Clamp(-rg / (rh + lambda), minLeafBound, maxLeafBound);
                if (mono > 0 && wL > wR + 1e-9) continue;
                if (mono < 0 && wL < wR - 1e-9) continue;

                double gain = 0.5 * ((lg * lg) / (lh + lambda) + (rg * rg) / (rh + lambda) - parentScore);
                if (gain > bestGain)
                {
                    bestGain = gain;
                    bestF = f;
                    bestThr = thr;
                }
            }
        }

        return (bestF, bestThr, bestGain);
    }

    private static double ComputeLeafWeight(IEnumerable<int> indices, double[] g, double[] h, double lambda)
    {
        double sg = 0.0, sh = 0.0;
        foreach (int i in indices) { sg += g[i]; sh += h[i]; }
        return Math.Clamp(-sg / (sh + lambda), -1.8, 1.8);
    }

    private static bool SolveLinearSystem(double[,] a, double[] b, out double[] x)
    {
        int n = b.Length;
        x = new double[n];
        var m = new double[n, n + 1];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++) m[i, j] = a[i, j];
            m[i, n] = b[i];
        }

        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            double maxVal = Math.Abs(m[col, col]);
            for (int r = col + 1; r < n; r++)
            {
                double v = Math.Abs(m[r, col]);
                if (v > maxVal) { maxVal = v; pivot = r; }
            }
            if (maxVal < 1e-11) return false;
            if (pivot != col)
            {
                for (int c = col; c <= n; c++)
                    (m[col, c], m[pivot, c]) = (m[pivot, c], m[col, c]);
            }
            double diag = m[col, col];
            for (int c = col; c <= n; c++) m[col, c] /= diag;
            for (int r = 0; r < n; r++)
            {
                if (r == col) continue;
                double factor = m[r, col];
                if (Math.Abs(factor) < 1e-14) continue;
                for (int c = col; c <= n; c++) m[r, c] -= factor * m[col, c];
            }
        }
        for (int i = 0; i < n; i++) x[i] = m[i, n];
        return true;
    }

    private static double Sigmoid(double z) => 1.0 / (1.0 + Math.Exp(-z));

    private static double NormalCdf(double x)
    {
        // Abramowitz & Stegun 7.1.26 erf approximation
        double t = 1.0 / (1.0 + 0.2316419 * Math.Abs(x));
        double d = 0.3989422804014327 * Math.Exp(-0.5 * x * x);
        double poly = t * (0.319381530 + t * (-0.356563782 + t * (1.781477937 + t * (-1.821255978 + t * 1.330274429))));
        double cdf = 1.0 - d * poly;
        return x >= 0 ? cdf : 1.0 - cdf;
    }
}
