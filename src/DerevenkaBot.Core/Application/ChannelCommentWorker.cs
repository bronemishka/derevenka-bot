using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DerevenkaBot.Core.Application;

public sealed class ChannelCommentWorker(ImageDatabase db, ImageOptions images, ChatOptions chat, IChatProvider provider,
    ITelegramGateway telegram, ILogger<ChannelCommentWorker> logger) : BackgroundService
{
    private readonly ChannelStore store = new(db, images.OwnerUserId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!images.Enabled || !chat.Enabled || images.OwnerUserId <= 0) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await ProcessOneAsync(stoppingToken)) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Channel queue unavailable: {Type}", ex.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    public async Task<bool> ProcessOneAsync(CancellationToken ct, DateTimeOffset? now = null)
    {
        if (!images.Enabled || !chat.Enabled || images.OwnerUserId <= 0 ||
            store.Claim(now ?? DateTimeOffset.UtcNow) is not { } job) return false;
        var (post, profile) = job;
        var caption = post.Caption;
        var stage = "Не удалось получить картинку.";
        try
        {
            if (!post.Preview && (caption.Contains("#безбота", StringComparison.OrdinalIgnoreCase) || images.UseFakeProvider))
                return true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(chat.TimeoutSeconds));
            var files = post.Parts.Values.Select(p => p.Image).OfType<InputFile>().Take(images.MaxInputImages).ToList();
            if (caption.Length == 0 && files.Count == 0) return true;
            var messages = new List<ChatMessage>();
            long bytes = 0;
            foreach (var file in files)
            {
                await using var stream = await telegram.DownloadAsync(file, timeout.Token);
                var png = await LocalAssetStore.NormalizeAsync(stream, file.MimeType, images, timeout.Token);
                bytes += png.Bytes.Length;
                if (bytes > 24 * 1024 * 1024) break;
                messages.Add(new("user", $"Кадр {messages.Count + 1}") { Image = new(png.Bytes, "image/png") });
            }
            var limited = caption.Length <= chat.MaxInputCharacters ? caption : caption[..chat.MaxInputCharacters];
            messages.Insert(0, new("user", ChannelVoice.Context(profile, limited, messages.Count)));
            if (store.Profile().Revision != profile.Revision) return true;
            stage = "Не удалось получить ответ от модели.";
            var reaction = await provider.CommentAsync(ChannelVoice.Instructions(), messages, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            // Pause, rebind or forget while a paid request was in progress also cancels publication and learning.
            if (store.Profile().Revision != profile.Revision) return true;
            var ok = ChannelVoice.Publishable(reaction.Comment, profile);
            if (post.Preview)
            {
                await telegram.SendTextAsync(post.ChatId, post.ReplyId, ok
                    ? "🧪 <b>Только для тебя</b>\n\n" + Texts.Escape(reaction.Comment)
                    : "🧪 На этот пост я бы промолчал.", ct);
                return true;
            }
            if (!ok)
            {
                store.Finish(profile.Revision, "Пропустил пост без подходящей шутки.");
                return true;
            }
            stage = "Не получилось отправить комментарий. Проверь права бота в обсуждении и доступность поста.";
            await telegram.SendCommentAsync(post.ChatId, post.ReplyId, reaction.Comment, ct);
            store.Finish(profile.Revision, "Комментарий опубликован.", reaction);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Channel comment unavailable: {Type}", ex.GetType().Name);
            if (post.Preview) await telegram.SendTextAsync(post.ChatId, post.ReplyId, stage, ct);
            else store.Finish(profile.Revision, stage);
        }
        return true;
    }
}
