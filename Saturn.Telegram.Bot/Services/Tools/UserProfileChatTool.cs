using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenAI.Chat;
using Saturn.Bot.Service.Services.Abstractions;
using Saturn.Bot.Service.Services.Tools.Utils;
using Saturn.Telegram.Db.Repositories.Abstractions;
using Telegram.Bot;
using Saturn.Bot.Service.Services.Prompts;

namespace Saturn.Bot.Service.Services.Tools;

/// <summary>
/// Reads the Telegram profile (bio and avatar) of a member of the chat the request came from.
/// Bound to a single chat, so it is created per request instead of being registered in DI.
/// </summary>
public class UserProfileChatTool : IChatTool
{
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string FunctionName => "get_user_profile";

    public ChatTool Definition => ToolDefinition;

    private static readonly ChatTool ToolDefinition = PromptLibrary.Tool("get_user_profile", new
    {
        type = "object",
        properties = new
        {
            user_id = new { type = "integer" },
            username = new { type = "string" }
        }
    });

    private readonly ITelegramBotClient _telegramBotClient;
    private readonly IAiService _aiService;
    private readonly IMessageRepository _messageRepository;
    private readonly long _chatId;
    private readonly ILogger<UserProfileChatTool> _logger;

    public UserProfileChatTool(
        ITelegramBotClient telegramBotClient,
        IAiService aiService,
        IMessageRepository messageRepository,
        long chatId,
        ILogger<UserProfileChatTool> logger)
    {
        _telegramBotClient = telegramBotClient;
        _aiService = aiService;
        _messageRepository = messageRepository;
        _chatId = chatId;
        _logger = logger;
    }

    public async Task<string> ExecuteAsync(string arguments, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(arguments);
        var chatAuthors = await _messageRepository.GetChatAuthorsAsync(_chatId, cancellationToken);
        var member = ChatMemberLookup.Find(chatAuthors, doc.RootElement, out var error);
        if (member == null)
        {
            return error!;
        }

        _logger.LogInformation("Reading profile of user {UserId} (@{Username}) in chat {ChatId}", member.UserId, member.Username, _chatId);

        var bioTask = GetBioAsync(member.UserId, cancellationToken);
        var avatarTask = DescribeAvatarAsync(member.UserId, cancellationToken);
        await Task.WhenAll(bioTask, avatarTask);

        return JsonSerializer.Serialize(new
        {
            user_id = member.UserId,
            username = member.Username,
            name = $"{member.FirstName} {member.LastName}".Trim(),
            bio = bioTask.Result ?? "нет или скрыто",
            avatar = avatarTask.Result ?? "нет или скрыта"
        }, JsonOptions);
    }

    private async Task<string?> GetBioAsync(long userId, CancellationToken cancellationToken)
    {
        try
        {
            var chat = await _telegramBotClient.GetChat(userId, cancellationToken);
            return string.IsNullOrWhiteSpace(chat.Bio) ? null : chat.Bio;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Failed to get bio of user {UserId}", userId);
            return null;
        }
    }

    private async Task<string?> DescribeAvatarAsync(long userId, CancellationToken cancellationToken)
    {
        try
        {
            var fileData = await ChatMemberLookup.DownloadAvatarAsync(_telegramBotClient, userId, cancellationToken);
            if (fileData == null)
            {
                return null;
            }

            return await _aiService.CompleteChatAsync(
            [
                new UserChatMessage(
                    ChatMessageContentPart.CreateImagePart(new BinaryData(fileData), "image/jpeg", ChatImageDetailLevel.Auto),
                    ChatMessageContentPart.CreateTextPart(PromptLibrary.Get("AvatarDescription")))
            ], cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Failed to describe avatar of user {UserId}", userId);
            return null;
        }
    }
}
