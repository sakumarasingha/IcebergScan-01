using IcebergOrders.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Mail;
using System.Text;

namespace IcebergOrders.Services;

public sealed class EmailService
{
    private readonly string _sender;
    private readonly string _password;
    private readonly string[] _recipients;
    private readonly bool _enabled;
    private readonly ILogger<EmailService> _logger;

    public EmailService(IConfiguration config, ILogger<EmailService> logger)
    {
        _logger    = logger;
        _sender    = config["GMAIL_SENDER"]    ?? "";
        _password  = config["GMAIL_PASSWORD"]  ?? "";
        _enabled   = bool.TryParse(config["SEND_EMAIL"], out var v) && v;
        _recipients = (config["ALERT_RECIPIENTS"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public async Task SendAlertAsync(List<IcebergSignal> signals, DateTime scanTime)
    {
        if (!_enabled)
        {
            _logger.LogInformation("Email disabled — skipping ({Count} signals)", signals.Count);
            return;
        }

        if (_recipients.Length == 0 || string.IsNullOrEmpty(_sender))
        {
            _logger.LogWarning("Email not configured — no recipients or sender");
            return;
        }

        var subject = signals.Count == 1
            ? $"[Iceberg] {signals[0].Symbol} — {signals[0].Direction} @ ${signals[0].PriceLevel:F2}"
            : $"[Iceberg] {signals.Count} Signals Detected — {scanTime:HH:mm} UTC";

        var body = BuildHtmlBody(signals, scanTime);

        try
        {
            using var client = new SmtpClient("smtp.gmail.com", 587)
            {
                EnableSsl   = true,
                Credentials = new NetworkCredential(_sender, _password)
            };

            using var msg = new MailMessage
            {
                From       = new MailAddress(_sender, "Iceberg Scanner"),
                Subject    = subject,
                Body       = body,
                IsBodyHtml = true
            };

            foreach (var r in _recipients)
                msg.To.Add(r);

            await client.SendMailAsync(msg);
            _logger.LogInformation("Alert email sent to {Recipients}", string.Join(", ", _recipients));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send alert email");
        }
    }

    private static string BuildHtmlBody(List<IcebergSignal> signals, DateTime scanTime)
    {
        var sb = new StringBuilder();
        sb.AppendLine("""
            <!DOCTYPE html>
            <html>
            <head>
            <style>
              body { font-family: Arial, sans-serif; background: #0d1117; color: #c9d1d9; margin: 0; padding: 20px; }
              h1 { color: #58a6ff; border-bottom: 1px solid #30363d; padding-bottom: 8px; }
              h2 { color: #f0f6fc; margin-top: 30px; }
              .signal-card {
                background: #161b22; border: 1px solid #30363d; border-radius: 8px;
                padding: 16px; margin-bottom: 20px;
              }
              .direction-buy  { color: #3fb950; font-weight: bold; font-size: 1.1em; }
              .direction-sell { color: #f85149; font-weight: bold; font-size: 1.1em; }
              .score-total { font-size: 1.4em; font-weight: bold; color: #e3b341; }
              table { border-collapse: collapse; width: 100%; margin-top: 12px; }
              th { background: #21262d; color: #8b949e; font-size: 0.8em;
                   text-transform: uppercase; padding: 6px 10px; text-align: left; }
              td { padding: 6px 10px; border-bottom: 1px solid #21262d; }
              .bar { display: inline-block; height: 10px; background: #388bfd;
                     border-radius: 2px; vertical-align: middle; }
              .footer { color: #8b949e; font-size: 0.8em; margin-top: 30px; border-top: 1px solid #30363d; padding-top: 10px; }
            </style>
            </head>
            <body>
            """);

        sb.AppendLine($"<h1>🧊 Iceberg Order Report — {scanTime:yyyy-MM-dd HH:mm} UTC</h1>");
        sb.AppendLine($"<p>{signals.Count} iceberg signal{(signals.Count > 1 ? "s" : "")} detected across the watchlist.</p>");

        foreach (var s in signals.OrderByDescending(x => x.TotalScore))
        {
            var dirClass = s.Direction.Contains("Buyer") ? "direction-buy" : "direction-sell";
            var emoji    = s.Direction.Contains("Buyer") ? "🟢" : "🔴";

            sb.AppendLine($"""
                <div class="signal-card">
                  <h2>{emoji} {s.Symbol} &nbsp; <span style="color:#8b949e;font-size:0.7em">@ ${s.CurrentPrice:F2}</span></h2>
                  <div class="{dirClass}">{s.Direction}</div>
                  <div style="margin:6px 0">
                    Absorption Level: <strong>${s.PriceLevel:F2}</strong> &nbsp;|&nbsp;
                    Score: <span class="score-total">{s.TotalScore:F2} / 10</span>
                  </div>
                  <table>
                    <tr>
                      <th>Signal</th><th>Score</th><th>Detail</th>
                    </tr>
                    <tr>
                      <td>Absorption</td>
                      <td>{ScoreBar(s.AbsorptionScore)} {s.AbsorptionScore:F2}</td>
                      <td>{s.VolumeAtLevel:N0} vol at level ({s.VolumeRatio:F1}× avg bar vol)</td>
                    </tr>
                    <tr>
                      <td>Delta Divergence</td>
                      <td>{ScoreBar(s.DeltaDivergenceScore)} {s.DeltaDivergenceScore:F2}</td>
                      <td>Net Δ = {s.NetDelta:+#;-#;0} shares — price held</td>
                    </tr>
                    <tr>
                      <td>Time at Price</td>
                      <td>{ScoreBar(s.TimeAtPriceScore)} {s.TimeAtPriceScore:F2}</td>
                      <td>{s.MinutesAtLevel} min consolidated at level</td>
                    </tr>
                    <tr>
                      <td>Print Pattern</td>
                      <td>{ScoreBar(s.PrintPatternScore)} {s.PrintPatternScore:F2}</td>
                      <td>{s.RepeatedPrintCount}× repeated {s.RepeatPrintSize:N0}-share clips</td>
                    </tr>
                    <tr>
                      <td>Structural Context</td>
                      <td>{ScoreBar(s.StructuralScore)} {s.StructuralScore:F2}</td>
                      <td>Near {s.NearestStructuralLevel} (${s.DistanceFromStructure:F2} away)</td>
                    </tr>
                    <tr style="background:#0d1117">
                      <td><strong>Session VWAP</strong></td>
                      <td colspan="2">${s.SessionVwap:F2}</td>
                    </tr>
                  </table>
                </div>
                """);
        }

        sb.AppendLine("""
              <div class="footer">
                Generated by Iceberg Scanner · Alpaca Markets data · For informational purposes only.<br>
                This is not financial advice.
              </div>
            </body>
            </html>
            """);

        return sb.ToString();
    }

    private static string ScoreBar(double score)
    {
        var pct = (int)(Math.Min(score / 2.0, 1.0) * 80);
        return $"<span class='bar' style='width:{pct}px'></span>";
    }
}
