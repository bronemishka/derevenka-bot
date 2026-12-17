using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;

namespace DerevenkaBot.Tests;

public sealed class ChannelStoreTests : IDisposable
{
    private readonly ImageOptions options = new()
    {
        StoragePath = Path.Combine(Path.GetTempPath(), "derevenka-tests", Guid.NewGuid().ToString("N"))
    };
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private readonly ChannelStore store;

    public ChannelStoreTests()
    {
        var db = new ImageDatabase(options);
        db.Migrate();
        db.Migrate();
        store = new ChannelStore(db, 1);
        store.Connect(-1, "Основной", now.ToUnixTimeSeconds());
    }

    private bool Add(int id, string? album = null, int delay = 0) =>
        store.Enqueue(-1, -2, new(id, "пост", null), album, now.ToUnixTimeSeconds(), now.AddSeconds(delay));

    [Fact]
    public void AlbumSurvivesRestartWaitsForQuietPeriodAndRejectsLateParts()
    {
        Assert.True(Add(3, "a"));
        Assert.True(Add(1, "a", 2));
        Assert.False(Add(1, "a", 3));
        var restarted = new ChannelStore(new(options), 1);
        Assert.Null(restarted.Claim(now.AddSeconds(4)));
        var claimed = restarted.Claim(now.AddSeconds(5));
        Assert.NotNull(claimed);
        Assert.Equal(new[] { 1, 3 }, claimed.Value.Post.Parts.Keys);
        Assert.False(Add(2, "a", 6));
        Assert.Null(store.Claim(now.AddSeconds(10)));
    }

    [Fact]
    public async Task OnlyOneWorkerCanClaimAPost()
    {
        Assert.True(Add(5));
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => store.Claim(now))));
        Assert.Single(results, x => x.HasValue);
        Assert.False(Add(5));
    }

    [Fact]
    public void LearningIsBoundedAndIsolatedByOwnerAndSettingsRevision()
    {
        var original = store.Directory().Selected;
        for (var i = 0; i < 10; i++) store.Finish(original, "ok", new("шутка" + i, "фото" + i, "память" + i));
        store.Finish(original, "ok", new("последняя", "ещё фото", ""));
        var remembered = new ChannelStore(new(options), 1).Directory();
        Assert.Equal("память9", remembered.Lore);
        Assert.Equal(6, remembered.Selected.Recent.Count);
        Assert.Equal("фото5", remembered.Selected.Recent.First().Post);
        Assert.Empty(new ChannelStore(new(options), 2).Directory().Selected.Recent);
        store.SetMemory("", forgetRecent: true);
        store.Finish(original, "stale", new("шутка", "фото", "заметка"));
        Assert.Empty(store.Directory().Lore);
        Assert.Empty(store.Directory().Selected.Recent);
    }

    [Fact]
    public void UpgradeKeepsTheOriginalSubscriptionLoreHistoryAndQueuedPost()
    {
        Assert.True(Add(60));
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                   $"Data Source={Path.Combine(options.StoragePath, "images.db")}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                DELETE FROM ImageSchema WHERE Version=12;
                UPDATE ChannelProfiles SET Payload='{"ChannelId":-1,"Title":"Родной","EnabledFrom":123,"Lore":"старый мем","Recent":[{"Post":"кот","Comment":"босс"}],"LastResult":"успех","Revision":7}' WHERE OwnerId=1;
                INSERT INTO ChannelProfiles(OwnerId,Payload) VALUES(2,'{"ChannelId":0,"Lore":"запас","Revision":1}');
                """;
            cmd.ExecuteNonQuery();
        }
        var db = new ImageDatabase(options);
        db.Migrate();
        var second = store.Connect(-3, "Другой", now.ToUnixTimeSeconds()).Selected;
        db.Migrate();
        var state = store.Directory();
        Assert.Equal(2, state.Channels.Count);
        Assert.Equal(-3, state.SelectedId);
        Assert.Equal("старый мем", state.Lore);
        Assert.Empty(second.Recent);
        var job = store.Claim(now);
        Assert.NotNull(job);
        Assert.Equal(-1, job.Value.Profile.ChannelId);
        Assert.Equal("Родной", job.Value.Profile.Title);
        Assert.Equal(123, job.Value.Profile.EnabledFrom);
        Assert.Equal("успех", job.Value.Profile.LastResult);
        Assert.Equal(7, job.Value.Profile.Revision);
        Assert.Equal(new ChannelMemory("кот", "босс"), Assert.Single(job.Value.Profile.Recent));
        var empty = new ChannelStore(db, 2).Directory();
        Assert.Empty(empty.Channels);
        Assert.Equal("запас", empty.Lore);
    }

    [Fact]
    public void PauseAndRemoveOnlyAffectJobsOfThatChannelEvenWhenReconnected()
    {
        var since = now.ToUnixTimeSeconds();
        var original = store.Directory().Selected;
        Assert.True(Add(7, "album"));
        var other = store.Connect(-3, "Второй", since).Selected;
        Assert.True(store.Enqueue(-3, -4, new(7, "текст", null), "album", since, now));
        var paused = store.Configure(original, p => p with { EnabledFrom = null }).Selected;
        Assert.True(store.IsCurrent(other));
        Assert.False(store.IsCurrent(original));
        store.Remove(paused);
        Assert.Equal(-3, store.Directory().SelectedId);
        var fresh = store.Connect(-1, "Вернулся", since).Selected;
        Assert.False(store.IsCurrent(original));
        Assert.True(store.IsCurrent(fresh));
        store.Finish(original, "старый ответ", new("шутка", "описание", "устарело"));
        Assert.Empty(store.Directory().Lore);
        var claimed = store.Claim(now.AddSeconds(5));
        Assert.NotNull(claimed);
        Assert.Equal(-3, claimed.Value.Post.ChannelId);
        Assert.Null(store.Claim(now.AddSeconds(5)));
    }

    [Fact]
    public void PausingClearsPendingPostsAndOldPostsDoNotCatchUp()
    {
        Assert.True(Add(1));
        store.Configure(store.Directory().Selected, p => p with { EnabledFrom = null });
        Assert.False(Add(2));
        store.Configure(store.Directory().Selected, p => p with { EnabledFrom = now.ToUnixTimeSeconds() + 1 });
        Assert.False(Add(3));
        Assert.Null(store.Claim(now.AddMinutes(1)));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(options.StoragePath, true);
    }
}
