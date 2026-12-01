using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenAI.Chat;
using Saturn.Bot.Service.Services.Abstractions;
using Saturn.Bot.Service.Services.Prompts;
using Saturn.Bot.Service.Services.Tools.Utils;
using Saturn.Telegram.Db.Repositories.Abstractions;
using Saturn.Telegram.Lib.Exceptions;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Saturn.Bot.Service.Services.Tools;

/// <summary>
/// Edits the Telegram avatar of a chat member during an AI chat conversation and posts the result.
/// Shares the paid edit quota with edit_image. Created per request.
/// </summary>
public class EditAvatarChatTool : IChatTool
{
    private static readonly GenerationProgressOptions ProgressOptions = new(
        Title: "🖌 Колдую над аватаркой",
        ProcessingStage: "редактирую",
        ChatAction: ChatAction.UploadPhoto,
        ExpectedDuration: TimeSpan.FromSeconds(30),
        FailureText: "не смог отредактировать аватарку, попробуй ещё раз");

    private readonly ITelegramBotClient _telegramBotClient;
    private readonly IAiService _aiService;
    private readonly IMessageRepository _messageRepository;
    private readonly IGenerationProgressService _generationProgressService;
    private readonly ImageEditQuota _quota;
    private readonly ChatToolContext _context;
    private readonly ILogger _logger;
    private bool _imageSent;

    public EditAvatarChatTool(
        ITelegramBotClient telegramBotClient,
        IAiService aiService,
        IMessageRepository messageRepository,
        IGenerationProgressService generationProgressService,
        ImageEditQuota quota,
        ChatToolContext context,
        ILogger logger)
    {
        _telegramBotClient = telegramBotClient;
        _aiService = aiService;
        _messageRepository = messageRepository;
        _generationProgressService = generationProgressService;
        _quota = quota;
        _context = context;
        _logger = logger;
    }

    public string FunctionName => "edit_avatar";

    public ChatTool Definition => ToolDefinition;

    private static readonly ChatTool ToolDefinition = PromptLibrary.Tool("edit_avatar", new
    {
        type = "object",
        properties = new
        {
            user_id = new { type = "integer" },
            username = new { type = "string" },
            prompt = new { type = "string" }
        },
        required = new[] { "prompt" }
    });

    public async Task<string> ExecuteAsync(string arguments, CancellationToken cancellationToken)
    {
        if (_imageSent)
        {
            return ToolArguments.Error("Одна аватарка за ответ");
        }

        using var doc = JsonDocument.Parse(arguments);
        var prompt = ToolArguments.GetString(doc.RootElement, "prompt");
        if (prompt == null)
        {
            return ToolArguments.Error("Опиши, что сделать с аватаркой");
        }

        var request = _context.Request;
        var chatAuthors = await _messageRepository.GetChatAuthorsAsync(request.Chat.Id, cancellationToken);
        var member = ChatMemberLookup.Find(chatAuthors, doc.RootElement, out var error);
        if (member == null)
        {
            return error!;
        }

        byte[]? avatar;
        try
        {
            avatar = await ChatMemberLookup.DownloadAvatarAsync(_telegramBotClient, member.UserId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to download avatar of user {UserId}", member.UserId);
            avatar = null;
        }

        if (avatar == null)
        {
            return ToolArguments.Error(
                "У участника нет аватарки или она скрыта настройками приватности. Не выдумывай результат, скажи об этом своими словами");
        }

        // The model tends to soften or lose details when retelling the request, so the edit model also gets the original wording
        prompt = PromptLibrary.Get("Media/EditAvatar", new { prompt, request = _context.RequestText });

        var user = request.From!;
        var charge = await _quota.TryChargeAsync(user, nameof(EditAvatarChatTool), cancellationToken);
        if (charge == ImageEditCharge.Denied)
        {
            var balance = await _quota.GetBalanceAsync(user, cancellationToken);
            var wait = _quota.GetFreeEditWait(user);
            return ToolArguments.Result(new
            {
                ok = false,
                limitReached = true,
                note =
                    $"Аватарку НЕ отредактировал: бесплатное редактирование на этот час у собеседника уже использовано, " +
                    $"а платное стоит {_quota.Cost} трич койнов, у него на балансе {balance}. " +
                    $"Следующее бесплатное редактирование будет через {Math.Ceiling(wait.TotalMinutes):0} мин. " +
                    "Ответь ему своими словами, что редактировать пока не будешь: можно подождать до бесплатного или пополнить баланс командой «баланс». " +
                    "Не делай вид, что картинка будет"
            });
        }

        try
        {
            _logger.LogInformation("Editing avatar of user {TargetUserId} for user {UserId} in chat {ChatId} ({Charge}): {Prompt}",
                member.UserId, user.Id, request.Chat.Id, charge, prompt);
            await _generationProgressService.RunAsync(
                request,
                ProgressOptions,
                onStatusChanged => _aiService.EditImageAsync([avatar], prompt, onStatusChanged),
                async result =>
                {
                    using var stream = new MemoryStream(result);
                    await _telegramBotClient.SendPhoto(request.Chat.Id, new InputFileStream(stream),
                        replyParameters: new ReplyParameters
                            { MessageId = request.Id, AllowSendingWithoutReply = true },
                        cancellationToken: cancellationToken);
                },
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await _quota.RefundAsync(user, charge, nameof(EditAvatarChatTool), CancellationToken.None);
            _logger.LogWarning(ex, "Avatar editing from the AI chat failed");
            return ex switch
            {
                AiContentModerationException => ToolArguments.Error(
                    "Аватарка не прошла модерацию, так отредактировать нельзя"),
                AiBudgetExhaustedException => ToolArguments.Error("Деньги на генерацию кончились"),
                _ => ToolArguments.Error("Не получилось отредактировать, собеседник уже видит сообщение об ошибке")
            };
        }

        _imageSent = true;
        _context.MarkActionTaken();
        var name = $"{member.FirstName} {member.LastName}".Trim();
        return ToolArguments.Result(new { ok = true, note = $"Отредактированная аватарка участника {name} отправлена в чат" });
    }
}
