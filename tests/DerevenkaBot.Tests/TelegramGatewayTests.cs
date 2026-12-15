using System.Net;
using System.Text.Json;
using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Telegram;
using Telegram.Bot;

namespace DerevenkaBot.Tests;

public sealed class TelegramGatewayTests
{
    [Theory]
    [InlineData("member", false, true, DiscussionAccess.PrivacyMode)]
    [InlineData("administrator", false, true, DiscussionAccess.Ready)]
    [InlineData("member", true, true, DiscussionAccess.Ready)]
    [InlineData("member", true, false, DiscussionAccess.CannotSend)]
    [InlineData("left", false, false, DiscussionAccess.NotMember)]
    public async Task DiscussionCheckUsesLinkedGroupAndBotPrivacy(string status, bool allMessages, bool send, DiscussionAccess expected)
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            var user = new { id = 123, is_bot = true, first_name = "Test", can_read_all_group_messages = allMessages };
            static HttpResponseMessage Result(object result) => new(HttpStatusCode.OK)
                { Content = new StringContent(JsonSerializer.Serialize(new { ok = true, result })) };
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/getMe")) return Result(user);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var body = json.RootElement;
            var id = body.GetProperty("chat_id").GetInt64();
            if (path.EndsWith("/getChat"))
            {
                if (id == -1) return Result(new { id, type = "channel", linked_chat_id = -2 });
                Assert.Equal(-2, id);
                return Result(new { id, type = "supergroup", permissions = new { can_send_messages = send } });
            }
            Assert.EndsWith("/getChatMember", path);
            Assert.Equal(-2, id);
            Assert.Equal(123, body.GetProperty("user_id").GetInt64());
            return Result(new { status, user });
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        Assert.Equal(expected, await gateway.CheckDiscussionAsync(-1, default));
    }

    [Fact]
    public async Task InaccessibleChannelDoesNotBreakOwnerMenu()
    {
        using var http = new HttpClient(new Stub(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            { Content = new StringContent("""{"ok":false,"error_code":400,"description":"Bad Request: chat not found"}""") })));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        Assert.Equal(DiscussionAccess.Unknown, await gateway.CheckDiscussionAsync(-1, default));
    }

    [Fact]
    public async Task CommentsUseStrictPlainRepliesInTheDiscussionWithoutChatButtons()
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith("/sendMessage", request.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var body = json.RootElement;
            Assert.Equal(-987, body.GetProperty("chat_id").GetInt64());
            Assert.Equal("шутка <3", body.GetProperty("text").GetString());
            Assert.False(body.TryGetProperty("parse_mode", out _));
            Assert.False(body.TryGetProperty("reply_markup", out _));
            var reply = body.GetProperty("reply_parameters");
            Assert.Equal(70, reply.GetProperty("message_id").GetInt32());
            Assert.False(reply.TryGetProperty("allow_sending_without_reply", out var allow) && allow.GetBoolean());
            return Success();
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        await gateway.SendCommentAsync(-987, 70, "шутка <3", default);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(21)]
    public async Task GameCardUsesInlineActionsAndNoReplyToSomeoneElsesMessage(int? editId)
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith(editId == null ? "/sendMessage" : "/editMessageText", request.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var message = json.RootElement;
            Assert.False(message.TryGetProperty("reply_parameters", out _));
            Assert.Equal(42, message.GetProperty("chat_id").GetInt64());
            if (editId != null) Assert.Equal(editId, message.GetProperty("message_id").GetInt32());
            var rows = message.GetProperty("reply_markup").GetProperty("inline_keyboard");
            Assert.Equal("ss:menu", rows[0][0].GetProperty("callback_data").GetString());
            Assert.Equal("https://t.me/TestBot?start=santa", rows[1][0].GetProperty("url").GetString());
            Assert.Equal("012345", rows[1][1].GetProperty("copy_text").GetProperty("text").GetString());
            return Success();
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        var card = new BotCard("Игра").Row(new BotButton("Игры", "ss:menu"))
            .Row(new BotButton("Войти", Url: "https://t.me/TestBot?start=santa"), new BotButton("Код", Copy: "012345"));
        await gateway.ShowCardAsync(42, card, editId, default);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatAnswerOffersDrawingAndPreviewOffersEditAndConfirmation(bool fallback)
    {
        var sent = new List<JsonElement>();
        using var http = new HttpClient(new Stub(async request =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            sent.Add(json.RootElement.Clone());
            if (fallback && request.RequestUri!.AbsolutePath.EndsWith("/sendRichMessage"))
                return new(HttpStatusCode.BadRequest) { Content = new StringContent("""{"ok":false,"error_code":400,"description":"unsupported"}""") };
            return Success();
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        var actor = new Actor(1, 1, true);
        await gateway.SendChatAnswerAsync(actor, 10, "Выбранный ответ", default, true);
        Assert.All(sent, body => Assert.Contains("ai:ui:draw", body.GetProperty("reply_markup").GetRawText()));
        await gateway.SendDrawingDraftAsync(actor, 17, "Маяк & море", default);
        Assert.Contains("Маяк &amp; море", sent.Last().GetProperty("text").GetString());
        Assert.Equal(17, sent.Last().GetProperty("reply_parameters").GetProperty("message_id").GetInt32());
        foreach (var callback in new[] { "ai:ui:render", "ai:ui:revise" })
            Assert.Contains(callback, sent.Last().GetProperty("reply_markup").GetRawText());
    }
    [Fact]
    public async Task SdkSendsMessageWithReply()
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith("/sendMessage", request.RequestUri!.AbsolutePath);
            var bodyText = await request.Content!.ReadAsStringAsync();
            using var body = JsonDocument.Parse(bodyText);
            Assert.Equal("Html", body.RootElement.GetProperty("parse_mode").GetString());
            Assert.Equal(42, body.RootElement.GetProperty("reply_parameters").GetProperty("message_id").GetInt32());
            Assert.False(body.RootElement.TryGetProperty("reply_markup", out _));
            return Success();
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        Assert.Equal(17, await gateway.SendTextAsync(1, 42, "Привет", default));
    }
    [Theory]
    [InlineData(1536, 864, 3, false)]
    [InlineData(1440, 2560, 11 * 1024 * 1024, true)]
    public async Task ResultShowsOriginalDimensionsAndOffersActionsForItsMediaType(int width, int height, long size, bool document)
    {
        var node = Guid.NewGuid();
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith(document ? "/sendDocument" : "/sendPhoto", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadAsStringAsync();
            Assert.Contains($"{width} × {height}", body);
            if (document) Assert.Contains("Лес &amp; свет", body);
            else Assert.DoesNotContain("Смягчённый вариант", body);
            Assert.Contains("ai:ui:new", body);
            Assert.Contains("ai:c:" + node.ToString("N"), body);
            Assert.Contains("ai:q:" + node.ToString("N"), body);
            if (document) Assert.DoesNotContain("ai:o:", body);
            else Assert.Contains("ai:o:" + node.ToString("N"), body);
            Assert.Contains("primary", body);
            return Success();
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        await gateway.PublishAsync(new() { GenerationId = node, Actor = new(1, 1, true), AlternativePrompt = document ? "Лес & свет" : null },
            new(Guid.NewGuid(), "image/png", size, "hash", width, height, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1)),
            new MemoryStream([1, 2, 3]), default);
    }
    [Fact]
    public async Task RichHomePanelUsesStructuredFormattingAndOwnerButtonsOnlyInPrivate()
    {
        var sent = new List<JsonElement>();
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith("/sendRichMessage", request.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            sent.Add(json.RootElement.Clone()); return Success();
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        await gateway.SendPanelAsync(new(1, 1, true), 10, Texts.Help, BotPanel.Home, true, default);
        await gateway.SendPanelAsync(new(-100, 1, false), 10, Texts.Help, BotPanel.Home, true, default);
        Assert.Contains("<details>", sent[0].GetProperty("rich_message").GetProperty("html").GetString());
        foreach (var panel in sent)
        {
            Assert.False(panel.GetProperty("reply_markup").TryGetProperty("force_reply", out _));
            var choices = panel.GetProperty("reply_markup").GetProperty("inline_keyboard")[0];
            Assert.Equal("💬 Чат", choices[0].GetProperty("text").GetString());
            Assert.Equal("ai:ui:chat", choices[0].GetProperty("callback_data").GetString());
            Assert.Equal("🎨 Картинки", choices[1].GetProperty("text").GetString());
            Assert.Equal("ai:ui:images", choices[1].GetProperty("callback_data").GetString());
            Assert.Contains("ss:start", panel.GetProperty("reply_markup").GetRawText());
        }
        Assert.Contains("ai:ui:access", sent[0].GetProperty("reply_markup").GetRawText());
        Assert.DoesNotContain("ai:ui:access", sent[1].GetProperty("reply_markup").GetRawText());
    }
    [Theory]
    [InlineData(false, "auto", "ИИ подберёт размер")]
    [InlineData(false, "1024x1536", "1024 × 1536")]
    [InlineData(true, "auto", "тестовый режим")]
    public async Task ImagesPanelShowsCurrentSizingModeAndOffersCreationEditingAndReturn(bool fake, string size, string hint)
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith("/sendRichMessage", request.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var html = json.RootElement.GetProperty("rich_message").GetProperty("html").GetString();
            Assert.Contains(hint, WebUtility.HtmlDecode(html));
            var rows = json.RootElement.GetProperty("reply_markup").GetProperty("inline_keyboard");
            Assert.Equal("ai:ui:new", rows[0][0].GetProperty("callback_data").GetString());
            Assert.Equal(1, rows[0].GetArrayLength());
            Assert.Equal("ai:ui:help", rows[1][0].GetProperty("callback_data").GetString());
            return Success();
        }));
        var images = new ImageOptions { UseFakeProvider = fake, DefaultSize = size };
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), images);
        await gateway.SendPanelAsync(new(1, 1, true), 10, Texts.ImagesMenu(images), BotPanel.Images, false, default);
    }
    [Fact]
    public async Task IdentityPanelCopiesTheInitiatorsUserId()
    {
        var sent = new List<JsonElement>();
        using var http = new HttpClient(new Stub(async request =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            sent.Add(json.RootElement.Clone()); return Success();
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        var actor = new Actor(-100, 77, false);
        await gateway.SendPanelAsync(actor, 10, Texts.Identity(actor), BotPanel.Identity, false, default);
        Assert.Equal("77", sent[0].GetProperty("reply_markup").GetProperty("inline_keyboard")[0][0].GetProperty("copy_text").GetProperty("text").GetString());
    }
    [Fact]
    public async Task CallbackToastHasNoMarkupAndFitsTelegramLimitWithoutBrokenEmoji()
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var toast = json.RootElement.GetProperty("text").GetString()!;
            Assert.InRange(toast.Length, 1, 200); Assert.DoesNotContain("<b>", toast);
            Assert.DoesNotContain('\uFFFD', toast);
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":true}") };
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        await gateway.AnswerCallbackAsync("id", "<b>" + string.Concat(Enumerable.Repeat("🎨", 200)) + "</b>", default);
    }
    private static HttpResponseMessage Success() => new(HttpStatusCode.OK) { Content = new StringContent("""
        {"ok":true,"result":{"message_id":17,"date":1700000000,"chat":{"id":1,"type":"private"}}}
        """) };
    [Fact]
    public async Task RemovingAnAlreadyDeletedProgressMessageIsIdempotent()
    {
        using var http = new HttpClient(new Stub(request =>
        {
            Assert.EndsWith("/deleteMessage", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) {
                Content = new StringContent("{\"ok\":false,\"error_code\":400,\"description\":\"Bad Request: message to delete not found\"}") });
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        await gateway.DeleteStatusAsync(1, 17, default);
    }
    [Fact]
    public async Task AccessReviewUsesOwnerPrivateChatAndSafeDecisionButtons()
    {
        var request = new AccessRequest { Applicant = new(2, 2, true), DisplayName = "Друг <script>", Username = "friend" };
        using var http = new HttpClient(new Stub(async message =>
        {
            Assert.EndsWith("/sendMessage", message.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await message.Content!.ReadAsStringAsync());
            Assert.Equal(777, json.RootElement.GetProperty("chat_id").GetInt64());
            Assert.Contains("&lt;script&gt;", json.RootElement.GetProperty("text").GetString());
            var buttons = json.RootElement.GetProperty("reply_markup").GetProperty("inline_keyboard")[0];
            Assert.Equal("ai:ar:y:" + request.Id.ToString("N"), buttons[0].GetProperty("callback_data").GetString());
            Assert.Equal("ai:ar:n:" + request.Id.ToString("N"), buttons[1].GetProperty("callback_data").GetString());
            Assert.Equal("success", buttons[0].GetProperty("style").GetString());
            return Success();
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        await gateway.SendAccessReviewAsync(777, request, default);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedPanelProvidesRequestButtonOrGroupDeepLink(bool isPrivate)
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var button = json.RootElement.GetProperty("reply_markup").GetProperty("inline_keyboard")[0][0];
            Assert.Equal(isPrivate ? "ai:ui:request" : "https://t.me/TestBot?start=access",
                button.GetProperty(isPrivate ? "callback_data" : "url").GetString());
            return Success();
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http),
            new(), new() { Username = "TestBot" });
        await gateway.SendPanelAsync(new(isPrivate ? 2 : -100, 2, isPrivate), 10, Texts.Denied, BotPanel.Locked, false, default);
    }
    [Fact]
    public async Task PrivatePromptOpensReplyComposerWithCancelButton()
    {
        var actor = new Actor(77, 77, true);
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith("/sendMessage", request.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var markup = json.RootElement.GetProperty("reply_markup");
            Assert.True(markup.GetProperty("force_reply").GetBoolean());
            Assert.Equal(10, json.RootElement.GetProperty("reply_parameters").GetProperty("message_id").GetInt32());
            Assert.Equal("ai:ui:cancel", markup.GetProperty("inline_keyboard")[0][0].GetProperty("callback_data").GetString());
            return Success();
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        await gateway.RequestReplyAsync(actor, 10, Texts.Prompt("new", actor), default);
    }
    [Fact]
    public async Task GroupPromptOpensReplyComposerForTheInitiator()
    {
        var actor = new Actor(-100, 77, false);
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith("/sendMessage", request.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var message = json.RootElement;
            var markup = message.GetProperty("reply_markup");
            Assert.True(markup.GetProperty("force_reply").GetBoolean());
            Assert.True(markup.GetProperty("selective").GetBoolean());
            Assert.Equal(10, message.GetProperty("reply_parameters").GetProperty("message_id").GetInt32());
            Assert.Contains("tg://user?id=77", message.GetProperty("text").GetString());
            Assert.Contains("/cancel", message.GetProperty("text").GetString());
            return Success();
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        await gateway.RequestReplyAsync(actor, 10, Texts.Prompt("new", actor), default);
    }
    [Fact]
    public async Task PrivateRichNavigationEditsExistingPanelInsteadOfSendingNewMessage()
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith("/editMessageText", request.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(17, json.RootElement.GetProperty("message_id").GetInt32());
            Assert.False(json.RootElement.TryGetProperty("text", out _));
            Assert.Contains("<h2>", json.RootElement.GetProperty("rich_message").GetProperty("html").GetString());
            return Success();
        }));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        await gateway.UpdatePanelAsync(new(1, 1, true), 17, Texts.Help, BotPanel.Home, false, default);
    }
    [Fact]
    public async Task UnchangedPanelRefreshIsASuccessfulNoOp()
    {
        using var http = new HttpClient(new Stub(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) {
            Content = new StringContent("{\"ok\":false,\"error_code\":400,\"description\":\"Bad Request: message is not modified\"}") })));
        var gateway = new TelegramGateway(new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new());
        await gateway.UpdatePanelAsync(new(1, 1, true), 17, Texts.Help, BotPanel.Home, false, default);
    }
    private sealed class Stub(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
