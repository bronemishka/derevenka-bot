using System.Text.Json;
using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;
using DerevenkaBot.Core.Telegram;
using Microsoft.Extensions.Logging.Abstractions;

namespace DerevenkaBot.Tests;

public sealed class ChannelCommentTests : IDisposable
{
    private readonly ImageOptions options = new()
    {
        Enabled = true, OwnerUserId = 1, UseFakeProvider = false,
        StoragePath = Path.Combine(Path.GetTempPath(), "derevenka-tests", Guid.NewGuid().ToString("N"))
    };
    private readonly Gateway telegram = new();
    private readonly Provider provider = new();
    private readonly ChatOptions chat = new();
    private readonly ImageDatabase db;
    private readonly ChannelStore store;
    private readonly ImageUpdateHandler handler;
    private readonly ChannelCommentWorker worker;
    private int sequence;
    private static readonly object Channel = new { id = -10001, type = "channel", title = "Свои <3" };
    private static readonly object Group = new { id = -10002, type = "supergroup", title = "Комментарии" };

    public ChannelCommentTests()
    {
        db = new(options);
        db.Migrate();
        store = new(db, 1);
        var chats = new ChatService(db, options, chat, provider, telegram, NullLogger<ChatService>.Instance);
        handler = new(options, new() { Username = "TestBot" }, db, new(db, options), new LocalAssetStore(options, db), telegram, chats);
        worker = new(db, options, chat, provider, telegram, NullLogger<ChannelCommentWorker>.Instance);
    }

    private Task<bool> Send(object message) => handler.HandleAsync(JsonSerializer.SerializeToElement(
        new { update_id = ++sequence, message }), default);

    private Task<bool> Command(string text, object? reply = null, long user = 1, bool inGroup = false)
    {
        Dictionary<string, object> message = new()
        {
            ["message_id"] = sequence + 1, ["text"] = text, ["from"] = new { id = user, first_name = "Я" },
            ["chat"] = inGroup ? Group : new { id = user, type = "private" }
        };
        if (reply != null) message["reply_to_message"] = reply;
        return Send(message);
    }

    private async Task Click(string data, long user = 1)
    {
        var callback = new { id = "cb", data, from = new { id = user, first_name = "Я" },
            message = new { message_id = 100, chat = new { id = user, type = "private" } } };
        Assert.True(await handler.HandleAsync(JsonSerializer.SerializeToElement(new { update_id = ++sequence, callback_query = callback }), default));
    }

    private async Task Bind()
    {
        var forward = new { message_id = 10, forward_origin = new { type = "channel", chat = Channel, message_id = 3 } };
        Assert.True(await Command("/channel@TestBot on", forward));
        Assert.Equal(-10001, store.Directory().Selected.ChannelId);
        Assert.Contains("Свои &lt;3", telegram.Cards.Last().Text);
    }

    private static Dictionary<string, object> Post(int id, string? text = "Опять перенесли встречу", string? photo = null, string? album = null)
    {
        long date = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Dictionary<string, object> message = new()
        {
            ["message_id"] = id, ["date"] = date, ["chat"] = Group, ["is_automatic_forward"] = true, ["sender_chat"] = Channel,
            ["forward_origin"] = new { type = "channel", date, chat = Channel, message_id = id + 50 }
        };
        if (text != null) message[photo == null ? "text" : "caption"] = text;
        if (photo != null) message["photo"] = new[] { new { file_id = photo, file_unique_id = "abc", width = 32, height = 32 } };
        if (album != null) message["media_group_id"] = album;
        return message;
    }

