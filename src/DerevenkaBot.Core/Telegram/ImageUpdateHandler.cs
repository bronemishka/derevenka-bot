using System.Text.Json;
using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;

namespace DerevenkaBot.Core.Telegram;

// Public integration entry point: existing hosts can route their raw Update here without running polling.
public sealed class ImageUpdateHandler(ImageOptions options, TelegramOptions bot, ImageDatabase db,
    ImageJobService jobs, IImageAssetStore assets, ITelegramGateway telegram, ChatService? chats = null,
    TelegramAccessProfiles? profileSync = null)
{
    private readonly ImageAccessService access = new(db, options);
    private readonly ImageConversationService conversation = new(db);
    private readonly PromptCleanup promptCleanup = new(db, telegram);
    private readonly AccessRequestService requests = new(db, options);
    private readonly TelegramImageInputs uploads = new(db, options, assets, telegram);
    private readonly SantaHandler santa = new(db, options, bot, telegram, chats);
    private readonly ChannelHandler channel = new(db, options, telegram, chats);
    public Task<bool> HandleAsync(global::Telegram.Bot.Types.Update update, CancellationToken ct) =>
        HandleAsync(JsonSerializer.SerializeToElement(update, global::Telegram.Bot.JsonBotAPI.Options), ct);
    internal void BufferAlbums(IEnumerable<global::Telegram.Bot.Types.Update> updates)
    {
        if (!options.Enabled) return;
        // Record parts in the same getUpdates response before any Telegram acknowledgement can delay a sibling.
        foreach (var update in updates)
        {
            if (update.Message is not { MediaGroupId: { } group, From: { IsBot: false } sender } message ||
                message.IsAutomaticForward) continue;
            var actor = new Actor(message.Chat.Id, sender.Id, message.Chat.Type == global::Telegram.Bot.Types.Enums.ChatType.Private);
            if (access.IsAllowed(actor))
                uploads.Remember(actor, message.Id, group,
                    GetFile(JsonSerializer.SerializeToElement(message, global::Telegram.Bot.JsonBotAPI.Options)), bufferOnly: true);
        }
    }
    public async Task<bool> HandleAsync(JsonElement update, CancellationToken ct)
    {
        if (!options.Enabled) return false;
        var key = "update:" + update.GetProperty("update_id").GetInt64();
        if (update.TryGetProperty("callback_query", out var callback)) return await Callback(callback, key, ct);
        if (!update.TryGetProperty("message", out var message)) return false;
        if (message.TryGetProperty("is_automatic_forward", out var automatic) && automatic.ValueKind == JsonValueKind.True)
            return channel.Observe(message);
        if (!message.TryGetProperty("from", out var from) ||
            from.TryGetProperty("is_bot", out var isBot) && isBot.GetBoolean()) return false;
        var actor = GetActor(message, from);
        var messageId = message.GetProperty("message_id").GetInt32();
        var text = message.TryGetProperty("text", out var t) ? t.GetString()! :
            message.TryGetProperty("caption", out t) ? t.GetString()! : "";
        var command = ""; var prompt = text.Trim();
        if (prompt.StartsWith('/') && !message.TryGetProperty("forward_origin", out _))
        {
            var pieces = prompt.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            var name = pieces[0].Split('@', 2);
            if (name.Length == 2 && !name[1].Equals(bot.Username, StringComparison.OrdinalIgnoreCase)) return false;
            command = name[0].ToLowerInvariant();
            prompt = pieces.Length == 2 ? pieces[1].Trim() : "";
            if (command == "/channel")
            {
                if (!channel.IsOwner(actor)) return false;
                if (!MarkCallback(key)) return true;
                await CloseForNavigationAsync(actor, ct);
                await channel.CommandAsync(actor, messageId, message, prompt, ct);
                return true;
            }
            if (command == "/santa" || command == "/start" && (prompt == "santa" || prompt.StartsWith("santa_", StringComparison.Ordinal)))
            {
                access.Observe(actor, ReadProfile(from));
                await santa.OpenAsync(actor, prompt == "santa" ? "" : prompt, ct);
                return true;
            }
            if (command.StartsWith("/ai_")) command = "/" + command[4..];
            if (command == "/start") command = "/help";
            if (command is not ("/chat" or "/imagine" or "/edit" or "/reset" or "/cancel" or "/help" or "/usage" or "/allow" or "/revoke" or "/access" or "/id" or "/request_access" or "/requests")) return false;
        }
        int? replyId = message.TryGetProperty("reply_to_message", out var reply) ? reply.GetProperty("message_id").GetInt32() : null;
        TelegramUserProfile? forwardedTarget = null;
        var file = GetFile(message);
        var albumId = message.TryGetProperty("media_group_id", out var album) ? album.GetString() : null;
        if ((file != null || albumId != null) && db.Run(s => s.Updates.Any(x => x.Id == key))) return true;
        var explicitImagine = command == "/imagine";
        var useActivePrompt = explicitImagine || actor.IsPrivate && command is "" or "/cancel";
        var replyPrompt = replyId != null ? conversation.FindReply(actor.ChatId, replyId.Value) :
            useActivePrompt ? conversation.FindActive(actor) : null;
        // A private note can leave this chat only as a reply to the matching invitation.
        if (replyId == null && command == "" && replyPrompt != null &&
            (replyPrompt.Action.StartsWith("ss:tosanta:") || replyPrompt.Action.StartsWith("ss:togift:")))
            replyPrompt = null;
        if (replyPrompt?.Action.StartsWith("ss:", StringComparison.Ordinal) == true && command is "" or "/cancel")
        {
            if (ReadProfile(from) is { } player)
            {
                access.Observe(actor, player);
                await santa.InputAsync(actor, player, replyPrompt, message.TryGetProperty("text", out _) ? prompt : "", command == "/cancel", ct);
            }
            return true;
        }
        // A pending /chat invitation also requires an explicit Reply.
        if (replyId == null && replyPrompt?.Action is "chat" or "draw-edit") replyPrompt = null;
        if (explicitImagine && replyPrompt != null && (replyPrompt.Owner != actor || replyPrompt.ExpiresAt <= DateTimeOffset.UtcNow))
        {
            // A client may still attach an old reply target to a fresh command.
            if (replyPrompt.Owner == actor) await promptCleanup.RemoveClosedAsync(actor, ct);
            replyPrompt = null;
            replyId = null;
        }
        if (replyPrompt != null && (command == "" || explicitImagine && replyPrompt.Action is "new" or "edit" ||
            command == "/chat" && replyPrompt.Action == "chat"))
        {
            if (replyPrompt.Owner != actor || replyPrompt.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                if (replyPrompt.Owner == actor && db.Run(s => s.ChatRequests.Any(x => x.Id == key) ||
                    s.Jobs.Any(x => x.IdempotencyKey == key) || s.Updates.Any(x => x.Id == key))) return true;
                var allowed = access.IsAllowed(actor);
                var feedback = replyPrompt.Owner != actor ? Texts.OtherUserPrompt : Texts.PromptExpired;
                await telegram.SendPanelAsync(actor, messageId, allowed ? feedback : Texts.Denied,
                    allowed ? BotPanel.Home : BotPanel.Locked, access.IsOwner(actor.UserId), ct);
                if (replyPrompt.Owner == actor) await promptCleanup.RemoveOnCancelAsync(replyPrompt, ct);
                return true;
            }
            command = replyPrompt.Action switch { "chat" => "/chat", "draw-edit" => "draw-edit", "allow" => "/allow", "revoke" => "/revoke", _ => "/imagine" };
            if (command is "/allow" or "/revoke" && message.TryGetProperty("forward_origin", out _))
            {
                forwardedTarget = GetReplyUser(message);
                if (forwardedTarget == null)
                { await telegram.SendTextAsync(actor.ChatId, messageId, Texts.ReplyUserUnavailable, ct); return true; }
                prompt = forwardedTarget.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            replyId = replyPrompt.SourceMessageId;
        }
        else if (explicitImagine) replyPrompt = null;
        var chatAnswer = replyId is { } answerId ? chats?.FindAnswer(actor, answerId) : null;
        var chatReply = chatAnswer != null;
        if (command == "" && file == null && albumId == null && !message.TryGetProperty("document", out _) && !chatReply)
        {
            if (actor.IsPrivate && ReadProfile(from) is { HasDetails: true } sender) access.Observe(actor, sender);
            return false;
        }
        var actorAllowed = access.Observe(actor, ReadProfile(from));
        if (command == "/request_access")
        { await RequestAccess(actor, from, messageId, key, ct); return true; }
        if (command == "/requests")
        { await ShowRequests(actor, messageId, ct); return true; }
        if (command == "/id")
        {
            if (MarkCallback(key)) await CloseForNavigationAsync(actor, ct);
            await telegram.SendPanelAsync(actor, messageId, Texts.Identity(actor), BotPanel.Identity, access.IsOwner(actor.UserId), ct); return true;
        }
        if (command is "/allow" or "/revoke" or "/access")
        {
            if (command != "/access" && prompt.Length == 0 && replyId == null && access.IsOwner(actor.UserId))
            {
                if (MarkCallback(key)) await Ask(actor, messageId, command[1..], null, ct);
                return true;
            }
            var targetUser = replyId != null ? GetReplyUser(reply) : null;
            var adminPrompt = replyPrompt ?? conversation.FindActive(actor);
            var response = access.IsOwner(actor.UserId) && command != "/access" && prompt.Length == 0 && replyId != null && targetUser == null
                ? Texts.ReplyUserUnavailable
                : access.Manage(actor, command, prompt, key, targetUser?.UserId, forwardedTarget ?? targetUser);
            if (access.IsOwner(actor.UserId) && (command == "/allow" || command == "/access" && actor.IsPrivate))
                profileSync?.RequestRefresh();
            if (command != "/access" && response != Texts.AlreadyHandled && adminPrompt?.Owner == actor && adminPrompt.Action == command[1..] &&
                db.Run(s => s.Updates.Any(x => x.Id == key)))
            {
                conversation.Complete(adminPrompt);
                await promptCleanup.RemoveClosedAsync(actor, ct);
            }
            if (command == "/access" && actor.IsPrivate && access.IsOwner(actor.UserId))
            {
                if (MarkCallback(key)) await CloseForNavigationAsync(actor, ct);
                await telegram.SendPanelAsync(actor, messageId, response, BotPanel.Access, true, ct);
            }
            else await telegram.SendTextAsync(actor.ChatId, messageId, response, ct);
            return true;
        }
        if (!actorAllowed)
        {
            if (!actor.IsPrivate && command == "" && !chatReply) return false;
            if (command == "/help") await CloseForNavigationAsync(actor, ct);
            await telegram.SendPanelAsync(actor, messageId, Texts.Denied, BotPanel.Locked, false, ct); return true;
        }
        if (command == "draw-edit" && replyId is { } draftId)
        {
            if (chats?.Enabled != true) { await telegram.SendTextAsync(actor.ChatId, messageId, Texts.ChatDisabled, ct); return true; }
            if (prompt.Length == 0 || HasMedia(message))
            { await telegram.SendTextAsync(actor.ChatId, messageId, "Напиши правку к описанию текстом.", ct); return true; }
            var edit = chats.QueueDrawingDraft(actor, messageId, draftId, key, prompt);
            await promptCleanup.RemoveClosedAsync(actor, ct);
            if (!edit.Queued) await telegram.SendTextAsync(actor.ChatId, messageId, edit.Text, ct);
            return true;
        }
        if (command == "/chat" || command == "" && chatReply)
        {
            if (chats?.Enabled != true)
            { await telegram.SendTextAsync(actor.ChatId, messageId, Texts.ChatDisabled, ct); return true; }
            if (albumId != null)
            { await telegram.SendTextAsync(actor.ChatId, messageId, Texts.ChatSingleScreenshot, ct); return true; }
            if (file == null && (HasMedia(message) || HasMedia(reply) && GetFile(reply) == null))
            { await telegram.SendTextAsync(actor.ChatId, messageId, Texts.ChatScreenshotUnavailable, ct); return true; }
            ChatScreenshot? screenshot = file != null ? new(File: file) : replyPrompt?.Action == "chat" ? replyPrompt.Screenshot : null;
            if (screenshot == null && replyId is { } selected)
            {
                screenshot = chatAnswer?.Screenshot;
                if (screenshot == null && PublishedAsset(actor, selected) is { } original) screenshot = new(AssetId: original.Id);
                if (screenshot == null && GetFile(reply) is { } repliedFile) screenshot = new(File: repliedFile);
            }
            if (prompt.Length == 0)
            {
                if (MarkCallback(key)) await Ask(actor, messageId, "chat", null, ct, screenshot: screenshot);
                return true;
            }
            await chats.EnqueueAsync(actor, messageId, prompt, key, ct, screenshot);
            await promptCleanup.RemoveClosedAsync(actor, ct);
            return true;
        }
        if (command == "/cancel")
        {
            await CancelInput(actor, messageId, replyPrompt?.MessageId, key, ct);
            return true;
        }
        if (command == "/reset")
        {
            if (jobs.Reset(actor, key))
            {
                chats?.Reset(actor);
                await promptCleanup.RemoveClosedAsync(actor, ct);
            }
            await telegram.SendPanelAsync(actor, messageId, Texts.Reset, BotPanel.Home, access.IsOwner(actor.UserId), ct); return true;
        }
        if (command is "/help" or "/usage")
        {
            if (MarkCallback(key)) await CloseForNavigationAsync(actor, ct);
            await telegram.SendPanelAsync(actor, messageId, command == "/help"
                ? Texts.Help + (access.IsOwner(actor.UserId) ? Texts.AdminHelp : "") : jobs.Usage(actor),
                command == "/help" ? BotPanel.Home : BotPanel.Usage, access.IsOwner(actor.UserId), ct); return true;
        }
        if (command == "/edit")
        {
            if (MarkCallback(key)) await telegram.SendTextAsync(actor.ChatId, messageId, Texts.ImagineInstead, ct);
            return true;
        }
        if (db.Run(s => s.Jobs.Any(x => x.IdempotencyKey == key) || s.Updates.Any(x => x.Id == key))) return true;
        if (explicitImagine && replyId is { } drawingId && !HasMedia(message) &&
            jobs.EnqueueDrawingDraft(actor, drawingId, messageId, key, prompt) is { } fromDraft)
        {
            await AcknowledgeImage(actor, messageId, fromDraft, null, ct);
            return true;
        }
        var knownReply = replyId != null && db.Run(s => s.Messages.Any(x => x.ChatId == actor.ChatId && x.MessageId == replyId));
        string? uploadKey = null;
        int? sourceId = null;
        if (albumId != null || file != null)
        {
            var received = uploads.Remember(actor, messageId, albumId, file, draftUpdateKey: command == "" ? key : null);
            uploadKey = received.Key;
            if (received.Late)
            {
                if (command == "" || MarkCallback(key)) await telegram.SendTextAsync(actor.ChatId, messageId, Texts.LateAlbum, ct);
                return true;
            }
            // A sibling of the album that opened a prompt is part of that upload, not a second answer.
            if (!explicitImagine && albumId != null && replyPrompt?.UploadKey == uploadKey && prompt.Length == 0) return true;
            if (command == "")
            {
                if (received.First && actor.IsPrivate)
                    await telegram.SendTextAsync(actor.ChatId, messageId, Texts.DraftSaved(options.DraftMinutes), ct);
                return true;
            }
        }
        else if (HasMedia(message))
        { await telegram.SendTextAsync(actor.ChatId, messageId, Texts.InvalidFile, ct); return true; }
        else if (replyPrompt?.UploadKey != null)
        {
            uploadKey = replyPrompt.UploadKey;
            sourceId = replyPrompt.SourceMessageId;
        }
        else if (knownReply) sourceId = replyId;
        else if (replyId != null && replyPrompt == null && HasMedia(reply))
        {
            if (GetFile(reply) is not { } repliedFile)
            { await telegram.SendTextAsync(actor.ChatId, messageId, Texts.InvalidFile, ct); return true; }
            uploadKey = uploads.ForReply(actor, replyId.Value,
                reply.TryGetProperty("media_group_id", out var group) ? group.GetString() : null, repliedFile);
            sourceId = replyId;
        }
        if (command != "/imagine") return false;
        if (prompt.Length == 0)
        {
            var hasSource = uploadKey != null || sourceId != null || replyPrompt?.Action == "edit";
            if (MarkCallback(key)) await Ask(actor, messageId, hasSource ? "edit" : "new", sourceId, ct, uploadKey: uploadKey);
            return true;
        }
        var jobKey = albumId != null ? "imagine:" + uploadKey : key;
        if (albumId != null && db.Run(s => s.Jobs.Any(x => x.IdempotencyKey == jobKey))) return true;
        var continueEdit = replyPrompt?.Action == "edit";
        var boundAsset = uploadKey == null && sourceId == null ? replyPrompt?.InputAssetId : null;
        var result = await jobs.EnqueueAsync(new(jobKey, actor, messageId, prompt, StartNew: !continueEdit,
            RequireImage: continueEdit || sourceId != null, ReplyMessageId: sourceId, InputAssetId: boundAsset)
            { UploadKey = uploadKey, UseDraft = true }, ct);
        await AcknowledgeImage(actor, messageId, result, replyPrompt, ct);
        return true;
    }

    private async Task AcknowledgeImage(Actor actor, int messageId, EnqueueResult result, PromptReply? replyPrompt, CancellationToken ct)
    {
        if (result.Accepted)
        {
            if (replyPrompt != null) conversation.Complete(replyPrompt); else conversation.ClearPrompts(actor);
            await promptCleanup.RemoveClosedAsync(actor, ct);
        }
        var statusMessageId = await telegram.SendTextAsync(actor.ChatId, messageId, result.Text, ct);
        if (result.Accepted && result.JobId != null)
        {
            await new ImageStatusService(db, telegram).AcknowledgeAsync(result.JobId.Value, statusMessageId, ct);
        }
    }
    private async Task<bool> Callback(JsonElement callback, string key, CancellationToken ct)
    {
        var data = callback.TryGetProperty("data", out var d) ? d.GetString() : null;
        if (data == null || !(data.StartsWith("ch:") || data.StartsWith("ss:") || data.StartsWith("ai:ui:") || data.StartsWith("ai:r:") || data.StartsWith("ai:c:") || data.StartsWith("ai:o:") || data.StartsWith("ai:q:") || data.StartsWith("ai:ar:"))) return false;
        var id = callback.GetProperty("id").GetString()!;
        if (!callback.TryGetProperty("message", out var message))
        { await telegram.AnswerCallbackAsync(id, Texts.Unavailable, ct); return true; }
        var from = callback.GetProperty("from");
        var actor = GetActor(message, from);
        var profile = ReadProfile(from);
        var actorAllowed = access.Observe(actor, profile);
        var messageId = message.GetProperty("message_id").GetInt32();
        if (data.StartsWith("ch:", StringComparison.Ordinal))
        {
            if (channel.IsOwner(actor) && !MarkCallback(key))
            { await telegram.AnswerCallbackAsync(id, Texts.AlreadyHandled, ct); return true; }
            if (data is "ch:menu" or "ch:list" && channel.IsOwner(actor)) await CloseForNavigationAsync(actor, ct);
            await channel.ClickAsync(actor, messageId, data, id, ct);
            return true;
        }
        if (data.StartsWith("ss:", StringComparison.Ordinal))
        {
            if (profile == null) return false;
            await santa.ClickAsync(actor, profile, data, messageId, id, key, ct);
            return true;
        }
        if (profile != null && data == "ai:ui:cancel" && conversation.FindReply(actor.ChatId, messageId) is { } input &&
            input.Action.StartsWith("ss:", StringComparison.Ordinal))
        {
            await telegram.AnswerCallbackAsync(id, "Ввод закрыт", ct);
            await santa.InputAsync(actor, profile, input, "", true, ct);
            return true;
        }
        if (data.StartsWith("ai:ar:"))
        {
            var parts = data.Split(':');
            if (parts.Length != 4 || parts[2] is not ("y" or "n") || !Guid.TryParseExact(parts[3], "N", out var requestId))
            { await telegram.AnswerCallbackAsync(id, Texts.RequestNotFound, ct); return true; }
            var decision = requests.Decide(actor, requestId, parts[2] == "y");
            if (decision.Changed && decision.Request?.Status == AccessRequestStatus.Approved) profileSync?.RequestRefresh();
            await telegram.AnswerCallbackAsync(id, decision.Text, ct);
            if (decision.Request != null)
                await telegram.UpdateAccessReviewAsync(actor.ChatId, messageId, decision.Request, ct);
            return true;
        }
        if (data.StartsWith("ai:ui:")) return await Navigate(data[6..], actor, messageId, id, key, from, actorAllowed, ct);
        if (!Guid.TryParseExact(data[5..], "N", out var generation))
        { await telegram.AnswerCallbackAsync(id, Texts.Unavailable, ct); return true; }
        var asset = actorAllowed ? PublishedAsset(actor, messageId, generation) : null;
        if (asset == null) { await telegram.AnswerCallbackAsync(id, Texts.Unavailable, ct); return true; }
        if (data.StartsWith("ai:r:"))
        {
            if (jobs.Reset(actor, key)) await promptCleanup.RemoveClosedAsync(actor, ct);
            await telegram.AnswerCallbackAsync(id, "Сессия картинки закрыта. Для новой картинки напиши /imagine.", ct);
            return true;
        }
        if (!MarkCallback(key)) { await telegram.AnswerCallbackAsync(id, Texts.AlreadyHandled, ct); return true; }
        if (data.StartsWith("ai:q:"))
        {
            if (chats?.Enabled != true) { await telegram.AnswerCallbackAsync(id, Texts.ChatDisabled, ct); return true; }
            await telegram.AnswerCallbackAsync(id, "Задай вопрос об этой картинке.", ct);
            await Ask(actor, messageId, "chat", null, ct, screenshot: new(AssetId: asset.Id));
            return true;
        }
        await telegram.AnswerCallbackAsync(id, data.StartsWith("ai:c:") ? "✏️ Напиши, что изменить" : "📎 Отправляю оригинал…", ct);
        if (data.StartsWith("ai:c:")) await Ask(actor, messageId, "edit", messageId, ct);
        else
        {
            try
            {
                await using var stream = await assets.OpenReadAsync(asset.Id, ct);
                var originalMessageId = await telegram.SendOriginalAsync(actor, messageId, stream, ct);
                db.Run(s =>
                {
                    s.Messages.Add(new($"{actor.ChatId}:{originalMessageId}", actor.ChatId, originalMessageId, generation, asset.Id, !actor.IsPrivate));
                    return true;
                });
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            { await telegram.SendTextAsync(actor.ChatId, messageId, Texts.Unavailable, ct); }
        }
        return true;
    }
    private StoredAsset? PublishedAsset(Actor actor, int messageId, Guid? generation = null) => db.Run(s =>
    {
        var link = s.Messages.Find(x => x.ChatId == actor.ChatId && x.MessageId == messageId &&
            (generation == null || x.GenerationId == generation));
        if (link == null || !(link.IsPublic && !actor.IsPrivate || s.Sessions.Any(y => y.Owner == actor &&
            s.Generations.Any(g => g.Id == link.GenerationId && g.SessionId == y.Id)))) return null;
        return s.Assets.Find(x => x.Id == link.AssetId && x.ExpiresAt > DateTimeOffset.UtcNow);
    });
    private bool MarkCallback(string key) => db.Run(s =>
    {
        if (s.Updates.Any(x => x.Id == key)) return false;
        s.Updates.Add(new(key)); return true;
    });
    private async Task Ask(Actor actor, int replyMessageId, string action, int? sourceMessageId, CancellationToken ct,
        string? uploadKey = null, ChatScreenshot? screenshot = null)
    {
        Guid? inputAssetId = null;
        if (action is "new" or "edit" && sourceMessageId == null && uploadKey == null)
        {
            var draft = db.Run(s => s.Drafts.Find(x => x.Id == DatabaseState.ActorKey(actor) && x.ExpiresAt > DateTimeOffset.UtcNow));
            if (draft != null)
            {
                action = "edit";
                uploadKey = draft.UploadKey;
                if (uploadKey == null) inputAssetId = draft.AssetId;
            }
        }
        var text = action == "edit" && uploadKey == null && inputAssetId == null && !HasEditableImage(actor, sourceMessageId)
            ? Texts.UploadFirst + (actor.IsPrivate ? "" : "\n\n" + Texts.ReplyHint(actor)) : Texts.Prompt(action, actor);
        if (screenshot != null) text = "💬 <b>Что хочешь узнать по изображению?</b>\n" + Texts.ReplyHint(actor, true);
        var promptId = await telegram.RequestReplyAsync(actor, replyMessageId, text, ct);
        var sentAt = DateTimeOffset.UtcNow;
        conversation.Start(new($"{actor.ChatId}:{promptId}", actor, promptId, action, sourceMessageId,
            sentAt.AddMinutes(options.DraftMinutes)) { UploadKey = uploadKey, InputAssetId = inputAssetId, Screenshot = screenshot, SentAt = sentAt });
        await promptCleanup.RemoveClosedAsync(actor, ct);
    }
    private bool HasEditableImage(Actor actor, int? sourceMessageId) => db.Run(s =>
    {
        var now = DateTimeOffset.UtcNow;
        Guid? image;
        if (sourceMessageId != null)
            image = s.Messages.Find(x => x.ChatId == actor.ChatId && x.MessageId == sourceMessageId)?.AssetId;
        else
        {
            var draft = s.Drafts.Find(x => x.Id == DatabaseState.ActorKey(actor) && x.ExpiresAt > now);
            if (draft?.UploadKey != null) return true;
            var active = s.Active.Find(x => x.Id == DatabaseState.ActorKey(actor));
            var head = s.Sessions.Find(x => x.Id == active?.SessionId && !x.Closed)?.Head;
            image = draft?.AssetId ?? s.Generations.Find(x => x.Id == head)?.ResultAssetId;
        }
        return image != null && s.Assets.Any(x => x.Id == image && x.ExpiresAt > now);
    });
    private async Task<bool> Navigate(string action, Actor actor, int messageId, string callbackId, string key, JsonElement requester,
        bool actorAllowed, CancellationToken ct)
    {
        if (action == "request")
        {
            await telegram.AnswerCallbackAsync(callbackId, actor.IsPrivate ? "📨 Проверяю заявку…" : Texts.RequestInPrivate, ct);
            await RequestAccess(actor, requester, messageId, key, ct); return true;
        }
        if (action == "requests")
        {
            if (!MarkCallback(key)) { await telegram.AnswerCallbackAsync(callbackId, Texts.AlreadyHandled, ct); return true; }
            await telegram.AnswerCallbackAsync(callbackId, "📥", ct); await ShowRequests(actor, messageId, ct); return true;
        }
        if (action == "help" && !actorAllowed)
        {
            await CloseForNavigationAsync(actor, ct);
            await telegram.AnswerCallbackAsync(callbackId, "🏠", ct);
            await telegram.UpdatePanelAsync(actor, messageId, Texts.Denied, BotPanel.Locked, false, ct);
            return true;
        }
        if (action != "id" && !actorAllowed)
        { await telegram.AnswerCallbackAsync(callbackId, Texts.Denied, ct); return true; }
        if (action is "allow" or "revoke" or "access" && !access.IsOwner(actor.UserId))
        { await telegram.AnswerCallbackAsync(callbackId, Texts.OwnerRequired, ct); return true; }
        if (action is "allow" or "revoke" or "access" && !actor.IsPrivate)
        { await telegram.AnswerCallbackAsync(callbackId, Texts.PrivateAccess, ct); return true; }
        if (action is "chat" or "draw" or "revise" && chats?.Enabled != true)
        { await telegram.AnswerCallbackAsync(callbackId, Texts.ChatDisabled, ct); return true; }
        if (action == "draw")
        {
            var result = chats!.QueueDrawingDraft(actor, messageId, messageId, key);
            await telegram.AnswerCallbackAsync(callbackId, result.Text, ct);
            return true;
        }
        if (action == "revise")
        {
            if (chats!.FindAnswer(actor, messageId, drawing: true) is not { Failed: false })
            { await telegram.AnswerCallbackAsync(callbackId, Texts.DrawingUnavailable, ct); return true; }
            if (!MarkCallback(key)) { await telegram.AnswerCallbackAsync(callbackId, Texts.AlreadyHandled, ct); return true; }
            await telegram.AnswerCallbackAsync(callbackId, "Напиши, что изменить.", ct);
            await Ask(actor, messageId, "draw-edit", messageId, ct);
            return true;
        }
        if (action == "render")
        {
            var result = jobs.EnqueueDrawingDraft(actor, messageId, messageId, key);
            await telegram.AnswerCallbackAsync(callbackId, result?.Text ?? Texts.DrawingUnavailable, ct);
            if (result?.Accepted == true) await AcknowledgeImage(actor, messageId, result, null, ct);
            return true;
        }
        if (action is "chat" or "new" or "edit" or "allow" or "revoke")
        {
            if (!MarkCallback(key)) { await telegram.AnswerCallbackAsync(callbackId, Texts.AlreadyHandled, ct); return true; }
            await telegram.AnswerCallbackAsync(callbackId, "Напиши ответ в сообщении ниже.", ct);
            await Ask(actor, messageId, action, null, ct);
            return true;
        }
        if (action == "reset")
        {
            if (jobs.Reset(actor, key))
            {
                chats?.Reset(actor);
                await promptCleanup.RemoveClosedAsync(actor, ct);
            }
            await telegram.AnswerCallbackAsync(callbackId, Texts.Reset, ct); return true;
        }
        if (action == "cancel")
        {
            await CancelInput(actor, messageId, messageId, key, ct, callbackId);
            return true;
        }
        var panel = action switch { "images" => BotPanel.Images, "usage" => BotPanel.Usage, "access" => BotPanel.Access, "id" => BotPanel.Identity,
            "privacy" => BotPanel.Privacy, _ => BotPanel.Home };
        if (panel == BotPanel.Access) profileSync?.RequestRefresh();
        var text = panel switch {
            BotPanel.Images => Texts.ImagesMenu(options), BotPanel.Usage => jobs.Usage(actor), BotPanel.Access => access.Manage(actor, "/access", "", key),
            BotPanel.Identity => Texts.Identity(actor), BotPanel.Privacy => Texts.Privacy(options.RetentionDays),
            _ => Texts.Help + (access.IsOwner(actor.UserId) ? Texts.AdminHelp : "") };
        if (!MarkCallback(key)) { await telegram.AnswerCallbackAsync(callbackId, Texts.AlreadyHandled, ct); return true; }
        await CloseForNavigationAsync(actor, ct);
        await telegram.AnswerCallbackAsync(callbackId, "👌", ct);
        await telegram.UpdatePanelAsync(actor, messageId, text, panel, access.IsOwner(actor.UserId), ct);
        return true;
    }
    private async Task CloseForNavigationAsync(Actor actor, CancellationToken ct)
    {
        conversation.ClearPrompts(actor);
        await promptCleanup.RemoveClosedAsync(actor, ct);
    }
    private async Task CancelInput(Actor actor, int messageId, int? promptMessageId, string key, CancellationToken ct, string? callbackId = null)
    {
        if (!MarkCallback(key))
        {
            if (callbackId != null) await telegram.AnswerCallbackAsync(callbackId, Texts.AlreadyHandled, ct);
            return;
        }
        var (prompt, cancelled) = conversation.Cancel(actor, promptMessageId);
        try
        {
            if (callbackId != null)
                await telegram.AnswerCallbackAsync(callbackId, cancelled ? "Ввод отменён" : Texts.PromptExpired, ct);
            if (cancelled)
                await telegram.SendPanelAsync(actor, messageId, Texts.InputCancelled, BotPanel.Home, access.IsOwner(actor.UserId), ct);
            else if (callbackId == null)
                await telegram.SendTextAsync(actor.ChatId, messageId, Texts.PromptExpired, ct);
        }
        finally
        {
            if (prompt != null) await promptCleanup.RemoveOnCancelAsync(prompt, ct);
            else if (cancelled) await promptCleanup.RemoveClosedAsync(actor, ct);
        }
    }
    private async Task RequestAccess(Actor actor, JsonElement user, int messageId, string key, CancellationToken ct)
    {
        var profile = ReadProfile(user);
        var result = requests.Submit(actor, profile?.DisplayName ?? "", profile?.Username, key);
        await telegram.SendPanelAsync(actor, messageId, result.Text, access.IsAllowed(actor) ? BotPanel.Home : BotPanel.Locked,
            access.IsOwner(actor.UserId), ct);
    }
    private async Task ShowRequests(Actor actor, int messageId, CancellationToken ct)
    {
        if (!access.IsOwner(actor.UserId))
        { await telegram.SendTextAsync(actor.ChatId, messageId, Texts.OwnerRequired, ct); return; }
        if (!actor.IsPrivate || actor.ChatId != options.OwnerUserId)
        { await telegram.SendTextAsync(actor.ChatId, messageId, Texts.PrivateAccess, ct); return; }
        await telegram.SendAccessInboxAsync(actor, messageId, requests.Pending(actor), ct);
    }
    private static Actor GetActor(JsonElement message, JsonElement from) => new(
        message.GetProperty("chat").GetProperty("id").GetInt64(), from.GetProperty("id").GetInt64(),
        message.GetProperty("chat").GetProperty("type").GetString() == "private");
    private static TelegramUserProfile? GetReplyUser(JsonElement message)
    {
        // For forwarded messages use the visible original author, never the person forwarding it.
        JsonElement user;
        if (message.TryGetProperty("forward_origin", out var origin))
        {
            if (!origin.TryGetProperty("type", out var type) || type.GetString() != "user" ||
                !origin.TryGetProperty("sender_user", out user)) return null;
        }
        else if (message.TryGetProperty("sender_chat", out _) || !message.TryGetProperty("from", out user)) return null;
        return ReadProfile(user);
    }
    private static TelegramUserProfile? ReadProfile(JsonElement user)
    {
        if (!user.TryGetProperty("id", out var id) || !id.TryGetInt64(out var value) || value <= 0 ||
            user.TryGetProperty("is_bot", out var botFlag) && botFlag.GetBoolean()) return null;
        string? Field(string key) => user.TryGetProperty(key, out var field) ? field.GetString() : null;
        return TelegramUserProfile.FromNames(value, Field("first_name"), Field("last_name"), Field("username"));
    }
    internal static InputFile? GetFile(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object) return null;
        if (message.TryGetProperty("photo", out var photos) && photos.GetArrayLength() > 0)
        {
            var photo = photos[photos.GetArrayLength() - 1];
            return new(photo.GetProperty("file_id").GetString()!, null,
                photo.TryGetProperty("file_size", out var size) ? size.GetInt64() : null);
        }
        if (message.TryGetProperty("document", out var document) && document.TryGetProperty("mime_type", out var mime) &&
            mime.GetString() is "image/png" or "image/jpeg" or "image/webp")
            return new(document.GetProperty("file_id").GetString()!, mime.GetString(),
                document.TryGetProperty("file_size", out var size) ? size.GetInt64() : null);
        return null;
    }
    private static bool HasMedia(JsonElement message) => message.ValueKind == JsonValueKind.Object &&
        (message.TryGetProperty("photo", out _) || message.TryGetProperty("document", out _) ||
         message.TryGetProperty("video", out _) || message.TryGetProperty("animation", out _) ||
         message.TryGetProperty("audio", out _) || message.TryGetProperty("voice", out _) ||
         message.TryGetProperty("sticker", out _) || message.TryGetProperty("video_note", out _) ||
         message.TryGetProperty("live_photo", out _) || message.TryGetProperty("paid_media", out _));
}
