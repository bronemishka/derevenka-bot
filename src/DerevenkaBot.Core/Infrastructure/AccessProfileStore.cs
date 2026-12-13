using DerevenkaBot.Core.Domain;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace DerevenkaBot.Core.Infrastructure;

public sealed class AccessProfileStore(ImageDatabase db)
{
    // A persisted grant (including a revocation) takes precedence over AllowedUsers.
    private const string AllowedUsers = """
        WITH personal(id, enabled) AS (
            SELECT json_extract(Payload,'$.TargetId'), json_extract(Payload,'$.Allowed') FROM ImageAccessGrants
            WHERE json_extract(Payload,'$.Kind')='user'
        ), allowed(id) AS (
            SELECT id FROM personal WHERE enabled AND id>0
            UNION SELECT c.value FROM json_each($configured) c WHERE c.value>0
                AND NOT EXISTS (SELECT 1 FROM personal WHERE id=c.value)
        )
        """;

    private static SqliteCommand ForAllowed(SqliteConnection connection, long[] configured, string query)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = AllowedUsers + "\n" + query;
        cmd.Parameters.AddWithValue("$configured", JsonSerializer.Serialize(configured));
        return cmd;
    }

    internal void SeedFromRequests(long[] configured)
    {
        using var connection = db.OpenConnection();
        using var cmd = ForAllowed(connection, configured, """
            , requests AS (
                SELECT json_extract(Payload,'$.Applicant.UserId') AS id,
                    trim(coalesce(json_extract(Payload,'$.DisplayName'),'')) AS name,
                    nullif(ltrim(trim(json_extract(Payload,'$.Username')),'@'),'') AS handle,
                    row_number() OVER (PARTITION BY json_extract(Payload,'$.Applicant.UserId')
                        ORDER BY julianday(json_extract(Payload,'$.CreatedAt')) DESC, rowid DESC) AS latest
                FROM ImageAccessRequests
                WHERE coalesce(trim(json_extract(Payload,'$.DisplayName')),'')<>'' OR coalesce(trim(json_extract(Payload,'$.Username')),'')<>''
            )
            INSERT INTO ImageAccessProfiles(UserId, DisplayName, Username)
            SELECT a.id, coalesce(r.name,''), r.handle FROM allowed a LEFT JOIN requests r ON r.id=a.id AND r.latest=1
            WHERE true
            ON CONFLICT(UserId) DO UPDATE SET DisplayName=excluded.DisplayName, Username=excluded.Username
            WHERE NOT ImageAccessProfiles.Verified AND ImageAccessProfiles.DisplayName='' AND ImageAccessProfiles.Username IS NULL
                AND (excluded.DisplayName<>'' OR excluded.Username IS NOT NULL)
            """);
        cmd.ExecuteNonQuery();
    }

    internal (long UserId, long LeaseUntil)? ClaimDue(long[] configured)
    {
        var now = DateTimeOffset.UtcNow;
        var lease = now.AddMinutes(2).ToUnixTimeMilliseconds();
        using var connection = db.OpenConnection();
        using var cmd = ForAllowed(connection, configured, """
            UPDATE ImageAccessProfiles SET LookupAfter=$lease WHERE UserId=(
                SELECT UserId FROM ImageAccessProfiles JOIN allowed ON id=UserId
                WHERE LookupAfter<=$now ORDER BY LookupAfter, UserId LIMIT 1
            ) RETURNING UserId
            """);
        cmd.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$lease", lease);
        return cmd.ExecuteScalar() is long id ? (id, lease) : null;
    }

    internal bool FinishLookup(long[] configured, long id, long lease, TelegramUserProfile? profile, DateTimeOffset next)
    {
        using var connection = db.OpenConnection();
        using var cmd = ForAllowed(connection, configured, """
            UPDATE ImageAccessProfiles SET DisplayName=coalesce($name,DisplayName),
                Username=CASE WHEN $name IS NULL THEN Username ELSE $username END,
                Verified=CASE WHEN $name IS NULL THEN Verified ELSE 1 END, LookupAfter=$next
            WHERE UserId=$id AND LookupAfter=$lease AND UserId IN (SELECT id FROM allowed)
            """);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$lease", lease);
        cmd.Parameters.AddWithValue("$name", (object?)profile?.DisplayName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$username", (object?)profile?.Username ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$next", next.ToUnixTimeMilliseconds());
        return cmd.ExecuteNonQuery() != 0;
    }

    internal List<long> KnownGroups(long id)
    {
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT chat FROM (
                SELECT json_extract(Payload,'$.Actor.ChatId') AS chat FROM ImageChatRequests WHERE json_extract(Payload,'$.Actor.UserId')=$id
                UNION SELECT json_extract(Payload,'$.Actor.ChatId') FROM ImageJobs WHERE json_extract(Payload,'$.Actor.UserId')=$id
                UNION SELECT json_extract(Payload,'$.Owner.ChatId') FROM ImagePromptReplies WHERE json_extract(Payload,'$.Owner.UserId')=$id
                UNION SELECT json_extract(Payload,'$.Owner.ChatId') FROM ImageUploads WHERE json_extract(Payload,'$.Owner.UserId')=$id
            ) WHERE chat<0
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        var groups = new List<long>();
        while (reader.Read()) groups.Add(reader.GetInt64(0));
        return groups;
    }

    internal (int Total, int Known, int Handles) Counts(long[] configured)
    {
        using var connection = db.OpenConnection();
        using var cmd = ForAllowed(connection, configured, """
            SELECT count(*), count(CASE WHEN DisplayName<>'' OR Username IS NOT NULL THEN 1 END), count(Username)
            FROM allowed LEFT JOIN ImageAccessProfiles ON UserId=id
            """);
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    public void Remember(TelegramUserProfile profile, bool verified)
    {
        if (profile.UserId <= 0 || !profile.HasDetails) return;
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ImageAccessProfiles(UserId, DisplayName, Username, Verified, LookupAfter)
            VALUES($id, $name, $username, $verified, $next)
            ON CONFLICT(UserId) DO UPDATE SET DisplayName=excluded.DisplayName, Username=excluded.Username,
                Verified=excluded.Verified, LookupAfter=excluded.LookupAfter
            WHERE (excluded.Verified AND (NOT ImageAccessProfiles.Verified OR ImageAccessProfiles.DisplayName<>excluded.DisplayName
                OR ImageAccessProfiles.Username IS NOT excluded.Username OR ImageAccessProfiles.LookupAfter<=$soon))
               OR (NOT ImageAccessProfiles.Verified AND ImageAccessProfiles.DisplayName='' AND ImageAccessProfiles.Username IS NULL)
            """;
        var now = DateTimeOffset.UtcNow;
        cmd.Parameters.AddWithValue("$id", profile.UserId);
        cmd.Parameters.AddWithValue("$name", profile.DisplayName);
        cmd.Parameters.AddWithValue("$username", (object?)profile.Username ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$verified", verified);
        cmd.Parameters.AddWithValue("$next", verified ? now.AddDays(7).ToUnixTimeMilliseconds() : 0L);
        cmd.Parameters.AddWithValue("$soon", now.AddDays(1).ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }

    public Dictionary<long, TelegramUserProfile> ReadKnown()
    {
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT UserId, DisplayName, Username FROM ImageAccessProfiles WHERE DisplayName<>'' OR Username IS NOT NULL";
        using var reader = cmd.ExecuteReader();
        var profiles = new Dictionary<long, TelegramUserProfile>();
        while (reader.Read())
        {
            var profile = new TelegramUserProfile(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
            profiles.Add(profile.UserId, profile);
        }
        return profiles;
    }
}
