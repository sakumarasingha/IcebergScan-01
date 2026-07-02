using Alpaca.Markets;
using IcebergOrders.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IcebergOrders.Services;

public sealed class IcebergAnalyzer
{
    private const double BucketPct               = 0.0010; // 0.10% — price bucket width
    private const double StructuralTolerancePct   = 0.0015; // 0.15% — proximity to key level
    private const double DefaultScoreThreshold    = 3.0;    // out of 10 — fire alert above this

    private readonly double _scoreThreshold;
    private readonly ILogger<IcebergAnalyzer> _logger;

    public IcebergAnalyzer(IConfiguration config, ILogger<IcebergAnalyzer> logger)
    {
        _logger = logger;
        _scoreThreshold = double.TryParse(config["ICEBERG_SCORE_THRESHOLD"], out var t)
            ? t
            : DefaultScoreThreshold;
    }

    public IcebergSignal? Analyze(
        string symbol,
        List<IBar> bars,
        List<ITrade> trades,
        ISnapshot snapshot)
    {
        if (bars.Count < 5)
        {
            _logger.LogDebug("{Symbol}: not enough bars ({Count})", symbol, bars.Count);
            return null;
        }

        var currentPrice = snapshot.Trade?.Price ?? bars[^1].Close;
        if (currentPrice == 0) return null;

        // ── 1. Find the dominant absorption level ──────────────────────────────
        var (absorptionLevel, volumeAtLevel, avgBarVolume) = FindAbsorptionLevel(bars, currentPrice);
        if (absorptionLevel == 0) return null;

        var priceRange = PriceRangeAtLevel(bars, absorptionLevel, currentPrice);
        var volumeRatio = avgBarVolume > 0 ? volumeAtLevel / avgBarVolume : 0;
        // High volume + tight range = strong absorption
        var tightnessScore = Math.Max(0, 1.0 - (priceRange / (double)(absorptionLevel * 0.005m)));
        var absorptionScore = Math.Min(2.0, volumeRatio / 3.0 * tightnessScore);

        // ── 2. Delta divergence ────────────────────────────────────────────────
        var (netDelta, deltaScore) = ComputeDeltaDivergence(trades, absorptionLevel, currentPrice, priceRange);

        // ── 3. Time at price ───────────────────────────────────────────────────
        var (minutesAtLevel, timeScore) = ComputeTimeAtPrice(bars, absorptionLevel, currentPrice);

        // ── 4. Repeated print pattern ──────────────────────────────────────────
        var (repeatCount, repeatSize, printScore) = ComputePrintPattern(trades, absorptionLevel, currentPrice, priceRange);

        // ── 5. Structural context ──────────────────────────────────────────────
        var sessionHigh = bars.Max(b => b.High);
        var sessionLow  = bars.Min(b => b.Low);
        var sessionVwap = ComputeVwap(bars);
        var (structLabel, structDist, structScore) = ComputeStructuralScore(
            absorptionLevel, currentPrice, sessionHigh, sessionLow, sessionVwap);

        var totalScore = absorptionScore + deltaScore + timeScore + printScore + structScore;

        _logger.LogInformation(
            "{Symbol} @ {Level:F2} — score {Total:F2} [abs={A:F2} Δ={D:F2} time={T:F2} print={P:F2} struct={S:F2}]",
            symbol, absorptionLevel, totalScore,
            absorptionScore, deltaScore, timeScore, printScore, structScore);

        if (totalScore < _scoreThreshold) return null;

        return new IcebergSignal
        {
            Symbol               = symbol,
            PriceLevel           = absorptionLevel,
            Direction            = netDelta < 0 ? "Hidden Buyer (Absorption)" : "Hidden Seller (Distribution)",
            TotalScore           = Math.Round(totalScore, 2),
            AbsorptionScore      = Math.Round(absorptionScore, 2),
            DeltaDivergenceScore = Math.Round(deltaScore, 2),
            TimeAtPriceScore     = Math.Round(timeScore, 2),
            PrintPatternScore    = Math.Round(printScore, 2),
            StructuralScore      = Math.Round(structScore, 2),
            VolumeAtLevel        = volumeAtLevel,
            AvgBarVolume         = Math.Round(avgBarVolume, 0),
            VolumeRatio          = Math.Round(volumeRatio, 1),
            NetDelta             = netDelta,
            MinutesAtLevel       = minutesAtLevel,
            RepeatedPrintCount   = repeatCount,
            RepeatPrintSize      = repeatSize,
            NearestStructuralLevel = structLabel,
            DistanceFromStructure  = structDist,
            CurrentPrice         = currentPrice,
            SessionVwap          = sessionVwap,
            DetectedAt           = DateTime.UtcNow
        };
    }

