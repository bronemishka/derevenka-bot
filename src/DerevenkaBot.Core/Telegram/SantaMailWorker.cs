using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Telegram.Bot.Exceptions;

namespace DerevenkaBot.Core.Telegram;

public sealed class SantaMailWorker(ImageDatabase db, ITelegramGateway telegram, ILogger<SantaMailWorker> logger) : BackgroundService
{
    private readonly SantaStore store = new(db);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await ProcessOneAsync(stoppingToken)) await Task.Delay(1500, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning("Santa delivery unavailable: {Type}", ex.GetType().Name);
                await Task.Delay(3000, stoppingToken);
            }
        }
    }

    public async Task<bool> ProcessOneAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var delivery = store.Claim(DateTimeOffset.UtcNow);
        if (delivery == null) return false;
        var game = store.Find(delivery.Code);
        var letter = delivery.Letter;
        if (game?.Player(letter.UserId) == null || game.Stage == SantaStage.Closed)
        {
            store.Finish(delivery);
            return true;
        }
        try
        {
            await telegram.ShowCardAsync(letter.UserId, SantaCards.Delivery(game, letter), null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var api = ex as ApiRequestException;
            var delay = api?.Parameters?.RetryAfter ?? Math.Min(3600, 5 << Math.Min(delivery.Attempt, 9));
            var permanent = api?.ErrorCode is 400 or 403 || delivery.Attempt >= 12;
            store.Finish(delivery, permanent ? null : DateTimeOffset.UtcNow.AddSeconds(delay));
            logger.LogWarning("Santa notification failed: {Type}, status {Status}", ex.GetType().Name, api?.ErrorCode);
            if (api?.ErrorCode == 429) await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, delay)), ct);
            return true;
        }
        store.Finish(delivery);
        return true;
    }
}
