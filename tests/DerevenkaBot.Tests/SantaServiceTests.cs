using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;

namespace DerevenkaBot.Tests;

public sealed class SantaServiceTests : IDisposable
{
    private readonly ImageOptions options = new() { OwnerUserId = 1,
        StoragePath = Path.Combine(Path.GetTempPath(), "derevenka-tests", Guid.NewGuid().ToString("N")) };
    private readonly SantaStore store;
    private readonly SantaService santa;

    public SantaServiceTests()
    {
        var db = new ImageDatabase(options);
        db.Migrate();
        store = new(db);
        santa = new(store, options);
    }

    private static TelegramUserProfile User(int id) => new(id, "Игрок " + id, "friend" + id);
    private string Create(int count = 3)
    {
        var game = santa.Create("create", User(1), "Друзья").Game!;
        for (var i = 2; i <= count; i++) Assert.NotNull(santa.Join("join" + i, game.Code, User(i)).Game);
        return game.Code;
    }

    [Fact]
    public void OwnerCanLeaveKeepControlAndRunMultipleSeparateGames()
    {
        options.AllowedUsers = [2];
        Assert.Null(santa.Create("invalid", User(2), "Чужая").Game);
        var code = Create(4);
        Assert.Null(santa.Create("create", User(1), "Копия").Game);
        Assert.NotNull(santa.Create("second", User(1), "Коллеги").Game);
        Assert.Equal(2, santa.Mine(1).Count);
        Assert.Equal(code, Assert.Single(santa.Mine(3)).Code);
        var game = santa.Leave("out", code, 1, 1).Game!;
        Assert.Null(game.Player(1)); Assert.True(game.CanView(1));
        Assert.Null(santa.Draw("fake", code, 2, game.Revision).Game);
        Assert.Null(santa.Close("fake-close", code, 2, game.Revision).Game);
        Assert.Null(santa.Leave("fake-kick", code, 2, 4).Game);
        Assert.NotNull(santa.Draw("draw", code, 1, game.Revision).Game);
        Assert.Null(santa.Join("late", code, User(1)).Game);
        Assert.Null(santa.Leave("late-out", code, 2, 2).Game);
        Assert.Null(santa.Find(code)!.Recipient(1));
    }

    [Fact]
    public void ImpossibleExclusionsAndStaleConfirmationsNeverPublishPartialResults()
    {
        var code = Create(2);
        var initial = santa.Find(code)!;
        Assert.Null(santa.Draw("small", code, 1, initial.Revision).Game);
        santa.Join("join3", code, User(3));
        Assert.Null(santa.Draw("stale", code, 1, initial.Revision).Game);
        Assert.Null(santa.SetExclusion("not-owner", code, 2, 2, 3, true).Game);
        var restricted = santa.SetExclusion("exclude", code, 1, 2, 3, true).Game!;
        Assert.Null(santa.Draw("bad", code, 1, restricted.Revision).Game);
        Assert.All(santa.Find(code)!.Players, p => Assert.Null(p.RecipientId));
        Assert.Null(store.Claim(DateTimeOffset.UtcNow));
        var fixedGame = santa.Join("join4", code, User(4)).Game!;
        var drawn = santa.Draw("valid", code, 1, fixedGame.Revision).Game!;
        Assert.NotEqual(3L, drawn.Recipient(2)!.Id);
        Assert.NotEqual(2L, drawn.Recipient(3)!.Id);
        Assert.Equal(4, drawn.Players.Select(x => x.RecipientId).Distinct().Count());
    }

    [Fact]
    public async Task ConcurrentDrawPersistsOneAssignmentAndOneNotificationPerPlayer()
    {
        var code = Create(10);
        var revision = santa.Find(code)!.Revision;
        var draws = await Task.WhenAll(Enumerable.Range(1, 4).Select(n => Task.Run(() =>
            santa.Draw("draw" + n, code, 1, revision))));
        Assert.Single(draws, r => r.Game != null);
        var reopened = new ImageDatabase(options); reopened.Migrate();
        var saved = new SantaStore(reopened).Find(code)!;
        Assert.Equal(SantaStage.Drawn, saved.Stage);
        Assert.Equal(saved.Players.Select(x => x.Id).Order(), saved.Players.Select(x => x.RecipientId!.Value).Order());
        Assert.All(saved.Players, x => Assert.NotEqual(x.Id, x.RecipientId));
        var recipients = new HashSet<long>();
        while (store.Claim(DateTimeOffset.UtcNow) is { } item)
        {
            Assert.True(recipients.Add(item.Letter.UserId));
            store.Finish(item);
        }
        Assert.Equal(10, recipients.Count);
    }

    [Fact]
    public void MessagesTravelInBothDirectionsAndClosingRemovesPendingMail()
    {
        var code = Create();
        Assert.Null(santa.Write("early", code, 2, false, "тест").Game);
        var game = santa.Draw("draw", code, 1, santa.Find(code)!.Revision).Game!;
        while (store.Claim(DateTimeOffset.UtcNow) is { } notification) store.Finish(notification);
        var recipient = game.Recipient(2)!;
        Assert.NotNull(santa.Write("ask", code, 2, false, "Какой цвет?").Game);
        Assert.Null(santa.Write("ask", code, 2, false, "Какой цвет?").Game);
        var question = store.Claim(DateTimeOffset.UtcNow)!;
        Assert.Equal(new SantaLetter(recipient.Id, SantaMailKind.FromSanta, "Какой цвет?"), question.Letter);
        store.Finish(question);
        var updated = santa.Write("answer", code, recipient.Id, true, "Синий").Game!;
        Assert.Equal(new SantaLetter(2, SantaMailKind.FromRecipient, "Синий"), store.Claim(DateTimeOffset.UtcNow)!.Letter);
        Assert.NotNull(santa.Close("close", code, 1, updated.Revision).Game);
        Assert.Empty(santa.Mine(1)); Assert.Empty(santa.Find(code)!.Players);
        Assert.Null(store.Claim(DateTimeOffset.UtcNow.AddDays(1)));
    }

    [Fact]
    public void RemovalClearsRestrictionsAndUndeliveredReminders()
    {
        var code = Create();
        santa.SetText("wish", code, 2, "wish", "Книга");
        santa.SetExclusion("exclude", code, 1, 2, 3, true);
        santa.Remind("remind", code, 1);
        Assert.Null(santa.Remind("repeat", code, 1).Game);
        var game = santa.Leave("kick", code, 1, 3).Game!;
        Assert.Empty(game.Exclusions);
        Assert.Null(santa.Join("rejoin", code, User(3)).Game);
        Assert.Null(store.Claim(DateTimeOffset.UtcNow));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(options.StoragePath, true);
    }
}
