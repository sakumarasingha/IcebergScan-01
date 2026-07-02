using IcebergOrders.Models;
using IcebergOrders.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IcebergOrders.Functions;

public sealed class IcebergScanFunction
{
    // Top 20 most liquid US tickers by avg daily volume
    private static readonly string[] Watchlist =
    [
        "SPY", "QQQ", "AAPL", "MSFT", "NVDA",
        "AMZN", "TSLA", "META", "GOOGL", "AMD",
        "NFLX", "BAC",  "JPM",  "XOM",  "PLTR",
        "SOFI", "MARA", "COIN", "RIVN", "F"
    ];

    private readonly AlpacaService   _alpaca;
    private readonly IcebergAnalyzer _analyzer;
    private readonly EmailService    _email;
    private readonly int             _barsLookback;
    private readonly int             _tradesLookback;
    private readonly ILogger<IcebergScanFunction> _logger;

    public IcebergScanFunction(
        AlpacaService alpaca,
        IcebergAnalyzer analyzer,
        EmailService email,
        IConfiguration config,
        ILogger<IcebergScanFunction> logger)
    {
        _alpaca         = alpaca;
        _analyzer       = analyzer;
        _email          = email;
        _logger         = logger;
        _barsLookback   = int.TryParse(config["BARS_LOOKBACK_MINUTES"],   out var b) ? b : 60;
        _tradesLookback = int.TryParse(config["TRADES_LOOKBACK_MINUTES"], out var t) ? t : 15;
    }

    // Runs every 15 minutes during market hours
    [Function("IcebergScan")]
    public async Task Run([TimerTrigger("0 */15 * * * *")] TimerInfo timer)
    {
        var now = DateTime.UtcNow;
        _logger.LogInformation("IcebergScan triggered at {Time}", now);

        if (!IsMarketOpen(now))
        {
            _logger.LogInformation("Market closed — skipping scan");
            return;
        }

        var barsFrom   = now.AddMinutes(-_barsLookback);
        var tradesFrom = now.AddMinutes(-_tradesLookback);

        var signals = new List<IcebergSignal>();

        foreach (var symbol in Watchlist)
        {
            try
            {
                _logger.LogDebug("Scanning {Symbol}...", symbol);

                var (bars, trades, snapshot) = await FetchDataAsync(symbol, barsFrom, tradesFrom, now);

                if (snapshot is null)
                {
                    _logger.LogWarning("{Symbol}: snapshot unavailable — skipping", symbol);
                    continue;
                }

                var signal = _analyzer.Analyze(symbol, bars, trades, snapshot);
                if (signal is not null)
                {
                    signals.Add(signal);
                    _logger.LogInformation("SIGNAL: {Symbol} score={Score:F2} direction={Dir}",
                        symbol, signal.TotalScore, signal.Direction);
                }

                // Polite rate limiting — Alpaca free tier: 200 req/min
                await Task.Delay(350);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error scanning {Symbol}", symbol);
            }
        }

        _logger.LogInformation("Scan complete — {Count} signal(s) found", signals.Count);

        if (signals.Count > 0)
            await _email.SendAlertAsync(signals, now);
    }

    private async Task<(List<Alpaca.Markets.IBar> bars,
                         List<Alpaca.Markets.ITrade> trades,
                         Alpaca.Markets.ISnapshot? snapshot)>
        FetchDataAsync(string symbol, DateTime barsFrom, DateTime tradesFrom, DateTime to)
    {
        var barsTask     = _alpaca.GetBarsAsync(symbol, barsFrom, to);
        var tradesTask   = _alpaca.GetTradesAsync(symbol, tradesFrom, to);
        var snapshotTask = _alpaca.GetSnapshotAsync(symbol);

        await Task.WhenAll(barsTask, tradesTask, snapshotTask);

        return (barsTask.Result, tradesTask.Result, snapshotTask.Result);
    }

    // US equity market hours: 09:30–16:00 ET (14:30–21:00 UTC), Mon–Fri
    private static bool IsMarketOpen(DateTime utcNow)
    {
        var et = TimeZoneInfo.ConvertTimeFromUtc(
            utcNow,
            TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"));

        if (et.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return false;

        var open  = new TimeOnly(9,  30);
        var close = new TimeOnly(16, 00);
        var now   = TimeOnly.FromDateTime(et);

        return now >= open && now < close;
    }
}
