using System.Text.Json;
using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;
using DerevenkaBot.Core.Telegram;
using Microsoft.Extensions.Logging.Abstractions;

namespace DerevenkaBot.Tests;

public sealed class ImageModuleTests : IDisposable
{
    private readonly ImageOptions options = new() { Enabled = true, AllowedUsers = [1, 2], SafetySalt = "test-salt-for-development",
        StoragePath = Path.Combine(Path.GetTempPath(), "derevenka-tests", Guid.NewGuid().ToString("N")) };
    private readonly ImageDatabase db;
    private readonly ImageJobService jobs;
    private readonly LocalAssetStore assets;
    private readonly FakeImageProvider provider = new();
    private readonly FakeTelegram telegram = new();
    private static readonly Actor Alice = new(-100, 1, false);
    private static readonly Actor Bob = new(-100, 2, false);
    public ImageModuleTests()
    {
        db = new(options); db.Migrate(); jobs = new(db, options); assets = new(options, db);
    }
    private ImageJobWorker Worker(IImageGenerationProvider? p = null) => new(db, options, p ?? provider, assets, telegram, NullLogger<ImageJobWorker>.Instance);
    private Task<EnqueueResult> Enqueue(string key, Actor? actor = null, bool startNew = true, int? reply = null) =>
        jobs.EnqueueAsync(new(key, actor ?? Alice, 10, "нарисуй деревню", startNew, ReplyMessageId: reply), default);
    private async Task Complete()
    { var w = Worker(); Assert.True(await w.ProcessOneAsync(default)); Assert.True(await w.ProcessOneAsync(default)); }

