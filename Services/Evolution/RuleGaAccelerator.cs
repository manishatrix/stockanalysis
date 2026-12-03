using System.Numerics;
using System.Runtime.CompilerServices;
using ILGPU;
using ILGPU.Runtime;
using ILGPU.Runtime.Cuda;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

/// <summary>
/// Compact CSR (Compressed Sparse Row) FP32 panel of eligible stocks per day.
/// Shared by both the zero-allocation AVX2 SIMD CPU evaluator and the ILGPU CUDA GPU kernel.
/// Fits 27 years (6,700 days) x 559 stocks in ~145 MB of RAM/VRAM (< 3% of RTX 3050 6GB).
/// </summary>
public sealed class PackedRulePanel
{
    public int NumDays { get; init; }
    public int NumStocks { get; init; }
    public int NumSectors { get; init; }

    // CSR index into packed eligible entries per day: [DayOffsets[d] .. DayOffsets[d + 1])
    public int[] DayOffsets { get; init; } = Array.Empty<int>();
    public int[] PStockId { get; init; } = Array.Empty<int>();
    public int[] PSectorId { get; init; } = Array.Empty<int>();
    public float[] PFeat0 { get; init; } = Array.Empty<float>(); // mom20
    public float[] PFeat1 { get; init; } = Array.Empty<float>(); // mom60
    public float[] PFeat2 { get; init; } = Array.Empty<float>(); // rs60
    public float[] PFeat3 { get; init; } = Array.Empty<float>(); // rev5
    public float[] PFeat4 { get; init; } = Array.Empty<float>(); // trend
    public float[] PFeat5 { get; init; } = Array.Empty<float>(); // lowvol
    public float[] PFeat6 { get; init; } = Array.Empty<float>(); // volsurge
    public float[] PInvAtr { get; init; } = Array.Empty<float>();
    public float[] PPerSideCost { get; init; } = Array.Empty<float>();

    // Dense [d * NumStocks + s] FP32 lookup tables for held-position stop checks & open-to-open returns
    public float[] OpenF { get; init; } = Array.Empty<float>();
    public float[] CloseF { get; init; } = Array.Empty<float>();
    public float[] Atr14F { get; init; } = Array.Empty<float>();
    public byte[] LowerLiqByte { get; init; } = Array.Empty<byte>();

    // 1D [NumDays] macro series
    public byte[] BenchBelowSma100Byte { get; init; } = Array.Empty<byte>();
    public float[] DailyRfF { get; init; } = Array.Empty<float>();
    public float[] EraBaseCostF { get; init; } = Array.Empty<float>();
}

public sealed class ComputeDeviceStatus
{
    public bool CudaAvailable { get; init; }
    public string GpuName { get; init; } = "None";
    public long GpuMemoryMb { get; init; }
    public int GpuMultiprocessors { get; init; }
    public string CpuSimdDescription { get; init; } = string.Empty;
    public string ActiveDefaultBackend { get; init; } = string.Empty;
}

public interface IRuleGaAccelerator : IDisposable
{
    ComputeDeviceStatus DeviceStatus { get; }
    bool IsGpuAvailable { get; }
    RuleGaEvalSession CreateSession(PackedRulePanel panel, string computeMode);
}

/// <summary>
/// Manages a single walk-forward run's evaluation session (either CUDA GPU with persistent VRAM panel
/// or zero-allocation AVX2 SIMD CPU). Disposing releases temporary VRAM buffers cleanly.
/// </summary>
public sealed class RuleGaEvalSession : IDisposable
{
    private readonly PackedRulePanel _panel;
    private readonly RuleGaAccelerator _owner;
    private readonly bool _useGpu;

    // Persistent VRAM panel buffers (allocated ONCE per walk-forward run when _useGpu == true)
    private MemoryBuffer1D<int, Stride1D.Dense>? _dDayOffsets;
    private MemoryBuffer1D<int, Stride1D.Dense>? _dPStockId;
    private MemoryBuffer1D<int, Stride1D.Dense>? _dPSectorId;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dPFeat0;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dPFeat1;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dPFeat2;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dPFeat3;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dPFeat4;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dPFeat5;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dPFeat6;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dPInvAtr;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dPPerSideCost;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dOpenF;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dCloseF;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dAtr14F;
    private MemoryBuffer1D<byte, Stride1D.Dense>? _dLowerLiq;
    private MemoryBuffer1D<byte, Stride1D.Dense>? _dBenchBelow;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dDailyRf;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dEraBaseCost;

    // Reusable per-batch VRAM scratch buffers (zero per-generation GPU allocations!)
    private int _capBatch;
    private int _capWindowDays;
    private MemoryBuffer1D<float, Stride1D.Dense>? _dGenomes;      // [batch * 12]
    private MemoryBuffer1D<int, Stride1D.Dense>? _dSubFolds;       // [maxFolds * 2]
    private MemoryBuffer1D<float, Stride1D.Dense>? _dOutFitness;   // [batch]
    private MemoryBuffer1D<float, Stride1D.Dense>? _dDailyRets;    // [batch * capWindowDays]
    private MemoryBuffer1D<int, Stride1D.Dense>? _dTopStock;       // [batch * 76]
    private MemoryBuffer1D<int, Stride1D.Dense>? _dTopEntry;       // [batch * 76]
    private MemoryBuffer1D<float, Stride1D.Dense>? _dTopScore;     // [batch * 76]
    private MemoryBuffer1D<int, Stride1D.Dense>? _dHoldStock;      // [batch * 32]
    private MemoryBuffer1D<int, Stride1D.Dense>? _dHoldSector;     // [batch * 32]
    private MemoryBuffer1D<float, Stride1D.Dense>? _dHoldWeight;   // [batch * 32]
    private MemoryBuffer1D<float, Stride1D.Dense>? _dHoldEntryPx;  // [batch * 32]
    private MemoryBuffer1D<float, Stride1D.Dense>? _dHoldStopPx;   // [batch * 32]
    private MemoryBuffer1D<int, Stride1D.Dense>? _dSectorCounts;   // [batch * 64]
    private MemoryBuffer1D<float, Stride1D.Dense>? _dWinTrades;    // [batch * 512]
    private MemoryBuffer1D<float, Stride1D.Dense>? _dFoldSharpes;  // [batch * 12]

    private bool _disposed;

    public bool UsesGpu => _useGpu;
    public string BackendDescription { get; }

    internal RuleGaEvalSession(RuleGaAccelerator owner, PackedRulePanel panel, bool useGpu)
    {
        _owner = owner;
        _panel = panel;
        _useGpu = useGpu && owner.CudaAccelerator != null;

        if (_useGpu)
        {
            try
            {
                UploadPanelToGpu();
                BackendDescription = $"CUDA GPU: {owner.DeviceStatus.GpuName} ({owner.DeviceStatus.GpuMemoryMb} MiB VRAM · FP32)";
            }
            catch
            {
                ReleaseGpuBuffers();
                _useGpu = false;
                BackendDescription = $"CPU {owner.DeviceStatus.CpuSimdDescription} (GPU Fallback)";
            }
        }
        else
        {
            BackendDescription = $"CPU {owner.DeviceStatus.CpuSimdDescription}";
        }
    }

