using System.Text;
using System.Text.Json;
using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;
using DerevenkaBot.Core.Telegram;
using Microsoft.Extensions.Logging.Abstractions;

namespace DerevenkaBot.Tests;

public sealed class SantaTelegramTests : IDisposable
{
    private readonly ImageOptions options = new() { Enabled = true, OwnerUserId = 1,
        StoragePath = Path.Combine(Path.GetTempPath(), "derevenka-tests", Guid.NewGuid().ToString("N")) };
    private readonly Gateway telegram = new();
    private readonly ImageDatabase db;
    private readonly ImageUpdateHandler handler;
    private readonly SantaStore store;
    private int sequence;

    public SantaTelegramTests()
    {
        db = new(options);
        db.Migrate();
        store = new(db);
        var chat = new ChatService(db, options, new(), new FakeChatProvider(), telegram, NullLogger<ChatService>.Instance);
        handler = new(options, new() { Username = "TestBot" }, db, new(db, options), new LocalAssetStore(options, db), telegram, chat);
    }

    private async Task Send(long user, string text, long? group = null, int? reply = null)
    {
        var id = ++sequence;
        var from = new { id = user, first_name = $"Игрок {user}", username = $"player{user}" };
        var chat = new { id = group ?? user, type = group == null ? "private" : "supergroup" };
        var message = new Dictionary<string, object> { ["message_id"] = id, ["text"] = text, ["from"] = from, ["chat"] = chat };
        if (reply != null) message["reply_to_message"] = new { message_id = reply.Value };
        Assert.True(await handler.HandleAsync(JsonSerializer.SerializeToElement(new { update_id = id, message }), default));
    }

    private async Task Click(long user, string data, long? group = null, int message = 80)
    {
        var id = ++sequence;
        var from = new { id = user, first_name = $"Игрок {user}", username = $"player{user}" };
        var chat = new { id = group ?? user, type = group == null ? "private" : "supergroup" };
        var callback = new { id = id.ToString(), from, message = new { chat, message_id = message }, data };
        Assert.True(await handler.HandleAsync(JsonSerializer.SerializeToElement(new { update_id = id, callback_query = callback }), default));
    }
    private string Button(string prefix) => Assert.Single(telegram.Cards.Last().Card.Rows.SelectMany(row => row),
        b => b.Action?.StartsWith("ss:" + prefix, StringComparison.Ordinal) == true).Action!;
    private async Task<string> Create()
    {
        await Send(1, "/santa@TestBot");
        await Click(1, Button("create"));
        await Send(1, "Друзья <3", reply: telegram.LastPrompt);
        Assert.Contains("Друзья &lt;3", telegram.Cards.Last().Card.Text);
        return Assert.Single(store.Active(1)).Code;
    }

    [Fact]
    public async Task PrivatePartyFromInviteThroughDrawAndAnonymousAnswer()
    {
        var code = await Create();
        await Click(1, Button("settings"));
        await Click(1, Button("budget"));
        await Send(1, "до 1500 ₽");
        await Click(1, Button("open"));
        await Click(1, Button("invite"));
        Assert.Contains($"https://t.me/TestBot?start=santa_{code}", telegram.Cards.Last().Card.Text);
        await Send(2, "/start santa_" + code);
        Assert.Contains("1500", telegram.Cards.Last().Card.Text);
        Assert.Empty(store.Active(2));
        await Click(2, Button("join"));
        await Click(2, Button("wishes"));
        await Click(2, Button("wish:"));
        await Send(2, "Хочу <сюрприз>", reply: telegram.LastPrompt);
        await Send(3, "/santa");
        await Click(3, Button("code"));
        await Send(3, code.ToLowerInvariant());
        await Click(3, Button("join"));
        await Click(1, "ss:open:" + code);
        await Click(1, Button("check"));
        var confirm = Button("draw:");
        await Click(2, confirm);
        Assert.Equal(SantaStage.Open, store.Find(code)!.Stage);
        await Click(1, confirm);
        var saved = store.Find(code)!;
        Assert.Equal(SantaStage.Drawn, saved.Stage);
        using var worker = new SantaMailWorker(db, telegram, NullLogger<SantaMailWorker>.Instance);
        telegram.Cards.Clear();
        while (await worker.ProcessOneAsync(default)) { }
        Assert.Equal(new long[] { 1, 2, 3 }, telegram.Cards.Select(c => c.User).Order());
        Assert.All(telegram.Cards, c => Assert.DoesNotContain("@player", c.Card.Text));
        foreach (var member in saved.Players)
        {
            await Click(member.Id, "ss:recipient:" + code);
            var result = telegram.Cards.Last();
            Assert.Equal(member.Id, result.User);
            Assert.Contains("@player" + member.RecipientId, result.Card.Text);
            Assert.Equal(member.RecipientId == 2, result.Card.Text.Contains("&lt;сюрприз&gt;"));
            Assert.Equal(member.Id == 1, result.Card.Rows.SelectMany(row => row).Any(b => b.Action == "ss:ideas:" + code));
        }
        await Click(3, Button("togift"));
        Assert.False(await handler.HandleAsync(JsonSerializer.SerializeToElement(new { update_id = ++sequence,
            message = new { message_id = 900, text = "Посторонний текст", from = new { id = 3 }, chat = new { id = 3, type = "private" } } }), default));
        Assert.False(await worker.ProcessOneAsync(default));
        await Send(3, "Какой цвет?", reply: telegram.LastPrompt);
        Assert.True(await worker.ProcessOneAsync(default));
        var note = telegram.Cards.Last();
        Assert.Equal(saved.Player(3)!.RecipientId, note.User);
        Assert.Contains("Какой цвет?", note.Card.Text); Assert.DoesNotContain("player3", note.Card.Text);
        await Click(note.User, Button("tosanta"));
        await Send(note.User, "Красный", reply: telegram.LastPrompt);
        Assert.True(await worker.ProcessOneAsync(default));
        Assert.Equal(3, telegram.Cards.Last().User);
        Assert.Contains("Красный", telegram.Cards.Last().Card.Text);
        Assert.Empty(db.Run(s => s.AccessGrants)); Assert.Empty(db.Run(s => s.ChatRequests)); Assert.Empty(db.Run(s => s.Jobs));
        await Click(2, "ss:suggest:" + code);
        Assert.Empty(db.Run(s => s.ChatRequests));
        await Click(1, "ss:ideas:" + code);
        await Click(1, Button("suggest"));
        var chat = Assert.Single(db.Run(s => s.ChatRequests));
        Assert.Contains("1500", chat.Prompt); Assert.DoesNotContain("@player", chat.Prompt);
    }

