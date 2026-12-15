using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;

namespace DerevenkaBot.Core.Infrastructure;

public sealed class FakeChatProvider : IChatProvider
{
    public Task<ChannelReaction> CommentAsync(string instructions, IReadOnlyList<ChatMessage> post, CancellationToken ct) =>
        Task.FromResult(new ChannelReaction("Тестовый комментарий. Для настоящих шуток включи OpenAI.", "", ""));

    public Task<string> PrepareDrawingAsync(string prompt, DrawingSource source, CancellationToken ct) =>
        Task.FromResult(source.IsRevision ? source.Answer + " Правка: " + prompt : "Иллюстрация к теме «" + prompt + "» в тестовом режиме.");

    public Task<string> ReplyAsync(IReadOnlyList<ChatMessage> messages, CancellationToken ct) =>
        Task.FromResult("💬 Тестовый режим: сообщение получено. Для настоящих ответов включите OpenAI-провайдер.\n\n" + messages.Last().Content);
}
