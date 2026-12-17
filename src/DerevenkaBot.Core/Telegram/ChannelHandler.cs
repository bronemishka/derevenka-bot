using System.Globalization;
using System.Text.Json;
using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;
using static DerevenkaBot.Core.Application.Texts;

namespace DerevenkaBot.Core.Telegram;

internal sealed class ChannelHandler(ImageDatabase db, ImageOptions options, ITelegramGateway telegram, ChatService? chat)
{
    private readonly ChannelStore store = new(db, options.OwnerUserId);
    private bool Available => chat?.Enabled == true && !options.UseFakeProvider;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public bool IsOwner(Actor actor) => actor.IsPrivate && options.OwnerUserId > 0 &&
        actor.UserId == options.OwnerUserId && actor.ChatId == options.OwnerUserId;

    private static string String(JsonElement message, string field) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty(field, out var value) ? value.GetString() ?? "" : "";

    private static ChannelPart Part(JsonElement message, int id) => new(id,
        (String(message, "text") is { Length: > 0 } text ? text : String(message, "caption")).Trim(),
        ImageUpdateHandler.GetFile(message));

    private static bool Origin(JsonElement message, out JsonElement channel)
    {
        channel = default;
        return message.TryGetProperty("forward_origin", out var origin) && String(origin, "type") == "channel" &&
            origin.TryGetProperty("chat", out channel) && String(channel, "type") == "channel";
    }

    // Only the copy Telegram itself puts in the linked discussion can receive a post comment.
    public bool Observe(JsonElement message)
    {
        if (!Available || options.OwnerUserId <= 0 ||
            !message.TryGetProperty("chat", out var group) || String(group, "type") != "supergroup" ||
            !message.TryGetProperty("date", out var sent) || !sent.TryGetInt64(out var date)) return false;
        if (!message.TryGetProperty("sender_chat", out var channel) && !Origin(message, out channel)) return false;
        if (String(channel, "type") != "channel" || !channel.TryGetProperty("id", out var source)) return false;
        var part = Part(message, message.GetProperty("message_id").GetInt32());
        var album = String(message, "media_group_id");
        if (album.Length == 0 && part.Text.Length == 0 && part.Image == null) return false;
        return store.Enqueue(source.GetInt64(), group.GetProperty("id").GetInt64(), part,
            album.Length == 0 ? null : album, date, DateTimeOffset.UtcNow, sourceTitle: String(channel, "title"));
    }

