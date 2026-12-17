using System.Text.Json;
using DerevenkaBot.Core.Domain;
using Microsoft.Data.Sqlite;

namespace DerevenkaBot.Core.Infrastructure;

public sealed class ChannelStore(ImageDatabase db, long ownerId)
{
    public ChannelDirectory Directory()
    {
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        return Read(cmd);
    }

    private ChannelDirectory Read(SqliteCommand cmd)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$owner", ownerId);
        cmd.CommandText = "SELECT Payload FROM ChannelProfiles WHERE OwnerId=$owner";
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<ChannelDirectory>(json)! : new();
    }

    // Selecting a card is only navigation. Jobs always use the source channel on the Telegram update.
    public ChannelDirectory Select(long channelId) => Update(d =>
    {
        if (d.Find(channelId) == null || d.SelectedId == channelId) return false;
        d.SelectedId = channelId;
        return true;
    });

    public ChannelDirectory Connect(long channelId, string title, long since)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(channelId, 0);
        return Update(d =>
        {
            var old = d.Find(channelId);
            var p = old ?? new ChannelProfile { ChannelId = channelId };
            d.SelectedId = channelId;
            var updated = p with { Title = string.IsNullOrWhiteSpace(title) ? p.Title : title, EnabledFrom = p.EnabledFrom ?? since };
            if (updated != old)
            {
                updated = updated with { Revision = ++d.Revision };
                if (old == null) d.Channels.Add(updated);
                else d.Channels[d.Channels.IndexOf(old)] = updated;
            }
            return true;
        });
    }

    public ChannelDirectory Configure(ChannelProfile original, Func<ChannelProfile, ChannelProfile> change) =>
        Update(d =>
        {
            var p = d.Find(original.ChannelId);
            if (p == null || p.Revision != original.Revision) return false;
            var updated = change(p);
            if (updated.ChannelId != p.ChannelId) throw new InvalidOperationException("channel_id_changed");
            d.SelectedId = p.ChannelId;
            if (updated != p)
                d.Channels[d.Channels.IndexOf(p)] = updated with { Revision = ++d.Revision };
            return true;
        });

    public ChannelDirectory Remove(ChannelProfile original) => Update(d =>
    {
        var p = d.Find(original.ChannelId);
        if (p == null || p.Revision != original.Revision) return false;
        d.Channels.Remove(p);
        if (d.SelectedId == p.ChannelId) d.SelectedId = d.Channels.FirstOrDefault()?.ChannelId ?? 0;
        d.Revision++;
        return true;
    });

    public ChannelDirectory SetMemory(string lore, bool forgetRecent = false, long? expectedRevision = null) => Update(d =>
    {
        if (expectedRevision != null && expectedRevision != d.Revision) return false;
        d.Lore = lore;
        d.Revision++;
        for (var i = 0; i < d.Channels.Count; i++)
        {
            var p = d.Channels[i];
            d.Channels[i] = p with { Revision = d.Revision, Recent = forgetRecent ? [] : p.Recent };
        }
        return true;
    });

    public bool IsCurrent(ChannelProfile original) => original.ChannelId == 0 ||
        Directory().Find(original.ChannelId)?.Revision == original.Revision;

    public void Finish(ChannelProfile original, string result, ChannelReaction? reaction = null) => Update(d =>
    {
        var p = d.Find(original.ChannelId);
        if (p == null || p.Revision != original.Revision) return false;
        if (reaction?.Memory.Length is > 0 and <= 1200) d.Lore = reaction.Memory;
        d.Channels[d.Channels.IndexOf(p)] = p with
        {
            LastResult = result,
            Recent = reaction == null ? p.Recent : p.Recent.Append(new ChannelMemory(
                reaction.Summary.Length <= 240 ? reaction.Summary : "", reaction.Comment)).TakeLast(6).ToList()
        };
        return true;
    });

    private ChannelDirectory Update(Func<ChannelDirectory, bool> change)
    {
        using var connection = db.OpenConnection();
        using var tx = connection.BeginTransaction(deferred: false);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        var next = Read(cmd);
        var previous = next.Channels.ToDictionary(p => p.ChannelId);
        if (!change(next)) return next;
        foreach (var current in next.Channels)
            if (current.EnabledFrom != null || previous.GetValueOrDefault(current.ChannelId)?.EnabledFrom == null)
                previous.Remove(current.ChannelId);
        // Only removed or newly paused channels lose pending work.
        foreach (var old in previous.Values)
        {
            cmd.CommandText = """
                UPDATE ChannelPosts SET Payload=NULL WHERE OwnerId=$owner AND Payload IS NOT NULL
                    AND json_extract(Payload,'$.ChannelId')=$channel
                """;
            cmd.Parameters.AddWithValue("$channel", old.ChannelId);
            cmd.ExecuteNonQuery();
            cmd.Parameters.RemoveAt("$channel");
        }
        Save(cmd, next);
        tx.Commit();
        return next;
    }

    private static void Save(SqliteCommand cmd, ChannelDirectory directory)
    {
        cmd.CommandText = """
            INSERT INTO ChannelProfiles(OwnerId,Payload) VALUES($owner,$data)
            ON CONFLICT(OwnerId) DO UPDATE SET Payload=excluded.Payload
            """;
        cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(directory));
        cmd.ExecuteNonQuery();
        cmd.Parameters.RemoveAt("$data");
    }

    public bool Enqueue(long channelId, long chatId, ChannelPart part, string? album, long sentAt,
        DateTimeOffset now, bool preview = false, string? sourceTitle = null)
    {
        if (ownerId <= 0 || part.MessageId <= 0 || (preview ? chatId != ownerId : chatId >= 0 || channelId >= 0)) return false;
        using var connection = db.OpenConnection();
        using var tx = connection.BeginTransaction(deferred: false);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        var directory = Read(cmd);
        var profile = directory.Find(channelId);
        if (preview && channelId != 0 && profile == null) return false;
        if (!preview && (profile?.EnabledFrom is not long start ||
            sentAt < start || sentAt < now.AddHours(-1).ToUnixTimeSeconds())) return false;

        var key = album == null ? $"{chatId}:post:{part.MessageId}" : $"{chatId}:album:{album}";
        cmd.CommandText = "SELECT Payload FROM ChannelPosts WHERE OwnerId=$owner AND PostKey=$key";
        cmd.Parameters.AddWithValue("$key", key);
        var previous = cmd.ExecuteScalar();
        // Keep a key after claiming, even if a late album member or redelivered update arrives.
        if (previous is DBNull) return false;
        var post = previous is string json ? JsonSerializer.Deserialize<ChannelPost>(json)! :
            new ChannelPost(channelId, chatId, preview, new());
        if (post.ChannelId != channelId || post.Parts.Count >= 10 || !post.Parts.TryAdd(part.MessageId, part)) return false;
        // Telegram supplies the current title even for channels initially connected by numeric ID.
        if (!preview && profile != null && !string.IsNullOrWhiteSpace(sourceTitle) && sourceTitle != profile.Title)
        {
            directory.Channels[directory.Channels.IndexOf(profile)] = profile with { Title = sourceTitle };
            Save(cmd, directory);
        }
        cmd.CommandText = """
            DELETE FROM ChannelPosts WHERE OwnerId=$owner AND Due<$cutoff;
            INSERT INTO ChannelPosts(OwnerId,PostKey,Due,Payload) VALUES($owner,$key,$due,$data)
            ON CONFLICT(OwnerId,PostKey) DO UPDATE SET Due=excluded.Due, Payload=excluded.Payload
            """;
        cmd.Parameters.AddWithValue("$cutoff", now.AddDays(-2).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$due", now.AddSeconds(album == null ? 0 : 3).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(post));
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    public (ChannelPost Post, ChannelProfile Profile, string Lore)? Claim(DateTimeOffset now)
    {
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.Parameters.AddWithValue("$owner", ownerId);
        cmd.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        cmd.CommandText = """
            SELECT rowid,Payload,Due FROM ChannelPosts WHERE OwnerId=$owner AND Payload IS NOT NULL AND Due<=$now
            ORDER BY rowid LIMIT 1
            """;
        // Idle ticks only read the pending index. Re-read inside the write transaction before claiming.
        if (cmd.ExecuteScalar() == null) return null;
        using var tx = connection.BeginTransaction(deferred: false);
        cmd.Transaction = tx;
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        var id = reader.GetInt64(0);
        var post = JsonSerializer.Deserialize<ChannelPost>(reader.GetString(1))!;
        var expired = reader.GetInt64(2) < now.AddHours(-1).ToUnixTimeMilliseconds();
        reader.Close();
        // Consume before calling the paid provider. An uncertain request is never retried automatically.
        cmd.CommandText = "UPDATE ChannelPosts SET Payload=NULL WHERE rowid=$id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
        var directory = Read(cmd);
        var profile = post.Preview && post.ChannelId == 0 ? new ChannelProfile() : directory.Find(post.ChannelId);
        tx.Commit();
        if (expired || profile == null || !post.Preview && profile.EnabledFrom == null) return null;
        return (post, profile, directory.Lore);
    }
}
