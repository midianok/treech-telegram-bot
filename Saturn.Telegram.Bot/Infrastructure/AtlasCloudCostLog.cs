namespace Saturn.Bot.Service.Infrastructure;

/// <summary>
/// Отдельная категория логгера для стоимости запросов к AtlasCloud:
/// её записи уровня Information дублируются в Telegram-чат с логами.
/// </summary>
public static class AtlasCloudCostLog
{
    public const string Category = "AtlasCloud.Cost";
}
