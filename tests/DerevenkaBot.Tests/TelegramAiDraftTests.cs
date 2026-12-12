using System.Net;
using System.Text.Json;
using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Telegram;
using Telegram.Bot;

namespace DerevenkaBot.Tests;

public sealed class TelegramAiDraftTests
{
    [Fact]
    public async Task WebSourcesAreClickableInRichMessagesAndInTheSendMessageFallback()
    {
        const string text = "🌐 Факт [docs.example](<https://docs.example/page?x=1&y=2>)";
        const string link = "<a href=\"https://docs.example/page?x=1&amp;y=2\">docs.example</a>";
        var calls = 0;
        using var http = new HttpClient(new Stub(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            if (++calls == 1)
            {
                Assert.Contains(link, body.RootElement.GetProperty("rich_message").GetProperty("html").GetString());
                return new(HttpStatusCode.NotFound) { Content = new StringContent("""{"ok":false,"error_code":404,"description":"unsupported"}""") };
            }
            Assert.Contains(link, body.RootElement.GetProperty("text").GetString());
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"result":{"message_id":88,"date":0,"chat":{"id":1,"type":"private"}}}""") };
        }));
        Assert.Equal(88, await Gateway(http).SendChatAnswerAsync(new(1, 1, true), 10, text, default));
        Assert.Equal(2, calls);
    }
    [Fact]
    public async Task ChatDraftAndFinalReplyRenderMarkdownAndEscapeRawHtml()
    {
        const string markdown = "## Ответ\n\nТекст **жирный** и *курсив* <b>&\nПродолжение\n\n- `код`\n- [ссылка](https://example.com)\n\n```cs\nList<int> items = [];\n```\n\n| A | B |\n| --- | --- |\n| 1 | 2 |";
        var calls = 0;
        using var http = new HttpClient(new Stub(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var root = body.RootElement;
            var html = root.GetProperty("rich_message").GetProperty("html").GetString();
            Assert.Contains("<h2>Ответ</h2>", html);
            Assert.Contains("<strong>жирный</strong> и <em>курсив</em> &lt;b&gt;&amp;<br>Продолжение", html);
            Assert.Contains("<ul>", html);
            Assert.Contains("<li><code>код</code></li>", html);
            Assert.Contains("<a href=\"https://example.com\">ссылка</a>", html);
            Assert.Contains("<pre><code class=\"language-cs\">List&lt;int&gt;", html);
            Assert.Contains("<table>", html);
            Assert.Contains("<td>2</td>", html);
            calls++;
            if (calls == 1)
            {
                Assert.EndsWith("/sendRichMessageDraft", request.RequestUri!.AbsolutePath);
                return Success();
            }
            Assert.EndsWith("/sendRichMessage", request.RequestUri!.AbsolutePath);
            Assert.Equal(42, root.GetProperty("reply_parameters").GetProperty("message_id").GetInt32());
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":99,\"date\":0,\"chat\":{\"id\":1,\"type\":\"private\"}}}") };
        }));
        var gateway = Gateway(http);
        await gateway.ShowChatProgressAsync(new(1, 1, true), Guid.NewGuid(), default, markdown);
        Assert.Equal(99, await gateway.SendChatAnswerAsync(new(1, 1, true), 42, markdown, default));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task GroupReplyTriesRichFormattingAndFallsBackToEscapedText()
    {
        const string markdown = "**Ответ** <b> ![картинка](https://example.com/image.png) [ссылка](tg://user?id=42)";
        var calls = 0;
        using var http = new HttpClient(new Stub(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            if (++calls == 1)
            {
                Assert.EndsWith("/sendRichMessage", request.RequestUri!.AbsolutePath);
                var html = body.RootElement.GetProperty("rich_message").GetProperty("html").GetString();
                Assert.Equal("<p><strong>Ответ</strong> &lt;b&gt; картинка ссылка</p>", html);
                return new(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"ok\":false,\"error_code\":404,\"description\":\"Not Found\"}")
                };
            }

            Assert.EndsWith("/sendMessage", request.RequestUri!.AbsolutePath);
            Assert.Contains("&lt;b&gt;", body.RootElement.GetProperty("text").GetString());
            Assert.Equal(42, body.RootElement.GetProperty("reply_parameters").GetProperty("message_id").GetInt32());
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":99,\"date\":0,\"chat\":{\"id\":-100,\"type\":\"group\"}}}") };
        }));

        Assert.Equal(99, await Gateway(http, false).SendChatAnswerAsync(new(-100, 1, false), 42, markdown, default));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task IncompleteMarkdownKeepsStreamingWithTheSameDraftId()
    {
        var ids = new List<long>();
        var previews = new List<string>();
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith("/sendRichMessageDraft", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            ids.Add(body.RootElement.GetProperty("draft_id").GetInt64());
            previews.Add(body.RootElement.GetProperty("rich_message").GetProperty("html").GetString()!);
            return Success();
        }));
        var gateway = Gateway(http);
        var actor = new Actor(1, 1, true);
        var draftId = Guid.NewGuid();
        await gateway.ShowChatProgressAsync(actor, draftId, default, "**от");
        await gateway.ShowChatProgressAsync(actor, draftId, default, "**ответ**\n\n```cs\nvar item = ");
        Assert.Equal(ids[0], ids[1]);
        Assert.Contains("**от", previews[0]);
        Assert.Contains("<strong>ответ</strong>", previews[1]);
        Assert.Contains("</code></pre>", previews[1]);
    }

    [Fact]
    public async Task PrivateChatUsesThinkingWithStableDraftId()
    {
        var ids = new List<long>();
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith("/sendRichMessageDraft", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            ids.Add(body.RootElement.GetProperty("draft_id").GetInt64());
            var html = body.RootElement.GetProperty("rich_message").GetProperty("html").GetString();
            Assert.Contains("<tg-thinking>", html); Assert.Contains("Думаю над ответом", html);
            return Success();
        }));
        var gateway = Gateway(http);
        await gateway.ShowChatProgressAsync(new(1, 1, true), Guid.Empty, default);
        await gateway.ShowChatProgressAsync(new(1, 1, true), Guid.Empty, default);
        Assert.Equal(new long[] { 1, 1 }, ids);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task GroupChatOrDisabledDraftUsesTyping(bool isPrivate, bool enabled)
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith("/sendChatAction", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("typing", body.RootElement.GetProperty("action").GetString());
            return Success();
        }));
        await Gateway(http, enabled).ShowChatProgressAsync(new(isPrivate ? 1 : -100, 1, isPrivate), Guid.NewGuid(), default);
    }

    [Fact]
    public async Task ChatDraftUnsupportedEndpointFallsBackAndRateLimitIsRespected()
    {
        var drafts = 0; var actions = 0;
        using var http = new HttpClient(new Stub(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/sendRichMessageDraft"))
            {
                drafts++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) {
                    Content = new StringContent("{\"ok\":false,\"error_code\":404,\"description\":\"Not Found\"}") });
            }
            actions++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) {
                Content = new StringContent("{\"ok\":false,\"error_code\":429,\"description\":\"Too Many Requests\",\"parameters\":{\"retry_after\":60}}") });
        }));
        var gateway = Gateway(http);
        await gateway.ShowChatProgressAsync(new(1, 1, true), Guid.NewGuid(), default);
        await gateway.ShowChatProgressAsync(new(1, 1, true), Guid.NewGuid(), default);
        Assert.Equal(1, drafts); Assert.Equal(1, actions);
    }

    [Fact]
    public async Task PrivateGenerationUsesNativeThinkingWithStableNonzeroDraftId()
    {
        var ids = new List<long>();
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.EndsWith("/sendRichMessageDraft", request.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var root = json.RootElement;
            ids.Add(root.GetProperty("draft_id").GetInt64());
            Assert.Contains("<tg-thinking>", root.GetProperty("rich_message").GetProperty("html").GetString());
            Assert.False(root.TryGetProperty("can_stop", out var stop) && stop.GetBoolean());
            return Success();
        }));
        var gateway = Gateway(http);
        var job = new ImageJob { Id = Guid.Empty, Actor = new(1, 1, true) };
        await gateway.ShowGenerationProgressAsync(job, default);
        await gateway.ShowGenerationProgressAsync(job, default);
        Assert.Equal(new long[] { 1, 1 }, ids);
    }
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task GroupOrDisabledDraftsUsePhotoChatAction(bool isPrivate, bool enabled)
    {
        using var http = new HttpClient(new Stub(request =>
        {
            Assert.EndsWith("/sendChatAction", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Success());
        }));
        await Gateway(http, enabled).ShowGenerationProgressAsync(new() { Actor = new(isPrivate ? 1 : -100, 1, isPrivate) }, default);
    }
    [Fact]
    public async Task UnsupportedDraftEndpointFallsBackWithoutRepeatedUnsupportedRequests()
    {
        var drafts = 0; var actions = 0;
        using var http = new HttpClient(new Stub(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/sendRichMessageDraft"))
            {
                drafts++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) {
                    Content = new StringContent("{\"ok\":false,\"error_code\":404,\"description\":\"Not Found\"}") });
            }
            Assert.EndsWith("/sendChatAction", request.RequestUri.AbsolutePath);
            actions++; return Task.FromResult(Success());
        }));
        var gateway = Gateway(http);
        var job = new ImageJob { Actor = new(1, 1, true) };
        await gateway.ShowGenerationProgressAsync(job, default);
        await gateway.ShowGenerationProgressAsync(job, default);
        Assert.Equal(1, drafts); Assert.Equal(2, actions);
    }
    [Fact]
    public async Task TelegramRetryAfterIsRespectedWithoutAffectingProviderWork()
    {
        var calls = 0;
        using var http = new HttpClient(new Stub(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) {
                Content = new StringContent("{\"ok\":false,\"error_code\":429,\"description\":\"Too Many Requests\",\"parameters\":{\"retry_after\":60}}") });
        }));
        var gateway = Gateway(http);
        var job = new ImageJob { Actor = new(1, 1, true) };
        await gateway.ShowGenerationProgressAsync(job, default);
        await gateway.ShowGenerationProgressAsync(job, default);
        Assert.Equal(1, calls);
    }
    private static TelegramGateway Gateway(HttpClient http, bool enabled = true) => new(
        new TelegramBotClient(new TelegramBotClientOptions("123:fake") { RetryCount = 0 }, http), new ImageOptions(),
        new TelegramOptions { UseAiDrafts = enabled });
    private static HttpResponseMessage Success() => new(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":true}") };
    private sealed class Stub(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