    public async Task CommandAsync(Actor actor, int id, JsonElement message, string prompt, CancellationToken ct)
    {
        if (!IsOwner(actor)) return;
        var pieces = prompt.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        var action = pieces.FirstOrDefault()?.ToLowerInvariant() ?? "";
        var arg = pieces.Length == 2 ? pieces[1].Trim() : "";
        var replied = message.TryGetProperty("reply_to_message", out var reply);
        var directory = store.Directory();
        var profile = directory.Selected;
        var note = "";
        switch (action)
        {
            case "list":
                await telegram.ShowCardAsync(actor.ChatId, Channels(directory), null, ct);
                return;
            case "on" when Available:
            case "off":
                long channelId;
                string title;
                if (arg.Length == 0 && replied && Origin(reply, out var channel))
                {
                    channelId = channel.GetProperty("id").GetInt64();
                    title = String(channel, "title");
                }
                else if (long.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out channelId) && channelId < 0)
                    title = directory.Find(channelId)?.Title ?? arg;
                else if (arg.Length == 0 && !replied && profile.ChannelId < 0)
                    (channelId, title) = (profile.ChannelId, profile.Title);
                else
                {
                    note = "Перешли в личку оригинальный пост канала и ответь на него <code>/channel " + action + "</code>.";
                    break;
                }
                if (channelId >= 0) break;
                if (action == "on")
                    directory = store.Connect(channelId, title, Now);
                else if (directory.Find(channelId) is { } target)
                    directory = store.Configure(target, p => p with { EnabledFrom = null });
                else note = "Этот канал пока не подключён.";
                break;
            case "about":
                if (profile.ChannelId == 0) note = "Сначала подключи канал.";
                else if (arg.Length is 0 or > 400)
                    note = "Опиши тему и стиль выбранного канала в <code>/channel about текст</code> (до 400 знаков). Очистить — <code>/channel about -</code>.";
                else directory = store.Configure(profile, p => p with { About = arg == "-" ? "" : arg });
                break;
            case "test" when chat?.Enabled == true:
                var sample = replied && arg.Length == 0
                    ? Part(reply, id) : new ChannelPart(id, arg, ImageUpdateHandler.GetFile(message));
                if (replied && arg.Length == 0 && Origin(reply, out var source))
                    profile = directory.Find(source.GetProperty("id").GetInt64()) ?? profile;
                if (sample.Text.Length == 0 && sample.Image == null)
                    note = "Ответь командой <code>/channel test</code> на текст или фото. Можно написать пробный текст после команды.";
                else if (store.Enqueue(profile.ChannelId, actor.ChatId, sample, null, Now, DateTimeOffset.UtcNow, preview: true))
                {
                    var label = profile.ChannelId == 0 ? "" : $" для «{Escape(profile.Title)}»";
                    await telegram.SendTextAsync(actor.ChatId, id, $"🧪 Придумываю шутку{label}. Результат останется в личке.", ct);
                    return;
                }
                break;
            case "memory":
                if (arg.Length is > 0 and <= 1200) directory = store.SetMemory(arg);
                await telegram.ShowCardAsync(actor.ChatId, Memory(directory, arg.Length > 1200), null, ct);
                return;
        }
        await telegram.ShowCardAsync(actor.ChatId, await HomeAsync(directory, ct, note), null, ct);
    }

    public async Task ClickAsync(Actor actor, int messageId, string data, string callback, CancellationToken ct)
    {
        if (!IsOwner(actor)) { await telegram.AnswerCallbackAsync(callback, OwnerRequired, ct); return; }
        var directory = store.Directory();
        var parts = data.Split(':');
        var action = parts[1];
        var target = parts.Length >= 3 && long.TryParse(parts[2], out var channelId) ? directory.Find(channelId) : null;
        var scoped = action is "pause" or "resume" or "remove" or "delete" or "clear" or "clearok";
        if (scoped && (target == null || parts.Length != 4 || !long.TryParse(parts[3], out var revision) || revision != target.Revision)
            || action == "select" && target == null
            || action == "forgetall" && (parts.Length != 3 || !long.TryParse(parts[2], out var rev) || rev != directory.Revision)
            || action == "forget")
        {
            await telegram.AnswerCallbackAsync(callback, "Настройки изменились. Открой /channel заново.", ct);
            return;
        }
        await telegram.AnswerCallbackAsync(callback, "👌", ct);
        var card = action switch
        {
            "list" => Channels(directory, parts.Length == 3 && int.TryParse(parts[2], out var page) ? page : 0),
            "add" => new BotCard("➕ <b>Подключить канал</b>\n\n" + Setup +
                "\n\nОстальные каналы продолжат работать. Общие мемы доступны во всех подключённых каналах.")
                .Row(new BotButton("↩️ К каналам", "ch:list")),
            "select" => await HomeAsync(store.Select(target!.ChannelId), ct),
            "pause" => await HomeAsync(store.Configure(target!, p => p with { EnabledFrom = null }), ct),
            "resume" when Available => await HomeAsync(store.Configure(target!, p => p with { EnabledFrom = p.EnabledFrom ?? Now }), ct),
            "remove" => Confirm(target!, "Отключить канал и удалить его историю? Общие заметки останутся.", "delete"),
            "delete" when target!.EnabledFrom == null => Channels(store.Remove(target)),
            "memory" => Memory(target == null ? directory : store.Select(target.ChannelId)),
            "clear" => Confirm(target!, "Забыть недавние посты и ответы только здесь? Общие заметки останутся.", "clearok"),
            "clearok" => Memory(store.Configure(target!, p => p with { Recent = [] })),
            "confirm" => new BotCard("Стереть общие заметки и историю во всех каналах? Подключения и описания останутся.")
                .Row(new BotButton("Да, забыть всё", $"ch:forgetall:{directory.Revision}"), new BotButton("Отмена", "ch:memory")),
            "forgetall" => Memory(store.SetMemory("", forgetRecent: true, expectedRevision: directory.Revision)),
            _ => await HomeAsync(directory, ct)
        };
        await telegram.ShowCardAsync(actor.ChatId, card, messageId, ct);
    }

    private static BotCard Confirm(ChannelProfile p, string question, string action) =>
        new BotCard($"<b>{Escape(p.Title)}</b>\n{question}")
            .Row(new BotButton("Да", $"ch:{action}:{p.ChannelId}:{p.Revision}"), new BotButton("Отмена", $"ch:select:{p.ChannelId}"));

    private const string Setup = """
        1. Добавь меня администратором в группу обсуждений канала с минимальными правами.
        2. Перешли мне пост из этого канала и ответь на него <code>/channel on</code>. Можно также указать ID канала после команды.
        """;

    private static BotCard Channels(ChannelDirectory directory, int page = 0)
    {
        const int size = 8;
        var channels = directory.Channels;
        var pages = Math.Max(1, (channels.Count + size - 1) / size);
        page = Math.Clamp(page, 0, pages - 1);
        var card = new BotCard("📢 <b>Мои каналы</b>\n\n" + (channels.Count == 0 ? Setup :
            "Выбери канал для настройки. Другие каналы продолжат работать. Галочка отмечает выбранный канал, ⏸ означает паузу."));
        foreach (var p in channels.Skip(page * size).Take(size))
        {
            var marker = (p.ChannelId == directory.SelectedId ? "✓ " : "") + (p.EnabledFrom == null ? "⏸ " : "");
            card.Row(new BotButton(marker + p.Title, $"ch:select:{p.ChannelId}"));
        }
        if (pages > 1)
        {
            var buttons = new List<BotButton>();
            if (page > 0) buttons.Add(new("← Назад", $"ch:list:{page - 1}"));
            if (page + 1 < pages) buttons.Add(new("Далее →", $"ch:list:{page + 1}"));
            card.Row(buttons.ToArray());
        }
        return card.Row(new BotButton("➕ Подключить канал", "ch:add"), new BotButton("🧠 Память", "ch:memory"))
            .Row(new BotButton("🏠 Главное меню", "ai:ui:help"));
    }

    private async Task<BotCard> HomeAsync(ChannelDirectory directory, CancellationToken ct, string note = "")
    {
        var p = directory.Selected;
        var status = "⏸ на паузе";
        if (p.ChannelId < 0 && p.EnabledFrom != null && Available)
        {
            status = await telegram.CheckDiscussionAsync(p.ChannelId, ct) switch
            {
                DiscussionAccess.Ready => "🟢 доступ к обсуждениям есть",
                DiscussionAccess.PrivacyMode => "⚠️ не вижу новые посты\nВключён режим приватности. Назначь меня администратором группы обсуждений с минимальными правами и нажми «Обновить». Повторять /channel on не нужно.",
                DiscussionAccess.NotMember => "⚠️ меня нет в группе обсуждений\nДобавь меня туда и нажми «Обновить».",
                DiscussionAccess.CannotSend => "⚠️ не могу писать в обсуждении\nРазреши мне отправлять сообщения в группе и нажми «Обновить».",
                DiscussionAccess.NoDiscussion => "⚠️ нет привязанной группы\nВ настройках канала открой «Обсуждение» и выбери группу.",
                DiscussionAccess.NotChannel => "⚠️ указан ID другого чата\nПоставь на паузу и подключи сам канал по пересланному посту.",
                _ => "🟡 канал сохранён, проверить права не удалось\nДля закрытого канала это возможно. Проверь мои права в группе обсуждений."
            };
        }
        var state = p.ChannelId == 0 ? "Канал пока не подключён." : $"{Escape(p.Title)} · {status}";
        var hint = !Available ? "\nДля публикации нужны включённый /chat и реальный провайдер ИИ." : "";
        if (p.About.Length > 0) hint += "\nО канале · " + Escape(p.About);
        if (note.Length > 0) hint += "\n" + note;
        if (p.LastResult.Length > 0) hint += "\nПоследний пост · " + Escape(p.LastResult);
        var setup = p.ChannelId == 0 ? Setup :
            "Тема и стиль этого канала — <code>/channel about текст</code>. Мемы общие, история постов у каждого канала своя.";
        var card = new BotCard($"""
            💬 <b>Комментатор Деревеньки</b>
            {state}{hint}

            {setup}

            Новые посты и фото отправлю в ИИ. Максимум один комментарий на пост. Добавь <code>#безбота</code>, чтобы я пропустил публикацию.
            🧪 Для пробы ответь на текст или фото командой <code>/channel test</code>. Шутку увидишь только ты.
            """);
        var key = $"{p.ChannelId}:{p.Revision}";
        if (p.EnabledFrom != null) card.Row(new BotButton("⏸ Пауза", $"ch:pause:{key}"));
        else if (p.ChannelId < 0)
        {
            if (Available) card.Row(new BotButton("▶️ Включить", $"ch:resume:{key}"));
            card.Row(new BotButton("Отключить канал", $"ch:remove:{key}"));
        }
        return card.Row(new BotButton($"📢 Каналы ({directory.Channels.Count})", "ch:list"), new BotButton("➕ Добавить", "ch:add"))
            .Row(new BotButton("🧠 Память", $"ch:memory:{p.ChannelId}"),
                new BotButton("🔄 Обновить", p.ChannelId < 0 ? $"ch:select:{p.ChannelId}" : "ch:menu"))
            .Row(new BotButton("🏠 Главное меню", "ai:ui:help"));
    }

    private static BotCard Memory(ChannelDirectory directory, bool tooLong = false)
    {
        var p = directory.Selected;
        var lore = directory.Lore.Length == 0 ? "Пока присматриваюсь к вашим шуткам." : Escape(directory.Lore);
        var recent = p.Recent.Count == 0 ? "" : $"\n\n<b>Недавние посты · {Escape(p.Title)}</b>\n" +
            string.Join("\n", p.Recent.Select(m => "• " + Escape(m.Post)));
        var warning = tooLong ? "\nТекст длиннее 1200 знаков, изменения не сохранены." : "";
        var card = new BotCard($"🧠 <b>Общая память всех каналов</b>\n{lore}{recent}\n\n" +
            "Для каждого канала отдельно помню до шести постов и своих реплик. Пробы не запоминаю. " +
            "Чтобы заменить общие заметки, напиши <code>/channel memory новый текст</code> (до 1200 знаков)." + warning);
        if (p.Recent.Count > 0)
            card.Row(new BotButton("Забыть историю этого канала", $"ch:clear:{p.ChannelId}:{p.Revision}"));
        return card.Row(new BotButton("Забыть всё", "ch:confirm"), new BotButton("↩️ Назад", "ch:menu"));
    }
}