    // ─── Signal 1: Absorption ──────────────────────────────────────────────────

    private static (decimal level, long volume, double avgVol) FindAbsorptionLevel(
        List<IBar> bars, decimal currentPrice)
    {
        if (bars.Count == 0) return (0, 0, 0);

        var bucketWidth = currentPrice * (decimal)BucketPct;
        if (bucketWidth == 0) return (0, 0, 0);

        // Group bars by price bucket using VWAP or midpoint
        var buckets = new Dictionary<int, long>();
        foreach (var bar in bars)
        {
            var mid = bar.Vwap > 0 ? bar.Vwap : (bar.High + bar.Low) / 2m;
            var bucket = (int)(mid / bucketWidth);
            buckets[bucket] = buckets.GetValueOrDefault(bucket) + (long)bar.Volume;
        }

        var avgVol = bars.Average(b => (double)b.Volume);
        var best = buckets.MaxBy(kv => kv.Value);
        var levelPrice = best.Key * bucketWidth + bucketWidth / 2m;

        return (levelPrice, best.Value, avgVol);
    }

    private static double PriceRangeAtLevel(List<IBar> bars, decimal level, decimal currentPrice)
    {
        var bucketWidth = currentPrice * (decimal)BucketPct;
        var barsAtLevel = bars.Where(b =>
        {
            var mid = b.Vwap > 0 ? b.Vwap : (b.High + b.Low) / 2m;
            return Math.Abs(mid - level) < bucketWidth * 2;
        }).ToList();

        if (barsAtLevel.Count == 0) return (double)(currentPrice * 0.01m);

        var rangeHigh = barsAtLevel.Max(b => b.High);
        var rangeLow  = barsAtLevel.Min(b => b.Low);
        return (double)(rangeHigh - rangeLow);
    }

    // ─── Signal 2: Delta Divergence ───────────────────────────────────────────

    private static (long netDelta, double score) ComputeDeltaDivergence(
        List<ITrade> trades, decimal level, decimal currentPrice, double priceRange)
    {
        if (trades.Count == 0) return (0, 0);

        var tolerance = currentPrice * (decimal)(BucketPct * 2);
        var tradesAtLevel = trades.Where(t => Math.Abs(t.Price - level) < tolerance).ToList();
        if (tradesAtLevel.Count == 0) return (0, 0);

        long buyVol = 0, sellVol = 0;
        foreach (var trade in tradesAtLevel)
        {
            var size = (long)trade.Size;
            if (trade.TakerSide == TakerSide.Buy)
                buyVol += size;
            else if (trade.TakerSide == TakerSide.Sell)
                sellVol += size;
            else
            {
                // Unknown: classify by position relative to absorption level midpoint
                if (trade.Price >= level) buyVol += size;
                else sellVol += size;
            }
        }

        var totalVol = buyVol + sellVol;
        if (totalVol == 0) return (0, 0);

        var netDelta = buyVol - sellVol;
        var imbalanceRatio = Math.Abs(netDelta) / (double)totalVol; // 0..1

        // Strong divergence: price didn't move despite heavy one-sided delta
        var priceMovePct = priceRange / (double)currentPrice;
        var divergence = imbalanceRatio * (1.0 - Math.Min(1.0, priceMovePct / 0.005));
        var score = Math.Min(2.0, divergence * 2.0);

        return (netDelta, score);
    }

