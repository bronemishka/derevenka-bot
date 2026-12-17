using System.Net;
using System.Text.Json;
using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;

namespace DerevenkaBot.Tests;

public sealed class OpenAiChatProviderTests
{
    [Fact]
    public async Task CommentAndPrivateMemoryShareOneStructuredRequestWithImagesAndNoWebTools()
    {
        var calls = 0;
        using var http = new HttpClient(new Stub(async request =>
        {
            calls++;
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var body = json.RootElement;
            Assert.Empty(body.GetProperty("tools").EnumerateArray());
            Assert.False(body.GetProperty("store").GetBoolean());
            Assert.Equal("комментатор", body.GetProperty("instructions").GetString());
            var format = body.GetProperty("text").GetProperty("format");
            Assert.Equal("json_schema", format.GetProperty("type").GetString());
            Assert.True(format.GetProperty("strict").GetBoolean());
            Assert.Contains(format.GetProperty("schema").GetProperty("required").EnumerateArray(),
                key => key.GetString() == "followup");
            Assert.False(format.GetProperty("schema").GetProperty("additionalProperties").GetBoolean());
            var input = body.GetProperty("input");
            Assert.Equal("пост", input[0].GetProperty("content").GetString());
            Assert.Equal("input_image", input[1].GetProperty("content")[1].GetProperty("type").GetString());
            return Response("""{"output":[{"type":"message","content":[{"type":"output_text","text":"{\"comment\":\" У меня кот занял кресло. \",\"followup\":\" Не мешайте директору работать. \",\"memory\":\"мем\",\"summary\":\"деталь\"}"}]}]}""");
        })) { BaseAddress = new("https://api.openai.com/v1/") };
        var provider = new OpenAiChatProvider(http, new(), new());
        var reaction = await provider.CommentAsync("комментатор",
            [new("user", "пост"), new("user", "кадр") { Image = new([1], "image/png") }], default);
        Assert.Equal(new ChannelReaction("У меня кот занял кресло. Не мешайте директору работать.", "деталь", "мем"), reaction);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("Только начало.", "")]
    [InlineData("", "Только конец.")]
    [InlineData("Повтор.", "Повтор.")]
    public async Task SilentOrIncompleteCommentsStayPrivate(string comment, string followup)
    {
        var text = JsonSerializer.Serialize(new { comment, followup, summary = "пост", memory = "мем" });
        var result = JsonSerializer.Serialize(new { output = new[] { new { type = "message",
            content = new[] { new { type = "output_text", text } } } } });
        using var http = new HttpClient(new Stub(_ => Task.FromResult(Response(result))))
            { BaseAddress = new("https://api.openai.com/v1/") };
        var response = await new OpenAiChatProvider(http, new(), new()).CommentAsync("тест", [new("user", "пост")], default);
        Assert.Empty(response.Comment);
    }

