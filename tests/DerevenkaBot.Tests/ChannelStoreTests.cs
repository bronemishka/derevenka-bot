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
        store.Configure(p => p with { ChannelId = -1, EnabledFrom = now.ToUnixTimeSeconds() });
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
        var revision = store.Profile().Revision;
        for (var i = 0; i < 10; i++) store.Finish(revision, "ok", new("шутка" + i, "фото" + i, "память" + i));
        store.Finish(revision, "ok", new("последняя", "ещё фото", ""));
        var remembered = new ChannelStore(new(options), 1).Profile();
        Assert.Equal("память9", remembered.Lore);
        Assert.Equal(6, remembered.Recent.Count);
        Assert.Equal("фото5", remembered.Recent.First().Post);
        Assert.Empty(new ChannelStore(new(options), 2).Profile().Recent);
        store.Configure(p => p with { Lore = "", Recent = [] });
        store.Finish(revision, "stale", new("шутка", "фото", "заметка"));
        Assert.Empty(store.Profile().Lore);
        Assert.Empty(store.Profile().Recent);
    }

    [Fact]
    public void PausingClearsPendingPostsAndOldPostsDoNotCatchUp()
    {
        Assert.True(Add(1));
        store.Configure(p => p with { EnabledFrom = null });
        Assert.False(Add(2));
        store.Configure(p => p with { EnabledFrom = now.ToUnixTimeSeconds() + 1 });
        Assert.False(Add(3));
        Assert.Null(store.Claim(now.AddMinutes(1)));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(options.StoragePath, true);
    }
}