    // ─── Signal 3: Time at Price ───────────────────────────────────────────────

    private static (int minutes, double score) ComputeTimeAtPrice(
        List<IBar> bars, decimal level, decimal currentPrice)
    {
        var tolerance = currentPrice * (decimal)(BucketPct * 2);
        var count = bars.Count(b =>
        {
            var mid = b.Vwap > 0 ? b.Vwap : (b.High + b.Low) / 2m;
            return Math.Abs(mid - level) < tolerance;
        });

        var ratio = bars.Count > 0 ? (double)count / bars.Count : 0;
        var score = Math.Min(2.0, ratio * 5.0);

        return (count, score);
    }

    // ─── Signal 4: Print Pattern (repeated clip sizes) ────────────────────────

    private static (int count, decimal size, double score) ComputePrintPattern(
        List<ITrade> trades, decimal level, decimal currentPrice, double priceRange)
    {
        if (trades.Count == 0) return (0, 0, 0);

        var tolerance = currentPrice * (decimal)(BucketPct * 2);
        var tradesAtLevel = trades
            .Where(t => Math.Abs(t.Price - level) < tolerance && t.Size > 0)
            .ToList();

        if (tradesAtLevel.Count < 3) return (tradesAtLevel.Count, 0, 0);

        // Bucket sizes to nearest round lot (100 shares) to catch algo clips
        var sizeGroups = tradesAtLevel
            .GroupBy(t => RoundToLot((long)t.Size))
            .Where(g => g.Key >= 100)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault();

        if (sizeGroups is null) return (0, 0, 0);

        var repeatCount = sizeGroups.Count();
        var repeatSize  = sizeGroups.Key;

        // 3 repeats barely scores; 10+ is strong
        var score = Math.Min(2.0, (repeatCount - 2) / 5.0);

        return (repeatCount, repeatSize, score);
    }

    private static decimal RoundToLot(long size) => (decimal)(size / 100 * 100);

    // ─── Signal 5: Structural Context ─────────────────────────────────────────

    private static (string label, decimal dist, double score) ComputeStructuralScore(
        decimal level, decimal currentPrice,
        decimal sessionHigh, decimal sessionLow, decimal vwap)
    {
        var candidates = new List<(string label, decimal price)>
        {
            ("Round $1",     Math.Round(level, 0)),
            ("Round $5",     Math.Round(level / 5m, 0) * 5m),
            ("Round $10",    Math.Round(level / 10m, 0) * 10m),
            ("Session High", sessionHigh),
            ("Session Low",  sessionLow),
            ("VWAP",         vwap),
        };

        var tol = currentPrice * (decimal)StructuralTolerancePct;

        var best = candidates
            .Select(c => (c.label, dist: Math.Abs(level - c.price)))
            .MinBy(c => c.dist);

        if (best.dist <= tol)     return (best.label, best.dist, 2.0);
        if (best.dist <= tol * 2) return (best.label, best.dist, 1.0);

        return (best.label, best.dist, 0.0);
    }

    // ─── VWAP ─────────────────────────────────────────────────────────────────

    private static decimal ComputeVwap(List<IBar> bars)
    {
        if (bars.Count == 0) return 0;

        var withVwap = bars.Where(b => b.Vwap > 0).ToList();
        if (withVwap.Count > 0)
            return withVwap.Average(b => b.Vwap);

        var totalV = bars.Sum(b => b.Volume);
        return totalV > 0
            ? bars.Sum(b => (b.High + b.Low + b.Close) / 3m * b.Volume) / totalV
            : bars[^1].Close;
    }
}
