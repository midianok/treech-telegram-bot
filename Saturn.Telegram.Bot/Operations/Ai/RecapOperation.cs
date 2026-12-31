using Microsoft.Extensions.Options;
using Saturn.Bot.Service.Options;
using Saturn.Bot.Service.Services;
using Saturn.Bot.Service.Services.Abstractions;
using Saturn.Bot.Service.Services.Prompts;
using Saturn.Telegram.Lib.Attributes;
using Saturn.Telegram.Lib.Infrastructure.Abstractions;
using Saturn.Telegram.Lib.Operation;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Saturn.Bot.Service.Operations.Ai;

[ChatOnly]
public class RecapOperation(
    ITelegramBotClient bot,
    IOptions<BotOptions> options,
    RecapService recapService,
    IAiService ai,
    IGenerationProgressService progress,
    ISaveMessageService saveMessage) : IOperation
{
    private const int MaxCaptionLength = 1024;

    public bool Validate(Message msg, UpdateType type) =>
        type == UpdateType.Message &&
        !string.IsNullOrWhiteSpace(options.Value.AdminUsername) &&
        string.Equals(msg.From?.Username, options.Value.AdminUsername, StringComparison.OrdinalIgnoreCase) &&
        RecapService.TryParseCommand(msg.Text, out _);

    public async Task OnMessageAsync(Message msg, UpdateType type, CancellationToken cancellationToken)
    {
        if (!RecapService.TryParseCommand(msg.Text, out var month)) return;

        var progressOptions = new GenerationProgressOptions(
            Title: "🎞 Собираю рекап",
            ProcessingStage: "рисую обложку",
            ChatAction: ChatAction.UploadPhoto,
            ExpectedDuration: TimeSpan.FromMinutes(month == null ? 3 : 1),
            FailureText: "не смог закончить рекап, попробуй ещё раз");

        var reply = new ReplyParameters { MessageId = msg.Id };
        await progress.RunAsync(
            msg, progressOptions,
            async status =>
            {
                var text = await recapService.CreateAsync(msg, month, status, cancellationToken);
                if (text == null) return (Text: "за этот период в чате тишина", Image: (byte[]?)null);

                status("рисую обложку");
                var prompt = PromptLibrary.Get("Recap/Image", new { text });
                try
                {
                    var image = await ai.GenerateImageAsync(prompt, status);
                    return (Text: text, Image: image);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    await SendTextAsync(text);
                    throw;
                }
            },
            async result =>
            {
                var caption = result.Text.Length <= MaxCaptionLength ? result.Text : null;
                if (result.Image == null || caption == null)
                    await SendTextAsync(result.Text);

                if (result.Image == null) return;

                using var stream = new MemoryStream(result.Image);
                var photo = await bot.SendPhoto(msg.Chat, new InputFileStream(stream, "recap.jpg"),
                    caption: caption,
                    replyParameters: reply, cancellationToken: cancellationToken);
                await saveMessage.SaveMessageAsync(photo);
            },
            cancellationToken);

        async Task SendTextAsync(string text)
        {
            var message = await bot.SendMessage(msg.Chat, text, replyParameters: reply, cancellationToken: cancellationToken);
            await saveMessage.SaveMessageAsync(message);
        }
    }
}