    [Fact]
    public async Task OnlyPrivateOwnerCanEnableAndOnlyAutomaticForwardsFromSelectedChannelAreUsed()
    {
        Assert.False(await Send(Post(1)));
        Assert.False(await Command("/channel on -10001", user: 2));
        Assert.False(await Command("/channel on -10001", inGroup: true));
        Assert.Null(store.Directory().Selected.EnabledFrom);
        await Bind();
        var other = Post(2);
        other["sender_chat"] = new { id = -333, type = "channel" };
        Assert.False(await Send(other));
        var manual = Post(3);
        manual.Remove("is_automatic_forward");
        manual["from"] = new { id = 42, is_bot = false };
        Assert.False(await Send(manual));
        Assert.False(await handler.HandleAsync(JsonSerializer.SerializeToElement(new { update_id = ++sequence, channel_post = Post(4) }), default));
        Assert.False(await worker.ProcessOneAsync(default));
        Assert.Empty(provider.Calls);
        var raw = JsonSerializer.Serialize(new { update_id = ++sequence, message = Post(5) });
        var sdk = JsonSerializer.Deserialize<global::Telegram.Bot.Types.Update>(raw, global::Telegram.Bot.JsonBotAPI.Options)!;
        Assert.True(await handler.HandleAsync(sdk, default));
        Assert.True(await worker.ProcessOneAsync(default));
        Assert.Equal((-10002L, 5, "Пост хуйня, я уже в куртке."), Assert.Single(telegram.Comments));
        Assert.DoesNotContain("Секрет памяти", telegram.Comments.Single().Text);
        Assert.False(await Send(Post(5)));
        Assert.False(await worker.ProcessOneAsync(default));
        Assert.Single(provider.Calls);
        Assert.Empty(db.Run(s => s.Chats));
    }

    [Fact]
    public async Task CaptionAndPhotosMakeOneCommentOnFirstMessageAndTeachNextPost()
    {
        await Bind();
        Assert.True(await Send(Post(13, null, "пёс", "a")));
        Assert.True(await Send(Post(12, "Наш офис", "кот", "a")));
        Assert.False(await worker.ProcessOneAsync(default));
        Assert.True(await worker.ProcessOneAsync(default, DateTimeOffset.UtcNow.AddSeconds(5)));
        Assert.Equal(12, Assert.Single(telegram.Comments).Id);
        Assert.Equal(new[] { "кот", "пёс" }, telegram.Downloads);
        var messages = Assert.Single(provider.Calls);
        Assert.Contains("Наш офис", messages[0].Content);
        Assert.All(messages.Skip(1), m => Assert.Equal("image/png", m.Image!.ContentType));
        Assert.Equal(3, messages.Count);
        provider.Result = new("Директор снова с хвостом!", "пёс на кресле", "");
        Assert.True(await Send(Post(15, null, "третье фото")));
        Assert.True(await worker.ProcessOneAsync(default));
        Assert.Contains("Секрет памяти", provider.Calls[1][0].Content);
        Assert.Contains("кот на стуле", provider.Calls[1][0].Content);
        Assert.Contains("Пост хуйня", provider.Calls[1][0].Content);
        Assert.Equal(2, telegram.Comments.Count);
        Assert.Empty(db.Run(s => s.Assets));
        Assert.Empty(db.Run(s => s.Uploads));
    }

    [Fact]
    public async Task PreviewWorksBeforeBindingIsPrivateAndLeavesNoMemory()
    {
        Assert.True(await Command("/channel test", Post(80, "Фото", "номер1")));
        Assert.True(await worker.ProcessOneAsync(default));
        Assert.Empty(telegram.Comments);
        Assert.Empty(store.Directory().Selected.Recent);
        Assert.Empty(store.Directory().Lore);
        Assert.Equal("номер1", Assert.Single(telegram.Downloads));
        Assert.All(telegram.Text, t => Assert.Equal(1, t.Chat));
        Assert.Contains("я уже в куртке", telegram.Text.Last().Body);
        Assert.DoesNotContain("Секрет памяти", telegram.Text.Last().Body);
    }

    [Fact]
    public async Task MemoryCanBeInspectedCorrectedAndErasedOnlyByOwner()
    {
        await Bind();
        await Send(Post(21));
        await worker.ProcessOneAsync(default);
        var count = telegram.Cards.Count;
        await Click("ch:memory", 2);
        Assert.Equal(count, telegram.Cards.Count);
        await Click("ch:memory");
        Assert.Contains("Секрет памяти", telegram.Cards.Last().Text);
        await Command("/channel memory Кот <директор>");
        Assert.Contains("Кот &lt;директор&gt;", telegram.Cards.Last().Text);
        Assert.Single(store.Directory().Selected.Recent);
        await Click("ch:confirm");
        var forget = telegram.Cards.Last().Rows[0][0].Action!;
        await Click(forget, 2);
        Assert.Equal("Кот <директор>", store.Directory().Lore);
        await Click(forget);
        Assert.Empty(store.Directory().Lore);
        Assert.NotNull(store.Directory().Selected.EnabledFrom);
    }

