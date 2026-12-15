using System.Security.Cryptography;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;

namespace DerevenkaBot.Core.Application;

public sealed class SantaService(SantaStore store, ImageOptions options)
{
    public const string Unavailable = "Игра недоступна. Проверь код или открой /santa.";
    public const string OwnerOnly = "Создавать игры может только владелец бота.";
    public const int Limit = 100;
    public bool CanCreate(long id) => id > 0 && id == options.OwnerUserId;
    public List<SantaGame> Mine(long id) => store.Active(id);
    public SantaGame? Find(string code) => store.Find(code);

    public SantaResult Create(string key, TelegramUserProfile owner, string title)
    {
        if (!CanCreate(owner.UserId)) return new(null, OwnerOnly);
        title = title.Trim();
        if (title.Length is 0 or > 60 || title.Contains('\n')) return new(null, "Напиши название в одну строку, до 60 символов.");
        var game = new SantaGame
        {
            OwnerId = owner.UserId, Code = RandomNumberGenerator.GetHexString(16), Name = title,
            Players = [SantaMember.From(owner)]
        };
        return store.Change(key, game.Code, (_, _) => null, game);
    }

    public SantaResult Join(string key, string code, TelegramUserProfile user) => store.Change(key, code, (game, _) =>
    {
        if (game.Stage != SantaStage.Open) return "Жеребьёвка уже прошла.";
        if (user.UserId <= 0 || game.Removed.Contains(user.UserId)) return Unavailable;
        if (game.Player(user.UserId) != null) return "Ты уже участвуешь в этой игре.";
        if (game.Players.Count >= Limit) return "Все места заняты.";
        game.Players.Add(SantaMember.From(user));
        return null;
    });

    public SantaResult Leave(string key, string code, long actor, long target) => store.Change(key, code, (game, _) =>
    {
        if (actor != target && actor != game.OwnerId) return Unavailable;
        if (game.Stage != SantaStage.Open) return "После жеребьёвки состав зафиксирован.";
        if (game.Player(target) is not { } member) return Unavailable;
        game.Players.Remove(member);
        game.Exclusions.RemoveAll(x => x.First == target || x.Second == target);
        if (actor != target) game.Removed.Add(target);
        return null;
    });

    public SantaResult SetText(string key, string code, long id, string field, string text) => store.Change(key, code, (game, _) =>
    {
        if (string.IsNullOrWhiteSpace(text)) return "Пришли текст или нажми «Отмена».";
        text = text.Trim();
        if (text == "-") text = "";
        var max = field switch { "wish" => 1000, "rules" => 600, _ => 80 };
        if (text.Length > max) return $"Сократи текст до {max} символов.";
        if (field == "wish" && game.Player(id) is { } member)
        {
            member.Wish = text;
            return null;
        }
        if (id != game.OwnerId || game.Stage != SantaStage.Open) return Unavailable;
        switch (field)
        {
            case "budget": game.Budget = text; break;
            case "date": game.ExchangeDate = text; break;
            case "rules": game.Rules = text; break;
            default: return Unavailable;
        }
        return null;
    });

    public SantaResult SetExclusion(string key, string code, long id, long first, long second, bool exclude) =>
        store.Change(key, code, (game, _) =>
        {
            if (id != game.OwnerId || game.Stage != SantaStage.Open || first == second ||
                game.Player(first) == null || game.Player(second) == null) return Unavailable;
            if (exclude == game.Excluded(first, second)) return "Эта настройка уже сохранена.";
            var pair = new SantaPair(Math.Min(first, second), Math.Max(first, second));
            if (exclude) game.Exclusions.Add(pair);
            else game.Exclusions.Remove(pair);
            return null;
        });

    public SantaResult Draw(string key, string code, long id, int revision) => store.Change(key, code, (game, mail) =>
    {
        if (id != game.OwnerId) return Unavailable;
        if (game.Stage != SantaStage.Open) return "Жеребьёвка уже прошла. Пары сохранены.";
        if (revision != game.Revision) return "Игра изменилась. Проверь состав и подтверди жеребьёвку ещё раз.";
        if (game.Players.Count < 3) return "Для жеребьёвки нужны хотя бы три участника.";
        if (!game.TryDraw()) return "С этими исключениями распределить подарки не получится. Измени ограничения или добавь участников.";
        game.LastReminder = null;
        foreach (var member in game.Players) mail.Add(new(member.Id, SantaMailKind.Draw));
        return null;
    });

    public SantaResult Remind(string key, string code, long id) => store.Change(key, code, (game, mail) =>
    {
        if (id != game.OwnerId) return Unavailable;
        var now = DateTimeOffset.UtcNow;
        if (game.LastReminder?.AddHours(12) > now) return "Следующее напоминание можно отправить через 12 часов после предыдущего.";
        foreach (var player in game.Players)
        {
            if (player.Id == id || game.Stage == SantaStage.Open && player.Wish.Length > 0) continue;
            mail.Add(new(player.Id, SantaMailKind.Reminder));
        }
        if (mail.Count == 0) return "Сейчас напоминать некому.";
        game.LastReminder = now;
        return null;
    });

    public SantaResult Write(string key, string code, long id, bool toSanta, string text) => store.Change(key, code, (game, mail) =>
    {
        if (game.Stage != SantaStage.Drawn || game.Player(id) == null) return Unavailable;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1000) return "Напиши сообщение до 1000 символов.";
        var target = toSanta ? game.Players.Find(p => p.RecipientId == id) : game.Recipient(id);
        if (target == null) return Unavailable;
        mail.Add(new(target.Id, toSanta ? SantaMailKind.FromRecipient : SantaMailKind.FromSanta, text.Trim()));
        return null;
    });

    public SantaResult Close(string key, string code, long id, int revision) => store.Change(key, code, (game, _) =>
    {
        if (id != game.OwnerId) return Unavailable;
        if (game.Revision != revision) return "Игра изменилась. Открой её и подтверди завершение ещё раз.";
        game.Stage = SantaStage.Closed;
        game.Players.Clear();
        game.Exclusions.Clear();
        game.Removed.Clear();
        return null;
    });
}