    [Theory]
    [InlineData("""{"type":"output_text","text":"не JSON"}""")]
    [InlineData("""{"type":"output_text","text":"{\"comment\":\"пост\"}"}""")]
    [InlineData("""{"type":"refusal","refusal":"не отвечу"}""")]
    public async Task InvalidChannelOutputIsNeverUsedAsTheComment(string part)
    {
        using var http = new HttpClient(new Stub(_ => Task.FromResult(Response(
            """{"output":[{"type":"message","content":[""" + part + "]}]}")))) { BaseAddress = new("https://api.openai.com/v1/") };
        await Assert.ThrowsAsync<ProviderException>(() =>
            new OpenAiChatProvider(http, new(), new()).CommentAsync("тест", [new("user", "текст")], default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrawingPreparationUsesTheSelectedAnswerAndUserInstructionWithoutWebTools(bool revision)
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var root = json.RootElement;
            Assert.Empty(root.GetProperty("tools").EnumerateArray());
            Assert.Contains(revision ? "правке" : "иллюстрации", root.GetProperty("instructions").GetString());
            var messages = root.GetProperty("input").EnumerateArray().ToArray();
            Assert.Contains(messages, x => x.GetProperty("role").GetString() == "assistant" && x.GetProperty("content").GetString() == "Про маяк");
            Assert.Contains(messages, x => x.GetProperty("role").GetString() == "user" && x.GetProperty("content").GetString() == "Зимний пейзаж");
            return Response("""{"output":[{"type":"message","content":[{"type":"output_text","text":"Белый маяк зимой"}]}]}""");
        })) { BaseAddress = new("https://api.openai.com/v1/") };
        Assert.Equal("Белый маяк зимой", await new OpenAiChatProvider(http, new(), new())
            .PrepareDrawingAsync("Зимний пейзаж", new("id", "Про маяк", revision), default));
    }
    [Fact]
    public async Task SendsScreenshotAndQuestionTogetherAsResponsesContent()
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var content = json.RootElement.GetProperty("input")[0].GetProperty("content");
            Assert.Equal("input_text", content[0].GetProperty("type").GetString());
            Assert.Equal("Что на экране?", content[0].GetProperty("text").GetString());
            Assert.Equal("input_image", content[1].GetProperty("type").GetString());
            Assert.Equal("data:image/png;base64,AQID", content[1].GetProperty("image_url").GetString());
            Assert.Equal("high", content[1].GetProperty("detail").GetString());
            return Response("""{"output":[{"type":"message","content":[{"type":"output_text","text":"ответ"}]}]}""");
        })) { BaseAddress = new("https://api.openai.com/v1/") };
        Assert.Equal("ответ", await new OpenAiChatProvider(http, new(), new()).ReplyAsync(
            [new("user", "Что на экране?") { Image = new([1, 2, 3], "image/png") }], default));
    }

    [Fact]
    public async Task RefusalIsNeverPresentedAsADrawingDescription()
    {
        using var http = new HttpClient(new Stub(_ => Task.FromResult(Response(
            """{"output":[{"type":"message","content":[{"type":"refusal","refusal":"Не удалось подготовить описание."}]}]}"""))))
            { BaseAddress = new("https://api.openai.com/v1/") };
        var provider = new OpenAiChatProvider(http, new(), new());
        var failure = await Assert.ThrowsAsync<ProviderException>(() => provider.PrepareDrawingAsync("тема", new("id", "ответ", false), default));
        Assert.Equal("drawing_refused", failure.Code);
    }
    [Fact]
    public async Task StreamsTextBeforeHttpBodyCompletes()
    {
        var head = "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"Привет\"}\n\n";
        var tail = "data: {\"type\":\"response.output_text.delta\",\"delta\":\", мир!\"}\n\ndata: {\"type\":\"response.completed\"}\n\n";
        using var stream = new GatedStream(head, tail);
        using var http = new HttpClient(new Stub(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(stream) }))) { BaseAddress = new("https://api.openai.com/v1/") };
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new OpenAiChatProvider(http, new(), new());
        var task = provider.ReplyStreamingAsync([new("user", "вопрос")], text => received.TrySetResult(text), default);
        Assert.Equal("Привет", await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(task.IsCompleted);
        stream.Release.SetResult();
        Assert.Equal("Привет, мир!", await task);
    }

    [Theory]
    [InlineData("data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n")]
    [InlineData("data: {\"type\":\"response.failed\"}\n\n")]
    [InlineData("data: {\"type\":\"response.incomplete\"}\n\n")]
    [InlineData("data: {\"type\":\"error\"}\n\n")]
    [InlineData("data: invalid\n\n")]
    public async Task InterruptedOrFailedStreamIsNotTreatedAsCompletedAnswer(string data)
    {
        var calls = 0;
        using var http = new HttpClient(new Stub(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(data, System.Text.Encoding.UTF8, "text/event-stream") });
        })) { BaseAddress = new("https://api.openai.com/v1/") };
        await Assert.ThrowsAsync<ProviderException>(() => new OpenAiChatProvider(http, new(), new()).ReplyAsync([new("user", "вопрос")], default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SendsResponsesRequestWithHistoryAndReadsTextAfterReasoning()
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.openai.com/v1/responses", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("fake-key", request.Headers.Authorization.Parameter);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var root = body.RootElement;
            Assert.Equal("test-text-model", root.GetProperty("model").GetString());
            Assert.False(root.GetProperty("store").GetBoolean());
            Assert.True(root.GetProperty("stream").GetBoolean());
            Assert.Equal("web_search", Assert.Single(root.GetProperty("tools").EnumerateArray()).GetProperty("type").GetString());
            Assert.False(root.TryGetProperty("tool_choice", out _)); // Responses chooses tools automatically.
            Assert.Equal(4096, root.GetProperty("max_output_tokens").GetInt32());
            var input = root.GetProperty("input").EnumerateArray().ToArray();
            Assert.Equal(new[] { "user", "assistant", "user" }, input.Select(x => x.GetProperty("role").GetString()));
            Assert.Equal("мой вопрос", input.Last().GetProperty("content").GetString());
            return Response("""
                {"output":[{"type":"reasoning","summary":[]},{"type":"message","role":"assistant","content":[
                  {"type":"output_text","text":"Первая часть"},{"type":"output_text","text":"Вторая часть"}]}]}
                """);
        })) { BaseAddress = new("https://api.openai.com/v1/") };
        var provider = new OpenAiChatProvider(http, new() { ApiKey = "fake-key" }, new() { Model = "test-text-model" });
        var answer = await provider.ReplyAsync([new("user", "привет"), new("assistant", "здравствуй"), new("user", "мой вопрос")], default);
        Assert.Equal("Первая часть\n\nВторая часть", answer);
    }

    [Fact]
    public async Task DisabledWebSearchOffersNoToolsAndExplainsTheLimitationToTheModel()
    {
        using var http = new HttpClient(new Stub(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Empty(body.RootElement.GetProperty("tools").EnumerateArray());
            Assert.Contains("Веб-поиск отключён", body.RootElement.GetProperty("instructions").GetString());
            return Response("""{"output":[{"type":"message","content":[{"type":"output_text","text":"Ответ."}]}]}""");
        })) { BaseAddress = new("https://api.openai.com/v1/") };
        var provider = new OpenAiChatProvider(http, new(), new() { WebSearchEnabled = false });
        Assert.Equal("Ответ.", await provider.ReplyAsync([new("user", "вопрос")], default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchReturnsInlineCitationsAtTheRightTextAcrossJsonAndSse(bool streaming)
    {
        const string marker = "\uE200cite\uE202turn0search0\uE201";
        const string prefix = "🌍 Первый факт ";
        var start = prefix.EnumerateRunes().Count();
        var end = start + marker.Length;
        var notes = new[]
        {
            new { type = "url_citation", start_index = start, end_index = end, url = "https://first.example/item", title = "Первый" },
            new { type = "url_citation", start_index = start, end_index = end, url = "https://first.example/item", title = "Дубль" },
            new { type = "url_citation", start_index = start, end_index = end, url = "https://second.example/a(b)?x=1&y=2", title = "Второй" },
            new { type = "url_citation", start_index = 0, end_index = 3, url = "javascript:alert(1)", title = "Чужая разметка" }
        };
        var output = new object[] {
            new { type = "message", phase = "commentary", content = new[] { new { type = "output_text", text = "Сейчас посмотрю." } } },
            new { type = "web_search_call", status = "completed" },
            new { type = "message", content = new[] { new { type = "output_text", text = prefix + marker + ". Второй факт.", annotations = notes } } }
        };
        var payload = JsonSerializer.Serialize(new { output });
        var sse = "data: {\"type\":\"response.web_search_call.searching\"}\n\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Черновик без ссылок\"}\n\n" +
            "data: " + JsonSerializer.Serialize(new { type = "response.completed", response = new { output } }) + "\n\n";
        using var http = new HttpClient(new Stub(_ => Task.FromResult(streaming
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, System.Text.Encoding.UTF8, "text/event-stream") }
            : Response(payload)))) { BaseAddress = new("https://api.openai.com/v1/") };
        var snapshots = new List<string>();
        var answer = await new OpenAiChatProvider(http, new(), new()).ReplyStreamingAsync([new("user", "проверь")], snapshots.Add, default);
        Assert.Equal(prefix + "[first.example](<https://first.example/item>) [second.example](<https://second.example/a(b)?x=1&y=2>). Второй факт.", answer);
        if (streaming) Assert.Equal(new[] { "🔎 Ищу в интернете…", answer }, snapshots);
        else Assert.Equal(answer, Assert.Single(snapshots));
    }

    [Fact]
    public async Task StreamOnlyAnnotationsPreserveClaimTextAndMissingOffsetsKeepSourcesOnTheirOwnPart()
    {
        const string data = """
            data: {"type":"response.output_text.delta","output_index":1,"content_index":0,"delta":"🌙 Факт. Ещё текст."}

            data: {"type":"response.output_text.annotation.added","output_index":1,"content_index":0,"annotation":{"type":"url_citation","start_index":2,"end_index":6,"url":"https://one.example/"}}

            data: {"type":"response.content_part.done","output_index":1,"content_index":0,"part":{"type":"output_text","text":"🌙 Факт. Ещё текст."}}

            data: {"type":"response.content_part.done","output_index":1,"content_index":1,"part":{"type":"output_text","text":"Продолжение.","annotations":[{"type":"url_citation","url":"https://two.example/"}]}}

            data: {"type":"response.completed"}

            """;
        using var http = new HttpClient(new Stub(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(data, System.Text.Encoding.UTF8, "text/event-stream") }))) { BaseAddress = new("https://api.openai.com/v1/") };
        var answer = await new OpenAiChatProvider(http, new(), new()).ReplyAsync([new("user", "проверь")], default);
        Assert.Equal("🌙 Факт [one.example](<https://one.example/>). Ещё текст.\n\nПродолжение. [two.example](<https://two.example/>)", answer);
    }

    [Fact]
    public async Task UnsupportedSearchReportsTheCauseWithoutSecondModelCall()
    {
        var calls = 0;
        using var http = new HttpClient(new Stub(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(
                """{"error":{"message":"Unsupported tool web_search for this model","param":"tools"}}""") });
        })) { BaseAddress = new("https://api.openai.com/v1/") };
        var error = await Assert.ThrowsAsync<ProviderException>(() => new OpenAiChatProvider(http, new(), new()).ReplyAsync([new("user", "вопрос")], default));
        Assert.Equal("chat_web_search_unavailable", error.Code);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task HttpErrorsNeverTriggerAutomaticPaidRetries(int status)
    {
        var calls = 0;
        using var http = new HttpClient(new Stub(_ =>
        {
            calls++; return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
        })) { BaseAddress = new("https://api.openai.com/v1/") };
        await Assert.ThrowsAsync<ProviderException>(() => new OpenAiChatProvider(http, new(), new()).ReplyAsync([new("user", "вопрос")], default));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("{\"output\":[]}")]
    [InlineData("{\"error\":{\"message\":\"failed\"},\"output\":[]}")]
    public async Task EmptyOrFailedResponsesProduceControlledError(string response)
    {
        using var http = new HttpClient(new Stub(_ => Task.FromResult(Response(response)))) { BaseAddress = new("https://api.openai.com/v1/") };
        await Assert.ThrowsAsync<ProviderException>(() => new OpenAiChatProvider(http, new(), new()).ReplyAsync([new("user", "вопрос")], default));
    }

    [Fact]
    public async Task RefusalIsReturnedAsReadableAnswer()
    {
        using var http = new HttpClient(new Stub(_ => Task.FromResult(Response("""
            {"output":[{"type":"message","content":[{"type":"refusal","refusal":"Не могу помочь с этим запросом."}]}]}
            """)))) { BaseAddress = new("https://api.openai.com/v1/") };
        Assert.Equal("Не могу помочь с этим запросом.",
            await new OpenAiChatProvider(http, new(), new()).ReplyAsync([new("user", "вопрос")], default));
    }

    private static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK)
        { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
    private sealed class Stub(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
    private sealed class GatedStream(string head, string tail) : Stream
    {
        private readonly MemoryStream first = new(System.Text.Encoding.UTF8.GetBytes(head));
        private readonly MemoryStream second = new(System.Text.Encoding.UTF8.GetBytes(tail));
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (first.Position < first.Length) return await first.ReadAsync(buffer, cancellationToken);
            await Release.Task.WaitAsync(cancellationToken);
            return await second.ReadAsync(buffer, cancellationToken);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        { if (disposing) { first.Dispose(); second.Dispose(); } base.Dispose(disposing); }
    }
}
