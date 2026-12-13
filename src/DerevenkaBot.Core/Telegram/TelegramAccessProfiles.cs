using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;

namespace DerevenkaBot.Core.Telegram;

public sealed record ProfileSyncResult(int Total, int Known, int Handles, int Fetched, TimeSpan? RetryAfter);

public sealed class TelegramAccessProfiles(ITelegramBotClient client, ImageDatabase db, ImageOptions options,
    ILogger<TelegramAccessProfiles> logger) : BackgroundService
{
    private readonly AccessProfileStore store = new(db);
    private readonly SemaphoreSlim wake = new(0, 1);

    public void RequestRefresh()
    {
        lock (wake) { if (wake.CurrentCount == 0) wake.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await RefreshAsync(stoppingToken);
                if (result.RetryAfter is { } delay) await Task.Delay(delay, stoppingToken);
                else await wake.WaitAsync(TimeSpan.FromMinutes(30), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning("Access profile sync deferred: {Type}", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
            }
        }
    }

    public async Task<ProfileSyncResult> RefreshAsync(CancellationToken ct)
    {
        var users = options.AllowedUsers;
        ct.ThrowIfCancellationRequested();
        store.SeedFromRequests(users);
        var fetched = 0;
        TimeSpan? retry = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (store.ClaimDue(users) is not { } claim) break;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(25));
                var profile = await LookupAsync(claim.UserId, timeout.Token);
                var saved = store.FinishLookup(users, claim.UserId, claim.LeaseUntil, profile,
                    DateTimeOffset.UtcNow.AddDays(profile == null ? 1 : 7));
                if (saved && profile != null) fetched++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var api = ex as ApiRequestException;
                retry = api?.ErrorCode == 429 ? TimeSpan.FromSeconds(Math.Max(1, api.Parameters?.RetryAfter ?? 30))
                    : TimeSpan.FromMinutes(2);
                store.FinishLookup(users, claim.UserId, claim.LeaseUntil, null, DateTimeOffset.UtcNow.Add(retry.Value));
                logger.LogWarning("Telegram profile lookup deferred: {Type}, status {Status}", ex.GetType().Name, api?.ErrorCode);
                break;
            }
        }
        var (total, known, handles) = store.Counts(users);
        return new(total, known, handles, fetched, retry);
    }

    private async Task<TelegramUserProfile?> LookupAsync(long id, CancellationToken ct)
    {
        try
        {
            var chat = await client.GetChat(id, ct);
            if (chat.Type == ChatType.Private && chat.Id == id && !string.IsNullOrWhiteSpace(chat.FirstName))
                return TelegramUserProfile.FromNames(id, chat.FirstName, chat.LastName, chat.Username);
        }
        catch (ApiRequestException ex) when (ex.ErrorCode is 400 or 403) { }
        foreach (var group in store.KnownGroups(id))
        {
            try
            {
                var member = await client.GetChatMember(group, id, ct);
                if (!member.User.IsBot && member.User.Id == id && !string.IsNullOrWhiteSpace(member.User.FirstName))
                    return TelegramUserProfile.FromNames(id, member.User.FirstName, member.User.LastName, member.User.Username);
            }
            catch (ApiRequestException ex) when (ex.ErrorCode is 400 or 403) { }
        }
        return null;
    }
}