    [Fact]
    public async Task PauseDuringGenerationCancelsCommentButKeepsCommonMemoryForNewChannels()
    {
        await Bind();
        await Command("/channel memory старый мем");
        provider.BeforeReply = async () => { await Command("/channel off"); };
        await Send(Post(22));
        Assert.True(await worker.ProcessOneAsync(default));
        Assert.Empty(telegram.Comments);
        Assert.Empty(store.Directory().Selected.Recent);
        Assert.False(await Send(Post(23)));
        await Command("/channel on -333");
        Assert.Equal("старый мем", store.Directory().Lore);
        Assert.False(await Send(Post(24)));
    }

    [Fact]
    public async Task ThreeChannelsUseSharedJokesButEachGetsItsOwnTitleTopicHistoryAndReplyTarget()
    {
        await Bind();
        await Command("/channel about фото животных");
        await Send(Post(72, "Новый директор"));
        Assert.True(await worker.ProcessOneAsync(default));
        await Command("/channel on", new { message_id = 17, forward_origin = new
            { type = "channel", chat = new { type = "channel", id = -333, title = "Техно" } } });
        await Command("/channel about собираем компьютеры");
        var pc = Post(72, "Новое железо");
        pc["sender_chat"] = new { id = -333, type = "channel", title = "Техно" };
        pc["chat"] = new { id = -444, type = "supergroup" };
        Assert.True(await Send(pc));
        await Command("/channel on -555");
        await Command("/channel list");
        var channels = telegram.Cards.Last().Rows.SelectMany(row => row)
            .Where(b => b.Action?.StartsWith("ch:select:") == true).ToArray();
        Assert.Equal(3, channels.Length);
        Assert.Equal(-555, store.Directory().SelectedId);
        provider.Result = new("Вентилятор хороший. У соседей уже сдуло бельё.", "сборка ПК", "Общая шутка");
        provider.BeforeReply = () => Click(channels.First().Action!);
        Assert.True(await worker.ProcessOneAsync(default));
        Assert.Equal(-10001, store.Directory().SelectedId);
        var context = provider.Calls[1][0].Content;
        Assert.Contains("Техно", context);
        Assert.Contains("собираем компьютеры", context);
        Assert.Contains("Секрет памяти", context);
        Assert.DoesNotContain("кот на стуле", context);
        Assert.DoesNotContain("фото животных", context);
        Assert.DoesNotContain("в куртке", context);
        Assert.Equal(-444, telegram.Comments.Last().Chat);
        Assert.Equal(72, telegram.Comments.Last().Id);
        Assert.Single(store.Directory().Find(-333)!.Recent);
        Assert.Empty(store.Directory().Find(-555)!.Recent);

        provider.BeforeReply = null;
        provider.Result = new("Директор вернулся. Опять хочет корм.", "кот вернулся", "");
        Assert.True(await Send(Post(74)));
        Assert.True(await worker.ProcessOneAsync(default));
        var first = provider.Calls.Last()[0].Content;
        Assert.Contains("Общая шутка", first);
        Assert.Contains("фото животных", first);
        Assert.Contains("кот на стуле", first);
        Assert.DoesNotContain("сборка ПК", first);
        Assert.Equal(-10002, telegram.Comments.Last().Chat);
        Assert.Equal(3, telegram.Comments.Count);
    }

    [Fact]
    public async Task NumericBindingLearnsTheRealChannelTitleAndPublishesOneLongerReply()
    {
        await Command("/channel on -10001");
        var comment = "Провода ты уложил так аккуратно, что я уже начал подозревать, что компьютер работает на честном слове. " +
            "Потом заметил тот одинокий шнур, который срезал путь прямо через материнку. Сразу видно местного.";
        provider.Result = new(comment, "фото сборки", "");
        Assert.True(await Send(Post(87, "Собрал ПК")));
        Assert.True(await worker.ProcessOneAsync(default));
        Assert.Equal("Свои <3", store.Directory().Selected.Title);
        Assert.Contains("Свои <3", Assert.Single(provider.Calls)[0].Content);
        Assert.Equal(comment, Assert.Single(telegram.Comments).Text);
        Assert.Contains("2–3 предложений", provider.Instructions);
        Assert.Contains("followup", provider.Instructions);
    }

