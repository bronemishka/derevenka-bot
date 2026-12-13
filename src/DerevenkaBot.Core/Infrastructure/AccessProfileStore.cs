using DerevenkaBot.Core.Domain;

namespace DerevenkaBot.Core.Infrastructure;

public sealed class AccessProfileStore(ImageDatabase db)
{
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
