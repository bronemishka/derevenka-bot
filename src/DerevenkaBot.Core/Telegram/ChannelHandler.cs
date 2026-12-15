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
            album.Length == 0 ? null : album, date, DateTimeOffset.UtcNow);
    }

    public async Task CommandAsync(Actor actor, int id, JsonElement message, string prompt, CancellationToken ct)
    {
        if (!IsOwner(actor)) return;
        var pieces = prompt.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        var action = pieces.FirstOrDefault()?.ToLowerInvariant() ?? "";
        var arg = pieces.Length == 2 ? pieces[1].Trim() : "";
        var replied = message.TryGetProperty("reply_to_message", out var reply);
        var profile = store.Profile();
        var note = "";
        switch (action)
        {
            case "on" when Available:
                long channelId;
                string title;
                if (arg.Length == 0 && replied && Origin(reply, out var channel))
                {
                    channelId = channel.GetProperty("id").GetInt64();
                    title = String(channel, "title");
                }
                else if (long.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out channelId) && channelId < 0)
                    title = arg;
                else if (arg.Length == 0 && !replied && profile.ChannelId < 0)
                    (channelId, title) = (profile.ChannelId, profile.Title);
                else
                {
                    note = "Перешли в личку оригинальный пост канала и ответь на него <code>/channel on</code>.";
                    break;
                }
                if (channelId >= 0) break;
                if (profile.ChannelId != 0 && profile.ChannelId != channelId && profile.EnabledFrom != null)
                {
                    note = "Сначала поставь текущий канал на паузу. При смене канала я забуду старые шутки.";
                    break;
                }
                profile = store.Configure(p => p.ChannelId == channelId
                    ? p with { EnabledFrom = p.EnabledFrom ?? Now }
                    : new() { ChannelId = channelId, Title = title, EnabledFrom = Now });
                break;
            case "off":
                profile = store.Configure(p => p with { EnabledFrom = null });
                break;
            case "test" when chat?.Enabled == true:
                var sample = replied && arg.Length == 0
                    ? Part(reply, id) : new ChannelPart(id, arg, ImageUpdateHandler.GetFile(message));
                if (sample.Text.Length == 0 && sample.Image == null)
                    note = "Ответь командой <code>/channel test</code> на текст или фото. Можно написать пробный текст после команды.";
                else if (store.Enqueue(profile.ChannelId, actor.ChatId, sample, null, Now, DateTimeOffset.UtcNow, preview: true))
                {
                    await telegram.SendTextAsync(actor.ChatId, id, "🧪 Придумываю шутку. Результат останется в личке.", ct);
                    return;
                }
                break;
            case "memory":
                if (arg.Length is > 0 and <= 1200)
                    profile = store.Configure(p => p with { Lore = arg, Recent = [] });
                await telegram.ShowCardAsync(actor.ChatId, Memory(profile, arg.Length > 1200), null, ct);
                return;
        }
        await telegram.ShowCardAsync(actor.ChatId, await HomeAsync(profile, ct, note), null, ct);
    }

    public async Task ClickAsync(Actor actor, int messageId, string data, string callback, CancellationToken ct)
    {
        if (!IsOwner(actor)) { await telegram.AnswerCallbackAsync(callback, OwnerRequired, ct); return; }
        var profile = store.Profile();
        var parts = data.Split(':');
        var action = parts[1];
        if (action is "pause" or "resume" or "forget" &&
            (parts.Length != 3 || !long.TryParse(parts[2], out var revision) || revision != profile.Revision))
        {
            await telegram.AnswerCallbackAsync(callback, "Настройки изменились. Открой /channel заново.", ct);
            return;
        }
        await telegram.AnswerCallbackAsync(callback, "👌", ct);
        var card = action switch
        {
            "pause" => await HomeAsync(store.Configure(p => p with { EnabledFrom = null }), ct),
            "resume" when Available && profile.ChannelId < 0 => await HomeAsync(store.Configure(p => p with { EnabledFrom = Now }), ct),
            "memory" => Memory(profile),
            "confirm" => new BotCard("Забыть все наблюдения и шесть последних шуток? Канал останется подключён.")
                .Row(new BotButton("Да, забыть", $"ch:forget:{profile.Revision}"), new BotButton("Отмена", "ch:memory")),
            "forget" => Memory(store.Configure(p => p with { Lore = "", Recent = [] })),
            _ => await HomeAsync(profile, ct)
        };
        await telegram.ShowCardAsync(actor.ChatId, card, messageId, ct);
    }

    private async Task<BotCard> HomeAsync(ChannelProfile p, CancellationToken ct, string note = "")
    {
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
        if (p.ChannelId < 0 && p.EnabledFrom == null) hint += "\nПри подключении другого канала я забуду старые шутки.";
        if (note.Length > 0) hint += "\n" + note;
        if (p.LastResult.Length > 0) hint += "\nПоследний пост · " + Escape(p.LastResult);
        var setup = p.ChannelId == 0 ? """
            1. Добавь меня в группу обсуждений канала. Дай мне видеть все сообщения и писать ответы, например назначь администратором этой группы.
            2. Перешли мне пост из канала и ответь на него командой <code>/channel on</code>. Можно также указать ID после команды.
            """ : "Проверяю только новые посты. Старые публикации не комментирую.";
        var card = new BotCard($"""
            💬 <b>Комментатор Деревеньки</b>
            {state}{hint}

            {setup}

            Новые посты и фото отправлю в ИИ. Максимум один комментарий на пост. Добавь <code>#безбота</code>, чтобы я пропустил публикацию.
            🧪 Для пробы ответь на текст или фото командой <code>/channel test</code>. Шутку увидишь только ты.
            """);
        if (p.EnabledFrom != null) card.Row(new BotButton("⏸ Пауза", $"ch:pause:{p.Revision}"));
        else if (p.ChannelId < 0 && Available) card.Row(new BotButton("▶️ Включить", $"ch:resume:{p.Revision}"));
        return card.Row(new BotButton("🧠 Что я запомнил", "ch:memory"), new BotButton("🔄 Обновить", "ch:menu"))
            .Row(new BotButton("🏠 Главное меню", "ai:ui:help"));
    }

    private static BotCard Memory(ChannelProfile p, bool tooLong = false)
    {
        var lore = p.Lore.Length == 0 ? "Пока присматриваюсь к вашим шуткам." : Escape(p.Lore);
        var recent = p.Recent.Count == 0 ? "" : "\n\n<b>Недавние посты</b>\n" +
            string.Join("\n", p.Recent.Select(m => "• " + Escape(m.Post)));
        var warning = tooLong ? "\nТекст длиннее 1200 знаков, изменения не сохранены." : "";
        return new BotCard($"🧠 <b>Память канала</b>\n{lore}{recent}\n\n" +
            "Я учусь на постах этого канала. Учитываю до шести последних публикаций и своих реплик. " +
            "Пробные шутки не запоминаю. Чтобы заменить заметки и очистить недавние посты, напиши " +
            "<code>/channel memory новый текст</code> (до 1200 знаков)." + warning)
            .Row(new BotButton("Забыть всё", "ch:confirm"), new BotButton("↩️ Назад", "ch:menu"));
    }
}
