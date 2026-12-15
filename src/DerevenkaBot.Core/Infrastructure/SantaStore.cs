using System.Text.Json;
using DerevenkaBot.Core.Domain;
using Microsoft.Data.Sqlite;

namespace DerevenkaBot.Core.Infrastructure;

public sealed record SantaResult(SantaGame? Game, string? Error = null);
public sealed record SantaLetter(long UserId, SantaMailKind Kind, string Body = "");
public sealed record SantaDelivery(long Id, string Code, SantaLetter Letter, int Attempt);

public sealed class SantaStore(ImageDatabase db)
{
    public SantaGame? Find(string code)
    {
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        return Read(cmd, code);
    }

    private static SantaGame? Read(SqliteCommand cmd, string code)
    {
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT Payload FROM SantaGames WHERE Code=$code";
        cmd.Parameters.AddWithValue("$code", code);
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SantaGame>(json) : null;
    }

    public List<SantaGame> Active(long userId)
    {
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Payload FROM SantaGames WHERE json_extract(Payload,'$.Stage')<>$closed
            AND (json_extract(Payload,'$.OwnerId')=$user OR EXISTS (
                SELECT 1 FROM json_each(Payload,'$.Players') WHERE json_extract(value,'$.Id')=$user))
            ORDER BY rowid DESC
            """;
        cmd.Parameters.AddWithValue("$user", userId);
        cmd.Parameters.AddWithValue("$closed", (int)SantaStage.Closed);
        using var reader = cmd.ExecuteReader();
        var games = new List<SantaGame>();
        while (reader.Read()) games.Add(JsonSerializer.Deserialize<SantaGame>(reader.GetString(0))!);
        return games;
    }

    // Keep the draw, its notifications and the Telegram update key in one immediate transaction.
    internal SantaResult Change(string key, string code, Func<SantaGame, List<SantaLetter>, string?> change, SantaGame? create = null)
    {
        using var connection = db.OpenConnection();
        using var tx = connection.BeginTransaction(deferred: false);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO SantaActions(Id, GameCode) VALUES($id, $code)";
        cmd.Parameters.AddWithValue("$id", key);
        cmd.Parameters.AddWithValue("$code", code);
        if (cmd.ExecuteNonQuery() == 0) return new(null, "Это действие уже выполнено. Открой /santa.");
        var game = create ?? Read(cmd, code);
        if (game == null || game.Stage == SantaStage.Closed) return new(null, "Эта игра недоступна.");
        var oldStage = game.Stage;
        var oldCount = game.Players.Count;
        var mail = new List<SantaLetter>();
        if (change(game, mail) is { } error) return new(null, error);
        game.Revision++;
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$code", code);
        cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(game));
        cmd.CommandText = create == null ? "UPDATE SantaGames SET Payload=$data WHERE Code=$code"
            : "INSERT INTO SantaGames(Code, Payload) VALUES($code, $data)";
        cmd.ExecuteNonQuery();
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$code", code);
        if (game.Stage == SantaStage.Closed)
        {
            cmd.CommandText = "DELETE FROM SantaMail WHERE GameCode=$code";
            cmd.ExecuteNonQuery();
        }
        else if (oldStage != game.Stage || game.Players.Count < oldCount)
        {
            cmd.CommandText = """
                DELETE FROM SantaMail WHERE GameCode=$code AND Kind=$reminder AND
                  ($drawn OR UserId NOT IN (SELECT json_extract(value,'$.Id') FROM json_each($players)))
                """;
            cmd.Parameters.AddWithValue("$reminder", (int)SantaMailKind.Reminder);
            cmd.Parameters.AddWithValue("$drawn", game.Stage == SantaStage.Drawn);
            cmd.Parameters.AddWithValue("$players", JsonSerializer.Serialize(game.Players));
            cmd.ExecuteNonQuery();
        }
        foreach (var letter in mail)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = "INSERT INTO SantaMail(GameCode,UserId,Kind,Body) VALUES($code,$user,$kind,$body)";
            cmd.Parameters.AddWithValue("$code", code);
            cmd.Parameters.AddWithValue("$user", letter.UserId);
            cmd.Parameters.AddWithValue("$kind", (int)letter.Kind);
            cmd.Parameters.AddWithValue("$body", letter.Body);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return new(game);
    }

    public SantaDelivery? Claim(DateTimeOffset now)
    {
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE SantaMail SET Due=$lease, Attempts=Attempts+1
            WHERE Id=(SELECT Id FROM SantaMail WHERE Due<=$now ORDER BY Due,Id LIMIT 1)
            RETURNING Id, GameCode, UserId, Kind, Body, Attempts
            """;
        cmd.Parameters.AddWithValue("$lease", now.AddMinutes(2).ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetString(1),
            new(reader.GetInt64(2), (SantaMailKind)reader.GetInt32(3), reader.GetString(4)), reader.GetInt32(5)) : null;
    }

    public void Finish(SantaDelivery delivery, DateTimeOffset? retry = null)
    {
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = retry == null ? "DELETE FROM SantaMail WHERE Id=$id AND Attempts=$attempt"
            : "UPDATE SantaMail SET Due=$retry WHERE Id=$id AND Attempts=$attempt";
        if (retry != null) cmd.Parameters.AddWithValue("$retry", retry.Value.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$id", delivery.Id);
        cmd.Parameters.AddWithValue("$attempt", delivery.Attempt);
        cmd.ExecuteNonQuery();
    }
}