    [Fact]
    public async Task GuestCannotCreateAndGroupNeverReceivesGameDetails()
    {
        options.AllowedUsers = [2];
        await Click(2, "ss:start");
        Assert.DoesNotContain(telegram.Cards.Last().Card.Rows.SelectMany(row => row), b => b.Action == "ss:create");
        await Click(2, "ss:create"); Assert.Equal(0, telegram.LastPrompt);
        var code = await Create();
        await Send(1, "/santa " + code, group: -100);
        var groupCard = telegram.Cards.Last().Card;
        Assert.DoesNotContain(code, groupCard.Text); Assert.DoesNotContain("Друзья", groupCard.Text);
        Assert.Equal("https://t.me/TestBot?start=santa", groupCard.Rows.Single().Single().Url);
        var count = telegram.Cards.Count;
        await Click(1, "ss:open:" + code, group: -100);
        Assert.Equal(count, telegram.Cards.Count);
        await Click(5, "ss:open:" + code);
        Assert.DoesNotContain("Друзья", telegram.Cards.Last().Card.Text);
        await Send(5, "/chat вопрос");
        Assert.Contains(Texts.Denied, telegram.Plain);
    }

    [Fact]
    public async Task GuestCanCancelPromptAndOrganizerCanLeaveWithoutLosingControl()
    {
        var code = await Create();
        await Click(1, Button("leave"));
        await Click(1, Button("out"));
        Assert.Null(store.Find(code)!.Player(1)); Assert.NotEmpty(Button("invite"));
        await Click(1, Button("join"));
        Assert.NotNull(store.Find(code)!.Player(1));
        await Click(2, "ss:code");
        await Click(2, "ai:ui:cancel", message: telegram.LastPrompt);
        Assert.Null(new ImageConversationService(db).FindActive(new(2, 2, true)));
        await Click(2, "ss:code");
        await Send(2, "/cancel");
        Assert.Null(new ImageConversationService(db).FindActive(new(2, 2, true)));
        Assert.Empty(db.Run(s => s.Jobs));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(options.StoragePath, true);
    }

    private sealed class Gateway : ITelegramGateway
    {
        public int LastPrompt { get; private set; }
        public List<(long User, BotCard Card)> Cards { get; } = [];
        public List<string> Plain { get; } = [];
        public Task ShowCardAsync(long chatId, BotCard card, int? editMessageId, CancellationToken ct)
        {
            foreach (var button in card.Rows.SelectMany(row => row))
                if (button.Action != null) Assert.InRange(Encoding.UTF8.GetByteCount(button.Action), 1, 64);
            Cards.Add((chatId, card));
            return Task.CompletedTask;
        }
        public Task<int> RequestReplyAsync(Actor actor, int messageId, string text, CancellationToken ct) =>
            Task.FromResult(LastPrompt = Math.Max(LastPrompt + 1, 1000));
        public Task<int> SendTextAsync(long chatId, int messageId, string text, CancellationToken ct)
        { Plain.Add(text); return Task.FromResult(91); }
        public Task<int> PublishAsync(ImageJob job, StoredAsset asset, Stream stream, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> DownloadAsync(InputFile file, CancellationToken ct) => throw new NotSupportedException();
        public Task AnswerCallbackAsync(string id, string text, CancellationToken ct) => Task.CompletedTask;
    }
}
