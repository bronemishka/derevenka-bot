using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Telegram.Bot.Exceptions;

namespace DerevenkaBot.Core.Telegram;

public sealed class PromptCleanup(ImageDatabase db, ITelegramGateway telegram)
{
    public async Task<bool> RemoveClosedAsync(Actor? actor, CancellationToken ct)
    {
        var prompt = db.ClaimClosedPrompt(actor, null, DateTimeOffset.UtcNow);
        if (prompt == null) return false;
        await RemoveAsync(prompt, ct);
        return true;
    }

    public async Task RemoveOnCancelAsync(PromptReply target, CancellationToken ct)
    {
        var prompt = db.ClaimClosedPrompt(target.Owner, target.Id, DateTimeOffset.UtcNow);
        var unavailable = prompt == null
            ? db.Run(s => s.Prompts.Any(x => x.Id == target.Id && x.Owner == target.Owner && x.RemovalUnavailable))
            : await RemoveAsync(prompt, ct);
        if (unavailable)
            await telegram.SendTextAsync(target.Owner.ChatId, target.MessageId, Texts.RemovePromptManually, ct);
    }

    private async Task<bool> RemoveAsync(PromptReply prompt, CancellationToken ct)
    {
        var removed = false;
        var unavailable = false;
        DateTimeOffset? retry = null;
        try
        {
            await telegram.DeleteStatusAsync(prompt.Owner.ChatId, prompt.MessageId, ct);
            removed = true;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode is 400 or 403)
        { unavailable = true; }
        catch (Exception ex) when (ex is RequestException or HttpRequestException or IOException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            var delay = (ex as ApiRequestException)?.Parameters?.RetryAfter ?? 30;
            retry = DateTimeOffset.UtcNow.AddSeconds(Math.Max(1, delay));
        }
        db.Run(s =>
        {
            var index = s.Prompts.FindIndex(x => x.Id == prompt.Id && x.RetryRemovalAt == prompt.RetryRemovalAt);
            if (index >= 0) s.Prompts[index] = s.Prompts[index] with
                { Removed = removed, RemovalUnavailable = unavailable, RetryRemovalAt = retry };
            return true;
        });
        return unavailable;
    }
}

internal sealed class PromptCleanupWorker(ImageDatabase db, ITelegramGateway telegram, ILogger<PromptCleanupWorker> logger) : BackgroundService
{
    private readonly PromptCleanup cleanup = new(db, telegram);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(10);
            try
            {
                if (await cleanup.RemoveClosedAsync(null, stoppingToken)) delay = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Telegram prompt cleanup failed: {Type}", ex.GetType().Name); }
            await Task.Delay(delay, stoppingToken);
        }
    }
}
