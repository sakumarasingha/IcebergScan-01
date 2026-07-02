namespace IcebergOrders.Models;

public record IcebergSignal
{
    public required string Symbol { get; init; }
    public required decimal PriceLevel { get; init; }
    public required string Direction { get; init; }        // "Hidden Buyer" | "Hidden Seller"
    public required double TotalScore { get; init; }

    // Individual signal scores (0–2 each, threshold sum = 3.0)
    public required double AbsorptionScore { get; init; }
    public required double DeltaDivergenceScore { get; init; }
    public required double TimeAtPriceScore { get; init; }
    public required double PrintPatternScore { get; init; }
    public required double StructuralScore { get; init; }

    // Supporting data
    public required long VolumeAtLevel { get; init; }
    public required double AvgBarVolume { get; init; }
    public required double VolumeRatio { get; init; }
    public required long NetDelta { get; init; }
    public required int MinutesAtLevel { get; init; }
    public required int RepeatedPrintCount { get; init; }
    public required decimal RepeatPrintSize { get; init; }
    public required string NearestStructuralLevel { get; init; }
    public required decimal DistanceFromStructure { get; init; }
    public required decimal CurrentPrice { get; init; }
    public required decimal SessionVwap { get; init; }
    public required DateTime DetectedAt { get; init; }
}
