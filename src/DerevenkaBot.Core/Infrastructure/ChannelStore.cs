using System.Text.Json;
using DerevenkaBot.Core.Domain;
using Microsoft.Data.Sqlite;

namespace DerevenkaBot.Core.Infrastructure;

public sealed class ChannelStore(ImageDatabase db, long ownerId)
{
    public ChannelProfile Profile()
    {
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        return Read(cmd);
    }

    private ChannelProfile Read(SqliteCommand cmd)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$owner", ownerId);
        cmd.CommandText = "SELECT Payload FROM ChannelProfiles WHERE OwnerId=$owner";
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<ChannelProfile>(json)! : new();
    }

    public ChannelProfile Configure(Func<ChannelProfile, ChannelProfile> change) => Update(change, null);

    public void Finish(long revision, string result, ChannelReaction? reaction = null) =>
        Update(p => p with
        {
            LastResult = result,
            Lore = reaction?.Memory.Length is > 0 and <= 1200 ? reaction.Memory : p.Lore,
            Recent = reaction == null ? p.Recent : p.Recent.Append(new ChannelMemory(
                reaction.Summary.Length <= 240 ? reaction.Summary : "", reaction.Comment)).TakeLast(6).ToList()
        }, revision);

    private ChannelProfile Update(Func<ChannelProfile, ChannelProfile> change, long? expected)
    {
        using var connection = db.OpenConnection();
        using var tx = connection.BeginTransaction(deferred: false);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        var current = Read(cmd);
        if (expected != null && current.Revision != expected) return current;
        var next = change(current);
        if (next == current) return current;
        if (expected == null)
        {
            next = next with { Revision = current.Revision + 1 };
            if (next.ChannelId != current.ChannelId || next.EnabledFrom == null && current.EnabledFrom != null)
            {
                cmd.CommandText = "UPDATE ChannelPosts SET Payload=NULL WHERE OwnerId=$owner AND Payload IS NOT NULL";
                cmd.ExecuteNonQuery();
            }
        }
        cmd.CommandText = """
            INSERT INTO ChannelProfiles(OwnerId,Payload) VALUES($owner,$data)
            ON CONFLICT(OwnerId) DO UPDATE SET Payload=excluded.Payload
            """;
        cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(next));
        cmd.ExecuteNonQuery();
        tx.Commit();
        return next;
    }

    public bool Enqueue(long channelId, long chatId, ChannelPart part, string? album, long sentAt,
        DateTimeOffset now, bool preview = false)
    {
        if (ownerId <= 0 || part.MessageId <= 0 || (preview ? chatId != ownerId : chatId >= 0 || channelId >= 0)) return false;
        using var connection = db.OpenConnection();
        using var tx = connection.BeginTransaction(deferred: false);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        var profile = Read(cmd);
        if (!preview && (profile.ChannelId != channelId || profile.EnabledFrom is not long start ||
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

    public (ChannelPost Post, ChannelProfile Profile)? Claim(DateTimeOffset now)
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
        var profile = Read(cmd);
        tx.Commit();
        if (expired || (!post.Preview && (profile.ChannelId != post.ChannelId || profile.EnabledFrom == null))) return null;
        return (post, profile);
    }
}