    private void UploadPanelToGpu()
    {
        var acc = _owner.CudaAccelerator!;
        _dDayOffsets = acc.Allocate1D(_panel.DayOffsets);
        _dPStockId = acc.Allocate1D(_panel.PStockId.Length > 0 ? _panel.PStockId : new int[1]);
        _dPSectorId = acc.Allocate1D(_panel.PSectorId.Length > 0 ? _panel.PSectorId : new int[1]);
        _dPFeat0 = acc.Allocate1D(_panel.PFeat0.Length > 0 ? _panel.PFeat0 : new float[1]);
        _dPFeat1 = acc.Allocate1D(_panel.PFeat1.Length > 0 ? _panel.PFeat1 : new float[1]);
        _dPFeat2 = acc.Allocate1D(_panel.PFeat2.Length > 0 ? _panel.PFeat2 : new float[1]);
        _dPFeat3 = acc.Allocate1D(_panel.PFeat3.Length > 0 ? _panel.PFeat3 : new float[1]);
        _dPFeat4 = acc.Allocate1D(_panel.PFeat4.Length > 0 ? _panel.PFeat4 : new float[1]);
        _dPFeat5 = acc.Allocate1D(_panel.PFeat5.Length > 0 ? _panel.PFeat5 : new float[1]);
        _dPFeat6 = acc.Allocate1D(_panel.PFeat6.Length > 0 ? _panel.PFeat6 : new float[1]);
        _dPInvAtr = acc.Allocate1D(_panel.PInvAtr.Length > 0 ? _panel.PInvAtr : new float[1]);
        _dPPerSideCost = acc.Allocate1D(_panel.PPerSideCost.Length > 0 ? _panel.PPerSideCost : new float[1]);

        _dOpenF = acc.Allocate1D(_panel.OpenF);
        _dCloseF = acc.Allocate1D(_panel.CloseF);
        _dAtr14F = acc.Allocate1D(_panel.Atr14F);
        _dLowerLiq = acc.Allocate1D(_panel.LowerLiqByte);
        _dBenchBelow = acc.Allocate1D(_panel.BenchBelowSma100Byte);
        _dDailyRf = acc.Allocate1D(_panel.DailyRfF);
        _dEraBaseCost = acc.Allocate1D(_panel.EraBaseCostF);
        acc.Synchronize();
    }

    private void EnsureBatchScratch(int batchSize, int windowDays)
    {
        if (batchSize <= _capBatch && windowDays <= _capWindowDays) return;

        ReleaseScratchBuffers();
        var acc = _owner.CudaAccelerator!;
        _capBatch = Math.Max(batchSize, _capBatch);
        _capWindowDays = Math.Max(windowDays, Math.Max(256, _capWindowDays));

        _dGenomes = acc.Allocate1D<float>(_capBatch * 12);
        _dSubFolds = acc.Allocate1D<int>(24); // up to 12 sub-folds (start, end)
        _dOutFitness = acc.Allocate1D<float>(_capBatch);
        _dDailyRets = acc.Allocate1D<float>(_capBatch * _capWindowDays);
        _dTopStock = acc.Allocate1D<int>(_capBatch * 76);
        _dTopEntry = acc.Allocate1D<int>(_capBatch * 76);
        _dTopScore = acc.Allocate1D<float>(_capBatch * 76);
        _dHoldStock = acc.Allocate1D<int>(_capBatch * 32);
        _dHoldSector = acc.Allocate1D<int>(_capBatch * 32);
        _dHoldWeight = acc.Allocate1D<float>(_capBatch * 32);
        _dHoldEntryPx = acc.Allocate1D<float>(_capBatch * 32);
        _dHoldStopPx = acc.Allocate1D<float>(_capBatch * 32);
        _dSectorCounts = acc.Allocate1D<int>(_capBatch * 64);
        _dWinTrades = acc.Allocate1D<float>(_capBatch * 512);
        _dFoldSharpes = acc.Allocate1D<float>(_capBatch * 12);
    }

    /// <summary>
    /// Evaluates a full batch of genomes on [startDay, endDay) using either the RTX 3050 CUDA kernel
    /// or the zero-allocation AVX2 SIMD CPU evaluator.
    /// </summary>
    public double[] EvaluateBatchFitness(
        IReadOnlyList<Nifty500RuleGenome> genomes,
        int startDay,
        int endDay,
        IReadOnlyList<(int Start, int End)> subFolds,
        Nifty500RuleGaConfig cfg,
        int minRoundTrips,
        CancellationToken ct)
    {
        if (genomes.Count == 0) return Array.Empty<double>();

        if (_useGpu && _owner.CudaKernel != null)
        {
            return EvaluateBatchOnCuda(genomes, startDay, endDay, subFolds, cfg, minRoundTrips);
        }

        return EvaluateBatchCpuAvx2(_panel, genomes, startDay, endDay, subFolds, cfg, minRoundTrips, ct);
    }

    /// <summary>
    /// Evaluates a batch of genomes on a validation slice (Sharpe - 0.35 * MaxDD).
    /// </summary>
    public double[] EvaluateBatchValidationScore(
        IReadOnlyList<Nifty500RuleGenome> genomes,
        int startDay,
        int endDay,
        Nifty500RuleGaConfig cfg,
        CancellationToken ct)
    {
        if (genomes.Count == 0) return Array.Empty<double>();
        var singleFold = new[] { (startDay, endDay) };

        if (_useGpu && _owner.CudaKernel != null)
        {
            return EvaluateBatchOnCuda(genomes, startDay, endDay, singleFold, cfg, minRoundTrips: 0, isValidationMode: true);
        }

        return EvaluateBatchCpuAvx2(_panel, genomes, startDay, endDay, singleFold, cfg, minRoundTrips: 0, ct, isValidationMode: true);
    }

    private double[] EvaluateBatchOnCuda(
        IReadOnlyList<Nifty500RuleGenome> genomes,
        int startDay,
        int endDay,
        IReadOnlyList<(int Start, int End)> subFolds,
        Nifty500RuleGaConfig cfg,
        int minRoundTrips,
        bool isValidationMode = false)
    {
        int batch = genomes.Count;
        int winLen = Math.Max(1, endDay - startDay);
        int nFolds = Math.Min(12, subFolds.Count);

        var acc = _owner.CudaAccelerator!;
        lock (_owner.GpuExecutionLock)
        {
            EnsureBatchScratch(batch, winLen);

            var flatGenomes = new float[batch * 12];
            for (int g = 0; g < batch; g++)
            {
                var gm = genomes[g];
                int b = g * 12;
                flatGenomes[b + 0] = (float)gm.WMom20;
                flatGenomes[b + 1] = (float)gm.WMom60;
                flatGenomes[b + 2] = (float)gm.WRs60;
                flatGenomes[b + 3] = (float)gm.WRev5;
                flatGenomes[b + 4] = (float)gm.WTrend;
                flatGenomes[b + 5] = (float)gm.WLowVol;
                flatGenomes[b + 6] = (float)gm.WVolSurge;
                flatGenomes[b + 7] = gm.K;
                flatGenomes[b + 8] = gm.R;
                flatGenomes[b + 9] = (float)gm.StopAtr;
                flatGenomes[b + 10] = (float)gm.RankBuffer;
                flatGenomes[b + 11] = (float)gm.RegimeExposure;
            }

            var flatFolds = new int[24];
            for (int f = 0; f < nFolds; f++)
            {
                flatFolds[f * 2] = subFolds[f].Start;
                flatFolds[f * 2 + 1] = subFolds[f].End;
            }

            _dGenomes!.View.SubView(0, batch * 12).CopyFromCPU(flatGenomes);
            _dSubFolds!.CopyFromCPU(flatFolds);

            var panelViews = new GpuPanelViews(
                _dDayOffsets!.View,
                _dPStockId!.View,
                _dPSectorId!.View,
                _dPFeat0!.View,
                _dPFeat1!.View,
                _dPFeat2!.View,
                _dPFeat3!.View,
                _dPFeat4!.View,
                _dPFeat5!.View,
                _dPFeat6!.View,
                _dPInvAtr!.View,
                _dPPerSideCost!.View,
                _dOpenF!.View,
                _dCloseF!.View,
                _dAtr14F!.View,
                _dLowerLiq!.View,
                _dBenchBelow!.View,
                _dDailyRf!.View,
                _dEraBaseCost!.View);

            var scratchViews = new GpuScratchViews(
                _dGenomes!.View,
                _dSubFolds!.View,
                _dOutFitness!.View,
                _dDailyRets!.View,
                _dTopStock!.View,
                _dTopEntry!.View,
                _dTopScore!.View,
                _dHoldStock!.View,
                _dHoldSector!.View,
                _dHoldWeight!.View,
                _dHoldEntryPx!.View,
                _dHoldStopPx!.View,
                _dSectorCounts!.View,
                _dWinTrades!.View,
                _dFoldSharpes!.View);

            var simParams = new GpuSimParams(
                _panel.NumDays,
                _panel.NumStocks,
                Math.Min(64, Math.Max(1, _panel.NumSectors)),
                startDay,
                endDay,
                _capWindowDays,
                nFolds,
                minRoundTrips,
                (float)cfg.MaxSingleStockWeight,
                (float)cfg.MaxSectorWeight,
                (float)cfg.TurnoverCapAnnual,
                (float)cfg.TurnoverPenaltyWeight,
                cfg.UseInverseAtrWeighting ? 1 : 0,
                isValidationMode ? 1 : 0);

            _owner.CudaKernel!(batch, panelViews, scratchViews, simParams);
            acc.Synchronize();

            var outF = new float[batch];
            _dOutFitness!.View.SubView(0, batch).CopyToCPU(outF);

            var result = new double[batch];
            for (int i = 0; i < batch; i++) result[i] = outF[i];
            return result;
        }
    }