    [Fact]
    public async Task ScopedButtonsAndForwardedPreviewDoNotUseTheLastOpenedChannel()
    {
        await Bind();
        var pauseOriginal = telegram.Cards.Last().Rows[0][0].Action!;
        await Command("/channel on -333");
        await Command("/channel test", Post(80, "тестируем"));
        Assert.True(await worker.ProcessOneAsync(default));
        Assert.Contains("Свои", provider.Calls.Single()[0].Content);
        Assert.Empty(telegram.Comments);
        Assert.Equal(-333, store.Directory().SelectedId);
        await Click(pauseOriginal);
        Assert.Null(store.Directory().Find(-10001)!.EnabledFrom);
        Assert.NotNull(store.Directory().Find(-333)!.EnabledFrom);
        var remove = telegram.Cards.Last().Rows.SelectMany(row => row).Single(b => b.Action!.StartsWith("ch:remove:"));
        await Click(remove.Action!);
        var confirm = telegram.Cards.Last().Rows[0][0].Action!;
        await Click(confirm, user: 2);
        Assert.Equal(2, store.Directory().Channels.Count);
        await Click(confirm);
        Assert.Equal(-333, Assert.Single(store.Directory().Channels).ChannelId);
        Assert.False(await Send(Post(88)));
    }

    [Fact]
    public async Task LocalResetRetainsSharedMemoryAndOtherChannelHistory()
    {
        await Bind();
        await Send(Post(101));
        await worker.ProcessOneAsync(default);
        await Command("/channel on -333");
        store.Finish(store.Directory().Selected, "ok", new("шутка", "история", ""));
        await Click("ch:memory:-10001");
        var clear = telegram.Cards.Last().Rows.SelectMany(row => row).Single(b => b.Action!.StartsWith("ch:clear:"));
        await Click(clear.Action!);
        await Click(telegram.Cards.Last().Rows[0][0].Action!);
        var state = store.Directory();
        Assert.Empty(state.Find(-10001)!.Recent);
        Assert.Single(state.Find(-333)!.Recent);
        Assert.Equal("Секрет памяти", state.Lore);
        await Click("ch:confirm");
        await Click(telegram.Cards.Last().Rows[0][0].Action!);
        Assert.Empty(store.Directory().Lore);
        Assert.All(store.Directory().Channels, p => Assert.Empty(p.Recent));
    }

    [Fact]
    public async Task RefreshChecksPrivacyAgainWithoutRebindingTheChannel()
    {
        telegram.Access = DiscussionAccess.PrivacyMode;
        await Bind();
        var bound = store.Directory().Selected;
        Assert.Contains("режим приватности", telegram.Cards.Last().Text);
        Assert.DoesNotContain("🟢", telegram.Cards.Last().Text);
        telegram.Access = DiscussionAccess.Ready;
        await Click("ch:menu");
        Assert.Contains("🟢", telegram.Cards.Last().Text);
        Assert.Equal(bound.EnabledFrom, store.Directory().Selected.EnabledFrom);
        Assert.Equal(bound.Revision, store.Directory().Selected.Revision);
        Assert.Empty(provider.Calls);
        Assert.Empty(telegram.Comments);
    }

    [Fact]
    public async Task PrivatePauseAndResumeRespectStaleCardsAndKeepTheLearnedContext()
    {
        await Bind();
        await Send(Post(30));
        await worker.ProcessOneAsync(default);
        var pause = telegram.Cards.Last().Rows[0][0].Action!;
        await Click(pause);
        Assert.Null(store.Directory().Selected.EnabledFrom);
        Assert.False(await Send(Post(31)));
        var resume = telegram.Cards.Last().Rows[0][0].Action!;
        await Click(resume);
        await Click(pause);
        Assert.NotNull(store.Directory().Selected.EnabledFrom);
        Assert.Equal("Секрет памяти", store.Directory().Lore);
        Assert.True(await Send(Post(32)));
    }

    [Fact]
    public async Task UnsupportedMediaAndBrokenImagesAreNeverInventedOrSentToTheModel()
    {
        await Bind();
        var unsupported = Post(60, null);
        unsupported["document"] = new { file_id = "pdf", mime_type = "application/pdf" };
        Assert.False(await Send(unsupported));
        var broken = Post(61, null);
        broken["document"] = new { file_id = "broken", mime_type = "image/png" };
        Assert.True(await Send(broken));
        Assert.True(await worker.ProcessOneAsync(default));
        Assert.Equal("broken", Assert.Single(telegram.Downloads));
        Assert.Empty(provider.Calls);
        Assert.Empty(telegram.Comments);
        Assert.Contains("картинку", store.Directory().Selected.LastResult);
    }

