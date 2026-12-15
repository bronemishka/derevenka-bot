using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;
using static DerevenkaBot.Core.Application.Texts;

namespace DerevenkaBot.Core.Telegram;

internal static class SantaCards
{
    private const int PageSize = 8;
    private static BotButton B(string text, string action) => new(text, "ss:" + action);
    private static BotButton Back(SantaGame game) => B("‹ К игре", "open:" + game.Code);
    private static BotButton Menu => B("🎅 Мои игры", "menu");
    private static string Title(SantaGame game) => $"🎅 <b>{Escape(game.Name)}</b>";
    private static string Name(SantaMember player) => Escape(player.Name) +
        (player.Username == null ? "" : " · @" + Escape(player.Username));
    private static string Label(SantaMember player) => player.Name +
        (player.Username == null ? "" : " · @" + player.Username);
    private static string Terms(SantaGame game) =>
        (game.Budget.Length == 0 ? "" : "\n💰 " + Escape(game.Budget)) +
        (game.ExchangeDate.Length == 0 ? "" : "\n📅 " + Escape(game.ExchangeDate)) +
        (game.Rules.Length == 0 ? "" : "\n\n" + Escape(game.Rules));

    public static BotCard Home(List<SantaGame> games, bool canCreate, int page = 0)
    {
        var card = new BotCard("🎅 <b>Тайный Санта</b>\n\n" + (games.Count > 0
            ? "Выбери игру, чтобы посмотреть условия, пожелания и своего получателя."
            : canCreate ? "Создай игру и отправь друзьям приглашение." : "Открой ссылку от организатора или введи код приглашения."));
        if (canCreate) card.Row(B("➕ Создать игру", "create"));
        card.Row(B("🎟 Ввести код", "code"));
        foreach (var game in games.Skip(page * PageSize).Take(PageSize))
            card.Row(B((game.Stage == SantaStage.Drawn ? "🎁 " : "🎄 ") + game.Name, "open:" + game.Code));
        Pages(card, page, games.Count, "menu:");
        return card.Row(new BotButton("🏠 Главное меню", "ai:ui:help"));
    }

    private static void Pages(BotCard card, int page, int count, string action)
    {
        var buttons = new List<BotButton>();
        if (page > 0) buttons.Add(B("‹ Назад", action + (page - 1)));
        if ((page + 1) * PageSize < count) buttons.Add(B("Дальше ›", action + (page + 1)));
        if (buttons.Count > 0) card.Row(buttons.ToArray());
    }

    public static BotCard Preview(SantaGame game) => new BotCard(Title(game) + Terms(game) +
        $"\n\nУчастников — {game.Players.Count}. После вступления можно заполнить пожелания. Твоё имя увидят участники игры.")
        .Row(B("🎄 Участвовать", "join:" + game.Code)).Row(Menu);

    public static BotCard Game(SantaGame game, long id, string? notice = null)
    {
        var code = game.Code;
        var open = game.Stage == SantaStage.Open;
        var owner = game.OwnerId == id;
        var player = game.Player(id);
        var status = open ? "Идёт набор" : "Пары распределены";
        var role = player == null ? "Ты организуешь игру без участия в обмене." :
            player.Wish.Length == 0 ? "Добавь пожелания, чтобы Санте было проще выбрать подарок." : "Твои пожелания сохранены.";
        var card = new BotCard(Title(game) + $"\n{status} · участников {game.Players.Count}" + Terms(game) +
            "\n\n" + role + (notice == null ? "" : "\n\n" + Escape(notice)));
        if (open && owner) card.Row(B("🔗 Пригласить друзей", "invite:" + code), B("⚙️ Условия", "settings:" + code));
        if (!open && player != null)
            card.Row(B("🎁 Кому я дарю?", "recipient:" + code), B("✉️ Написать Санте", "tosanta:" + code));
        if (player != null) card.Row(B("💌 Мои пожелания", "wishes:" + code));
        card.Row(B("👥 Участники", "people:" + code));
        if (owner && open) card.Row(B("🎲 Жеребьёвка", "check:" + code));
        if (owner) card.Row(B("🔔 Напомнить", "reminder:" + code), B("🏁 Завершить", "finish:" + code));
        if (open) card.Row(player == null ? B("🎄 Участвовать", "join:" + code) :
            B(owner ? "Выйти из жеребьёвки" : "Выйти из игры", "leave:" + code));
        return card.Row(Menu);
    }

    public static BotCard Invite(SantaGame game, string username)
    {
        var link = string.IsNullOrWhiteSpace(username) ? null : $"https://t.me/{username.TrimStart('@')}?start=santa_{game.Code}";
        var card = new BotCard(Title(game) + "\n\nПриглашение для друзей\n" + (link == null ? "" : link + "\n\n") +
            $"Код игры <code>{game.Code}</code>\nДруг может ввести его в разделе «Тайный Санта».");
        if (link != null)
            card.Row(new BotButton("📤 Поделиться приглашением", Url: "https://t.me/share/url?url=" + Uri.EscapeDataString(link) +
                "&text=" + Uri.EscapeDataString("🎅 Тайный Санта · " + game.Name)));
        return card.Row(new BotButton("📋 Скопировать код", Copy: game.Code)).Row(Back(game));
    }