    // ==================== ZERO-ALLOCATION AVX2 SIMD CPU EVALUATOR ====================

    private sealed class CpuThreadScratch
    {
        public float[] Scores;
        public int[] TopStock = new int[76];
        public int[] TopEntry = new int[76];
        public float[] TopScore = new float[76];
        public int[] HoldStock = new int[32];
        public int[] HoldSector = new int[32];
        public float[] HoldWeight = new float[32];
        public float[] HoldEntryPx = new float[32];
        public float[] HoldStopPx = new float[32];
        public int[] NextHoldStock = new int[32];
        public int[] NextHoldSector = new int[32];
        public float[] NextHoldWeight = new float[32];
        public float[] NextHoldEntryPx = new float[32];
        public float[] NextHoldStopPx = new float[32];
        public int[] NextHoldEntryIdx = new int[32];
        public float[] NextHoldOldWeight = new float[32];
        public int[] SectorCounts = new int[64];
        public float[] DailyRets;
        public float[] WinTrades = new float[1024];
        public float[] FoldSharpes = new float[12];

        public CpuThreadScratch(int numStocks, int windowDays)
        {
            Scores = new float[Math.Max(64, numStocks + 16)];
            DailyRets = new float[Math.Max(64, windowDays)];
        }
    }

    public static double[] EvaluateBatchCpuAvx2(
        PackedRulePanel panel,
        IReadOnlyList<Nifty500RuleGenome> genomes,
        int startDay,
        int endDay,
        IReadOnlyList<(int Start, int End)> subFolds,
        Nifty500RuleGaConfig cfg,
        int minRoundTrips,
        CancellationToken ct,
        bool isValidationMode = false)
    {
        int batch = genomes.Count;
        int winLen = Math.Max(1, endDay - startDay);
        var results = new double[batch];

        Parallel.For(
            0,
            batch,
            new ParallelOptions { CancellationToken = ct },
            () => new CpuThreadScratch(panel.NumStocks, winLen),
            (gIdx, _, sc) =>
            {
                results[gIdx] = EvaluateSingleGenomeCpuAvx2(panel, genomes[gIdx], startDay, endDay, subFolds, cfg, minRoundTrips, isValidationMode, sc);
                return sc;
            },
            _ => { });

        return results;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static double EvaluateSingleGenomeCpuAvx2(
        PackedRulePanel p,
        Nifty500RuleGenome g,
        int startDay,
        int endDay,
        IReadOnlyList<(int Start, int End)> subFolds,
        Nifty500RuleGaConfig cfg,
        int minRoundTrips,
        bool isValidationMode,
        CpuThreadScratch sc)
    {
        int S = p.NumStocks;
        int numSec = Math.Min(64, Math.Max(1, p.NumSectors));
        int len = endDay - startDay;
        if (len < 5) return -1_000_000.0;

        float w0 = (float)g.WMom20, w1 = (float)g.WMom60, w2 = (float)g.WRs60, w3 = (float)g.WRev5,
              w4 = (float)g.WTrend, w5 = (float)g.WLowVol, w6 = (float)g.WVolSurge;
        int K = Math.Clamp(g.K, 10, 30);
        int R = Math.Clamp(g.R, 5, 21);
        int bufLim = Math.Clamp((int)Math.Round(g.RankBuffer * K), K, 75);
        float stopMult = (float)g.StopAtr;
        float bearExp = (float)g.RegimeExposure;
        float maxStockW = (float)cfg.MaxSingleStockWeight;
        int maxPerSector = Math.Max(1, (int)Math.Floor(K * cfg.MaxSectorWeight));
        bool invAtr = cfg.UseInverseAtrWeighting;

        var vw0 = new Vector<float>(w0);
        var vw1 = new Vector<float>(w1);
        var vw2 = new Vector<float>(w2);
        var vw3 = new Vector<float>(w3);
        var vw4 = new Vector<float>(w4);
        var vw5 = new Vector<float>(w5);
        var vw6 = new Vector<float>(w6);
        int vecLen = Vector<float>.Count;

        int holdCount = 0;
        int daysSinceRebal = R;
        float totalTurnover = 0f;
        int totalRoundTrips = 0;
        int winCount = 0;
        float totalWinProfit = 0f;

        var scores = sc.Scores;
        var topStock = sc.TopStock;
        var topEntry = sc.TopEntry;
        var topScore = sc.TopScore;
        var holdStock = sc.HoldStock;
        var holdSector = sc.HoldSector;
        var holdWeight = sc.HoldWeight;
        var holdEntryPx = sc.HoldEntryPx;
        var holdStopPx = sc.HoldStopPx;
        var dailyRets = sc.DailyRets;
        var secCounts = sc.SectorCounts;
        var winTrades = sc.WinTrades;

        for (int d = startDay; d < endDay; d++)
        {
            int idxOut = d - startDay;
            int execDay = d + 1;
            int nextDay = d + 2;
            if (nextDay >= p.NumDays)
            {
                dailyRets[idxOut] = 0f;
                continue;
            }

            int rowSig = d * S;
            int rowExec = execDay * S;
            int rowNext = nextDay * S;
            float baseCost = p.EraBaseCostF[d];
            float txCostToday = 0f;

            // 1. ATR stop check on close[d] -> exit at open[d+1]
            for (int h = holdCount - 1; h >= 0; h--)
            {
                int s = holdStock[h];
                float cSig = p.CloseF[rowSig + s];
                if (cSig <= 0f || cSig <= holdStopPx[h])
                {
                    float exitO = p.OpenF[rowExec + s];
                    if (exitO <= 0f) exitO = cSig;
                    float perSide = baseCost + (p.LowerLiqByte[rowSig + s] != 0 ? 0.0010f : 0f);
                    float w = holdWeight[h];
                    txCostToday += w * perSide;
                    totalTurnover += w;
                    if (holdEntryPx[h] > 0f && exitO > 0f)
                    {
                        float trRet = ((exitO - holdEntryPx[h]) / holdEntryPx[h]) - (2f * perSide);
                        totalRoundTrips++;
                        if (trRet > 0f)
                        {
                            totalWinProfit += trRet;
                            if (winCount < winTrades.Length) winTrades[winCount++] = trRet;
                        }
                    }
                    // Swap-remove
                    holdCount--;
                    if (h < holdCount)
                    {
                        holdStock[h] = holdStock[holdCount];
                        holdSector[h] = holdSector[holdCount];
                        holdWeight[h] = holdWeight[holdCount];
                        holdEntryPx[h] = holdEntryPx[holdCount];
                        holdStopPx[h] = holdStopPx[holdCount];
                    }
                }
            }

            // 2. Rebalance every R days using AVX2 SIMD scoring + O(N) partial top-bufLim selection
            if (daysSinceRebal >= R)
            {
                daysSinceRebal = 0;
                int eStart = p.DayOffsets[d];
                int eEnd = p.DayOffsets[d + 1];
                int count = eEnd - eStart;

                if (count > 0)
                {
                    // AVX2 SIMD vectorized scoring (8 stocks/instruction on Ryzen 5600GT)
                    int i = 0;
                    for (; i <= count - vecLen; i += vecLen)
                    {
                        int off = eStart + i;
                        var v = new Vector<float>(p.PFeat0, off) * vw0
                              + new Vector<float>(p.PFeat1, off) * vw1
                              + new Vector<float>(p.PFeat2, off) * vw2
                              + new Vector<float>(p.PFeat3, off) * vw3
                              + new Vector<float>(p.PFeat4, off) * vw4
                              + new Vector<float>(p.PFeat5, off) * vw5
                              + new Vector<float>(p.PFeat6, off) * vw6;
                        v.CopyTo(scores, i);
                    }
                    for (; i < count; i++)
                    {
                        int off = eStart + i;
                        scores[i] = w0 * p.PFeat0[off] + w1 * p.PFeat1[off] + w2 * p.PFeat2[off]
                                  + w3 * p.PFeat3[off] + w4 * p.PFeat4[off] + w5 * p.PFeat5[off] + w6 * p.PFeat6[off];
                    }

                    // Partial Top-bufLim selection (sorted descending, O(N) average — skips full 500-stock sort!)
                    int topN = 0;
                    float minTop = -1e9f;
                    for (int k = 0; k < count; k++)
                    {
                        float val = scores[k];
                        if (topN == bufLim && val <= minTop) continue;

                        int pos = topN < bufLim ? topN++ : bufLim - 1;
                        while (pos > 0 && val > topScore[pos - 1])
                        {
                            topScore[pos] = topScore[pos - 1];
                            topStock[pos] = topStock[pos - 1];
                            topEntry[pos] = topEntry[pos - 1];
                            pos--;
                        }
                        topScore[pos] = val;
                        topStock[pos] = p.PStockId[eStart + k];
                        topEntry[pos] = eStart + k;
                        minTop = topScore[topN - 1];
                    }

                    Array.Clear(secCounts, 0, numSec);

                    // Keep existing holdings still inside topN (<= rank_buffer * K), sell the rest
                    int nextCount = 0;
                    var nStock = sc.NextHoldStock;
                    var nSector = sc.NextHoldSector;
                    var nWeight = sc.NextHoldWeight;
                    var nEntryPx = sc.NextHoldEntryPx;
                    var nStopPx = sc.NextHoldStopPx;
                    var nEntryIdx = sc.NextHoldEntryIdx;
                    var nOldW = sc.NextHoldOldWeight;

                    for (int h = 0; h < holdCount; h++)
                    {
                        int s = holdStock[h];
                        int foundTop = -1;
                        for (int t = 0; t < topN; t++)
                        {
                            if (topStock[t] == s) { foundTop = t; break; }
                        }

                        if (foundTop >= 0 && nextCount < K)
                        {
                            int sid = holdSector[h];
                            if (sid < numSec) secCounts[sid]++;
                            nStock[nextCount] = s;
                            nSector[nextCount] = sid;
                            nEntryPx[nextCount] = holdEntryPx[h];
                            nStopPx[nextCount] = holdStopPx[h];
                            nEntryIdx[nextCount] = topEntry[foundTop];
                            nOldW[nextCount] = holdWeight[h];
                            nextCount++;
                        }
                        else
                        {
                            float exitO = p.OpenF[rowExec + s];
                            if (exitO <= 0f) exitO = p.CloseF[rowSig + s];
                            float perSide = baseCost + (p.LowerLiqByte[rowSig + s] != 0 ? 0.0010f : 0f);
                            float w = holdWeight[h];
                            txCostToday += w * perSide;
                            totalTurnover += w;
                            if (holdEntryPx[h] > 0f && exitO > 0f)
                            {
                                float trRet = ((exitO - holdEntryPx[h]) / holdEntryPx[h]) - (2f * perSide);
                                totalRoundTrips++;
                                if (trRet > 0f)
                                {
                                    totalWinProfit += trRet;
                                    if (winCount < winTrades.Length) winTrades[winCount++] = trRet;
                                }
                            }
                        }
                    }

                    // Fill open slots up to K respecting sector cap (25%)
                    for (int t = 0; t < topN && nextCount < K; t++)
                    {
                        int s = topStock[t];
                        bool exists = false;
                        for (int j = 0; j < nextCount; j++) { if (nStock[j] == s) { exists = true; break; } }
                        if (exists) continue;

                        int eIdx = topEntry[t];
                        int sid = p.PSectorId[eIdx];
                        if (sid < numSec && secCounts[sid] >= maxPerSector) continue;
                        if (sid < numSec) secCounts[sid]++;

                        float entryO = p.OpenF[rowExec + s];
                        float atr = p.Atr14F[rowSig + s];
                        if (atr <= 0f) atr = entryO * 0.02f;

                        nStock[nextCount] = s;
                        nSector[nextCount] = sid;
                        nEntryPx[nextCount] = entryO;
                        nStopPx[nextCount] = entryO - (stopMult * atr);
                        nEntryIdx[nextCount] = eIdx;
                        nOldW[nextCount] = 0f;
                        nextCount++;
                    }

                    // Compute target weights (1/ATR or equal) scaled by regime exposure
                    float grossExp = p.BenchBelowSma100Byte[d] != 0 ? bearExp : 1.0f;
                    float sumInvAtr = 0f;
                    for (int j = 0; j < nextCount; j++)
                    {
                        sumInvAtr += invAtr ? p.PInvAtr[nEntryIdx[j]] : 1f;
                    }

                    holdCount = 0;
                    if (sumInvAtr > 0f && grossExp > 0f)
                    {
                        for (int j = 0; j < nextCount; j++)
                        {
                            float rw = invAtr ? p.PInvAtr[nEntryIdx[j]] : 1f;
                            float tw = grossExp * (rw / sumInvAtr);
                            if (tw > maxStockW) tw = maxStockW;
                            float deltaW = MathF.Abs(tw - nOldW[j]);
                            if (deltaW > 1e-5f)
                            {
                                txCostToday += deltaW * p.PPerSideCost[nEntryIdx[j]];
                                totalTurnover += deltaW;
                            }
                            holdStock[holdCount] = nStock[j];
                            holdSector[holdCount] = nSector[j];
                            holdWeight[holdCount] = tw;
                            holdEntryPx[holdCount] = nEntryPx[j];
                            holdStopPx[holdCount] = nStopPx[j];
                            holdCount++;
                        }
                    }
                }
            }
            else
            {
                daysSinceRebal++;
            }

            // 3. Open[d+1] -> Open[d+2] return + cash Rf - tx costs
            float investedW = 0f;
            float grossRet = 0f;
            for (int h = 0; h < holdCount; h++)
            {
                int s = holdStock[h];
                float o1 = p.OpenF[rowExec + s];
                float o2 = p.OpenF[rowNext + s];
                if (o1 > 0f && o2 > 0f)
                {
                    float r = (o2 - o1) / o1;
                    if (r < -0.35f) r = -0.35f;
                    else if (r > 0.50f) r = 0.50f;
                    float w = holdWeight[h];
                    grossRet += w * r;
                    investedW += w;
                }
            }
            float cashW = 1f - investedW;
            if (cashW < 0f) cashW = 0f;
            dailyRets[idxOut] = grossRet + (cashW * p.DailyRfF[d]) - txCostToday;
        }

        return ScoreDailyReturns(dailyRets, len, p.DailyRfF, startDay, subFolds, totalRoundTrips, minRoundTrips, totalTurnover, winTrades, winCount, totalWinProfit, cfg, isValidationMode, sc.FoldSharpes);
    }

    private static double ScoreDailyReturns(
        float[] dailyRets,
        int len,
        float[] dailyRf,
        int startDay,
        IReadOnlyList<(int Start, int End)> subFolds,
        int totalRoundTrips,
        int minRoundTrips,
        float totalTurnover,
        float[] winTrades,
        int winCount,
        float totalWinProfit,
        Nifty500RuleGaConfig cfg,
        bool isValidationMode,
        float[] foldSharpes)
    {
        if (isValidationMode)
        {
            float vSh = ComputeSharpeSlice(dailyRets, dailyRf, startDay, 0, len);
            float vDd = ComputeMaxDdSlice(dailyRets, len);
            return vSh - (0.35f * vDd);
        }

        if (totalRoundTrips < minRoundTrips) return -1_000_000.0;

        int fCount = 0;
        for (int f = 0; f < subFolds.Count && fCount < 12; f++)
        {
            int relS = Math.Max(0, subFolds[f].Start - startDay);
            int relE = Math.Min(len, subFolds[f].End - startDay);
            if (relE - relS < 40) continue;
            foldSharpes[fCount++] = ComputeSharpeSlice(dailyRets, dailyRf, startDay, relS, relE);
        }
        if (fCount == 0) return -1_000_000.0;

        float baseScore;
        if (fCount >= 5)
        {
            Array.Sort(foldSharpes, 0, fCount);
            int p20 = Math.Clamp((int)Math.Floor(0.20 * (fCount - 1)), 0, fCount - 1);
            baseScore = foldSharpes[p20];
        }
        else
        {
            float mean = 0f;
            for (int i = 0; i < fCount; i++) mean += foldSharpes[i];
            mean /= fCount;
            float v = 0f;
            for (int i = 0; i < fCount; i++) { float d = foldSharpes[i] - mean; v += d * d; }
            baseScore = mean - (0.5f * MathF.Sqrt(v / fCount));
        }

        float maxDd = ComputeMaxDdSlice(dailyRets, len);
        float years = MathF.Max(0.25f, len / 250f);
        float annTurn = totalTurnover / years;

        float score = baseScore - (0.5f * maxDd) - ((float)cfg.TurnoverPenaltyWeight * MathF.Max(0f, annTurn - (float)cfg.TurnoverCapAnnual));

        // Top 5% trade profit concentration check (Section 12.1)
        if (winCount >= 10 && totalWinProfit > 1e-6f)
        {
            Array.Sort(winTrades, 0, winCount);
            int topN = Math.Max(1, (int)Math.Ceiling(winCount * 0.05));
            float topSum = 0f;
            for (int i = winCount - topN; i < winCount; i++) topSum += winTrades[i];
            if (topSum / totalWinProfit > 0.50f) score -= 0.30f;
        }

        return score;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ComputeSharpeSlice(float[] rets, float[] rf, int startDay, int relS, int relE)
    {
        int n = relE - relS;
        if (n < 5) return 0f;
        float sum = 0f;
        int maxRf = rf.Length - 1;
        for (int i = relS; i < relE; i++)
        {
            int ri = startDay + i;
            if (ri > maxRf) ri = maxRf;
            sum += rets[i] - rf[ri];
        }
        float mean = sum / n;
        float varSum = 0f;
        for (int i = relS; i < relE; i++)
        {
            int ri = startDay + i;
            if (ri > maxRf) ri = maxRf;
            float ex = (rets[i] - rf[ri]) - mean;
            varSum += ex * ex;
        }
        float std = MathF.Sqrt(varSum / n);
        return std > 1e-7f ? (mean / std) * 15.811388f : 0f; // sqrt(250)
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ComputeMaxDdSlice(float[] rets, int len)
    {
        float eq = 1f, peak = 1f, maxDd = 0f;
        for (int i = 0; i < len; i++)
        {
            eq *= (1f + rets[i]);
            if (eq > peak) peak = eq;
            float dd = peak > 0f ? (peak - eq) / peak : 0f;
            if (dd > maxDd) maxDd = dd;
        }
        return maxDd;
    }

    private void ReleaseScratchBuffers()
    {
        _dGenomes?.Dispose(); _dGenomes = null;
        _dSubFolds?.Dispose(); _dSubFolds = null;
        _dOutFitness?.Dispose(); _dOutFitness = null;
        _dDailyRets?.Dispose(); _dDailyRets = null;
        _dTopStock?.Dispose(); _dTopStock = null;
        _dTopEntry?.Dispose(); _dTopEntry = null;
        _dTopScore?.Dispose(); _dTopScore = null;
        _dHoldStock?.Dispose(); _dHoldStock = null;
        _dHoldSector?.Dispose(); _dHoldSector = null;
        _dHoldWeight?.Dispose(); _dHoldWeight = null;
        _dHoldEntryPx?.Dispose(); _dHoldEntryPx = null;
        _dHoldStopPx?.Dispose(); _dHoldStopPx = null;
        _dSectorCounts?.Dispose(); _dSectorCounts = null;
        _dWinTrades?.Dispose(); _dWinTrades = null;
        _dFoldSharpes?.Dispose(); _dFoldSharpes = null;
        _capBatch = 0;
        _capWindowDays = 0;
    }

    private void ReleaseGpuBuffers()
    {
        ReleaseScratchBuffers();
        _dDayOffsets?.Dispose(); _dDayOffsets = null;
        _dPStockId?.Dispose(); _dPStockId = null;
        _dPSectorId?.Dispose(); _dPSectorId = null;
        _dPFeat0?.Dispose(); _dPFeat0 = null;
        _dPFeat1?.Dispose(); _dPFeat1 = null;
        _dPFeat2?.Dispose(); _dPFeat2 = null;
        _dPFeat3?.Dispose(); _dPFeat3 = null;
        _dPFeat4?.Dispose(); _dPFeat4 = null;
        _dPFeat5?.Dispose(); _dPFeat5 = null;
        _dPFeat6?.Dispose(); _dPFeat6 = null;
        _dPInvAtr?.Dispose(); _dPInvAtr = null;
        _dPPerSideCost?.Dispose(); _dPPerSideCost = null;
        _dOpenF?.Dispose(); _dOpenF = null;
        _dCloseF?.Dispose(); _dCloseF = null;
        _dAtr14F?.Dispose(); _dAtr14F = null;
        _dLowerLiq?.Dispose(); _dLowerLiq = null;
        _dBenchBelow?.Dispose(); _dBenchBelow = null;
        _dDailyRf?.Dispose(); _dDailyRf = null;
        _dEraBaseCost?.Dispose(); _dEraBaseCost = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_useGpu)
        {
            lock (_owner.GpuExecutionLock)
            {
                ReleaseGpuBuffers();
            }
        }
    }
}

// ==================== ILGPU CUDA KERNEL STRUCTS & FP32 KERNEL ====================

public readonly struct GpuPanelViews
{
    public readonly ArrayView<int> DayOffsets;
    public readonly ArrayView<int> PStockId;
    public readonly ArrayView<int> PSectorId;
    public readonly ArrayView<float> PFeat0;
    public readonly ArrayView<float> PFeat1;
    public readonly ArrayView<float> PFeat2;
    public readonly ArrayView<float> PFeat3;
    public readonly ArrayView<float> PFeat4;
    public readonly ArrayView<float> PFeat5;
    public readonly ArrayView<float> PFeat6;
    public readonly ArrayView<float> PInvAtr;
    public readonly ArrayView<float> PPerSideCost;
    public readonly ArrayView<float> OpenF;
    public readonly ArrayView<float> CloseF;
    public readonly ArrayView<float> Atr14F;
    public readonly ArrayView<byte> LowerLiq;
    public readonly ArrayView<byte> BenchBelow;
    public readonly ArrayView<float> DailyRf;
    public readonly ArrayView<float> EraBaseCost;

    public GpuPanelViews(
        ArrayView<int> dayOffsets, ArrayView<int> pStockId, ArrayView<int> pSectorId,
        ArrayView<float> f0, ArrayView<float> f1, ArrayView<float> f2, ArrayView<float> f3,
        ArrayView<float> f4, ArrayView<float> f5, ArrayView<float> f6,
        ArrayView<float> pInvAtr, ArrayView<float> pPerSideCost,
        ArrayView<float> openF, ArrayView<float> closeF, ArrayView<float> atr14F,
        ArrayView<byte> lowerLiq, ArrayView<byte> benchBelow, ArrayView<float> dailyRf, ArrayView<float> eraBaseCost)
    {
        DayOffsets = dayOffsets; PStockId = pStockId; PSectorId = pSectorId;
        PFeat0 = f0; PFeat1 = f1; PFeat2 = f2; PFeat3 = f3; PFeat4 = f4; PFeat5 = f5; PFeat6 = f6;
        PInvAtr = pInvAtr; PPerSideCost = pPerSideCost;
        OpenF = openF; CloseF = closeF; Atr14F = atr14F;
        LowerLiq = lowerLiq; BenchBelow = benchBelow; DailyRf = dailyRf; EraBaseCost = eraBaseCost;
    }
}

public readonly struct GpuScratchViews
{
    public readonly ArrayView<float> Genomes;
    public readonly ArrayView<int> SubFolds;
    public readonly ArrayView<float> OutFitness;
    public readonly ArrayView<float> DailyRets;
    public readonly ArrayView<int> TopStock;
    public readonly ArrayView<int> TopEntry;
    public readonly ArrayView<float> TopScore;
    public readonly ArrayView<int> HoldStock;
    public readonly ArrayView<int> HoldSector;
    public readonly ArrayView<float> HoldWeight;
    public readonly ArrayView<float> HoldEntryPx;
    public readonly ArrayView<float> HoldStopPx;
    public readonly ArrayView<int> SectorCounts;
    public readonly ArrayView<float> WinTrades;
    public readonly ArrayView<float> FoldSharpes;

    public GpuScratchViews(
        ArrayView<float> genomes, ArrayView<int> subFolds, ArrayView<float> outFitness,
        ArrayView<float> dailyRets, ArrayView<int> topStock, ArrayView<int> topEntry, ArrayView<float> topScore,
        ArrayView<int> holdStock, ArrayView<int> holdSector, ArrayView<float> holdWeight,
        ArrayView<float> holdEntryPx, ArrayView<float> holdStopPx, ArrayView<int> sectorCounts,
        ArrayView<float> winTrades, ArrayView<float> foldSharpes)
    {
        Genomes = genomes; SubFolds = subFolds; OutFitness = outFitness; DailyRets = dailyRets;
        TopStock = topStock; TopEntry = topEntry; TopScore = topScore;
        HoldStock = holdStock; HoldSector = holdSector; HoldWeight = holdWeight;
        HoldEntryPx = holdEntryPx; HoldStopPx = holdStopPx; SectorCounts = sectorCounts;
        WinTrades = winTrades; FoldSharpes = foldSharpes;
    }
}

public readonly struct GpuSimParams
{
    public readonly int NumDays;
    public readonly int NumStocks;
    public readonly int NumSectors;
    public readonly int StartDay;
    public readonly int EndDay;
    public readonly int DailyRetStride;
    public readonly int NumFolds;
    public readonly int MinRoundTrips;
    public readonly float MaxStockWeight;
    public readonly float MaxSectorWeight;
    public readonly float TurnoverCap;
    public readonly float TurnoverPenalty;
    public readonly int UseInverseAtr;
    public readonly int IsValidationMode;

    public GpuSimParams(
        int numDays, int numStocks, int numSectors, int startDay, int endDay, int dailyRetStride,
        int numFolds, int minRoundTrips, float maxStockWeight, float maxSectorWeight,
        float turnoverCap, float turnoverPenalty, int useInverseAtr, int isValidationMode)
    {
        NumDays = numDays; NumStocks = numStocks; NumSectors = numSectors;
        StartDay = startDay; EndDay = endDay; DailyRetStride = dailyRetStride;
        NumFolds = numFolds; MinRoundTrips = minRoundTrips;
        MaxStockWeight = maxStockWeight; MaxSectorWeight = maxSectorWeight;
        TurnoverCap = turnoverCap; TurnoverPenalty = turnoverPenalty;
        UseInverseAtr = useInverseAtr; IsValidationMode = isValidationMode;
    }
}

/// <summary>
/// Singleton hardware accelerator managing NVIDIA CUDA (ILGPU) on RTX GPUs with automatic CPU AVX2 fallback.
/// </summary>
public sealed class RuleGaAccelerator : IRuleGaAccelerator
{
    private readonly ILogger<RuleGaAccelerator> _logger;
    private Context? _context;
    internal Accelerator? CudaAccelerator { get; private set; }
    internal Action<Index1D, GpuPanelViews, GpuScratchViews, GpuSimParams>? CudaKernel { get; private set; }
    internal object GpuExecutionLock { get; } = new();

    public ComputeDeviceStatus DeviceStatus { get; }
    public bool IsGpuAvailable => CudaAccelerator != null && CudaKernel != null;

    public RuleGaAccelerator(ILogger<RuleGaAccelerator> logger)
    {
        _logger = logger;
        string cpuDesc = $"SIMD ({Vector<float>.Count * 32}-bit / {Environment.ProcessorCount} Threads)";

        bool cudaOk = false;
        string gpuName = "None";
        long gpuMemMb = 0;
        int gpuMp = 0;

        try
        {
            _context = Context.Create(builder => builder.Cuda().Optimize(OptimizationLevel.O2));
            var cudaDevice = _context.Devices.FirstOrDefault(d => d.AcceleratorType == AcceleratorType.Cuda);
            if (cudaDevice != null)
            {
                CudaAccelerator = cudaDevice.CreateAccelerator(_context);
                CudaKernel = CudaAccelerator.LoadAutoGroupedStreamKernel<Index1D, GpuPanelViews, GpuScratchViews, GpuSimParams>(EvaluateGenomesCudaKernel);
                cudaOk = true;
                gpuName = cudaDevice.Name;
                gpuMemMb = cudaDevice.MemorySize / (1024L * 1024L);
                gpuMp = cudaDevice.NumMultiprocessors;
                _logger.LogInformation("CUDA GPU Accelerator initialized: {Name} ({Mem} MiB VRAM, {MP} SMs).", gpuName, gpuMemMb, gpuMp);
            }
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "CUDA GPU unavailable; Rule GA will run on optimized CPU {CpuDesc}.", cpuDesc);
            CudaAccelerator?.Dispose();
            CudaAccelerator = null;
            CudaKernel = null;
        }

        DeviceStatus = new ComputeDeviceStatus
        {
            CudaAvailable = cudaOk,
            GpuName = gpuName,
            GpuMemoryMb = gpuMemMb,
            GpuMultiprocessors = gpuMp,
            CpuSimdDescription = cpuDesc,
            ActiveDefaultBackend = $"CPU {cpuDesc}" + (cudaOk ? $" (Fastest · {gpuName} CUDA Available)" : string.Empty)
        };
    }

    public RuleGaEvalSession CreateSession(PackedRulePanel panel, string computeMode)
    {
        string mode = (computeMode ?? "auto").Trim().ToLowerInvariant();
        // Auto mode picks zero-alloc AVX2 SIMD CPU (benchmarked ~12,270 evals/s on Ryzen 5600GT vs ~1,220 evals/s
        // on RTX 3050 due to per-genome rebalance/stop branch divergence). Explicit "gpu" still runs CUDA FP32.
        bool wantGpu = mode == "gpu" && IsGpuAvailable;
        return new RuleGaEvalSession(this, panel, wantGpu);
    }

    /// <summary>
    /// Pure FP32 CUDA kernel — 1 thread per genome in the population batch.
    /// Zero heap allocations, zero PCIe round trips, exact Section 11.3 & 12 math.
    /// </summary>
    private static void EvaluateGenomesCudaKernel(
        Index1D gIdx,
        GpuPanelViews p,
        GpuScratchViews sc,
        GpuSimParams cfg)
    {
        int g = gIdx.X;
        int gBase = g * 12;

        float w0 = sc.Genomes[gBase + 0];
        float w1 = sc.Genomes[gBase + 1];
        float w2 = sc.Genomes[gBase + 2];
        float w3 = sc.Genomes[gBase + 3];
        float w4 = sc.Genomes[gBase + 4];
        float w5 = sc.Genomes[gBase + 5];
        float w6 = sc.Genomes[gBase + 6];
        int K = (int)sc.Genomes[gBase + 7];
        if (K < 10) K = 10; if (K > 30) K = 30;
        int R = (int)sc.Genomes[gBase + 8];
        if (R < 5) R = 5; if (R > 21) R = 21;
        float stopMult = sc.Genomes[gBase + 9];
        float rankBuf = sc.Genomes[gBase + 10];
        float bearExp = sc.Genomes[gBase + 11];

        int bufLim = (int)(rankBuf * K + 0.5f);
        if (bufLim < K) bufLim = K;
        if (bufLim > 75) bufLim = 75;

        int maxPerSector = (int)(K * cfg.MaxSectorWeight);
        if (maxPerSector < 1) maxPerSector = 1;

        int S = cfg.NumStocks;
        int numSec = cfg.NumSectors;
        int len = cfg.EndDay - cfg.StartDay;
        if (len < 5)
        {
            sc.OutFitness[g] = -1_000_000f;
            return;
        }

        int topOff = g * 76;
        int holdOff = g * 32;
        int secOff = g * 64;
        int retOff = g * cfg.DailyRetStride;
        int winOff = g * 512;
        int foldOff = g * 12;

        int holdCount = 0;
        int daysSinceRebal = R;
        float totalTurnover = 0f;
        int totalRoundTrips = 0;
        int winCount = 0;
        float totalWinProfit = 0f;

        for (int d = cfg.StartDay; d < cfg.EndDay; d++)
        {
            int idxOut = d - cfg.StartDay;
            int execDay = d + 1;
            int nextDay = d + 2;
            if (nextDay >= cfg.NumDays)
            {
                sc.DailyRets[retOff + idxOut] = 0f;
                continue;
            }

            int rowSig = d * S;
            int rowExec = execDay * S;
            int rowNext = nextDay * S;
            float baseCost = p.EraBaseCost[d];
            float txCostToday = 0f;

            // 1. ATR stop check on close[d] -> next open[d+1]
            for (int h = holdCount - 1; h >= 0; h--)
            {
                int s = sc.HoldStock[holdOff + h];
                float cSig = p.CloseF[rowSig + s];
                if (cSig <= 0f || cSig <= sc.HoldStopPx[holdOff + h])
                {
                    float exitO = p.OpenF[rowExec + s];
                    if (exitO <= 0f) exitO = cSig;
                    float perSide = baseCost + (p.LowerLiq[rowSig + s] != 0 ? 0.0010f : 0f);
                    float w = sc.HoldWeight[holdOff + h];
                    txCostToday += w * perSide;
                    totalTurnover += w;

                    float ePx = sc.HoldEntryPx[holdOff + h];
                    if (ePx > 0f && exitO > 0f)
                    {
                        float trRet = ((exitO - ePx) / ePx) - (2f * perSide);
                        totalRoundTrips++;
                        if (trRet > 0f)
                        {
                            totalWinProfit += trRet;
                            if (winCount < 512)
                            {
                                sc.WinTrades[winOff + winCount] = trRet;
                                winCount++;
                            }
                        }
                    }

                    holdCount--;
                    if (h < holdCount)
                    {
                        sc.HoldStock[holdOff + h] = sc.HoldStock[holdOff + holdCount];
                        sc.HoldSector[holdOff + h] = sc.HoldSector[holdOff + holdCount];
                        sc.HoldWeight[holdOff + h] = sc.HoldWeight[holdOff + holdCount];
                        sc.HoldEntryPx[holdOff + h] = sc.HoldEntryPx[holdOff + holdCount];
                        sc.HoldStopPx[holdOff + h] = sc.HoldStopPx[holdOff + holdCount];
                    }
                }
            }

            // 2. Rebalance every R trading days
            if (daysSinceRebal >= R)
            {
                daysSinceRebal = 0;
                int eStart = p.DayOffsets[d];
                int eEnd = p.DayOffsets[d + 1];

                if (eEnd > eStart)
                {
                    int topN = 0;
                    float minTop = -1e9f;

                    for (int e = eStart; e < eEnd; e++)
                    {
                        float val = w0 * p.PFeat0[e] + w1 * p.PFeat1[e] + w2 * p.PFeat2[e]
                                  + w3 * p.PFeat3[e] + w4 * p.PFeat4[e] + w5 * p.PFeat5[e] + w6 * p.PFeat6[e];

                        if (topN == bufLim && val <= minTop) continue;

                        int pos = topN < bufLim ? topN++ : bufLim - 1;
                        while (pos > 0 && val > sc.TopScore[topOff + pos - 1])
                        {
                            sc.TopScore[topOff + pos] = sc.TopScore[topOff + pos - 1];
                            sc.TopStock[topOff + pos] = sc.TopStock[topOff + pos - 1];
                            sc.TopEntry[topOff + pos] = sc.TopEntry[topOff + pos - 1];
                            pos--;
                        }
                        sc.TopScore[topOff + pos] = val;
                        sc.TopStock[topOff + pos] = p.PStockId[e];
                        sc.TopEntry[topOff + pos] = e;
                        minTop = sc.TopScore[topOff + topN - 1];
                    }

                    for (int scIdx = 0; scIdx < numSec; scIdx++) sc.SectorCounts[secOff + scIdx] = 0;

                    // Keep holdings within topN, sell dropped holdings in-place
                    int keptCount = 0;
                    for (int h = 0; h < holdCount; h++)
                    {
                        int s = sc.HoldStock[holdOff + h];
                        int foundTop = -1;
                        for (int t = 0; t < topN; t++)
                        {
                            if (sc.TopStock[topOff + t] == s) { foundTop = t; break; }
                        }

                        if (foundTop >= 0 && keptCount < K)
                        {
                            int sid = sc.HoldSector[holdOff + h];
                            if (sid < numSec) sc.SectorCounts[secOff + sid]++;
                            if (keptCount != h)
                            {
                                sc.HoldStock[holdOff + keptCount] = s;
                                sc.HoldSector[holdOff + keptCount] = sid;
                                sc.HoldWeight[holdOff + keptCount] = sc.HoldWeight[holdOff + h];
                                sc.HoldEntryPx[holdOff + keptCount] = sc.HoldEntryPx[holdOff + h];
                                sc.HoldStopPx[holdOff + keptCount] = sc.HoldStopPx[holdOff + h];
                            }
                            keptCount++;
                        }
                        else
                        {
                            float exitO = p.OpenF[rowExec + s];
                            if (exitO <= 0f) exitO = p.CloseF[rowSig + s];
                            float perSide = baseCost + (p.LowerLiq[rowSig + s] != 0 ? 0.0010f : 0f);
                            float w = sc.HoldWeight[holdOff + h];
                            txCostToday += w * perSide;
                            totalTurnover += w;

                            float ePx = sc.HoldEntryPx[holdOff + h];
                            if (ePx > 0f && exitO > 0f)
                            {
                                float trRet = ((exitO - ePx) / ePx) - (2f * perSide);
                                totalRoundTrips++;
                                if (trRet > 0f)
                                {
                                    totalWinProfit += trRet;
                                    if (winCount < 512)
                                    {
                                        sc.WinTrades[winOff + winCount] = trRet;
                                        winCount++;
                                    }
                                }
                            }
                        }
                    }

                    holdCount = keptCount;

                    // Fill open slots up to K respecting sector cap
                    for (int t = 0; t < topN && holdCount < K; t++)
                    {
                        int s = sc.TopStock[topOff + t];
                        bool exists = false;
                        for (int j = 0; j < holdCount; j++)
                        {
                            if (sc.HoldStock[holdOff + j] == s) { exists = true; break; }
                        }
                        if (exists) continue;

                        int eIdx = sc.TopEntry[topOff + t];
                        int sid = p.PSectorId[eIdx];
                        if (sid < numSec && sc.SectorCounts[secOff + sid] >= maxPerSector) continue;
                        if (sid < numSec) sc.SectorCounts[secOff + sid]++;

                        float entryO = p.OpenF[rowExec + s];
                        float atr = p.Atr14F[rowSig + s];
                        if (atr <= 0f) atr = entryO * 0.02f;

                        sc.HoldStock[holdOff + holdCount] = s;
                        sc.HoldSector[holdOff + holdCount] = sid;
                        sc.HoldWeight[holdOff + holdCount] = 0f; // newly entered
                        sc.HoldEntryPx[holdOff + holdCount] = entryO;
                        sc.HoldStopPx[holdOff + holdCount] = entryO - (stopMult * atr);
                        holdCount++;
                    }

                    // Re-weight held stocks (1/ATR or equal) scaled by regime exposure
                    float grossExp = p.BenchBelow[d] != 0 ? bearExp : 1.0f;
                    float sumRw = 0f;
                    for (int j = 0; j < holdCount; j++)
                    {
                        int s = sc.HoldStock[holdOff + j];
                        float rw = 1f;
                        if (cfg.UseInverseAtr != 0)
                        {
                            float c = p.CloseF[rowSig + s];
                            float a = p.Atr14F[rowSig + s];
                            float atrPct = (c > 0f && a > 0f) ? (a / c) : 0.025f;
                            if (atrPct < 0.008f) atrPct = 0.008f;
                            else if (atrPct > 0.08f) atrPct = 0.08f;
                            rw = 1f / atrPct;
                        }
                        sumRw += rw;
                    }

                    if (sumRw > 0f && grossExp > 0f)
                    {
                        for (int j = 0; j < holdCount; j++)
                        {
                            int s = sc.HoldStock[holdOff + j];
                            float rw = 1f;
                            if (cfg.UseInverseAtr != 0)
                            {
                                float c = p.CloseF[rowSig + s];
                                float a = p.Atr14F[rowSig + s];
                                float atrPct = (c > 0f && a > 0f) ? (a / c) : 0.025f;
                                if (atrPct < 0.008f) atrPct = 0.008f;
                                else if (atrPct > 0.08f) atrPct = 0.08f;
                                rw = 1f / atrPct;
                            }
                            float tw = grossExp * (rw / sumRw);
                            if (tw > cfg.MaxStockWeight) tw = cfg.MaxStockWeight;
                            float oldW = sc.HoldWeight[holdOff + j];
                            float deltaW = tw >= oldW ? (tw - oldW) : (oldW - tw);
                            if (deltaW > 1e-5f)
                            {
                                float perSide = baseCost + (p.LowerLiq[rowSig + s] != 0 ? 0.0010f : 0f);
                                txCostToday += deltaW * perSide;
                                totalTurnover += deltaW;
                            }
                            sc.HoldWeight[holdOff + j] = tw;
                        }
                    }
                    else
                    {
                        holdCount = 0;
                    }
                }
            }
            else
            {
                daysSinceRebal++;
            }

            // 3. Daily open-to-open portfolio return + cash Rf - tx costs
            float investedW = 0f;
            float grossRet = 0f;
            for (int h = 0; h < holdCount; h++)
            {
                int s = sc.HoldStock[holdOff + h];
                float o1 = p.OpenF[rowExec + s];
                float o2 = p.OpenF[rowNext + s];
                if (o1 > 0f && o2 > 0f)
                {
                    float r = (o2 - o1) / o1;
                    if (r < -0.35f) r = -0.35f;
                    else if (r > 0.50f) r = 0.50f;
                    float w = sc.HoldWeight[holdOff + h];
                    grossRet += w * r;
                    investedW += w;
                }
            }
            float cashW = 1f - investedW;
            if (cashW < 0f) cashW = 0f;
            sc.DailyRets[retOff + idxOut] = grossRet + (cashW * p.DailyRf[d]) - txCostToday;
        }

        // Validation mode: Sharpe - 0.35 * MaxDD
        if (cfg.IsValidationMode != 0)
        {
            float vSh = GpuSharpe(sc.DailyRets, retOff, p.DailyRf, cfg.StartDay, 0, len, cfg.NumDays);
            float vDd = GpuMaxDd(sc.DailyRets, retOff, len);
            sc.OutFitness[g] = vSh - (0.35f * vDd);
            return;
        }

        if (totalRoundTrips < cfg.MinRoundTrips)
        {
            sc.OutFitness[g] = -1_000_000f;
            return;
        }

        // Multi-fold fitness (Section 12 & 18.5)
        int fCount = 0;
        for (int f = 0; f < cfg.NumFolds && fCount < 12; f++)
        {
            int relS = sc.SubFolds[f * 2] - cfg.StartDay;
            if (relS < 0) relS = 0;
            int relE = sc.SubFolds[f * 2 + 1] - cfg.StartDay;
            if (relE > len) relE = len;
            if (relE - relS < 40) continue;
            sc.FoldSharpes[foldOff + fCount] = GpuSharpe(sc.DailyRets, retOff, p.DailyRf, cfg.StartDay, relS, relE, cfg.NumDays);
            fCount++;
        }

        if (fCount == 0)
        {
            sc.OutFitness[g] = -1_000_000f;
            return;
        }

        float baseScore;
        if (fCount >= 5)
        {
            // Insertion sort on tiny fCount <= 12 array
            for (int i = 1; i < fCount; i++)
            {
                float key = sc.FoldSharpes[foldOff + i];
                int j = i - 1;
                while (j >= 0 && sc.FoldSharpes[foldOff + j] > key)
                {
                    sc.FoldSharpes[foldOff + j + 1] = sc.FoldSharpes[foldOff + j];
                    j--;
                }
                sc.FoldSharpes[foldOff + j + 1] = key;
            }
            int p20 = (int)(0.20f * (fCount - 1));
            baseScore = sc.FoldSharpes[foldOff + p20];
        }
        else
        {
            float mean = 0f;
            for (int i = 0; i < fCount; i++) mean += sc.FoldSharpes[foldOff + i];
            mean /= fCount;
            float v = 0f;
            for (int i = 0; i < fCount; i++) { float df = sc.FoldSharpes[foldOff + i] - mean; v += df * df; }
            baseScore = mean - (0.5f * MathF.Sqrt(v / fCount));
        }

        float maxDd = GpuMaxDd(sc.DailyRets, retOff, len);
        float years = len / 250f;
        if (years < 0.25f) years = 0.25f;
        float annTurn = totalTurnover / years;
        float overTurn = annTurn - cfg.TurnoverCap;
        if (overTurn < 0f) overTurn = 0f;

        float score = baseScore - (0.5f * maxDd) - (cfg.TurnoverPenalty * overTurn);

        // Top 5% profit concentration check (O(winCount * topN) partial max sum on GPU!)
        if (winCount >= 10 && totalWinProfit > 1e-6f)
        {
            int topN = (int)(winCount * 0.05f + 0.99f);
            if (topN < 1) topN = 1;
            if (topN > 26) topN = 26;
            float topSum = 0f;
            for (int k = 0; k < topN; k++)
            {
                int bestI = k;
                float bestV = sc.WinTrades[winOff + k];
                for (int j = k + 1; j < winCount; j++)
                {
                    float vj = sc.WinTrades[winOff + j];
                    if (vj > bestV) { bestV = vj; bestI = j; }
                }
                if (bestI != k)
                {
                    float tmp = sc.WinTrades[winOff + k];
                    sc.WinTrades[winOff + k] = bestV;
                    sc.WinTrades[winOff + bestI] = tmp;
                }
                topSum += bestV;
            }
            if (topSum / totalWinProfit > 0.50f) score -= 0.30f;
        }

        sc.OutFitness[g] = score;
    }

    private static float GpuSharpe(ArrayView<float> rets, int retOff, ArrayView<float> rf, int startDay, int relS, int relE, int numDays)
    {
        int n = relE - relS;
        if (n < 5) return 0f;
        float sum = 0f;
        int maxRf = numDays - 1;
        for (int i = relS; i < relE; i++)
        {
            int ri = startDay + i;
            if (ri > maxRf) ri = maxRf;
            sum += rets[retOff + i] - rf[ri];
        }
        float mean = sum / n;
        float varSum = 0f;
        for (int i = relS; i < relE; i++)
        {
            int ri = startDay + i;
            if (ri > maxRf) ri = maxRf;
            float ex = (rets[retOff + i] - rf[ri]) - mean;
            varSum += ex * ex;
        }
        float std = MathF.Sqrt(varSum / n);
        return std > 1e-7f ? (mean / std) * 15.811388f : 0f;
    }

    private static float GpuMaxDd(ArrayView<float> rets, int retOff, int len)
    {
        float eq = 1f, peak = 1f, maxDd = 0f;
        for (int i = 0; i < len; i++)
        {
            eq *= (1f + rets[retOff + i]);
            if (eq > peak) peak = eq;
            float dd = peak > 0f ? (peak - eq) / peak : 0f;
            if (dd > maxDd) maxDd = dd;
        }
        return maxDd;
    }

    public void Dispose()
    {
        CudaAccelerator?.Dispose();
        _context?.Dispose();
    }
}
