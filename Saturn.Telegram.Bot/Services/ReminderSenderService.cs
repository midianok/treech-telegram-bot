using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenAI.Chat;
using Saturn.Bot.Service.Services.Abstractions;
using Saturn.Bot.Service.Services.Prompts;
using Saturn.Telegram.Db.Entities;
using Saturn.Telegram.Db.Repositories.Abstractions;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Saturn.Bot.Service.Services;

/// <summary>Posts reminders set through the AI chat when their time comes, reworded by the chat's AI agent.</summary>
public class ReminderSenderService : BackgroundService
{
    private const int BatchSize = 20;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(20);

    private readonly ITelegramBotClient _telegramBotClient;
    private readonly IReminderRepository _reminderRepository;
    private readonly IChatCachedRepository _chatCachedRepository;
    private readonly IAiService _aiService;
    private readonly ILogger<ReminderSenderService> _logger;

    public ReminderSenderService(
        ITelegramBotClient telegramBotClient,
        IReminderRepository reminderRepository,
        IChatCachedRepository chatCachedRepository,
        IAiService aiService,
        ILogger<ReminderSenderService> logger)
    {
        _telegramBotClient = telegramBotClient;
        _reminderRepository = reminderRepository;
        _chatCachedRepository = chatCachedRepository;
        _aiService = aiService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            try
            {
                await SendDueRemindersAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Failed to process due reminders");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task SendDueRemindersAsync(CancellationToken cancellationToken)
    {
        var reminders = await _reminderRepository.GetDueAsync(DateTime.UtcNow, BatchSize, cancellationToken);
        foreach (var reminder in reminders)
        {
            try
            {
                var text = BuildText(reminder, await GenerateReminderTextAsync(reminder, cancellationToken));
                await _telegramBotClient.SendMessage(
                    reminder.ChatId,
                    text,
                    ParseMode.Html,
                    reminder.RequestMessageId == null
                        ? null
                        : new ReplyParameters
                            { MessageId = (int)reminder.RequestMessageId, AllowSendingWithoutReply = true },
                    cancellationToken: cancellationToken);
                _logger.LogInformation("Reminder {ReminderId} sent to chat {ChatId} for user {UserId}", reminder.Id,
                    reminder.ChatId, reminder.UserId);
            }
            catch (ApiRequestException ex) when (ex.ErrorCode != (int)HttpStatusCode.TooManyRequests)
            {
                _logger.LogWarning(ex, "Reminder {ReminderId} for chat {ChatId} rejected by Telegram, dropping it",
                    reminder.Id, reminder.ChatId);
            }

            await _reminderRepository.MarkSentAsync(reminder.Id, DateTime.UtcNow, cancellationToken);
        }
    }

    /// <summary>Asks the chat's AI agent to word the reminder in its own voice; falls back to the stored text if the model fails.</summary>
    private async Task<string> GenerateReminderTextAsync(ReminderEntity reminder, CancellationToken cancellationToken)
    {
        try
        {
            var chatEntity = await _chatCachedRepository.GetAsync(reminder.ChatId);
            var messages = new List<ChatMessage>();
            if (!string.IsNullOrEmpty(chatEntity.AiAgent?.Prompt))
            {
                messages.Add(new SystemChatMessage(chatEntity.AiAgent.Prompt));
            }

            messages.Add(new UserChatMessage(PromptLibrary.Get("Reminder",
                new { name = FormatName(reminder.User), text = reminder.Text })));

            var result = await _aiService.CompleteChatAsync(messages, cancellationToken);
            if (!string.IsNullOrWhiteSpace(result))
            {
                return result.Trim();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to generate text for reminder {ReminderId}, sending it as is", reminder.Id);
        }

        return $"напоминаю: {reminder.Text}";
    }

    private static string BuildText(ReminderEntity reminder, string body)
    {
        var text = $"⏰ {Mention(reminder.User, reminder.UserId)}\n{WebUtility.HtmlEncode(body)}";
        if (reminder.CreatedByUserId != reminder.UserId)
        {
            text += $"\n<i>просил(а) напомнить {WebUtility.HtmlEncode(FormatName(reminder.CreatedByUser))}</i>";
        }

        return text;
    }

    private static string Mention(UserEntity? user, long userId) =>
        string.IsNullOrEmpty(user?.Username)
            ? $"<a href=\"tg://user?id={userId}\">{WebUtility.HtmlEncode(FormatName(user))}</a>"
            : $"@{user.Username}";

    private static string FormatName(UserEntity? user)
    {
        if (user == null)
        {
            return "кто-то";
        }

        var name = $"{user.FirstName} {user.LastName}".Trim();
        if (!string.IsNullOrEmpty(name))
        {
            return name;
        }

        return string.IsNullOrEmpty(user.Username) ? "кто-то" : $"@{user.Username}";
    }
}