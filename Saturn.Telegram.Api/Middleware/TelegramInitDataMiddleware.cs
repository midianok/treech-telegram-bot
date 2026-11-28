using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Saturn.Telegram.Api.Middleware;

public class TelegramInitDataMiddleware(RequestDelegate next, IConfiguration config, ILogger<TelegramInitDataMiddleware> logger)
{
    public const string UserIdItemKey = "TelegramUserId";
    public const string UserItemKey = "TelegramUser";

    public async Task InvokeAsync(HttpContext ctx)
    {
        var botToken = config["BOT_TOKEN"];
        var initData = ctx.Request.Headers["X-Telegram-Init-Data"].FirstOrDefault();
        if (string.IsNullOrEmpty(botToken))
        {
            Reject(ctx, "BOT_TOKEN is not configured");
            return;
        }

        if (string.IsNullOrEmpty(initData))
        {
            Reject(ctx, "X-Telegram-Init-Data header is missing or empty");
            return;
        }

        if (!TryValidate(initData, botToken, out var userId, out var user, out var failure))
        {
            Reject(ctx, failure);
            return;
        }

        if (userId.HasValue)
        {
            ctx.Items[UserIdItemKey] = userId.Value;
        }

        if (user is not null)
        {
            ctx.Items[UserItemKey] = user;
        }

        await next(ctx);
    }

    private void Reject(HttpContext ctx, string reason)
    {
        logger.LogWarning("Init data rejected for {Method} {Path}: {Reason}. User-Agent: {UserAgent}",
            ctx.Request.Method, ctx.Request.Path, reason, ctx.Request.Headers.UserAgent.ToString());
        ctx.Response.StatusCode = 401;
    }

    private static bool TryValidate(string initData, string botToken, out long? userId, out TelegramInitDataUser? user, out string failure)
    {
        userId = null;
        user = null;
        failure = string.Empty;

        var pairs = initData.Split('&')
            .Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2)
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]));

        var fields = string.Join(",", pairs.Keys.OrderBy(k => k));

        if (!pairs.TryGetValue("hash", out var hash))
        {
            failure = $"no hash field (fields: {fields}; length {initData.Length})";
            return false;
        }

        if (!pairs.TryGetValue("auth_date", out var authDateStr) || !long.TryParse(authDateStr, out var unix))
        {
            failure = $"auth_date is missing or invalid (fields: {fields})";
            return false;
        }

        var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(unix);
        if (age > TimeSpan.FromHours(24))
        {
            failure = $"auth_date is too old: {age.TotalHours:F1} h";
            return false;
        }

        var dataCheckString = string.Join('\n', pairs
            .Where(p => p.Key != "hash")
            .OrderBy(p => p.Key)
            .Select(p => $"{p.Key}={p.Value}"));

        var secretKey = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(botToken));
        var expectedHashBytes = HMACSHA256.HashData(secretKey, Encoding.UTF8.GetBytes(dataCheckString));

        byte[] hashBytes;
        try
        {
            hashBytes = Convert.FromHexString(hash);
        }
        catch (FormatException)
        {
            failure = $"hash is not hex (length {hash.Length})";
            return false;
        }

        if (!CryptographicOperations.FixedTimeEquals(expectedHashBytes, hashBytes))
        {
            failure = $"hash mismatch (fields: {fields}; auth_date age {age.TotalMinutes:F0} min)";
            return false;
        }

        if (pairs.TryGetValue("user", out var userJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(userJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var idProp) && idProp.TryGetInt64(out var id))
                {
                    userId = id;
                    user = new TelegramInitDataUser(id,
                        GetString(root, "username"),
                        GetString(root, "first_name"),
                        GetString(root, "last_name"));
                }
            }
            catch (JsonException) { }
        }

        return true;
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>Пользователь из проверенного initData Mini App.</summary>
public record TelegramInitDataUser(long Id, string? Username, string? FirstName, string? LastName);