    [Fact]
    public async Task OptOutOnAnyAlbumPartAndDisabledAiPreventAllDownloads()
    {
        await Bind();
        await Send(Post(31, null, "первое", "b"));
        await Send(Post(32, "Серьёзно #БЕЗБОТА", "второе", "b"));
        Assert.True(await worker.ProcessOneAsync(default, DateTimeOffset.UtcNow.AddSeconds(5)));
        chat.Enabled = false;
        Assert.False(await Send(Post(33)));
        chat.Enabled = true;
        options.UseFakeProvider = true;
        Assert.False(await Send(Post(34)));
        Assert.Empty(telegram.Downloads);
        Assert.Empty(provider.Calls);
        Assert.Empty(telegram.Comments);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Нажмите https://example.org")]
    [InlineData("@username")]
    [InlineData("/imagine кот")]
    public async Task SilenceOrUnpublishableResultNeverLeaksNotes(string comment)
    {
        await Bind();
        provider.Result = new(comment, "Заметка", "Секрет");
        await Send(Post(40));
        Assert.True(await worker.ProcessOneAsync(default));
        Assert.Empty(telegram.Comments);
        Assert.Empty(telegram.Text);
        Assert.Empty(store.Directory().Selected.Recent);
    }

    [Fact]
    public async Task FailedTelegramReplyDoesNotRetryOrSendFallbackToGroup()
    {
        await Bind();
        telegram.Reject = true;
        await Send(Post(47));
        Assert.True(await worker.ProcessOneAsync(default));
        Assert.False(await worker.ProcessOneAsync(default));
        Assert.Single(provider.Calls);
        Assert.Empty(telegram.Text);
        Assert.Empty(store.Directory().Selected.Recent);
        Assert.Contains("права", store.Directory().Selected.LastResult);
    }

    public void Dispose()
    {
        worker.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(options.StoragePath, true);
    }

    private sealed class Provider : IChatProvider
    {
        public List<IReadOnlyList<ChatMessage>> Calls { get; } = [];
        public string Instructions { get; private set; } = "";
        public ChannelReaction Result = new("Пост хуйня, я уже в куртке.", "кот на стуле", "Секрет памяти");
        public Func<Task>? BeforeReply;
        public Task<string> ReplyAsync(IReadOnlyList<ChatMessage> messages, CancellationToken ct) => throw new NotSupportedException();
        public async Task<ChannelReaction> CommentAsync(string instructions, IReadOnlyList<ChatMessage> post, CancellationToken ct)
        {
            Instructions = instructions;
            Calls.Add(post);
            if (BeforeReply != null) await BeforeReply();
            return Result;
        }
    }

    private sealed class Gateway : ITelegramGateway
    {
        public List<BotCard> Cards { get; } = [];
        public List<(long Chat, string Body)> Text { get; } = [];
        public List<(long Chat, int Id, string Text)> Comments { get; } = [];
        public List<string> Downloads { get; } = [];
        public bool Reject;
        public DiscussionAccess Access;
        public Task<DiscussionAccess> CheckDiscussionAsync(long channelId, CancellationToken ct) => Task.FromResult(Access);
        public Task ShowCardAsync(long chatId, BotCard card, int? editMessageId, CancellationToken ct)
        { Cards.Add(card); return Task.CompletedTask; }
        public Task SendCommentAsync(long discussionId, int postId, string text, CancellationToken ct)
        {
            if (Reject) throw new InvalidOperationException();
            Comments.Add((discussionId, postId, text));
            return Task.CompletedTask;
        }
        public Task<int> SendTextAsync(long chatId, int messageId, string text, CancellationToken ct)
        { Text.Add((chatId, text)); return Task.FromResult(100); }
        public Task<int> PublishAsync(ImageJob job, StoredAsset asset, Stream stream, CancellationToken ct) => throw new NotSupportedException();
        public async Task<Stream> DownloadAsync(InputFile file, CancellationToken ct)
        {
            Downloads.Add(file.FileId);
            if (file.FileId == "broken") return new MemoryStream([1, 2, 3]);
            return new MemoryStream((await new FakeImageProvider().GenerateAsync(
                new("fake", "test", [], "low", "auto", null, "", Guid.NewGuid()), ct)).Bytes);
        }
        public Task AnswerCallbackAsync(string id, string text, CancellationToken ct) => Task.CompletedTask;
    }
}
