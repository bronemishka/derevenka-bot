using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;
using Microsoft.Extensions.Logging;

namespace DerevenkaBot.Core.Application;

public sealed class ChatService(ImageDatabase db, ImageOptions images, ChatOptions options,
    IChatProvider provider, ITelegramGateway telegram, ILogger<ChatService> logger, IImageAssetStore? assetStore = null)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new();
    private readonly ImageAccessService access = new(db, images);
    private readonly IImageAssetStore assets = assetStore ?? new LocalAssetStore(images, db);
    public bool Enabled => options.Enabled;

    public bool IsReply(Actor actor, int messageId) => FindAnswer(actor, messageId) != null;
    internal ChatTurn? FindAnswer(Actor actor, int messageId, bool drawing = false) => db.Run(s => s.Chats
        .Find(x => x.Id == DatabaseState.ActorKey(actor))?.History(drawing).Find(x => x.MessageIds.Contains(messageId)));

    public async Task EnqueueAsync(Actor actor, int messageId, string prompt, string key, CancellationToken ct,
        ChatScreenshot? screenshot = null)
    {
        if (!await ValidateAsync(actor, messageId, prompt, ct)) return;
        ct.ThrowIfCancellationRequested();
        db.Run(s =>
        {
            if (!access.IsAllowed(s, actor) || s.ChatRequests.Any(x => x.Id == key) || s.Updates.Any(x => x.Id == key)) return false;
            var actorKey = DatabaseState.ActorKey(actor);
            var chat = s.Chats.Find(x => x.Id == actorKey);
            if (chat == null) { chat = new() { Id = actorKey }; s.Chats.Add(chat); }
            Queue(s, chat, new() { Id = key, Actor = actor, MessageId = messageId, Prompt = prompt, Screenshot = screenshot });
            ImageConversationService.CloseActive(s, actor);
            return true;
        });
    }

    internal (bool Queued, string Text) QueueDrawingDraft(Actor actor, int messageId, int sourceId, string key, string? revision = null) => db.Run(s =>
    {
        if (!Enabled || !access.IsAllowed(s, actor)) return (false, Texts.DrawingUnavailable);
        if (revision?.Length > options.MaxInputCharacters) return (false, $"Сократи правку до {options.MaxInputCharacters} символов.");
        var chat = s.Chats.Find(x => x.Id == DatabaseState.ActorKey(actor));
        var source = chat?.History(revision != null).Find(x => !x.Failed && x.MessageIds.Contains(sourceId));
        if (chat == null || source == null) return (false, Texts.DrawingUnavailable);
        if (s.ChatRequests.Any(x => x.Id == key) || s.Updates.Any(x => x.Id == key)) return (false, Texts.AlreadyHandled);
        if (revision != null) ImageConversationService.CloseActive(s, actor);
        var previous = s.ChatRequests.Where(x => x.Actor == actor && x.ConversationVersion == chat.Version &&
            x.DrawingSource?.TurnKey == source.Key && x.Prompt == (revision ?? source.Prompt));
        if (previous.Any(x => x.Status is JobStatus.Queued or JobStatus.Generating)) return (false, "Готовлю описание…");
        if (previous.Any(x => chat.DrawingDrafts.Any(d => d.Key == x.Id && !d.Failed && d.MessageIds.Count > 0)))
            return (false, "Готовый черновик уже отправлен в этот чат.");
        Queue(s, chat, new() { Id = key, Actor = actor, MessageId = messageId, Prompt = revision ?? source.Prompt,
            DrawingSource = new(source.Key, source.Answer, revision != null) });
        return (true, "Готовлю описание…");
    });

    private static void Queue(DatabaseState state, ChatConversation chat, ChatRequest request)
    {
        request.ConversationVersion = chat.Version;
        request.Sequence = state.ChatRequests.Select(x => x.Sequence).DefaultIfEmpty().Max() + 1;
        state.ChatRequests.Add(request);
    }

    public void Reset(Actor actor) => db.Run(s =>
    {
        var chat = s.Chats.Find(x => x.Id == DatabaseState.ActorKey(actor));
        if (chat != null) { chat.Version++; chat.Turns.Clear(); chat.DrawingDrafts.Clear(); }
        foreach (var request in s.ChatRequests.Where(x => x.Actor == actor && x.Status is JobStatus.Queued or JobStatus.Generating))
            request.Finish(JobStatus.Cancelled);
        return true;
    });

    private async Task<bool> ValidateAsync(Actor actor, int messageId, string prompt, CancellationToken ct)
    {
        if (!Enabled) { await telegram.SendTextAsync(actor.ChatId, messageId, Texts.ChatDisabled, ct); return false; }
        if (prompt.Length > options.MaxInputCharacters)
        {
            await telegram.SendTextAsync(actor.ChatId, messageId,
                $"Сообщение слишком длинное. Сократи его до {options.MaxInputCharacters} символов.", ct);
            return false;
        }
        return true;
    }

    private bool IsCurrent(DatabaseState state, Actor actor, ChatRequest? request) => access.IsAllowed(state, actor) &&
        (request == null || state.ChatRequests.Any(x => x.Id == request.Id && x.LeaseOwner == request.LeaseOwner &&
            x.Status == JobStatus.Generating) && state.Chats.Any(x => x.Id == DatabaseState.ActorKey(actor) && x.Version == request.ConversationVersion));

    public async Task ReplyAsync(Actor actor, int messageId, string prompt, string key, CancellationToken ct, ChatRequest? request = null)
    {
        if (!await ValidateAsync(actor, messageId, prompt, ct)) return;
        var drawing = request?.DrawingSource != null;
        var actorKey = DatabaseState.ActorKey(actor);
        var version = request?.ConversationVersion ?? db.Run(s => s.Chats.Find(x => x.Id == actorKey)?.Version ?? 0);
        var gate = gates.GetOrAdd($"{actorKey}:{version}", _ => new(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!access.IsAllowed(actor)) return;
            var state = db.Run(s =>
            {
                if (!IsCurrent(s, actor, request)) return (Chat: (ChatConversation?)null, Duplicate: false);
                var chat = s.Chats.Find(x => x.Id == actorKey);
                if (chat == null) { chat = new() { Id = actorKey }; s.Chats.Add(chat); }
                var duplicate = s.Updates.Any(x => x.Id == key);
                if (!duplicate) s.Updates.Add(new(key));
                return (Chat: (ChatConversation?)chat, Duplicate: duplicate);
            });
            if (state.Chat == null) return;
            var turn = state.Chat.History(drawing).Find(x => x.Key == key);
            if (state.Duplicate && turn == null) return;
            if (!state.Duplicate)
            {
                turn = new() { Key = key, Prompt = prompt, Screenshot = request?.Screenshot };
                var snapshot = drawing ? "Готовлю описание для /imagine…" : "";
                using var progress = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var progressTask = ProgressAsync(actor, state.Chat.Version, request, Guid.NewGuid(), () => Volatile.Read(ref snapshot), progress.Token);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
                    if (request?.DrawingSource is { } source)
                    {
                        var description = (await provider.PrepareDrawingAsync(prompt, source, timeout.Token)).Trim();
                        if (description.StartsWith("/imagine", StringComparison.OrdinalIgnoreCase) &&
                            (description.Length == 8 || char.IsWhiteSpace(description[8]))) description = description[8..].Trim();
                        if (description.Length > 3000) throw new ProviderException("drawing_prompt_too_long");
                        turn.Answer = description;
                    }
                    else
                    {
                        var history = state.Chat.Turns.Where(x => !x.Failed).TakeLast(options.HistoryTurns)
                            .SelectMany(x => new[] { new ChatMessage("user", x.Prompt), new ChatMessage("assistant", x.Answer) }).ToList();
                        var image = turn.Screenshot == null ? null : await ReadScreenshotAsync(turn.Screenshot, timeout.Token);
                        history.Add(new("user", prompt) { Image = image });
                        if (image != null && !db.Run(s => IsCurrent(s, actor, request))) return;
                        turn.Answer = await provider.ReplyStreamingAsync(history, text => Volatile.Write(ref snapshot, text), timeout.Token);
                    }
                    if (string.IsNullOrWhiteSpace(turn.Answer)) throw new ProviderException("chat_empty_response");
                }
                catch (Exception ex) when (ex is ProviderException or HttpRequestException or JsonException or IOException ||
                    ex is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    logger.LogWarning("Chat provider failed: {Type}", ex.GetType().Name);
                    turn.Answer = ex switch
                    {
                        ProviderException { Code: "chat_web_search_unavailable" } => Texts.ChatSearchUnavailable,
                        ProviderException { Code: "chat_screenshot" } => Texts.ChatScreenshotUnavailable,
                        _ => drawing ? Texts.DrawingFailure : Texts.ChatFailure
                    };
                    turn.Failed = true;
                }
                finally
                {
                    await progress.CancelAsync();
                    await progressTask;
                }
                if (!access.IsAllowed(actor)) return;
                if (!db.Run(s =>
                {
                    var chat = s.Chats.Single(x => x.Id == actorKey);
                    if (chat.Version != state.Chat.Version || !IsCurrent(s, actor, request)) return false;
                    chat.Remember(turn, options.HistoryTurns, drawing);
                    return true;
                })) return;
            }
            var chunks = drawing ? [turn!.Answer] : Chunks(turn!.Answer).ToArray();
            // A Telegram retry reuses the saved answer, without another paid request.
            for (var i = turn.MessageIds.Count; i < chunks.Length; i++)
            {
                if (!db.Run(s => IsCurrent(s, actor, request) && s.Chats.Single(x => x.Id == actorKey).Version == state.Chat.Version)) return;
                var sent = drawing && !turn.Failed
                    ? await telegram.SendDrawingDraftAsync(actor, messageId, turn.Answer, ct)
                    : await telegram.SendChatAnswerAsync(actor, messageId, chunks[i], ct, offerDrawing: !turn.Failed && i == chunks.Length - 1);
                db.Run(s =>
                {
                    if (IsCurrent(s, actor, request)) s.Chats.Single(x => x.Id == actorKey).History(drawing).Find(x => x.Key == key)?.MessageIds.Add(sent);
                    return true;
                });
            }
        }
        finally { gate.Release(); }
    }

    private async Task<ProviderAsset> ReadScreenshotAsync(ChatScreenshot screenshot, CancellationToken ct)
    {
        try
        {
            if (screenshot.File?.Size > images.MaxInputFileMb * 1024L * 1024) throw new InvalidDataException("file_size");
            await using var stream = screenshot.AssetId is { } id ? await assets.OpenReadAsync(id, ct)
                : await telegram.DownloadAsync(screenshot.File!, ct);
            var png = await LocalAssetStore.NormalizeAsync(stream, screenshot.File?.MimeType, images, ct);
            return new(png.Bytes, "image/png");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { throw new ProviderException("chat_screenshot"); }
    }

    private async Task ProgressAsync(Actor actor, int version, ChatRequest? request, Guid draftId, Func<string> getText, CancellationToken ct)
    {
        string? previous = null;
        var lastSent = DateTimeOffset.MinValue;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!db.Run(s => IsCurrent(s, actor, request) && s.Chats.Single(x => x.Id == DatabaseState.ActorKey(actor)).Version == version)) return;
                var text = getText();
                try
                {
                    if (text != previous || DateTimeOffset.UtcNow - lastSent >= TimeSpan.FromSeconds(4))
                    {
                        await telegram.ShowChatProgressAsync(actor, draftId, ct, text);
                        previous = text; lastSent = DateTimeOffset.UtcNow;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { logger.LogDebug("Chat progress unavailable: {Type}", ex.GetType().Name); }
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static IEnumerable<string> Chunks(string answer)
    {
        var chunk = new StringBuilder();
        var escapedLength = 0;
        foreach (var (segment, href) in ChatCitationLinks.Segments(answer))
        {
            if (href != null)
            {
                var cost = Math.Min(3500, Texts.Escape(segment).Length);
                if (escapedLength + cost > 3500) { yield return chunk.ToString(); chunk.Clear(); escapedLength = 0; }
                chunk.Append(segment); escapedLength += cost;
                continue;
            }
            foreach (var rune in segment.EnumerateRunes())
            {
                var text = rune.ToString();
                var length = Texts.Escape(text).Length;
                if (escapedLength + length > 3500) { yield return chunk.ToString(); chunk.Clear(); escapedLength = 0; }
                chunk.Append(text); escapedLength += length;
            }
        }
        if (chunk.Length > 0) yield return chunk.ToString();
    }
}
