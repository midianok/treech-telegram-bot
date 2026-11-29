using Microsoft.Extensions.Logging;
using Saturn.Telegram.Lib.Extensions;
using Saturn.Telegram.Lib.Operation;

namespace Saturn.Bot.Service.Infrastructure;

/// <summary>
/// Пишет стоимость запросов к AtlasCloud и остаток баланса в отдельную категорию логгера:
/// её записи уровня Information дублируются в Telegram-чат с логами. К записи добавляется ссылка
/// на сообщение, которое породило запрос, если запрос сделан в рамках операции.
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

    public async Task LogCostAsync(string model, decimal costUsd, string note, CancellationToken cancellationToken = default)
    {
        var usdRubRate = await _currencyClient.GetUsdRubRateAsync(cancellationToken);
        var balanceUsd = await _billingClient.GetAvailableBalanceUsdAsync(cancellationToken);

        var cost = FormatMoney(costUsd, usdRubRate, "F2", "F6");
        var source = FormatSource();
        if (balanceUsd == null)
        {
            _logger.LogInformation("{Model}: {Cost} ({Note}), баланс недоступен{Source}", model, cost, note, source);
            return;
        }

        var balance = FormatMoney(balanceUsd.Value, usdRubRate, "F0", "F2");
        _logger.LogInformation("{Model}: {Cost} ({Note}), баланс {Balance}{Source}", model, cost, note, balance, source);
    }

    public void LogCostNotReported(string model, string note) =>
        _logger.LogWarning("{Model}: стоимость не получена ({Note}){Source}", model, note, FormatSource());

    /// <summary>
    /// Ссылка на сообщение, которое обрабатывает текущая операция. Ссылки бывают только у супергрупп,
    /// для остальных чатов пишутся id чата и сообщения; вне операции (напоминания и т.п.) — пусто.
    /// </summary>
    private static string FormatSource()
    {
        var message = OperationContext.CurrentMessage;
        if (message == null)
        {
            return string.Empty;
        }

        var link = MessageLinks.GetMessageLink(message.Chat.Id, message.Id);
        return link == null
            ? $"\nчат {message.Chat.Id}, сообщение {message.Id}"
            : $"\n[сообщение]({link})";
    }

    private static string FormatMoney(decimal usd, decimal? usdRubRate, string rubFormat, string usdFormat) =>
        usdRubRate == null
            ? $"{usd.ToString(usdFormat)} USD (курс рубля недоступен)"
            : $"{(usd * usdRubRate.Value).ToString(rubFormat)} ₽ / {usd.ToString(usdFormat)} USD";
}
