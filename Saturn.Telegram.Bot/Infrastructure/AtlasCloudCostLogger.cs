using Microsoft.Extensions.Logging;

namespace Saturn.Bot.Service.Infrastructure;

/// <summary>
/// Пишет стоимость запросов к AtlasCloud и остаток баланса в отдельную категорию логгера:
/// её записи уровня Information дублируются в Telegram-чат с логами.
/// </summary>
public class AtlasCloudCostLogger
{
    public const string Category = "AtlasCloud.Cost";

    private readonly CurrencyClient.CurrencyClient _currencyClient;
    private readonly AtlasCloudBillingClient.AtlasCloudBillingClient _billingClient;
    private readonly ILogger _logger;

    public AtlasCloudCostLogger(
        CurrencyClient.CurrencyClient currencyClient,
        AtlasCloudBillingClient.AtlasCloudBillingClient billingClient,
        ILoggerFactory loggerFactory)
    {
        _currencyClient = currencyClient;
        _billingClient = billingClient;
        _logger = loggerFactory.CreateLogger(Category);
    }

    public async Task LogCostAsync(string model, decimal costUsd, string note, CancellationToken сancellationToken = default)
    {
        var usdRubRate = await _currencyClient.GetUsdRubRateAsync(сancellationToken);
        var balanceUsd = await _billingClient.GetAvailableBalanceUsdAsync(сancellationToken);

        var cost = FormatMoney(costUsd, usdRubRate, "F2", "F6");
        if (balanceUsd == null)
        {
            _logger.LogInformation("{Model}: {Cost} ({Note}), баланс недоступен", model, cost, note);
            return;
        }

        var balance = FormatMoney(balanceUsd.Value, usdRubRate, "F0", "F2");
        _logger.LogInformation("{Model}: {Cost} ({Note}), баланс {Balance}", model, cost, note, balance);
    }

    public void LogCostNotReported(string model, string note) =>
        _logger.LogWarning("{Model}: стоимость не получена ({Note})", model, note);

    private static string FormatMoney(decimal usd, decimal? usdRubRate, string rubFormat, string usdFormat) =>
        usdRubRate == null
            ? $"{usd.ToString(usdFormat)} USD (курс рубля недоступен)"
            : $"{(usd * usdRubRate.Value).ToString(rubFormat)} ₽ / {usd.ToString(usdFormat)} USD";
}
