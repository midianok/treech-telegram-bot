namespace Saturn.Telegram.Lib.Extensions;

public static class MessageLinks
{
    private const long SupergroupIdOffset = -1_000_000_000_000;

    /// <summary>
    /// Base of a link to a message in the chat, like https://t.me/c/2680016267/. Only supergroups have
    /// such links (they open for chat members), so for other chats there is nothing to link to.
    /// </summary>
    public static string? GetMessageLinkPrefix(long chatId)
    {
        if (chatId > SupergroupIdOffset)
        {
            return null;
        }

        return $"https://t.me/c/{SupergroupIdOffset - chatId}/";
    }

    public static string? GetMessageLink(long chatId, int messageId) =>
        GetMessageLinkPrefix(chatId) is { } prefix ? $"{prefix}{messageId}" : null;
}
