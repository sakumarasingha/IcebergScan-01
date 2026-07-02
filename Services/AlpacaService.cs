using Alpaca.Markets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IcebergOrders.Services;

public sealed class AlpacaService
{
    private readonly IAlpacaDataClient _dataClient;
    private readonly ILogger<AlpacaService> _logger;

    public AlpacaService(IConfiguration config, ILogger<AlpacaService> logger)
    {
        _logger = logger;

        var mode = config["TRADING_MODE"] ?? "paper";
        string apiKey, secretKey;

        if (mode.Equals("paper", StringComparison.OrdinalIgnoreCase))
        {
            apiKey    = config["ALPACA_PAPER_API_KEY"]    ?? throw new InvalidOperationException("ALPACA_PAPER_API_KEY missing");
            secretKey = config["ALPACA_PAPER_SECRET_KEY"] ?? throw new InvalidOperationException("ALPACA_PAPER_SECRET_KEY missing");
            _dataClient = Environments.Paper.GetAlpacaDataClient(new SecretKey(apiKey, secretKey));
        }
        else
        {
            apiKey    = config["ALPACA_API_KEY"]    ?? throw new InvalidOperationException("ALPACA_API_KEY missing");
            secretKey = config["ALPACA_SECRET_KEY"] ?? throw new InvalidOperationException("ALPACA_SECRET_KEY missing");
            _dataClient = Environments.Live.GetAlpacaDataClient(new SecretKey(apiKey, secretKey));
        }
    }

    /// <summary>Returns up to one page (~1000) of 1-min bars for the given window.</summary>
    public async Task<List<IBar>> GetBarsAsync(string symbol, DateTime from, DateTime to)
    {
        try
        {
            var request = new HistoricalBarsRequest(symbol, from, to, BarTimeFrame.Minute)
            {
                Feed = MarketDataFeed.Iex
            };
            var page = await _dataClient.ListHistoricalBarsAsync(request);
            return [.. page.Items];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch bars for {Symbol}", symbol);
            return [];
        }
    }

    /// <summary>Returns up to one page of trades for the given window.</summary>
    public async Task<List<ITrade>> GetTradesAsync(string symbol, DateTime from, DateTime to)
    {
        try
        {
            var request = new HistoricalTradesRequest(symbol, from, to)
            {
                Feed = MarketDataFeed.Iex
            };
            var page = await _dataClient.ListHistoricalTradesAsync(request);
            return [.. page.Items];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch trades for {Symbol}", symbol);
            return [];
        }
    }

    public async Task<ISnapshot?> GetSnapshotAsync(string symbol)
    {
        try
        {
            return await _dataClient.GetSnapshotAsync(
                new LatestMarketDataRequest(symbol) { Feed = MarketDataFeed.Iex });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch snapshot for {Symbol}", symbol);
            return null;
        }
    }

    public async Task<IReadOnlyDictionary<string, ISnapshot>> GetSnapshotsAsync(IEnumerable<string> symbols)
    {
        try
        {
            return await _dataClient.ListSnapshotsAsync(
                new LatestMarketDataListRequest(symbols) { Feed = MarketDataFeed.Iex });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch snapshots");
            return new Dictionary<string, ISnapshot>();
        }
    }
}
