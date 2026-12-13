using System.Net;
using System.Text;
using System.Text.Json;
using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;
using DerevenkaBot.Core.Telegram;
using Microsoft.Extensions.Logging.Abstractions;
using Telegram.Bot;

namespace DerevenkaBot.Tests;

public sealed class TelegramAccessProfilesTests : IDisposable
{
    private readonly ImageOptions options = new() { OwnerUserId = 777,
        StoragePath = Path.Combine(Path.GetTempPath(), "derevenka-tests", Guid.NewGuid().ToString("N")) };
    private readonly ImageDatabase db;
    private readonly ImageAccessService access;
    private static readonly Actor Owner = new(777, 777, true);

    public TelegramAccessProfilesTests()
    {
        db = new(options); db.Migrate(); access = new(db, options);
    }

    [Fact]
    public async Task BackfillResolvesActiveUsersRetainsLegacyNamesAndChecksKnownSharedGroups()
    {
        options.AllowedUsers = [10, 20, 30, 40];
        access.Manage(Owner, "/revoke", "20", "revoke");
        access.Manage(Owner, "/allow", "50", "allow");
        access.Manage(Owner, "/allow", "chat -123", "group");
        db.Run(s =>
        {
            s.AccessRequests.Add(new() { Applicant = new(30, 30, true), DisplayName = "Из заявки", Username = "oldfriend" });
            s.AccessRequests.Add(new() { Applicant = new(20, 20, true), DisplayName = "Отозванный" });
            s.ChatRequests.Add(new() { Id = "past", Actor = new(-900, 50, false), Status = JobStatus.Completed });
            return true;
        });
        var privateLookups = new List<long>();
        var groupLookups = new List<(long, long)>();
        using var http = new HttpClient(new Stub((method, data) =>
        {
            var id = data.GetProperty("chat_id").GetInt64();
            if (method == "getChat")
            {
                privateLookups.Add(id);
                return Task.FromResult(id == 10 ? PrivateChat(id, "Анна", "Север", "north") : Missing());
            }
            Assert.Equal("getChatMember", method);
            groupLookups.Add((id, data.GetProperty("user_id").GetInt64()));
            return Task.FromResult(Ok(new { status = "member", user = new { id = 50, is_bot = false, first_name = "Из группы" } }));
        }));
        using var worker = Sync(http);
        var result = await worker.RefreshAsync(default);
        Assert.Equal(new ProfileSyncResult(4, 3, 2, 2, null), result);
        Assert.Equal(new long[] { 10, 30, 40, 50 }, privateLookups);
        Assert.Equal((-900L, 50L), Assert.Single(groupLookups));
        var known = new AccessProfileStore(db).ReadKnown();
        Assert.DoesNotContain(20, known.Keys); Assert.DoesNotContain(40, known.Keys);
        Assert.Equal("Анна Север", known[10].DisplayName);
        Assert.Equal("oldfriend", known[30].Username); Assert.Null(known[50].Username);
        using var reopened = Sync(http);
        Assert.Equal(0, (await reopened.RefreshAsync(default)).Fetched);
        Assert.Equal(4, privateLookups.Count);
        Assert.Equal(3, db.Run(s => s.AccessGrants.Count));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SlowLookupCannotOverwriteNewSenderDataOrRepopulateARevokedProfile(bool revoke)
    {
        options.AllowedUsers = [9];
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Stub((_, _) => { started.SetResult(); return response.Task; }));
        using var worker = Sync(http);
        var sync = worker.RefreshAsync(default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        if (revoke) access.Manage(Owner, "/revoke", "9", "revoke");
        else new AccessProfileStore(db).Remember(new(9, "Новое имя", null), true);
        response.SetResult(PrivateChat(9, "Старое", null, "removed"));
        Assert.Equal(0, (await sync).Fetched);
        var known = new AccessProfileStore(db).ReadKnown();
        if (revoke) Assert.Empty(known);
        else Assert.Equal(new TelegramUserProfile(9, "Новое имя", null), known[9]);
    }

    [Fact]
    public async Task TelegramFloodWaitStopsTheBatchWithoutChangingPermissions()
    {
        options.AllowedUsers = [1, 2];
        var calls = 0;
        using var http = new HttpClient(new Stub((method, _) =>
        {
            Assert.Equal("getChat", method); calls++;
            return Task.FromResult(Json(HttpStatusCode.TooManyRequests, new { ok = false, error_code = 429,
                description = "Too Many Requests", parameters = new { retry_after = 17 } }));
        }));
        using var worker = Sync(http);
        Assert.Equal(new ProfileSyncResult(2, 0, 0, 0, TimeSpan.FromSeconds(17)), await worker.RefreshAsync(default));
        Assert.Equal(1, calls);
        Assert.Empty(db.Run(s => s.AccessGrants)); Assert.True(access.IsAllowed(new(1, 1, true)));
    }

    private TelegramAccessProfiles Sync(HttpClient http) => new(new TelegramBotClient(
        new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), db, options, NullLogger<TelegramAccessProfiles>.Instance);
    private static HttpResponseMessage PrivateChat(long id, string first, string? last, string? username) =>
        Ok(new { id, type = "private", first_name = first, last_name = last, username, accent_color_id = 1,
            max_reaction_count = 1, accepted_gift_types = new { unlimited_gifts = false, limited_gifts = false,
                unique_gifts = false, premium_subscription = false, gifts_from_channels = false } });
    private static HttpResponseMessage Missing() => Json(HttpStatusCode.BadRequest, new { ok = false, error_code = 400, description = "Bad Request: chat not found" });
    private static HttpResponseMessage Ok(object result) => Json(HttpStatusCode.OK, new { ok = true, result });
    private static HttpResponseMessage Json(HttpStatusCode status, object payload) => new(status)
        { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
    private sealed class Stub(Func<string, JsonElement, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            return await send(request.RequestUri!.Segments.Last(), body.RootElement);
        }
    }
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(options.StoragePath, true);
    }
}
