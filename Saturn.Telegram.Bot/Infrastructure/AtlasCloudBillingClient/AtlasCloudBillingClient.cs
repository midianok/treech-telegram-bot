using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Saturn.Bot.Service.Infrastructure.AtlasCloudBillingClient;

public class AtlasCloudBillingClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<AtlasCloudBillingClient> _logger;

    public AtlasCloudBillingClient(HttpClient httpClient, ILogger<AtlasCloudBillingClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <summary>
    /// Доступный баланс аккаунта в долларах или null, если его не удалось получить.
    /// </summary>
    public async Task<decimal?> GetAvailableBalanceUsdAsync(CancellationToken сancellationToken)
    {
        try
        {
            using var json = await _httpClient.GetFromJsonAsync<JsonDocument>("public/v1/balance", сancellationToken);
            var root = json!.RootElement;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                root = data;
            }

            var balance = root.TryGetProperty("available", out var available) ? ReadUsd(available) : null;
            if (balance == null)
            {
                _logger.LogWarning("AtlasCloud balance response has no available USD amount");
            }

            return balance;
        }
        catch (Exception ex) when (!сancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "AtlasCloud balance request failed");
            return null;
        }
    }

    private static decimal? ReadUsd(JsonElement money)
    {
        if (money.ValueKind != JsonValueKind.Object || !money.TryGetProperty("value", out var value))
        {
            return null;
        }

        var currency = money.TryGetProperty("currency", out var currencyElement) ? currencyElement.GetString() : null;
        if (currency != null && !currency.Equals("usd", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
            JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var number) => number,
            _ => null
        };
    }
}