    public static BotCard Settings(SantaGame game) => new BotCard(Title(game) + Terms(game) +
        "\n\nВыбери, что указать. Исключения для жеребьёвки настраиваются в списке участников.")
        .Row(B("💰 Бюджет", "budget:" + game.Code), B("📅 Дата обмена", "date:" + game.Code))
        .Row(B("📝 Правила", "rules:" + game.Code)).Row(Back(game));

    public static BotCard People(SantaGame game, long id, int page, long? first = null)
    {
        var canManage = game.OwnerId == id && game.Stage == SantaStage.Open;
        var players = game.Players.Skip(page * PageSize).Take(PageSize).ToArray();
        var card = new BotCard(Title(game) + $"\n\n👥 Участники · {game.Players.Count}\n" +
            string.Join("\n", players.Select(p => $"{(p.Wish.Length == 0 ? "▫️" : "💌")} {Name(p)}")) +
            "\n\n💌 — пожелания заполнены." + (first is { } selected
                ? $"\nВыбери, с кем {Name(game.Player(selected)!)} не должен обмениваться подарками. Нажми ещё раз, чтобы снять исключение."
                : canManage ? "\nНажми на имя, чтобы настроить исключения или убрать участника." : ""));
        if (canManage)
            foreach (var p in players)
            {
                if (p.Id == first) continue;
                if (first == null) card.Row(B(Label(p), $"person:{game.Code}:{p.Id}"));
                else
                {
                    var excluded = game.Excluded(first.Value, p.Id);
                    var action = excluded ? "undo" : "ban";
                    card.Row(B((excluded ? "🚫 " : "") + Label(p), $"{action}:{game.Code}:{first}:{p.Id}"));
                }
            }
        Pages(card, page, game.Players.Count, first == null ? $"people:{game.Code}:" : $"pairs:{game.Code}:{first}:");
        return card.Row(Back(game));
    }

    public static BotCard Person(SantaGame game, SantaMember member)
    {
        var card = new BotCard(Title(game) + "\n\n👤 " + Name(member))
            .Row(B("🚫 Исключить пары", $"pairs:{game.Code}:{member.Id}"));
        if (game.OwnerId != member.Id) card.Row(B("Убрать из игры", $"kick:{game.Code}:{member.Id}"));
        return card.Row(B("‹ Участники", "people:" + game.Code));
    }

    public static BotCard Wish(SantaGame game, SantaMember member) =>
        new BotCard(Title(game) + "\n\n💌 <b>Мои пожелания</b>\n" +
            (member.Wish.Length == 0 ? "Что хочется получить? Можно добавить ссылки и написать, чего лучше не дарить." : Escape(member.Wish)) +
            "\n\nПосле жеребьёвки их увидит твой Санта.")
        .Row(B(member.Wish.Length == 0 ? "Добавить пожелания" : "Изменить пожелания", "wish:" + game.Code)).Row(Back(game));

    public static BotCard Recipient(SantaGame game, SantaMember recipient, bool ai)
    {
        var card = new BotCard(Title(game) + "\n\n🎁 <b>Ты даришь подарок</b>\n" +
            $"<a href=\"tg://user?id={recipient.Id}\">{Name(recipient)}</a>" + Terms(game) +
            "\n\n💌 <b>Пожелания</b>\n" + (recipient.Wish.Length == 0 ? "Пока нет. Можно спросить анонимно." : Escape(recipient.Wish)))
            .Row(B("✉️ Написать получателю", "togift:" + game.Code));
        if (ai) card.Row(B("💡 Идеи подарков с ИИ", "ideas:" + game.Code));
        return card.Row(Back(game));
    }

    public static BotCard Confirm(SantaGame game, string text, string label, string action) =>
        new BotCard(Title(game) + "\n\n" + text).Row(B(label, action)).Row(Back(game));

    public static BotCard Message(string text) => new BotCard(Escape(text)).Row(Menu);

    public static BotCard Delivery(SantaGame game, SantaLetter letter)
    {
        var heading = Title(game) + "\n\n";
        if (letter.Kind == SantaMailKind.Draw)
            return new BotCard(heading + "🎁 Жеребьёвка прошла! Открой карточку, чтобы узнать, кому ты даришь подарок.")
                .Row(B("Кому я дарю?", "recipient:" + game.Code)).Row(Back(game));
        if (letter.Kind == SantaMailKind.Reminder)
            return new BotCard(heading + (game.Stage == SantaStage.Open
                ? "💌 Заполни пожелания к подарку, пока идёт набор." : "🎄 Пора подготовить подарок!") + Terms(game)).Row(Back(game));
        var fromSanta = letter.Kind == SantaMailKind.FromSanta;
        return new BotCard(heading + (fromSanta ? "✉️ От твоего Санты" : "✉️ От получателя подарка") + "\n\n" + Escape(letter.Body))
            .Row(B("Ответить анонимно", (fromSanta ? "tosanta:" : "togift:") + game.Code)).Row(Back(game));
    }
}
