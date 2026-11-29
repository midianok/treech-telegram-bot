using Telegram.Bot.Types;

namespace Saturn.Telegram.Lib.Operation;

/// <summary>
/// Сообщение, которое обрабатывает текущая операция. Хранится в AsyncLocal, поэтому доступно
/// во всём асинхронном потоке операции, а в фоновых задачах (напоминания и т.п.) равно null.
/// </summary>
public static class OperationContext
{
    private static readonly AsyncLocal<Message?> Message = new();

    public static Message? CurrentMessage
    {
        get => Message.Value;
        set => Message.Value = value;
    }
}