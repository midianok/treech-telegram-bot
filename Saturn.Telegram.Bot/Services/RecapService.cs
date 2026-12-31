using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OpenAI.Chat;
using Saturn.Bot.Service.Services.Abstractions;
using Saturn.Bot.Service.Services.Prompts;
using Saturn.Telegram.Db;
using Saturn.Telegram.Lib.Exceptions;
using Telegram.Bot.Types;

namespace Saturn.Bot.Service.Services;

public class RecapService(IDbContextFactory<SaturnContext> contextFactory, IAiService ai)
{
    private const int MaxBatchLength = 64_000;
    private static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
    private static readonly DateTimeFormatInfo Russian = CultureInfo.GetCultureInfo("ru-RU").DateTimeFormat;

    public static bool TryParseCommand(string? text, out int? month)
    {
        month = null;
        if (text == null) return false;
        var trimmed = text.AsSpan().TrimStart();
        if (!trimmed.StartsWith("рекап", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("recap", StringComparison.OrdinalIgnoreCase)) return false;

        var parts = text.ToLowerInvariant().Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
        if (parts is not ["рекап" or "recap", ..]) return false;
        if (parts is [_, "за", "год"]) return true;
        if (parts is not [_, var name]) return false;

        var index = Array.IndexOf(Russian.MonthNames, name);
        if (index < 0) return false;
        month = index + 1;
        return true;
    }

    private static DateTime ToMoscowTime(DateTime timestamp)
    {
        // Npgsql's legacy timestamp mode returns local time for timestamptz.
        var utc = timestamp.Kind == DateTimeKind.Local ? timestamp.ToUniversalTime() : timestamp;
        return TimeZoneInfo.ConvertTimeFromUtc(utc, Moscow);
    }

    public async Task<string?> CreateAsync(Message request, int? month, Action<string> status, CancellationToken token)
    {
        var now = ToMoscowTime(request.Date);
        var period = month.HasValue ? $"{Russian.GetMonthName(month.Value)} {now.Year}" : $"{now.Year} год";
        var notes = new List<string>();
        for (var m = month ?? 1; m <= (month ?? now.Month); m++)
        {
            var start = new DateTime(now.Year, m, 1);
            if (start > now) break;

            var label = Russian.GetMonthName(m);
            status($"читаю {label}");
            var batches = await ReadMonthAsync(request, start, token);
            if (batches.Count == 0) continue;

            while (batches.Count > 1)
            {
                var summaries = new List<string>();
                foreach (var batch in batches)
                    summaries.Add(await CompleteAsync("Recap/Highlights", label, batch, token));
                batches = Pack(summaries);
            }

            if (month.HasValue)
                notes.Add(batches[0]);
            else
            {
                // Give each month a bounded share of the annual prompt.
                var highlights = await CompleteAsync("Recap/Highlights", label, batches[0], token);
                notes.Add($"{label}\n{highlights}");
            }
        }

        if (notes.Count == 0) return null;

        status("пишу итоги");
        var recap = await CompleteAsync("Recap/Story", period, string.Join("\n\n", notes), token);
        return $"🎞 Рекап за {period}\n\n{recap}";
    }

    private async Task<List<string>> ReadMonthAsync(Message request, DateTime start, CancellationToken token)
    {
        var from = TimeZoneInfo.ConvertTimeToUtc(start, Moscow);
        var until = TimeZoneInfo.ConvertTimeToUtc(start.AddMonths(1), Moscow);
        await using var db = await contextFactory.CreateDbContextAsync(token);
        var messages = await db.Messages
            .Where(x => x.ChatId == request.Chat.Id && !x.IsBot && x.Id != request.Id &&
                        x.MessageDate >= from && x.MessageDate < until && x.MessageDate <= request.Date &&
                        !string.IsNullOrWhiteSpace(x.Text))
            .OrderBy(x => x.MessageDate).ThenBy(x => x.Id)
            .Select(x => new { x.MessageDate, x.User!.Username, x.User.FirstName, x.Text })
            .ToListAsync(token);

        return Pack(messages.Where(x => !TryParseCommand(x.Text, out _)).Select(x =>
        {
            var date = ToMoscowTime(x.MessageDate);
            var author = string.IsNullOrEmpty(x.Username) ? x.FirstName : "@" + x.Username;
            return $"{date:dd.MM HH:mm} {author}: {x.Text}";
        }));
    }

    private static List<string> Pack(IEnumerable<string> lines)
    {
        var batches = new List<string>();
        var buffer = new StringBuilder();
        foreach (var line in lines)
        {
            if (buffer.Length + line.Length + Environment.NewLine.Length > MaxBatchLength)
            {
                batches.Add(buffer.ToString());
                buffer.Clear();
            }
            buffer.AppendLine(line);
        }
        if (buffer.Length > 0) batches.Add(buffer.ToString());
        return batches;
    }

    private async Task<string> CompleteAsync(string template, string period, string data, CancellationToken token)
    {
        var prompt = PromptLibrary.Get(template, new { period });
        var text = await ai.CompleteChatAsync([new SystemChatMessage(prompt), new UserChatMessage(data)], token);
        if (string.IsNullOrWhiteSpace(text)) throw new AiEmptyResponseException();

        // Leave room for the Telegram heading and keep 12 monthly summaries within a batch.
        const int maxLength = 4000;
        text = text.Trim();
        if (text.Length <= maxLength) return text;
        var end = char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
        return text[..end] + "…";
    }
}
