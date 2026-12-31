using Saturn.Bot.Service.Extensions;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Saturn.Bot.Service.Options;
using Saturn.Telegram.Db;
using Saturn.Telegram.Db.Entities;
using Saturn.Telegram.Lib.Operation;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Saturn.Bot.Service.Operations.Statistics;

public class ShowTopStatOperation : IOperation
{
    private const string YearlyCommand = "топ стата за год";
    private static readonly TimeZoneInfo MoscowTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");

    private readonly ITelegramBotClient _telegramBotClient;
    private readonly IDbContextFactory<SaturnContext> _contextFactory;
    private readonly BotOptions _botOptions;

    public ShowTopStatOperation(ITelegramBotClient telegramBotClient, IDbContextFactory<SaturnContext> contextFactory, IOptions<BotOptions> botOptions)
    {
        _telegramBotClient = telegramBotClient;
        _contextFactory = contextFactory;
        _botOptions = botOptions.Value;
    }

    public bool Validate(Message msg, UpdateType type) =>
        msg.HasText("топ стата") || msg.HasText(YearlyCommand);

    public async Task OnMessageAsync(Message msg, UpdateType type, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var isYearly = msg.HasText(YearlyCommand);
        var periodStart = isYearly ? GetYearStartUtc() : GetMondayDate();

        var topUsersByMessageCount = await db.Messages
            .Where(x => x.ChatId == msg.Chat.Id && x.MessageDate >= periodStart && x.MessageDate < DateTime.Now)
            .GroupBy(x => x.UserId)
            .Select(x => new
            {
                User = x.First().User!,
                MessageCount = x.Count()
            })
            .OrderByDescending(x => x.MessageCount)
            .Take(10).ToListAsync(cancellationToken);

        var replyMessage = new StringBuilder(isYearly
            ? "Топ по сообщениям с начала года:\n"
            : "Топ за неделю по сообщениям:\n");
        var iterator = 1;

        foreach (var user in topUsersByMessageCount)
        {
            var userName = user.User.GetSilentHtmlLink();
            var emoji = GetEmoji(iterator++);
            replyMessage.Append($"{emoji} {userName}: {user.MessageCount}\n");
        }

        var keyboard = new InlineKeyboardMarkup(
            InlineKeyboardButton.WithUrl("Открыть приложение", $"https://t.me/{_botOptions.BotUsername}/app?startapp={msg.Chat.Id}"));

        await _telegramBotClient.SendMessage(msg.Chat, replyMessage.ToString(), ParseMode.Html,
            new ReplyParameters { MessageId = msg.Id }, replyMarkup: keyboard,
            linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true }, cancellationToken: cancellationToken);
    }

    private static DateTime GetYearStartUtc()
    {
        var nowInMoscow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, MoscowTimeZone);
        var yearStartInMoscow = new DateTime(nowInMoscow.Year, 1, 1);
        return TimeZoneInfo.ConvertTimeToUtc(yearStartInMoscow, MoscowTimeZone);
    }

    private DateTime GetMondayDate() =>
        DateTime.Now.DayOfWeek switch
        {
            DayOfWeek.Monday => DateTime.Now.Date,
            DayOfWeek.Tuesday => DateTime.Now.AddDays(-1).Date,
            DayOfWeek.Wednesday => DateTime.Now.AddDays(-2).Date,
            DayOfWeek.Thursday => DateTime.Now.AddDays(-3).Date,
            DayOfWeek.Friday => DateTime.Now.AddDays(-4).Date,
            DayOfWeek.Saturday => DateTime.Now.AddDays(-5).Date,
            DayOfWeek.Sunday => DateTime.Now.AddDays(-6).Date,
            _ => throw new ArgumentOutOfRangeException()
        };

    private string GetEmoji(int iterator) =>
        iterator switch
        {
            1 => "🥇",
            2 => "🥈",
            3 => "🥉",
            _ => string.Empty
        };
}
