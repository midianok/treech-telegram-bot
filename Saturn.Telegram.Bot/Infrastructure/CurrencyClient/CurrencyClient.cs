using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Saturn.Bot.Service.Infrastructure.CurrencyClient;

public class CurrencyClient
{
    private const string UsdRubCacheKey = "currency:usd-rub";
    private static readonly TimeSpan UsdRubCacheDuration = TimeSpan.FromHours(12);
    private static readonly TimeSpan UsdRubFailureCacheDuration = TimeSpan.FromMinutes(10);

    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _memoryCache;
    private readonly ILogger<CurrencyClient> _logger;

    public CurrencyClient(HttpClient httpClient, IMemoryCache memoryCache, ILogger<CurrencyClient> logger)
    {
        _httpClient = httpClient;
        _memoryCache = memoryCache;
        _logger = logger;
    }

    /// <summary>
    /// Курс доллара к рублю. Кешируется на 12 часов; неудачная попытка — на 10 минут,
    /// чтобы недоступный API не тормозил каждый вызов.
    /// </summary>
    public async Task<decimal?> GetUsdRubRateAsync(CancellationToken cancellationToken)
    {
        if (_memoryCache.TryGetValue(UsdRubCacheKey, out decimal? cachedRate))
        {
            return cachedRate;
        }

        var rate = await FetchUsdRubRateAsync(cancellationToken);
        _memoryCache.Set(UsdRubCacheKey, rate, rate == null ? UsdRubFailureCacheDuration : UsdRubCacheDuration);
        return rate;
    }

    private async Task<decimal?> FetchUsdRubRateAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var doc = JsonDocument.Parse(await _httpClient.GetStringAsync("v6/latest/USD", cancellationToken));

            if (doc.RootElement.TryGetProperty("rates", out var rates)
                && rates.TryGetProperty("RUB", out var rub)
                && rub.TryGetDecimal(out var rate))
            {
                return rate;
            }

            _logger.LogWarning("USD/RUB rate is missing in the exchange rate response");
            return null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "USD/RUB exchange rate request failed");
            return null;
        }
    }

    public async Task<string> GetRatesAsync(string from, string[] to, CancellationToken cancellationToken)
    {
        try
        {
            using var doc = JsonDocument.Parse(
                await _httpClient.GetStringAsync($"v6/latest/{Uri.EscapeDataString(from.ToUpper())}", cancellationToken));

            if (!doc.RootElement.TryGetProperty("rates", out var rates))
            {
                return """{"error":"Не удалось получить курсы валют"}""";
            }

            var filteredRates = new Dictionary<string, double>();
            foreach (var currency in to)
            {
                var key = currency.ToUpper();
                if (rates.TryGetProperty(key, out var rate))
                {
                    filteredRates[key] = rate.GetDouble();
                }
            }

            return JsonSerializer.Serialize(new { base_currency = from.ToUpper(), rates = filteredRates });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Exchange rate request for {From} failed", from);
            return $$$"""{"error":"Не удалось получить курсы валют: {{{ex.Message}}}"}""";
        }
    }
}