    [Fact]
    public async Task DuplicateUpdateCreatesOneJobAndOneProviderCall()
    {
        await Enqueue("same"); await Enqueue("same");
        await Complete();
        Assert.Equal(1, provider.Calls); Assert.Single(db.Run(s => s.Jobs)); Assert.Single(telegram.Published);
    }
    [Fact]
    public async Task SessionsAreIsolatedByChatAndUser()
    {
        await Enqueue("alice"); await Enqueue("bob", Bob); await Enqueue("private", new(1, 1, true));
        Assert.Equal(3, db.Run(s => s.Active.Select(x => x.SessionId).Distinct().Count()));
        jobs.Reset(Bob, "reset");
        Assert.Equal(2, db.Run(s => s.Active.Count(x => x.SessionId != null)));
    }
    [Fact]
    public async Task ReplyBranchesFromExactOldNodeWithoutChangingAuthorSession()
    {
        await Enqueue("first"); await Complete(); var firstMessage = telegram.Published[0];
        var firstNode = db.Run(s => s.Generations.Single().Id);
        await Enqueue("second", startNew: false); await Complete();
        var authorSession = db.Run(s => s.Active.Single().SessionId);
        await Enqueue("bob-branch", Bob, false, firstMessage);
        var branch = db.Run(s => s.Generations.Last());
        Assert.Equal(firstNode, branch.SourceGenerationId);
        Assert.Equal(db.Run(s => s.Generations.First().ResultAssetId), Assert.Single(branch.InputAssets));
        Assert.NotEqual(authorSession, branch.SessionId);
        Assert.Equal(authorSession, db.Run(s => s.Active.Single(x => x.Id == "-100:1").SessionId));
    }
    [Fact]
    public async Task ResetDuringProviderCallDoesNotActivateOldResult()
    {
        var blocked = new BlockingProvider(provider);
        await Enqueue("old");
        var oldSession = db.Run(s => s.Active.Single().SessionId);
        var processing = Worker(blocked).ProcessOneAsync(default);
        await blocked.Started.Task;
        jobs.Reset(Alice, "reset"); await Enqueue("new");
        var current = db.Run(s => s.Active.Single().SessionId);
        blocked.Continue.SetResult(); await processing;
        Assert.NotEqual(oldSession, current);
        Assert.Equal(current, db.Run(s => s.Active.Single().SessionId));
        Assert.Null(db.Run(s => s.Sessions.Single(x => x.Id == current).Head));
    }
    [Fact]
    public async Task ParallelRequestsCannotBypassDailyQuotaOrBudget()
    {
        options.LimitsEnabled = true;
        options.DailyJobsPerUser = 2; options.UserDailyBudgetUsd = .5m;
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() => Enqueue("quota-" + i))));
        Assert.Equal(2, results.Count(x => x.Accepted));
        Assert.Equal(.5m, db.Run(s => s.Usage.Sum(x => x.ReservedUsd)));
    }
    [Fact]
    public async Task DisabledLimitsAcceptRequestsBeyondEveryQuotaBudgetAndQueueCap()
    {
        Assert.False(options.LimitsEnabled);
        options.DailyJobsPerUser = options.GlobalDailyJobs = options.GlobalMonthlyJobs = options.MaxPendingJobs = 1;
        options.UserDailyBudgetUsd = options.BotDailyBudgetUsd = options.BotMonthlyBudgetUsd = .01m;
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() => Enqueue("unlimited-" + i))));
        Assert.All(results, result => Assert.True(result.Accepted));
        Assert.Equal(12, db.Run(s => s.Jobs.Count));
        Assert.Equal(12, db.Run(s => s.Usage.Count));
        var usage = jobs.Usage(Alice);
        Assert.Contains("отключены", usage);
        Assert.DoesNotContain("/1 заявок", usage);
        Assert.DoesNotContain("Дневной бюджет", usage);
    }
    [Fact]
    public async Task RestartRestoresQueueAndFiles()
    {
        options.DefaultSize = "1536x1024";
        await Enqueue("persistent");
        options.DefaultSize = "auto";
        var restored = new ImageDatabase(options); restored.Migrate();
        Assert.Single(restored.Run(s => s.Jobs));
        Assert.Equal("1536x1024", restored.Run(s => s.Generations.Single().Size));
        await Complete();
        var assetId = restored.Run(s => s.Generations.Single().ResultAssetId!.Value);
        await using var stream = await new LocalAssetStore(options, restored).OpenReadAsync(assetId, default);
        Assert.True(stream.Length > 0);
    }
    [Fact]
    public async Task ExpiredGeneratingLeaseDoesNotMakeSecondPaidCall()
    {
        await Enqueue("unknown");
        db.Run(s => { s.Jobs[0].Status = JobStatus.Generating; s.Jobs[0].LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(-1); return true; });
        Assert.False(await Worker().ProcessOneAsync(default));
        Assert.Equal(0, provider.Calls);
        Assert.Equal(JobStatus.Unknown, db.Run(s => s.Jobs.Single().Status));
        Assert.False(db.Run(s => s.Usage.Single().Released));
    }
    [Fact]
    public async Task FailedTelegramDeliveryRetriesOnlyPublication()
    {
        await Enqueue("delivery");
        var worker = Worker(); await worker.ProcessOneAsync(default);
        telegram.FailPublish = true; await worker.ProcessOneAsync(default);
        db.Run(s => { s.Jobs[0].NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1); return true; });
        telegram.FailPublish = false; await worker.ProcessOneAsync(default);
        Assert.Equal(1, provider.Calls); Assert.Equal(JobStatus.Completed, db.Run(s => s.Jobs.Single().Status));
    }
    [Fact]
    public async Task ConcurrentWorkersRespectUserAndGlobalLimits()
    {
        await Enqueue("alice-1"); await Enqueue("alice-2"); await Enqueue("bob", Bob);
        var blocked = new BlockingProvider(provider);
        var processing = Worker(blocked).ProcessOneAsync(default);
        await blocked.Started.Task;
        options.MaxConcurrentJobs = 1;
        Assert.False(await Worker().ProcessOneAsync(default));
        options.MaxConcurrentJobs = 2;
        Assert.True(await Worker().ProcessOneAsync(default));
        Assert.Equal(JobStatus.Queued, db.Run(s => s.Jobs.Single(x => x.IdempotencyKey == "alice-2").Status));
        Assert.Equal(JobStatus.Ready, db.Run(s => s.Jobs.Single(x => x.IdempotencyKey == "bob").Status));
        blocked.Continue.SetResult(); await processing;
    }
    [Fact]
    public void RepeatedMigrationPreservesUnrelatedTables()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(options.StoragePath, "images.db")}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE ExistingModule(Id INTEGER PRIMARY KEY, Value TEXT); INSERT INTO ExistingModule VALUES(1,'keep');";
        command.ExecuteNonQuery();
        db.Migrate(); db.Migrate();
        command.CommandText = "SELECT Value FROM ExistingModule WHERE Id=1";
        Assert.Equal("keep", command.ExecuteScalar());
    }
    [Fact]
    public async Task GroupChatterAndOtherBotsCommandAreIgnored()
    {
        var handler = Handler();
        Assert.False(await handler.HandleAsync(Update("привет"), default));
        Assert.False(await handler.HandleAsync(Update("/imagine@OtherBot кот"), default));
        Assert.True(await handler.HandleAsync(Update("/imagine@TestBot кот"), default));
        Assert.Single(db.Run(s => s.Jobs));
    }
    [Fact]
    public async Task StartCommandShowsHelpWithoutCreatingGeneration()
    {
        Assert.True(await Handler().HandleAsync(Update("/start", isPrivate: true), default));
        Assert.Equal(Texts.Help, Assert.Single(telegram.SentTexts));
        Assert.Empty(db.Run(s => s.Jobs));
    }
    [Theory]
    [InlineData("/ai_allow 2", false)]
    [InlineData("/ai_allow user 2", false)]
    [InlineData("/ai_allow@TestBot user 2", true)]
    public async Task AllowCommandGrantsFriendWithoutCreatingGeneration(string command, bool isPrivate)
    {
        options.OwnerUserId = 1;
        Assert.True(await Handler().HandleAsync(Update(command, isPrivate: isPrivate), default));
        var grant = Assert.Single(db.Run(s => s.AccessGrants));
        Assert.Equal("user", grant.Kind); Assert.Equal(2, grant.TargetId); Assert.True(grant.Allowed);
        Assert.Contains("Доступ выдан", Assert.Single(telegram.SentTexts));
        Assert.Empty(db.Run(s => s.Jobs));
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AllowReplyUsesVisibleOriginalAuthorAndRejectsHiddenForward(bool forwarded, bool hidden)
    {
        options.OwnerUserId = 1;
        var reply = new Dictionary<string, object>
        {
            ["message_id"] = 5, ["from"] = new { id = forwarded ? 1 : 2, is_bot = false, first_name = forwarded ? "Переслал" : "Друг" }, ["text"] = "Привет"
        };
        if (forwarded)
            reply["forward_origin"] = hidden ? new { type = "hidden_user", sender_user_name = "Друг" } :
                (object)new { type = "user", sender_user = new { id = 2, is_bot = false, first_name = "Друг", username = "original" } };
        var update = JsonSerializer.SerializeToElement(new { update_id = 500, message = new {
            message_id = 10, chat = new { id = -100, type = "supergroup" }, from = new { id = 1 },
            text = "/ai_allow", reply_to_message = reply } });
        Assert.True(await Handler().HandleAsync(update, default));
        if (hidden)
        {
            Assert.Empty(db.Run(s => s.AccessGrants));
            Assert.Equal(Texts.ReplyUserUnavailable, Assert.Single(telegram.SentTexts));
        }
        else
        {
            var grant = Assert.Single(db.Run(s => s.AccessGrants));
            Assert.Equal(2, grant.TargetId); Assert.True(grant.Allowed);
            var profile = new AccessProfileStore(db).ReadKnown()[2];
            Assert.Equal("Друг", profile.DisplayName);
            Assert.Equal(forwarded ? "original" : null, profile.Username);
        }
        Assert.Empty(db.Run(s => s.Jobs));
    }
    [Fact]
    public async Task AllowCommandDoesNotPermitNonOwnerToGrantAccess()
    {
        options.OwnerUserId = 777;
        await Handler().HandleAsync(Update("/ai_allow 2"), default);
        Assert.Empty(db.Run(s => s.AccessGrants));
        Assert.Equal(Texts.OwnerRequired, Assert.Single(telegram.SentTexts));
    }
    [Fact]
    public async Task PhotoWithOrdinaryCaptionWaitsForImagineAndIsConsumedOnce()
    {
        telegram.DownloadBytes = (await provider.GenerateAsync(new("fake", "", [], "medium", "1024x1024", null, "", Guid.NewGuid()), default)).Bytes;
        var handler = Handler();
        var photo = JsonSerializer.SerializeToElement(new { update_id = 101, message = new { message_id = 11,
            chat = new { id = 1, type = "private" }, from = new { id = 1 }, caption = "измени фон",
            photo = new[] { new { file_id = "file" } } } });
        await handler.HandleAsync(photo, default); await handler.HandleAsync(photo, default);
        Assert.Empty(db.Run(s => s.Jobs)); Assert.Empty(db.Run(s => s.Prompts)); Assert.Empty(telegram.Downloaded);
        Assert.Contains("/imagine", Assert.Single(telegram.SentTexts));
        Assert.False(await handler.HandleAsync(Update("ещё ярче", 102, true), default));
        await handler.HandleAsync(Update("/imagine ещё ярче", 103, true), default); await Complete();
        Assert.Single(db.Run(s => s.Generations.Single().InputAssets));
        Assert.Equal("file", Assert.Single(telegram.Downloaded));
        await handler.HandleAsync(Update("/imagine новый пейзаж", 104, true), default);
        Assert.Empty(db.Run(s => s.Generations.Last().InputAssets));
        Assert.Null(db.Run(s => s.Generations.Last().UploadKey));
        Assert.Null(db.Run(s => s.Generations.Last().ParentGenerationId));
    }
    [Fact]
    public async Task ForgedPrivateCallbackDoesNotResetOtherUser()
    {
        await Enqueue("private", new(1, 1, true)); await Complete();
        var generation = db.Run(s => s.Generations.Single().Id);
        var update = JsonSerializer.SerializeToElement(new { update_id = 200, callback_query = new {
            id = "callback", data = "ai:r:" + generation.ToString("N"), from = new { id = 2 },
            message = new { message_id = telegram.Published[0], chat = new { id = 1, type = "private" } } } });
        await Handler().HandleAsync(update, default);
        Assert.Equal(Texts.Unavailable, telegram.CallbackText);
        Assert.NotNull(db.Run(s => s.Active.Single().SessionId));
    }
    [Fact]
    public async Task PublicResetButtonResetsOnlyClickerAndIsIdempotent()
    {
        await Enqueue("alice"); await Complete(); await Enqueue("bob", Bob);
        var generation = db.Run(s => s.Generations.First().Id);
        var update = JsonSerializer.SerializeToElement(new { update_id = 201, callback_query = new {
            id = "callback", data = "ai:r:" + generation.ToString("N"), from = new { id = 2 },
            message = new { message_id = telegram.Published[0], chat = new { id = -100, type = "supergroup" } } } });
        await Handler().HandleAsync(update, default);
        await Enqueue("bob-new", Bob);
        await Handler().HandleAsync(update, default);
        Assert.All(db.Run(s => s.Active), x => Assert.NotNull(x.SessionId));
    }
    [Fact]
    public async Task NonImageBytesAreRejected()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => assets.SaveAsync(new MemoryStream("not an image"u8.ToArray()), "image/png", default));
        Assert.Empty(db.Run(s => s.Assets));
    }
    [Fact]
    public async Task GuessedPrivateAssetIdCannotBeUsedByAnotherUser()
    {
        await Enqueue("private", new(1, 1, true)); await Complete();
        var assetId = db.Run(s => s.Generations.Single().ResultAssetId);
        var result = await jobs.EnqueueAsync(new("stolen", Bob, 10, "измени", InputAssetId: assetId), default);
        Assert.False(result.Accepted); Assert.Equal(Texts.Unavailable, result.Text);
        Assert.Single(db.Run(s => s.Jobs));
    }
    [Theory]
    [InlineData(false, false, JobStatus.Failed, true)]
    [InlineData(false, true, JobStatus.Unknown, false)]
    [InlineData(true, false, JobStatus.Queued, false)]
    public async Task ProviderErrorsHaveSafeRetryAndReservationPolicy(bool retry, bool unknown, JobStatus status, bool released)
    {
        await Enqueue("error");
        await Worker(new ErrorProvider(retry, unknown)).ProcessOneAsync(default);
        Assert.Equal(status, db.Run(s => s.Jobs.Single().Status));
        Assert.Equal(released, db.Run(s => s.Usage.Single().Released));
    }
    [Fact]
    public async Task BlockedEditQueuesOneNewDrawingAndPreservesTheNextPhotoDraftAcrossRestart()
    {
        await PreparePhotos();
        options.LimitsEnabled = true;
        options.DailyJobsPerUser = 1;
        options.DefaultSize = "1536x1024";
        const string original = "Мрачный лес, акварель, МаркерИсходника";
        var command = Media(Alice, 3700, "source", "/imagine " + original);
        await Handler().HandleAsync(command, default);
        await Handler().HandleAsync(Media(Alice, 3701, "next-photo"), default);
        var nextDraft = db.Run(s => s.Drafts.Single(d => d.ExpiresAt > DateTimeOffset.UtcNow));
        options.DefaultSize = "auto";
        var rejected = new ErrorProvider(false, false) { Code = "moderation_blocked_input" };
        Assert.True(await Worker(rejected).ProcessOneAsync(default));
        var attempted = Assert.Single(rejected.Requests);
        Assert.Equal(original, attempted.Prompt); Assert.Single(attempted.InputAssets);
        Assert.False(attempted.IsModerationAlternative);
        var parent = db.Run(s => s.Jobs.Single(j => j.AlternativePrompt == null));
        var child = db.Run(s => s.Jobs.Single(j => j.AlternativePrompt != null));
        Assert.Equal(JobStatus.Failed, parent.Status); Assert.Equal(JobStatus.Queued, child.Status);
        Assert.Equal(Texts.AlternativeQueued(child.AlternativePrompt!), parent.ModerationNotice);
        Assert.Contains(telegram.StatusEdits, edit => edit.Text == parent.ModerationNotice);
        Assert.Equal(nextDraft, db.Run(s => s.Drafts.Single(d => d.Id == nextDraft.Id)));
        Assert.True(db.Run(s => s.Usage.Single(u => u.Id == parent.Id).Released));
        Assert.False(db.Run(s => s.Usage.Single(u => u.Id == child.Id).Released));

        var recording = new RecordingProvider(provider);
        var reopened = new ImageDatabase(options);
        var worker = new ImageJobWorker(reopened, options, recording, assets, telegram, NullLogger<ImageJobWorker>.Instance);
        await Handler().HandleAsync(command, default);
        Assert.True(await worker.ProcessOneAsync(default)); Assert.True(await worker.ProcessOneAsync(default));
        Assert.False(await worker.ProcessOneAsync(default));
        var alternative = Assert.Single(recording.Drawings);
        Assert.True(alternative.IsModerationAlternative);
        Assert.Equal(attempted.SafetyIdentifier, alternative.SafetyIdentifier);
        Assert.Equal("1536x1024", alternative.Size);
        Assert.Equal(child.AlternativePrompt, alternative.Prompt);
        Assert.Contains("лесная тропа", alternative.Prompt); Assert.Contains("акварель", alternative.Prompt);
        Assert.DoesNotContain("МаркерИсходника", alternative.Prompt);
        Assert.Empty(alternative.InputAssets); Assert.Empty(recording.Edits);
        Assert.Equal("source", Assert.Single(telegram.Downloaded)); Assert.Single(telegram.Published);
        Assert.Equal(child.GenerationId, reopened.Run(s => s.Sessions.Single().Head));
    }

    [Theory]
    [InlineData("moderation_blocked_input", true, 2)]
    [InlineData("moderation_blocked_output", false, 1)]
    [InlineData("moderation_blocked", false, 1)]
    public async Task AlternativeRespectsTheBudgetAndStopsAfterItsOwnRefusal(string code, bool released, int count)
    {
        options.LimitsEnabled = true;
        options.DailyJobsPerUser = 1;
        await Enqueue("budget");
        var rejected = new ErrorProvider(false, false) { Code = code };
        var worker = Worker(rejected);
        Assert.True(await worker.ProcessOneAsync(default));
        var original = db.Run(s => s.Jobs.Single(j => j.AlternativePrompt == null));
        Assert.Equal(released, db.Run(s => s.Usage.Single(u => u.Id == original.Id).Released));
        if (count == 2)
        {
            Assert.True(await worker.ProcessOneAsync(default));
            Assert.Contains("и новый сюжет", db.Run(s => s.Jobs.Single(j => j.AlternativePrompt != null).ModerationNotice));
        }
        else Assert.Contains("Лимит", original.ModerationNotice);
        Assert.False(await worker.ProcessOneAsync(default));
        Assert.Equal(count, rejected.Requests.Count); Assert.Equal(count, db.Run(s => s.Jobs.Count));
    }

    [Theory]
    [InlineData(true, false, JobStatus.Queued)]
    [InlineData(false, true, JobStatus.Unknown)]
    public async Task IndeterminateOrRetryableProviderFailuresCannotStartAnAlternative(bool retryable, bool uncertain, JobStatus expected)
    {
        await Enqueue("undetermined");
        var rejected = new ErrorProvider(retryable, uncertain) { Code = "moderation_blocked" };
        Assert.True(await Worker(rejected).ProcessOneAsync(default));
        var only = db.Run(s => s.Jobs.Single());
        Assert.Equal(expected, only.Status); Assert.Null(only.ModerationNotice);
        Assert.False(db.Run(s => s.Usage.Single().Released));
    }

    [Theory]
    [InlineData("Маяк на берегу", false, false)]
    [InlineData("Повтори композицию", true, false)]
    [InlineData("Маяк на берегу", true, true)]
    public async Task DisabledUnrelatedOrResetRequestsStopAtTheOriginalRefusal(string prompt, bool enabled, bool reset)
    {
        options.GenerateSafeAlternative = enabled;
        await jobs.EnqueueAsync(new("original", Alice, 42, prompt, StartNew: true), default);
        var rejected = new ErrorProvider(false, false) { Code = "moderation_blocked_output",
            BeforeFailure = () => { if (reset) jobs.Reset(Alice, "reset"); } };
        var worker = Worker(rejected);
        Assert.True(await worker.ProcessOneAsync(default)); Assert.False(await worker.ProcessOneAsync(default));
        Assert.Single(rejected.Requests);
        Assert.Contains("созданное изображение", db.Run(s => s.Jobs.Single().ModerationNotice));
    }

    private ImageUpdateHandler Handler() => new(options, new() { Username = "TestBot" }, db, jobs, assets, telegram);
    [Fact]
    public async Task PrivateAdminPromptAcceptsPlainIdAndConsumesTheStepAfterSuccess()
    {
        options.OwnerUserId = 1;
        await Handler().HandleAsync(Update("/ai_allow", 1100, true), default);
        await Handler().HandleAsync(Update("123456789", 1101, true), default);
        Assert.Equal(123456789, db.Run(s => s.AccessGrants.Single().TargetId));
        Assert.Empty(db.Run(s => s.Jobs));
        Assert.Null(new ImageConversationService(db).FindActive(new(1, 1, true)));
        Assert.False(await Handler().HandleAsync(Update("нарисуй кота", 1102, true), default));
        Assert.Empty(db.Run(s => s.Jobs));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForwardedFriendCanBeGrantedFromPrivatePromptWithoutReply(bool hidden)
    {
        options.OwnerUserId = 1;
        await Handler().HandleAsync(Update("/ai_allow", 1103, true), default);
        object origin = hidden ? new { type = "hidden_user", sender_user_name = "Друг" } :
            (object)new { type = "user", sender_user = new { id = 2, is_bot = false } };
        var forwarded = JsonSerializer.SerializeToElement(new { update_id = 1104, message = new { message_id = 1104,
            chat = new { id = 1, type = "private" }, from = new { id = 1 },
            text = "/imagine текст в пересланном сообщении", forward_origin = origin } });
        await Handler().HandleAsync(forwarded, default);
        Assert.Empty(db.Run(s => s.Jobs));
        if (hidden)
        { Assert.Empty(db.Run(s => s.AccessGrants)); Assert.Equal(Texts.ReplyUserUnavailable, telegram.SentTexts.Last()); }
        else Assert.Equal(2, db.Run(s => s.AccessGrants.Single().TargetId));
    }
    [Fact]
    public async Task InvalidAdminInputAndBareOwnerIdNeverFallThroughToGeneration()
    {
        options.OwnerUserId = 1;
        await Handler().HandleAsync(Update("/ai_allow", 1105, true), default);
        await Handler().HandleAsync(Update("@friend", 1106, true), default);
        Assert.NotNull(new ImageConversationService(db).FindActive(new(1, 1, true)));
        await Handler().HandleAsync(Update("/cancel", 1107, true), default);
        var sent = telegram.SentTexts.Count;
        Assert.False(await Handler().HandleAsync(Update("123456789", 1108, true), default));
        Assert.Equal(sent, telegram.SentTexts.Count);
        Assert.Empty(db.Run(s => s.Jobs)); Assert.Empty(db.Run(s => s.AccessGrants));
    }
    [Fact]
    public async Task PrivateContinueAcceptsPlainTextAndKeepsExactSelectedSource()
    {
        var actor = new Actor(1, 1, true);
        await Enqueue("first", actor); await Complete();
        var first = db.Run(s => s.Generations.Single().Id);
        var sourceMessage = telegram.Published[0];
        await Enqueue("second", actor); await Complete();
        await Handler().HandleAsync(Callback("ai:c:" + first.ToString("N"), actor, sourceMessage, 1109), default);
        await Handler().HandleAsync(Update("сделай вечернее освещение", 1110, true), default);
        Assert.Equal(first, db.Run(s => s.Generations.Last().SourceGenerationId));
    }
    [Fact]
    public async Task OldCancelButtonCannotCancelNewerPromptAndCurrentCancelPreservesAcceptedJobs()
    {
        var actor = new Actor(1, 1, true);
        await Enqueue("accepted", actor);
        var session = db.Run(s => s.Active.Single().SessionId);
        await Handler().HandleAsync(Callback("ai:ui:new", actor, 99, 1111), default);
        var oldPrompt = new ImageConversationService(db).FindActive(actor)!;
        await Handler().HandleAsync(Callback("ai:ui:new", actor, 99, 1112), default);
        var newPrompt = new ImageConversationService(db).FindActive(actor)!;
        Assert.Equal((actor.ChatId, oldPrompt.MessageId), Assert.Single(telegram.Deleted));
        await Handler().HandleAsync(Callback("ai:ui:cancel", actor, oldPrompt.MessageId, 1113), default);
        Assert.Equal(newPrompt.Id, new ImageConversationService(db).FindActive(actor)!.Id);
        Assert.Empty(telegram.Panels);
        Assert.Equal((actor.ChatId, oldPrompt.MessageId), Assert.Single(telegram.Deleted));
        await Handler().HandleAsync(Callback("ai:ui:cancel", actor, newPrompt.MessageId, 1114), default);
        Assert.Null(new ImageConversationService(db).FindActive(actor));
        Assert.Equal(BotPanel.Home, Assert.Single(telegram.Panels));
        Assert.Equal((actor.ChatId, newPrompt.MessageId), telegram.Deleted.Last());
        Assert.Equal(session, db.Run(s => s.Active.Single().SessionId));
        Assert.Equal(JobStatus.Queued, db.Run(s => s.Jobs.Single().Status));
    }
    [Fact]
    public async Task CancelInReplyToExpiredPromptPreservesNewerPromptAndPhotoDraft()
    {
        var prompts = new ImageConversationService(db);
        prompts.Start(new("old", Alice, 101, "chat", null, DateTimeOffset.UtcNow.AddMinutes(-1)));
        prompts.Start(new("new", Alice, 102, "edit", null, DateTimeOffset.UtcNow.AddMinutes(15)));
        var draft = new Draft(DatabaseState.ActorKey(Alice), Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(15));
        db.Run(s => { s.Drafts.Add(draft); return true; });
        var cancel = PromptAnswer(Alice, 101, "/cancel", 2100);
        await Handler().HandleAsync(cancel, default);
        await Handler().HandleAsync(cancel, default);
        Assert.Equal((Alice.ChatId, 101), Assert.Single(telegram.Deleted));
        Assert.Equal(102, prompts.FindActive(Alice)!.MessageId);
        Assert.Equal(draft, db.Run(s => s.Drafts.Single()));
        Assert.Empty(db.Run(s => s.Jobs));
    }
    [Fact]
    public async Task AnotherGroupMemberCannotCancelOrDeleteTheInitiatorsPrompt()
    {
        await Handler().HandleAsync(Callback("ai:ui:new", Alice, 99, 2101), default);
        var prompts = new ImageConversationService(db);
        var prompt = prompts.FindActive(Alice)!;
        await Handler().HandleAsync(Callback("ai:ui:cancel", Bob, prompt.MessageId, 2102), default);
        await Handler().HandleAsync(PromptAnswer(Bob, prompt.MessageId, "/cancel", 2103), default);
        Assert.Empty(telegram.Deleted);
        Assert.Equal(prompt, prompts.FindActive(Alice));
    }
    [Fact]
    public async Task CancelCommandClosesActiveStepEvenIfTelegramRefusesToDeletePrompt()
    {
        var actor = new Actor(1, 1, true);
        await Handler().HandleAsync(Update("/imagine", 2104, true), default);
        var prompts = new ImageConversationService(db);
        var prompt = prompts.FindActive(actor)!;
        telegram.RejectDeletion = true;
        await Handler().HandleAsync(Update("/cancel", 2105, true), default);
        Assert.Null(prompts.FindActive(actor));
        Assert.Equal((actor.ChatId, prompt.MessageId), Assert.Single(telegram.Deleted));
        Assert.Equal(Texts.RemovePromptManually, telegram.SentTexts.Last());
        Assert.Empty(db.Run(s => s.Jobs));
    }
    [Theory]
    [InlineData("/imagine закат")]
    [InlineData("/start")]
    [InlineData("/reset")]
    [InlineData("/usage")]
    public async Task LeavingOrCompletingAForceReplyDeletesOnlyThatUsersPrompt(string command)
    {
        await Handler().HandleAsync(Callback("ai:ui:new", Bob, 82, 2801), default);
        await Handler().HandleAsync(Update("/imagine", 2802), default);
        var conversations = new ImageConversationService(db);
        var prompt = conversations.FindActive(Alice)!;
        var other = conversations.FindActive(Bob);
        await Handler().HandleAsync(PromptAnswer(Alice, prompt.MessageId, command, 2803), default);
        Assert.Equal((Alice.ChatId, prompt.MessageId), Assert.Single(telegram.Deleted));
        Assert.True(db.Run(s => s.Prompts.Single(p => p.Id == prompt.Id).Removed));
        Assert.Null(conversations.FindActive(Alice)); Assert.Equal(other, conversations.FindActive(Bob));
    }
    [Fact]
    public async Task ReplayedNavigationCannotCloseANewerForceReply()
    {
        var usage = Update("/usage", 2820);
        await Handler().HandleAsync(usage, default);
        await Handler().HandleAsync(Update("/imagine", 2821), default);
        var conversations = new ImageConversationService(db);
        var invitation = conversations.FindActive(Alice);
        Assert.NotNull(invitation);
        await Handler().HandleAsync(usage, default);
        Assert.Equal(invitation, conversations.FindActive(Alice));
        Assert.Empty(telegram.Deleted);
    }
    [Fact]
    public async Task ClientReplyingToOldPromptCanStillSendAFreshExplicitImagine()
    {
        var prompts = new ImageConversationService(db);
        prompts.Start(new("old", Alice, 57, "edit", 45, DateTimeOffset.UtcNow.AddMinutes(-1)));
        await Handler().HandleAsync(PromptAnswer(Alice, 57, "/imagine новый пейзаж", 2804), default);
        var generation = db.Run(s => s.Generations.Single());
        Assert.Equal("новый пейзаж", generation.Prompt);
        Assert.Null(generation.SourceGenerationId);
        Assert.Equal((Alice.ChatId, 57), Assert.Single(telegram.Deleted));
    }
    [Fact]
    public async Task ExpiredLegacyPromptsAreRemovedAfterRestartAndTransientFailuresAreRetriedSilently()
    {
        var prompts = new ImageConversationService(db);
        prompts.Start(new("expired", Alice, 11, "chat", null, DateTimeOffset.UtcNow.AddMinutes(-1)));
        prompts.Start(new("active", Alice, 12, "new", null, DateTimeOffset.UtcNow.AddMinutes(2)));
        prompts.Start(new("too-old", Bob, 13, "chat", null, DateTimeOffset.UtcNow.AddDays(-4)));
        var cleanup = new PromptCleanup(db, telegram);
        telegram.DeletionOffline = true;
        Assert.True(await cleanup.RemoveClosedAsync(null, default));
        Assert.False(await cleanup.RemoveClosedAsync(null, default));
        Assert.Empty(telegram.SentTexts);
        var retry = db.Run(s => s.Prompts.Single(x => x.Id == "expired"));
        Assert.False(retry.Removed); Assert.True(retry.RetryRemovalAt > DateTimeOffset.UtcNow);
        var reopened = new ImageDatabase(options);
        reopened.Run(s =>
        {
            var i = s.Prompts.FindIndex(x => x.Id == "expired");
            s.Prompts[i] = s.Prompts[i] with { RetryRemovalAt = DateTimeOffset.UtcNow.AddSeconds(-1) };
            return true;
        });
        telegram.DeletionOffline = false;
        var restarted = new PromptCleanup(reopened, telegram);
        Assert.True(await restarted.RemoveClosedAsync(null, default)); Assert.False(await restarted.RemoveClosedAsync(null, default));
        Assert.Equal(new[] { (Alice.ChatId, 11), (Alice.ChatId, 11) }, telegram.Deleted);
        Assert.Equal("active", prompts.FindActive(Alice)!.Id);
        Assert.Empty(telegram.Panels); Assert.Empty(telegram.SentTexts);
    }
    [Fact]
    public async Task GroupPendingPromptDoesNotCaptureUnrelatedChatter()
    {
        await Handler().HandleAsync(Callback("ai:ui:new", Alice, 99, 1115), default);
        Assert.False(await Handler().HandleAsync(Update("привет всем", 1116), default));
        Assert.Empty(db.Run(s => s.Jobs));
    }
    [Fact]
    public async Task ReplyToRawPhotoRequiresImagineAndUsesTheSelectedFile()
    {
        telegram.DownloadBytes = (await provider.GenerateAsync(new("fake", "", [], "medium", "1024x1024", null, "", Guid.NewGuid()), default)).Bytes;
        JsonElement Reply(string text, int id) => JsonSerializer.SerializeToElement(new { update_id = id, message = new { message_id = id,
            chat = new { id = -100, type = "supergroup" }, from = new { id = 1 }, text,
            reply_to_message = new { message_id = 11, photo = new[] { new { file_id = "file" } } } } });
        Assert.False(await Handler().HandleAsync(Reply("добавь снег", 1117), default));
        Assert.Empty(db.Run(s => s.Jobs));
        await Handler().HandleAsync(Reply("/imagine добавь снег", 1118), default); await Complete();
        Assert.Single(db.Run(s => s.Generations.Single().InputAssets));
        Assert.Equal("добавь снег", db.Run(s => s.Generations.Single().Prompt));
    }
    [Fact]
    public async Task EditWithoutSourceAsksForPhotoAndPhotoCaptionContinuesTheStep()
    {
        var actor = new Actor(1, 1, true);
        await Handler().HandleAsync(Callback("ai:ui:edit", actor, 99, 1118), default);
        Assert.Contains(Texts.UploadFirst, telegram.SentTexts.Last());
        telegram.DownloadBytes = (await provider.GenerateAsync(new("fake", "", [], "medium", "1024x1024", null, "", Guid.NewGuid()), default)).Bytes;
        var photo = JsonSerializer.SerializeToElement(new { update_id = 1119, message = new { message_id = 1119,
            chat = new { id = 1, type = "private" }, from = new { id = 1 }, caption = "добавь кота", photo = new[] { new { file_id = "file" } } } });
        await Handler().HandleAsync(photo, default); await Complete();
        Assert.Single(db.Run(s => s.Generations.Single().InputAssets));
        Assert.Null(new ImageConversationService(db).FindActive(actor));
    }
    [Theory]
    [InlineData("/imagine", "new")]
    [InlineData("/ai_allow", "allow")]
    [InlineData("/ai_revoke", "revoke")]
    public async Task MenuCommandWithoutArgumentsAsksForInputInsteadOfStartingAi(string command, string action)
    {
        options.OwnerUserId = 1;
        var update = Update(command, isPrivate: true);
        await Handler().HandleAsync(update, default); await Handler().HandleAsync(update, default);
        Assert.Equal(action, db.Run(s => s.Prompts.Single().Action));
        Assert.Single(telegram.SentTexts); Assert.Empty(db.Run(s => s.Jobs));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlbumPartsSurviveRestartAndDuplicatesAndReachOneEditInMessageOrder(bool commandInCaption)
    {
        await PreparePhotos();
        var third = Media(Alice, 123, "third", group: "trip");
        var first = Media(Alice, 121, "first", commandInCaption ? "/imagine@TestBot собери три фото" : "отпуск", "trip");
        await Handler().HandleAsync(third, default);
        await Handler().HandleAsync(first, default);
        await Handler().HandleAsync(first, default);
        if (!commandInCaption)
        {
            Assert.Empty(db.Run(s => s.Usage));
            await Handler().HandleAsync(Update("/ai_imagine собери три фото", 124), default);
        }
        db.Run(s =>
        {
            var upload = s.Uploads.Single();
            var job = s.Jobs.Single();
            Assert.Equal(upload.ExpiresAt.AddMinutes(-options.DraftMinutes).AddSeconds(3), upload.ReadyAt);
            Assert.Equal(upload.ReadyAt, job.NextAttemptAt);
            // Hold the window open for the worker assertion even when the test runner is paused.
            job.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1);
            return true;
        });
        Assert.False(await Worker().ProcessOneAsync(default));
        db.Migrate();
        await Handler().HandleAsync(Media(Alice, 122, "second", group: "trip"), default);
        await Handler().HandleAsync(third, default);
        Assert.True(db.Run(s => s.Jobs.Single().NextAttemptAt == s.Uploads.Single().ReadyAt));
        Assert.Empty(telegram.Downloaded);
        var model = new RecordingProvider(provider);
        FinishAlbumWindow();
        Assert.True(await Worker(model).ProcessOneAsync(default));
        Assert.True(await Worker(model).ProcessOneAsync(default));
        await Handler().HandleAsync(first, default);
        Assert.Equal(new[] { "first", "second", "third" }, telegram.Downloaded);
        Assert.Equal(3, Assert.Single(model.Edits).InputAssets.Count);
        Assert.Empty(model.Drawings);
        Assert.Single(db.Run(s => s.Jobs)); Assert.Single(db.Run(s => s.Usage));
        Assert.Equal("собери три фото", db.Run(s => s.Generations.Single().Prompt));
        Assert.Single(telegram.Published);
    }
    [Fact]
    public async Task SeparateUploadsStayWithTheirSenderAndChatUntilImagine()
    {
        await PreparePhotos();
        await Handler().HandleAsync(Media(Alice, 200, "a"), default);
        await Handler().HandleAsync(Media(Bob, 201, "b"), default);
        await Handler().HandleAsync(Media(new(1, 1, true), 202, "private"), default);
        var second = Media(Alice, 203, "c", "другая подпись");
        await Handler().HandleAsync(second, default); await Handler().HandleAsync(second, default);
        Assert.Empty(db.Run(s => s.Jobs)); Assert.Empty(telegram.Downloaded);
        await Handler().HandleAsync(Update("/imagine объедини фото", 204), default); await Complete();
        Assert.Equal(new[] { "a", "c" }, telegram.Downloaded);
        Assert.Equal(2, db.Run(s => s.Generations.Single().InputAssets.Count));
        Assert.Equal(2, db.Run(s => s.Drafts.Count(x => x.ExpiresAt > DateTimeOffset.UtcNow)));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImagineInPhotoOrDocumentCaptionUsesAttachmentAndNeverThePreviousDraft(bool document)
    {
        await PreparePhotos();
        var actor = new Actor(1, 1, true);
        await Handler().HandleAsync(Media(actor, 208, "old"), default);
        await Handler().HandleAsync(Media(actor, 209, "attached", "/ai_imagine@TestBot замени фон",
            mime: document ? "image/png" : null), default);
        var model = new RecordingProvider(provider);
        Assert.True(await Worker(model).ProcessOneAsync(default));
        Assert.Equal("attached", Assert.Single(telegram.Downloaded));
        Assert.Single(Assert.Single(model.Edits).InputAssets);
        Assert.Empty(model.Drawings);
    }
    [Theory]
    [InlineData("сделай фон зимним")]
    [InlineData("/imagine сделай фон зимним")]
    public async Task BareImagineOnPhotoKeepsSourceUntilInstruction(string instruction)
    {
        await PreparePhotos();
        var actor = new Actor(1, 1, true);
        var photo = Media(actor, 215, "source", "/imagine");
        await Handler().HandleAsync(photo, default); await Handler().HandleAsync(photo, default);
        Assert.Single(telegram.SentTexts); Assert.Empty(db.Run(s => s.Jobs));
        db.Migrate();
        await Handler().HandleAsync(Update(instruction, 216, true), default); await Complete();
        Assert.Equal("source", Assert.Single(telegram.Downloaded));
        Assert.Equal("сделай фон зимним", db.Run(s => s.Generations.Single().Prompt));
        Assert.Null(new ImageConversationService(db).FindActive(actor));
    }
    [Fact]
    public async Task ImagineReplyToEarlierPublicResultUsesOriginalAndPreservesAuthorsSession()
    {
        await Enqueue("one"); await Complete(); await Enqueue("two"); await Complete();
        var old = db.Run(s => s.Generations.First());
        var authorSession = db.Run(s => s.Active.Single().SessionId);
        Assert.False(await Handler().HandleAsync(PromptAnswer(Bob, telegram.Published[0], "здорово", 240), default));
        await Handler().HandleAsync(PromptAnswer(Bob, telegram.Published[0], "/imagine", 241), default);
        var prompt = new ImageConversationService(db).FindActive(Bob)!;
        await Handler().HandleAsync(PromptAnswer(Bob, prompt.MessageId, "/imagine добавь дом", 242), default);
        var edit = db.Run(s => s.Generations.Last());
        Assert.Equal(old.Id, edit.SourceGenerationId); Assert.Equal(old.ResultAssetId, Assert.Single(edit.InputAssets));
        Assert.Empty(telegram.Downloaded);
        Assert.Equal(authorSession, db.Run(s => s.Active.Single(x => x.Id == DatabaseState.ActorKey(Alice)).SessionId));
    }
    [Theory]
    [InlineData("/edit")]
    [InlineData("/ai_edit@TestBot замени фон")]
    public async Task RetiredEditPointsToImagineWithoutStartingOrConsumingDraft(string command)
    {
        await Handler().HandleAsync(Media(Alice, 220, "keep"), default);
        await Handler().HandleAsync(Update(command, 221), default);
        Assert.Equal(Texts.ImagineInstead, Assert.Single(telegram.SentTexts));
        Assert.Empty(db.Run(s => s.Jobs)); Assert.Empty(db.Run(s => s.Prompts));
        Assert.True(db.Run(s => s.Drafts.Single().ExpiresAt > DateTimeOffset.UtcNow));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidAlbumNeverSendsAPartialEditAndReleasesReservation(bool tooMany)
    {
        await PreparePhotos();
        if (tooMany) options.MaxInputImages = 1;
        await Handler().HandleAsync(Media(Alice, 230, "valid", "/imagine сделай коллаж", "test"), default);
        await Handler().HandleAsync(Media(Alice, 231, "broken", group: "test"), default);
        FinishAlbumWindow();
        Assert.True(await Worker().ProcessOneAsync(default));
        Assert.Equal(JobStatus.Failed, db.Run(s => s.Jobs.Single().Status)); Assert.True(db.Run(s => s.Usage.Single().Released));
        Assert.Equal(0, provider.Calls); Assert.Empty(telegram.Published);
        Assert.Equal(tooMany ? Texts.TooManyImages(1) : Texts.InvalidFile, telegram.StatusEdits.Last().Text);
        Assert.Empty(db.Run(s => s.Assets.Where(x => x.ExpiresAt > DateTimeOffset.UtcNow).ToList()));
    }
    [Fact]
    public async Task UnsupportedDocumentWithImagineNeverFallsBackToTextGeneration()
    {
        await Handler().HandleAsync(Media(Alice, 235, "doc", "/imagine поправь", mime: "application/pdf"), default);
        Assert.Equal(Texts.InvalidFile, Assert.Single(telegram.SentTexts));
        Assert.Empty(db.Run(s => s.Jobs)); Assert.Empty(telegram.Downloaded);
    }
    [Fact]
    public async Task ReplyToPublicAlbumUsesAllItsImagesOnlyInTheSelectedChat()
    {
        await PreparePhotos();
        await Handler().HandleAsync(Media(Alice, 250, "first", group: "group1"), default);
        await Handler().HandleAsync(Media(Alice, 251, "second", group: "group1"), default);
        var uploadKey = db.Run(s => s.Uploads.Single().Id);
        var noReply = await jobs.EnqueueAsync(new("no-reply", Bob, 252, "test", true) { UploadKey = uploadKey }, default);
        Assert.False(noReply.Accepted);
        var privateChat = await jobs.EnqueueAsync(new("other-chat", new(2, 2, true), 253, "test", true, ReplyMessageId: 250)
            { UploadKey = uploadKey }, default);
        Assert.False(privateChat.Accepted);
        var reply = JsonSerializer.SerializeToElement(new { update_id = 254, message = new { message_id = 254,
            chat = new { id = Bob.ChatId, type = "supergroup" }, from = new { id = Bob.UserId }, text = "/imagine",
            reply_to_message = new { message_id = 250, media_group_id = "group1", photo = new[] { new { file_id = "first" } } } } });
        await Handler().HandleAsync(reply, default);
        var prompt = new ImageConversationService(db).FindActive(Bob)!;
        await Handler().HandleAsync(PromptAnswer(Bob, prompt.MessageId, "сделай коллаж", 255), default);
        FinishAlbumWindow(); await Complete();
        Assert.Equal(new[] { "first", "second" }, telegram.Downloaded);
        Assert.Equal(Bob, db.Run(s => s.Jobs.Single().Actor));
    }
    [Fact]
    public async Task LegacyDraftIsBoundToBareImagineEvenIfItExpiresWhileUserIsTyping()
    {
        await PreparePhotos();
        var asset = await assets.SaveAsync(new MemoryStream(telegram.DownloadBytes), "image/png", default);
        db.Run(s =>
        {
            s.Assets[0] = asset with { Owner = Alice };
            s.Drafts.Add(new(DatabaseState.ActorKey(Alice), asset.Id, DateTimeOffset.UtcNow.AddMinutes(2)));
            return true;
        });
        await Handler().HandleAsync(Update("/imagine", 260), default);
        var prompt = new ImageConversationService(db).FindActive(Alice)!;
        db.Run(s => { s.Drafts[0] = s.Drafts[0] with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }; return true; });
        await Handler().HandleAsync(PromptAnswer(Alice, prompt.MessageId, "добавь туман", 261), default);
        Assert.Equal(asset.Id, Assert.Single(db.Run(s => s.Generations.Single().InputAssets)));
        Assert.Empty(telegram.Downloaded);
    }
    [Fact]
    public async Task RestartDuringUploadResumesAndProviderRetryReusesNormalizedFiles()
    {
        await PreparePhotos();
        await Handler().HandleAsync(Media(Alice, 265, "image", "/imagine закат"), default);
        db.Run(s =>
        {
            var job = s.Jobs.Single(); job.Status = JobStatus.Generating;
            job.LeaseUntil = DateTimeOffset.UtcNow.AddSeconds(-1); job.LeaseOwner = "stopped";
            return true;
        });
        await Worker(new ErrorProvider(retry: true, unknown: false)).ProcessOneAsync(default);
        Assert.Equal(JobStatus.Queued, db.Run(s => s.Jobs.Single().Status));
        Assert.Null(db.Run(s => s.Generations.Single().UploadKey));
        FinishAlbumWindow();
        await Complete();
        Assert.Equal("image", Assert.Single(telegram.Downloaded));
        Assert.Equal(1, provider.Calls); Assert.Single(telegram.Published);
    }
    [Fact]
    public async Task CancelDiscardsPendingImagesAndNextImagineDrawsFromScratch()
    {
        await Handler().HandleAsync(Media(Alice, 270, "cancelled"), default);
        await Handler().HandleAsync(Update("/cancel", 271), default);
        await Handler().HandleAsync(Update("/imagine новый сюжет", 272), default);
        var model = new RecordingProvider(provider);
        await Worker(model).ProcessOneAsync(default);
        Assert.Empty(Assert.Single(model.Drawings).InputAssets); Assert.Empty(model.Edits); Assert.Empty(telegram.Downloaded);
    }
    [Fact]
    public async Task ReplayedPassivePhotoCannotAnswerALaterImaginePromptWithItsOldCaption()
    {
        var actor = new Actor(1, 1, true);
        var photo = Media(actor, 275, "portrait", "наша собака");
        await Handler().HandleAsync(photo, default);
        await Handler().HandleAsync(Update("/imagine", 276, true), default);
        var prompt = new ImageConversationService(db).FindActive(actor)!;
        await Handler().HandleAsync(photo, default);
        Assert.Empty(db.Run(s => s.Jobs)); Assert.Empty(telegram.Downloaded);
        Assert.Equal(prompt, new ImageConversationService(db).FindActive(actor));
        await Handler().HandleAsync(Update("нарисуй её акварелью", 277, true), default);
        Assert.Equal("нарисуй её акварелью", db.Run(s => s.Generations.Single().Prompt));
    }
    [Fact]
    public async Task GroupUploadWaitsForImagineAndTakesPriorityOverPastResult()
    {
        await Enqueue("previous"); await Complete();
        var previous = db.Run(s => s.Generations.Single());
        telegram.DownloadBytes = (await provider.GenerateAsync(new("fake", "", [], "medium", "1024x1024", null, "", Guid.NewGuid()), default)).Bytes;
        var photo = JsonSerializer.SerializeToElement(new { update_id = 901, message = new { message_id = 11,
            chat = new { id = -100, type = "supergroup" }, from = new { id = 1 }, photo = new[] { new { file_id = "file" } } } });
        await Handler().HandleAsync(photo, default);
        Assert.Single(db.Run(s => s.Jobs));
        Assert.Empty(db.Run(s => s.Prompts));
        await Handler().HandleAsync(Update("/imagine сделай фон зимним", 902), default); await Complete();
        var edit = db.Run(s => s.Generations.Last());
        Assert.NotEqual(previous.ResultAssetId, Assert.Single(edit.InputAssets));
        Assert.Equal("file", Assert.Single(telegram.Downloaded));
        Assert.Null(edit.ParentGenerationId);
        Assert.NotEqual(previous.SessionId, edit.SessionId);
        Assert.Equal("auto", edit.Size);
    }
    [Fact]
    public async Task NewPictureButtonRequestsPromptWithoutChargingAndReplyStartsNewSession()
    {
        await Enqueue("old"); await Complete();
        var session = db.Run(s => s.Active.Single().SessionId);
        var calls = provider.Calls;
        await Handler().HandleAsync(Callback("ai:ui:new", Alice, telegram.Published[0], 700), default);
        Assert.Equal(calls, provider.Calls);
        Assert.Single(db.Run(s => s.Jobs));
        Assert.Equal(session, db.Run(s => s.Active.Single().SessionId));
        var prompt = db.Run(s => s.Prompts.Single());
        await Handler().HandleAsync(PromptAnswer(Alice, prompt.MessageId, "совсем другая картинка", 701), default);
        Assert.Equal(2, db.Run(s => s.Jobs.Count));
        Assert.Empty(db.Run(s => s.Generations.Last().InputAssets));
        Assert.Equal("auto", db.Run(s => s.Generations.Last().Size));
        Assert.NotEqual(session, db.Run(s => s.Active.Single().SessionId));
    }
    [Fact]
    public async Task ContinueButtonBranchesFromExactSelectedResultForClickingUser()
    {
        await Enqueue("first"); await Complete();
        var first = db.Run(s => s.Generations.Single().Id);
        var originalMessage = telegram.Published[0];
        await Enqueue("second", startNew: false); await Complete();
        var authorSession = db.Run(s => s.Active.Single().SessionId);
        var callback = Callback("ai:c:" + first.ToString("N"), Bob, originalMessage, 702);
        await Handler().HandleAsync(callback, default); await Handler().HandleAsync(callback, default);
        Assert.Single(db.Run(s => s.Prompts));
        var prompt = db.Run(s => s.Prompts.Single());
        await Handler().HandleAsync(PromptAnswer(Bob, prompt.MessageId, "добавь снег", 703), default);
        Assert.Equal(first, db.Run(s => s.Generations.Last().SourceGenerationId));
        Assert.Equal(authorSession, db.Run(s => s.Active.Single(x => x.Id == "-100:1").SessionId));
    }
    [Fact]
    public async Task OriginalButtonReturnsSavedFileWithoutNewGenerationAndIsIdempotent()
    {
        await Enqueue("picture"); await Complete();
        var generation = db.Run(s => s.Generations.Single());
        var callback = Callback("ai:o:" + generation.Id.ToString("N"), Bob, telegram.Published[0], 704);
        await Handler().HandleAsync(callback, default); await Handler().HandleAsync(callback, default);
        Assert.Single(telegram.Originals); Assert.Equal(1, provider.Calls);
        await using var stored = await assets.OpenReadAsync(generation.ResultAssetId!.Value, default);
        using var memory = new MemoryStream(); await stored.CopyToAsync(memory);
        Assert.Equal(memory.ToArray(), telegram.Originals[0]);
        Assert.Equal(generation.Id, db.Run(s => s.Messages.Last().GenerationId));
    }
    [Theory]
    [InlineData("ai:o:")]
    [InlineData("ai:c:")]
    public async Task ResultButtonsDoNotExposePrivateImagesToAnotherUser(string action)
    {
        await Enqueue("private", new(1, 1, true)); await Complete();
        var id = db.Run(s => s.Generations.Single().Id);
        await Handler().HandleAsync(Callback(action + id.ToString("N"), new(1, 2, true), telegram.Published[0], 705), default);
        Assert.Equal(Texts.Unavailable, telegram.CallbackText);
        Assert.Empty(telegram.Originals); Assert.Empty(db.Run(s => s.Prompts));
    }
    [Fact]
    public async Task AdminButtonPromptsForFriendIdAndRechecksOwnerOnSubmission()
    {
        options.OwnerUserId = 1;
        var owner = new Actor(1, 1, true);
        await Handler().HandleAsync(Callback("ai:ui:allow", owner, 99, 706), default);
        var prompt = db.Run(s => s.Prompts.Single());
        await Handler().HandleAsync(PromptAnswer(owner, prompt.MessageId, "123456789", 707), default);
        Assert.Equal(123456789, db.Run(s => s.AccessGrants.Single().TargetId));
        Assert.Empty(db.Run(s => s.Jobs));
    }
    [Fact]
    public async Task PromptCannotBeUsedByAnotherParticipantOrAfterReset()
    {
        await Handler().HandleAsync(Callback("ai:ui:new", Alice, 99, 708), default);
        var prompt = db.Run(s => s.Prompts.Single());
        await Handler().HandleAsync(PromptAnswer(Bob, prompt.MessageId, "чужой ответ", 709), default);
        Assert.Empty(db.Run(s => s.Jobs));
        Assert.Equal(Texts.OtherUserPrompt, telegram.SentTexts.Last());
        Assert.Equal(BotPanel.Home, telegram.Panels.Last());
        jobs.Reset(Alice, "reset-prompts");
        await Handler().HandleAsync(PromptAnswer(Alice, prompt.MessageId, "старый ответ", 710), default);
        Assert.Equal(Texts.PromptExpired, telegram.SentTexts.Last());
        Assert.Empty(db.Run(s => s.Jobs));
    }
    [Fact]
    public async Task GenerationUpdatesSingleStatusMessageInsteadOfFloodingChat()
    {
        await Handler().HandleAsync(Update("/imagine кот", isPrivate: true), default);
        Assert.Single(telegram.SentTexts);
        Assert.Equal(99, db.Run(s => s.Jobs.Single().StatusMessageId));
        await Complete();
        Assert.Single(telegram.SentTexts);
        Assert.Equal(new[] { Texts.Generating, Texts.Publishing, Texts.Delivered }, telegram.StatusEdits.Select(x => x.Text));
        Assert.All(telegram.StatusEdits, x => Assert.Equal(99, x.MessageId));
    }
    [Fact]
    public async Task OptionalStatusAndActivityFailuresDoNotLoseSuccessfulPaidResult()
    {
        telegram.FailPresentation = true;
        await Handler().HandleAsync(Update("/imagine кот", isPrivate: true), default);
        await Complete();
        Assert.Equal(JobStatus.Completed, db.Run(s => s.Jobs.Single().Status));
        Assert.Equal(1, provider.Calls); Assert.Single(telegram.Published);
    }
    [Theory]
    [InlineData("access")]
    [InlineData("allow")]
    [InlineData("revoke")]
    public async Task NonOwnerCannotUseForgedAdminNavigationCallbacks(string action)
    {
        options.OwnerUserId = 1;
        await Handler().HandleAsync(Callback("ai:ui:" + action, new(2, 2, true), 99, 711), default);
        Assert.Equal(Texts.OwnerRequired, telegram.CallbackText);
        Assert.Empty(db.Run(s => s.AccessGrants)); Assert.Empty(db.Run(s => s.Prompts));
    }
    [Fact]
    public void UsageEscapesConfiguredTextBeforeRenderingRichHtml()
    {
        options.PricingVersion = "<b>untrusted & text</b>";
        var usage = jobs.Usage(Alice);
        Assert.Contains("&lt;b&gt;untrusted &amp; text&lt;/b&gt;", usage);
        Assert.DoesNotContain(options.PricingVersion, usage);
    }
    private static JsonElement Callback(string data, Actor actor, int messageId, int updateId) => JsonSerializer.SerializeToElement(new {
        update_id = updateId, callback_query = new { id = "callback-" + updateId, data, from = new { id = actor.UserId },
            message = new { message_id = messageId, chat = new { id = actor.ChatId, type = actor.IsPrivate ? "private" : "supergroup" } } } });
    private static JsonElement Media(Actor actor, int id, string file, string? caption = null, string? group = null, string? mime = null)
    {
        var message = new Dictionary<string, object> { ["message_id"] = id, ["from"] = new { id = actor.UserId },
            ["chat"] = new { id = actor.ChatId, type = actor.IsPrivate ? "private" : "supergroup" } };
        if (mime == null) message["photo"] = new[] { new { file_id = "thumbnail" }, new { file_id = file } };
        else message["document"] = new { file_id = file, mime_type = mime };
        if (caption != null) message["caption"] = caption;
        if (group != null) message["media_group_id"] = group;
        return JsonSerializer.SerializeToElement(new { update_id = id, message });
    }
    private async Task PreparePhotos() => telegram.DownloadBytes = (await new FakeImageProvider().GenerateAsync(
        new("fake", "", [], "medium", "auto", null, "", Guid.NewGuid()), default)).Bytes;
    private void FinishAlbumWindow() => db.Run(s =>
    {
        foreach (var job in s.Jobs.Where(j => j.Status == JobStatus.Queued)) job.NextAttemptAt = DateTimeOffset.UtcNow;
        return true;
    });
    private static JsonElement PromptAnswer(Actor actor, int promptId, string text, int updateId) => JsonSerializer.SerializeToElement(new {
        update_id = updateId, message = new { message_id = updateId, text, from = new { id = actor.UserId },
            chat = new { id = actor.ChatId, type = actor.IsPrivate ? "private" : "supergroup" },
            reply_to_message = new { message_id = promptId, from = new { id = 123, is_bot = true } } } });
    private static JsonElement Update(string text, int id = 100, bool isPrivate = false) => JsonSerializer.SerializeToElement(new {
        update_id = id, message = new { message_id = 10, chat = new { id = isPrivate ? 1 : -100, type = isPrivate ? "private" : "supergroup" },
            from = new { id = 1 }, text } });
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(options.StoragePath)) Directory.Delete(options.StoragePath, true);
    }
    private sealed class BlockingProvider(FakeImageProvider inner) : IImageGenerationProvider
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ImageProviderResult> GenerateAsync(ImageProviderRequest request, CancellationToken ct)
        { Started.SetResult(); await Continue.Task.WaitAsync(ct); return await inner.GenerateAsync(request, ct); }
        public Task<ImageProviderResult> EditAsync(ImageProviderRequest request, CancellationToken ct) => GenerateAsync(request, ct);
    }
    private sealed class RecordingProvider(FakeImageProvider inner) : IImageGenerationProvider
    {
        public List<ImageProviderRequest> Drawings { get; } = [];
        public List<ImageProviderRequest> Edits { get; } = [];
        public Task<ImageProviderResult> GenerateAsync(ImageProviderRequest request, CancellationToken ct)
        { Drawings.Add(request); return inner.GenerateAsync(request, ct); }
        public Task<ImageProviderResult> EditAsync(ImageProviderRequest request, CancellationToken ct)
        { Edits.Add(request); return inner.EditAsync(request, ct); }
    }
    private sealed class ErrorProvider(bool retry, bool unknown) : IImageGenerationProvider
    {
        public string Code { get; init; } = "test";
        public List<ImageProviderRequest> Requests { get; } = [];
        public Action? BeforeFailure { get; init; }
        public Task<ImageProviderResult> GenerateAsync(ImageProviderRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            BeforeFailure?.Invoke();
            throw new ProviderException(Code, retry, unknown);
        }
        public Task<ImageProviderResult> EditAsync(ImageProviderRequest request, CancellationToken ct) => GenerateAsync(request, ct);
    }
    private sealed class FakeTelegram : ITelegramGateway
    {
        public List<int> Published { get; } = [];
        public List<(long ChatId, int MessageId)> Deleted { get; } = [];
        public List<BotPanel> Panels { get; } = [];
        public List<string> SentTexts { get; } = [];
        public List<(int MessageId, string Text)> StatusEdits { get; } = [];
        public List<byte[]> Originals { get; } = [];
        public bool FailPublish { get; set; }
        public bool FailPresentation { get; set; }
        public bool RejectDeletion { get; set; }
        public bool DeletionOffline { get; set; }
        public string? CallbackText { get; private set; }
        public byte[] DownloadBytes { get; set; } = [];
        public List<string> Downloaded { get; } = [];
        public Task<int> SendTextAsync(long chatId, int messageId, string text, CancellationToken ct)
        { SentTexts.Add(text); return Task.FromResult(99); }
        public Task<int> SendPanelAsync(Actor actor, int messageId, string text, BotPanel panel, bool isOwner, CancellationToken ct)
        {
            Panels.Add(panel);
            return SendTextAsync(actor.ChatId, messageId, text, ct);
        }
        public Task<int> PublishAsync(ImageJob job, StoredAsset asset, Stream stream, CancellationToken ct)
        { if (FailPublish) throw new IOException(); var id = 1000 + Published.Count; Published.Add(id); return Task.FromResult(id); }
        public Task<Stream> DownloadAsync(InputFile file, CancellationToken ct)
        {
            Downloaded.Add(file.FileId);
            return Task.FromResult<Stream>(new MemoryStream(file.FileId == "broken" ? [] : DownloadBytes));
        }
        public Task AnswerCallbackAsync(string id, string text, CancellationToken ct) { CallbackText = text; return Task.CompletedTask; }
        public Task<int> RequestReplyAsync(Actor actor, int messageId, string text, CancellationToken ct)
        { SentTexts.Add(text); return Task.FromResult(2000 + SentTexts.Count); }
        public async Task<int> SendOriginalAsync(Actor actor, int messageId, Stream stream, CancellationToken ct)
        {
            using var memory = new MemoryStream(); await stream.CopyToAsync(memory, ct);
            Originals.Add(memory.ToArray()); return 3000 + Originals.Count;
        }
        public Task EditStatusAsync(long chatId, int messageId, string text, CancellationToken ct)
        { if (FailPresentation) throw new IOException(); StatusEdits.Add((messageId, text)); return Task.CompletedTask; }
        public Task DeleteStatusAsync(long chatId, int messageId, CancellationToken ct)
        {
            Deleted.Add((chatId, messageId));
            if (DeletionOffline) throw new HttpRequestException("offline");
            if (RejectDeletion) throw new global::Telegram.Bot.Exceptions.ApiRequestException("Message can't be deleted", 400);
            return Task.CompletedTask;
        }
        public Task ShowGeneratingAsync(long chatId, CancellationToken ct)
        { if (FailPresentation) throw new IOException(); return Task.CompletedTask; }
    }
}
