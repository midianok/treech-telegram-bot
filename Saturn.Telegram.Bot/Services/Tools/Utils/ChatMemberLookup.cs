using System.Text.Json;
using Saturn.Telegram.Db.Repositories.Abstractions;
using Saturn.Telegram.Lib.Extensions;
using Telegram.Bot;

namespace Saturn.Bot.Service.Services.Tools.Utils;

/// <summary>
/// Finds the chat member a tool call is about by its user_id or username argument,
/// and downloads members' avatars.
/// </summary>
public static class ChatMemberLookup
{
    /// <summary>
    /// The member named by the user_id or username argument. When there is none or the name is ambiguous,
    /// returns null and <paramref name="error"/> holds the tool result to give back to the model.
    /// </summary>
    public static ChatAuthor? Find(List<ChatAuthor> chatAuthors, JsonElement arguments, out string? error)
    {
        error = null;
        var userId = ToolArguments.GetLong(arguments, "user_id");
        var username = ToolArguments.GetString(arguments, "username");

        ChatAuthor? member;
        if (userId != null)
        {
            member = chatAuthors.FirstOrDefault(a => a.UserId == userId);
        }
        else if (username != null)
        {
            var candidates = ChatAuthorMatcher.Find(chatAuthors, username);
            member = ChatAuthorMatcher.FindExactUsername(candidates, username);
            if (member == null && candidates.Count > 1)
            {
                error = ToolArguments.Result(new
                {
                    ambiguous_user = true,
                    note = "Под запрос подходят несколько участников. Спроси у собеседника, кого он имел в виду, перечислив варианты",
                    candidates = candidates.Select(a => new { user_id = a.UserId, username = a.Username, name = $"{a.FirstName} {a.LastName}".Trim() })
                });
                return null;
            }
            member ??= candidates.FirstOrDefault();
        }
        else
        {
            error = ToolArguments.Error("Укажи user_id или username");
            return null;
        }

        if (member == null)
        {
            error = ToolArguments.Error(
                $"В чате нет участника «{(object?)userId ?? username}». Не подставляй другого человека, уточни у собеседника");
        }
        return member;
    }

    /// <summary>The member's current avatar in the largest size, or null when there is none or it is hidden.</summary>
    public static async Task<byte[]?> DownloadAvatarAsync(ITelegramBotClient telegramBotClient, long userId, CancellationToken cancellationToken)
    {
        var photos = await telegramBotClient.GetUserProfilePhotos(userId, limit: 1, cancellationToken: cancellationToken);
        var fileId = photos.Photos.FirstOrDefault()?.MaxBy(x => x.FileSize)?.FileId;
        if (string.IsNullOrEmpty(fileId))
        {
            return null;
        }

        return await telegramBotClient.DownloadFileAsync(fileId, cancellationToken);
    }
}
