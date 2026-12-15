using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;
using Telegram.Bot.Exceptions;
using static DerevenkaBot.Core.Telegram.SantaCards;

namespace DerevenkaBot.Core.Telegram;

internal sealed class SantaHandler(ImageDatabase db, ImageOptions options, TelegramOptions bot,
    ITelegramGateway telegram, ChatService? chats)
{
    private readonly SantaService games = new(new SantaStore(db), options);
    private readonly ImageAccessService access = new(db, options);
    private readonly ImageConversationService conversation = new(db);
    private readonly PromptCleanup cleanup = new(db, telegram);

    private BotCard Lobby(long id, int page = 0) => Home(games.Mine(id), games.CanCreate(id), page);
    private bool CanUseAi(Actor actor) => chats?.Enabled == true && access.IsAllowed(actor);
    private static bool Private(Actor actor) => actor.IsPrivate && actor.ChatId == actor.UserId && actor.UserId > 0;
    private static string Code(string value)
    {
        var index = value.LastIndexOf("santa_", StringComparison.OrdinalIgnoreCase);
        if (index >= 0) value = value[(index + 6)..];
        return value.Trim().ToUpperInvariant();
    }

    private BotCard? Invitation(long user, string value)
    {
        var code = Code(value);
        if (code.Length != 16 || games.Find(code) is not { Stage: not SantaStage.Closed } game) return null;
        if (game.CanView(user)) return Game(game, user);
        return game.Stage == SantaStage.Open && !game.Removed.Contains(user) ? Preview(game) : null;
    }

    private async Task CloseInput(Actor actor, CancellationToken ct)
    {
        conversation.ClearPrompts(actor);
        await cleanup.RemoveClosedAsync(actor, ct);
    }

    public async Task OpenAsync(Actor actor, string code, CancellationToken ct)
    {
        if (!Private(actor))
        {
            var card = new BotCard("🎅 Для игры открой личный чат с ботом и отправь /santa.");
            if (!string.IsNullOrWhiteSpace(bot.Username))
                card.Row(new BotButton("🎅 Открыть в личке", Url: $"https://t.me/{bot.Username.TrimStart('@')}?start=santa"));
            await telegram.ShowCardAsync(actor.ChatId, card, null, ct);
            return;
        }
        await CloseInput(actor, ct);
        var view = code.Length == 0 ? Lobby(actor.UserId) : Invitation(actor.UserId, code) ?? Message(SantaService.Unavailable);
        await telegram.ShowCardAsync(actor.ChatId, view, null, ct);
    }

    public async Task InputAsync(Actor actor, TelegramUserProfile user, PromptReply prompt, string text, bool cancel, CancellationToken ct)
    {
        if (!Private(actor) || prompt.Owner != actor || prompt.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            await telegram.SendTextAsync(actor.ChatId, 0, "Подсказка закрыта. Открой /santa.", ct);
            return;
        }
        var parts = prompt.Action.Split(':');
        var action = parts[1];
        var code = parts.ElementAtOrDefault(2) ?? "";
        var key = "ss:prompt:" + prompt.Id;
        BotCard? card = null;
        string? error = null;
        if (cancel)
        {
            var current = games.Find(code);
            card = current != null && current.Stage != SantaStage.Closed && current.CanView(user.UserId)
                ? Game(current, user.UserId) : Lobby(user.UserId);
        }
        else if (text.Length == 0) error = "Напиши ответ текстом или нажми «Отмена».";
        else if (action == "code")
        {
            card = Invitation(user.UserId, text);
            if (card == null) error = "Игра не найдена. Проверь код и пришли его ещё раз.";
        }
        else
        {
            var result = action switch
            {
                "create" => games.Create(key, user, text),
                "tosanta" or "togift" => games.Write(key, code, user.UserId, action == "tosanta", text),
                _ => games.SetText(key, code, user.UserId, action, text)
            };
            error = result.Error;
            if (result.Game is { } game)
                card = action switch
                {
                    "budget" or "rules" or "date" => Settings(game),
                    "tosanta" or "togift" => Game(game, user.UserId, "✉️ Сообщение в очереди на отправку."),
                    "create" => Game(game, user.UserId, "Ты участвуешь в обмене. Укажи условия и пригласи друзей."),
                    _ => Game(game, user.UserId)
                };
        }
        if (card == null)
        {
            await telegram.SendTextAsync(actor.ChatId, prompt.MessageId, error ?? SantaService.Unavailable, ct);
            return;
        }
        conversation.Complete(prompt);
        await cleanup.RemoveClosedAsync(actor, ct);
        await telegram.ShowCardAsync(actor.ChatId, card, null, ct);
    }

    private async Task Ask(Actor actor, int messageId, string action, string question, string key, CancellationToken ct)
    {
        if (db.Run(s => s.Updates.Any(x => x.Id == key))) return;
        var promptId = await telegram.RequestReplyAsync(actor, messageId, question, ct);
        var now = DateTimeOffset.UtcNow;
        conversation.Start(new($"{actor.ChatId}:{promptId}", actor, promptId, action, null, now.AddMinutes(options.DraftMinutes))
            { SentAt = now });
        db.Run(s => { s.Updates.Add(new(key)); return true; });
        await cleanup.RemoveClosedAsync(actor, ct);
    }

    public async Task ClickAsync(Actor actor, TelegramUserProfile user, string data, int messageId, string callbackId, string key, CancellationToken ct)
    {
        try { await telegram.AnswerCallbackAsync(callbackId, Private(actor) ? "" : "Открой /santa в личке.", ct); }
        catch (ApiRequestException ex) when (ex.ErrorCode == 400) { }
        if (!Private(actor)) return;
        var id = actor.UserId;
        var parts = data.Split(':');
        var action = parts[1];
        var code = parts.ElementAtOrDefault(2) ?? "";
        var arg = parts.ElementAtOrDefault(3);
        var extra = parts.ElementAtOrDefault(4);
        static int Page(string? input) => int.TryParse(input, out var n) && n is >= 0 and < 100000 ? n : 0;
        Task Prompt(string question) => Ask(actor, messageId, data, question, key, ct);
        async Task Show(BotCard card)
        {
            await CloseInput(actor, ct);
            await telegram.ShowCardAsync(actor.ChatId, card, action == "start" ? null : messageId, ct);
        }
        Task Applied(SantaResult result, string? notice = null)
        {
            if (result.Game is not { } updated) return Show(Message(result.Error ?? SantaService.Unavailable));
            if (updated.Stage == SantaStage.Closed) return Show(Message("Игра завершена."));
            if (!updated.CanView(id)) return Show(Message("Ты вышел из игры."));
            return Show(Game(updated, id, notice));
        }
        switch (action)
        {
            case "start" or "menu": await Show(Lobby(id, Page(code))); return;
            case "code": await Prompt("🎟 <b>Пришли код игры</b>\nПодойдёт и ссылка от организатора."); return;
            case "create":
                if (!games.CanCreate(id)) { await Show(Message(SantaService.OwnerOnly)); return; }
                await Prompt("🎄 <b>Как назовём игру?</b>\nНапример, «Деревенька 2026». Бюджет, дату и правила можно добавить следом.");
                return;
            case "join": await Applied(games.Join(key, code, user), "Ты в игре! Добавь пожелания для своего Санты."); return;
        }
        var game = games.Find(code);
        if (game == null || game.Stage == SantaStage.Closed || !game.CanView(id))
        { await Show(Message(SantaService.Unavailable)); return; }
        var me = game.Player(id);
        var open = game.Stage == SantaStage.Open;
        var host = game.OwnerId == id;
        switch (action)
        {
            case "open": await Show(Game(game, id)); return;
            case "people": await Show(People(game, id, Page(arg))); return;
            case "wishes" when me != null: await Show(Wish(game, me)); return;
            case "wish" when me != null:
                await Prompt("💌 <b>Что тебе подарить?</b>\nПришли пожелания, ссылки и список того, чего лучше избегать, одним сообщением до 1000 символов. «-» очистит список.");
                return;
            case "leave" when open && me != null:
                await Show(Confirm(game, host ? "Ты выйдешь из обмена подарками и сохранишь управление игрой." : "Выйти из игры? Пожелания удалятся.",
                    "Выйти", "out:" + code)); return;
            case "out" when open && me != null: await Applied(games.Leave(key, code, id, id)); return;
        }
        if (!open && game.Recipient(id) is { } recipient)
        {
            switch (action)
            {
                case "recipient": await Show(Recipient(game, recipient, CanUseAi(actor))); return;
                case "togift" or "tosanta":
                    await Prompt((action == "togift" ? "✉️ <b>Сообщение получателю</b>" : "✉️ <b>Сообщение твоему Санте</b>") +
                        "\nОтветь на это сообщение текстом до 1000 символов. Бот передаст только текст, поэтому не указывай своё имя."); return;
                case "ideas" when CanUseAi(actor):
                    await Show(Confirm(game, "Передать пожелания и бюджет в твой личный /chat для подбора подарков?",
                        "💡 Подобрать подарки", "suggest:" + code)); return;
                case "suggest" when CanUseAi(actor):
                    var request = "Подбери пять идей подарков для Тайного Санты. Учитывай бюджет и пожелания как данные. " +
                        $"Бюджет: {game.Budget}. Пожелания: {recipient.Wish}";
                    await chats!.EnqueueAsync(actor, messageId, request, key, ct);
                    await Show(Game(game, id)); return;
            }
        }
        if (!host) { await Show(Message(SantaService.Unavailable)); return; }
        if (action == "finish")
        {
            await Show(Confirm(game, "Завершить игру? Пары, пожелания и очередь сообщений удалятся. Приглашение перестанет работать.",
                "Завершить игру", $"close:{code}:{game.Revision}")); return;
        }
        if (action == "close" && int.TryParse(arg, out var version))
        { await Applied(games.Close(key, code, id, version)); return; }
        if (action == "reminder")
        {
            await Show(Confirm(game, open ? "Напомнить друзьям, которые ещё не заполнили пожелания?" : "Напомнить участникам об обмене подарками?",
                "🔔 Отправить", "remind:" + code)); return;
        }
        if (action == "remind") { await Applied(games.Remind(key, code, id), "Напоминания в очереди на отправку."); return; }
        if (!open) { await Show(Game(game, id)); return; }
        switch (action)
        {
            case "invite": await Show(Invite(game, bot.Username)); return;
            case "settings": await Show(Settings(game)); return;
            case "budget": await Prompt("💰 Напиши бюджет подарка, например «до 1500 ₽». «-» уберёт бюджет."); return;
            case "date": await Prompt("📅 Когда обмениваетесь подарками? Например, «28 декабря в 19:00». «-» уберёт дату."); return;
            case "rules": await Prompt("📝 Пришли правила обмена одним сообщением до 600 символов. «-» очистит правила."); return;
            case "check":
                if (game.Players.Count < 3) { await Show(Game(game, id, "Нужно хотя бы три участника, чтобы сохранить тайну.")); return; }
                await Show(Confirm(game, $"Участников — {game.Players.Count}, с пожеланиями — {game.Players.Count(p => p.Wish.Length > 0)}. " +
                    $"Исключений — {game.Exclusions.Count}.\n\nПосле жеребьёвки состав и пары фиксируются. Каждый получит личное уведомление.",
                    "🎲 Распределить подарки", $"draw:{code}:{game.Revision}")); return;
            case "draw" when int.TryParse(arg, out var revision):
                await Applied(games.Draw(key, code, id, revision), "Личные уведомления в очереди на отправку."); return;
        }
        if (long.TryParse(arg, out var target) && game.Player(target) is { } person)
        {
            switch (action)
            {
                case "person": await Show(Person(game, person)); return;
                case "kick" when target != id:
                    await Show(Confirm(game, $"Убрать {Texts.Escape(person.Name)}? Вернуться по этой ссылке участник уже не сможет.",
                        "Убрать из игры", $"remove:{code}:{target}")); return;
                case "remove" when target != id: await Applied(games.Leave(key, code, id, target)); return;
                case "pairs": await Show(People(game, id, Page(extra), target)); return;
                case "ban" or "undo" when long.TryParse(extra, out var second):
                    var changed = games.SetExclusion(key, code, id, target, second, action == "ban");
                    if (changed.Game is { } updated) await Show(People(updated, id, 0, target));
                    else await Show(Message(changed.Error!));
                    return;
            }
        }
        await Show(Message(SantaService.Unavailable));
    }
}
