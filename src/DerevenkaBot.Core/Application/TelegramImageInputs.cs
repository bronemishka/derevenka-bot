using DerevenkaBot.Core.Domain;
using DerevenkaBot.Core.Infrastructure;

namespace DerevenkaBot.Core.Application;

public sealed class TelegramImageInputs(ImageDatabase db, ImageOptions options, IImageAssetStore assets, ITelegramGateway telegram)
{
    // Telegram delivers each album member as a separate message, with no end-of-album update.
    private static readonly TimeSpan AlbumQuietPeriod = TimeSpan.FromSeconds(3);

    public string ForReply(Actor actor, int messageId, string? albumId, InputFile file)
    {
        if (albumId != null)
        {
            var album = db.Run(s => s.Uploads.Find(x => x.AlbumId == albumId && x.Owner.ChatId == actor.ChatId &&
                (!actor.IsPrivate || x.Owner == actor) && x.ExpiresAt > DateTimeOffset.UtcNow &&
                x.Files.TryGetValue(messageId, out var member) && member?.FileId == file.FileId));
            if (album != null) return album.Id;
        }
        return Remember(actor, messageId, null, file).Key;
    }

    public (string Key, bool First, bool Late) Remember(Actor actor, int messageId, string? albumId, InputFile? file,
        string? draftUpdateKey = null, bool bufferOnly = false)
        => db.Run(s =>
        {
            var now = DateTimeOffset.UtcNow;
            var actorKey = DatabaseState.ActorKey(actor);
            var key = albumId == null ? $"file:{actorKey}:{messageId}" : $"album:{actorKey}:{albumId}";
            var draft = s.Drafts.Find(x => x.Id == actorKey);
            if (draftUpdateKey != null)
            {
                if (s.Updates.Any(x => x.Id == draftUpdateKey)) return (key, false, false);
                s.Updates.Add(new(draftUpdateKey));
            }
            if (draftUpdateKey != null && albumId == null)
            {
                var previous = s.Uploads.Find(x => x.Owner == actor && x.Id.StartsWith("photos:", StringComparison.Ordinal) &&
                    x.Files.ContainsKey(messageId));
                if (previous != null) return (previous.Id, false, false);
                key = draft?.ExpiresAt > now && draft.UploadKey?.StartsWith("photos:", StringComparison.Ordinal) == true
                    ? draft.UploadKey : $"photos:{actorKey}:{messageId}";
            }
            var upload = s.Uploads.Find(x => x.Id == key);
            if (upload == null)
            {
                upload = new ImageUpload { Id = key, Owner = actor, AlbumId = albumId };
                s.Uploads.Add(upload);
            }
            var first = !upload.Handled && !bufferOnly;
            if (first) upload.Handled = true;
            if (!upload.Files.ContainsKey(messageId))
            {
                if (upload.Sealed) return (key, false, true);
                // One excess entry is enough to reject an oversized set even if the configured limit changes.
                if (upload.Files.Count <= ImageOptions.MaximumInputImages) upload.Files.Add(messageId, file);
                upload.ReadyAt = albumId == null ? now : now + AlbumQuietPeriod;
                upload.ExpiresAt = now.AddMinutes(options.DraftMinutes);
                if (upload.AlbumId != null)
                {
                    foreach (var job in s.Jobs.Where(j => j.Status == JobStatus.Queued &&
                                 s.Generations.Any(g => g.Id == j.GenerationId && g.UploadKey == key)))
                        job.NextAttemptAt = upload.ReadyAt;
                }
            }
            if (draftUpdateKey != null && (first || draft?.UploadKey == key && draft.ExpiresAt > now))
            {
                var updated = new Draft(actorKey, Guid.Empty, upload.ExpiresAt) { UploadKey = key };
                if (draft != null) s.Drafts[s.Drafts.IndexOf(draft)] = updated; else s.Drafts.Add(updated);
            }
            return (key, first, false);
        });

    public async Task<List<Guid>> SaveInputsAsync(ImageJob job, string leaseOwner, string uploadKey, CancellationToken ct)
    {
        var upload = db.Run(s => s.Uploads.Find(x => x.Id == uploadKey && x.Owner.ChatId == job.Actor.ChatId &&
            (!job.Actor.IsPrivate || x.Owner == job.Actor)))
            ?? throw new ProviderException("input_file");
        if (upload.Files.Count > options.MaxInputImages) throw new ProviderException("input_count");
        if (upload.AlbumId != null && upload.Files.Count < 2) throw new ProviderException("input_incomplete");
        var files = upload.Files.Values.OfType<InputFile>().ToList();
        if (files.Count == 0 || files.Count != upload.Files.Count) throw new ProviderException("input_file");

        var saved = new List<Guid>();
        var assigned = false;
        try
        {
            foreach (var file in files)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    await using var stream = await telegram.DownloadAsync(file, timeout.Token);
                    saved.Add((await assets.SaveAsync(stream, file.MimeType, timeout.Token)).Id);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                { throw new ProviderException("input_file"); }
            }
            assigned = db.Run(s =>
            {
                if (!s.Jobs.Any(j => j.Id == job.Id && j.LeaseOwner == leaseOwner && j.Status == JobStatus.Generating)) return false;
                var generation = s.Generations.Single(g => g.Id == job.GenerationId);
                foreach (var id in saved)
                {
                    var index = s.Assets.FindIndex(a => a.Id == id);
                    s.Assets[index] = s.Assets[index] with { Owner = job.Actor };
                }
                generation.InputAssets = saved;
                generation.UploadKey = null;
                return true;
            });
            if (!assigned) throw new InvalidOperationException("lease_lost");
            return saved;
        }
        finally
        {
            if (!assigned)
                foreach (var id in saved) await assets.DeleteAsync(id, CancellationToken.None);
        }
    }
}
