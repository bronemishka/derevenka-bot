using System.Text.Json;
using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Domain;
using Microsoft.Data.Sqlite;

namespace DerevenkaBot.Core.Infrastructure;

public sealed class DatabaseState
{
    public List<ImageSession> Sessions { get; set; } = [];
    public List<ActiveSession> Active { get; set; } = [];
    public List<ImageGeneration> Generations { get; set; } = [];
    public List<StoredAsset> Assets { get; set; } = [];
    public List<TelegramMessage> Messages { get; set; } = [];
    public List<ImageJob> Jobs { get; set; } = [];
    public List<UsageRecord> Usage { get; set; } = [];
    public List<Draft> Drafts { get; set; } = [];
    public List<HandledUpdate> Updates { get; set; } = [];
    public List<AccessGrant> AccessGrants { get; set; } = [];
    public List<PromptReply> Prompts { get; set; } = [];
    public List<AccessRequest> AccessRequests { get; set; } = [];
    public List<ChatConversation> Chats { get; set; } = [];
    public List<ChatRequest> ChatRequests { get; set; } = [];
    public List<ImageUpload> Uploads { get; set; } = [];
    public static string ActorKey(Actor actor) => $"{actor.ChatId}:{actor.UserId}";
}
public sealed record HandledUpdate(string Id);
public sealed record AccessGrant(string Id, string Kind, long TargetId, bool Allowed, long GrantedBy, DateTimeOffset UpdatedAt);

// Small-group repository: an immediate SQLite transaction serializes reservations, leases and session changes.
// Payloads are versioned by schema migration; no prompt or image bytes are written to logs.
public sealed class ImageDatabase(ImageOptions options)
{
    private string ConnectionString
    {
        get
        {
            Directory.CreateDirectory(options.StoragePath);
            return new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(options.StoragePath, "images.db"), DefaultTimeout = 30 }.ToString();
        }
    }
    internal SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        return connection;
    }
    public void Migrate()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE IF NOT EXISTS ImageSchema(Version INTEGER PRIMARY KEY);";
        command.ExecuteNonQuery();
        using var tx = connection.BeginTransaction(deferred: false);
        command.Transaction = tx;
        foreach (var table in Tables)
        {
            command.CommandText = $"CREATE TABLE IF NOT EXISTS {table}(Id TEXT PRIMARY KEY, Payload TEXT NOT NULL CHECK(json_valid(Payload)));";
            command.ExecuteNonQuery();
        }
        command.CommandText = """
            CREATE UNIQUE INDEX IF NOT EXISTS IX_ImageJobs_Key ON ImageJobs(json_extract(Payload,'$.IdempotencyKey'));
            CREATE INDEX IF NOT EXISTS IX_ImageJobs_Status ON ImageJobs(json_extract(Payload,'$.Status'),json_extract(Payload,'$.NextAttemptAt'));
            CREATE INDEX IF NOT EXISTS IX_ImageGenerations_Session ON ImageGenerations(json_extract(Payload,'$.SessionId'));
            INSERT OR IGNORE INTO ImageSchema VALUES(1);
            INSERT OR IGNORE INTO ImageSchema VALUES(2);
            INSERT OR IGNORE INTO ImageSchema VALUES(3);
            INSERT OR IGNORE INTO ImageSchema VALUES(4);
            INSERT OR IGNORE INTO ImageSchema VALUES(5);
            INSERT OR IGNORE INTO ImageSchema VALUES(6);
            INSERT OR IGNORE INTO ImageSchema VALUES(7);
            CREATE INDEX IF NOT EXISTS IX_ImagePrompts_Removal ON ImagePromptReplies(julianday(json_extract(Payload,'$.ExpiresAt')))
                WHERE coalesce(json_extract(Payload,'$.Removed'),0)=0;
            INSERT OR IGNORE INTO ImageSchema VALUES(8);
            CREATE UNIQUE INDEX IF NOT EXISTS IX_ImageAccessRequests_PendingUser ON ImageAccessRequests(json_extract(Payload,'$.Applicant.UserId')) WHERE json_extract(Payload,'$.Status')=0;
            CREATE TABLE IF NOT EXISTS ImageAccessProfiles(
                UserId INTEGER PRIMARY KEY CHECK(UserId > 0), DisplayName TEXT NOT NULL DEFAULT '', Username TEXT,
                Verified INTEGER NOT NULL DEFAULT 0, LookupAfter INTEGER NOT NULL DEFAULT 0);
            INSERT OR IGNORE INTO ImageSchema VALUES(9);
            CREATE TABLE IF NOT EXISTS SantaGames(Code TEXT PRIMARY KEY, Payload TEXT NOT NULL CHECK(json_valid(Payload)));
            CREATE TABLE IF NOT EXISTS SantaActions(Id TEXT PRIMARY KEY, GameCode TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS SantaMail(
                Id INTEGER PRIMARY KEY AUTOINCREMENT, GameCode TEXT NOT NULL, UserId INTEGER NOT NULL,
                Kind INTEGER NOT NULL, Body TEXT NOT NULL, Due INTEGER NOT NULL DEFAULT 0, Attempts INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS IX_SantaMail_Due ON SantaMail(Due);
            INSERT OR IGNORE INTO ImageSchema VALUES(10);
            CREATE TABLE IF NOT EXISTS ChannelProfiles(OwnerId INTEGER PRIMARY KEY, Payload TEXT NOT NULL CHECK(json_valid(Payload)));
            CREATE TABLE IF NOT EXISTS ChannelPosts(
                OwnerId INTEGER NOT NULL, PostKey TEXT NOT NULL, Due INTEGER NOT NULL, Payload TEXT,
                PRIMARY KEY(OwnerId,PostKey));
            CREATE INDEX IF NOT EXISTS IX_ChannelPosts_Pending ON ChannelPosts(OwnerId,Due) WHERE Payload IS NOT NULL;
            INSERT OR IGNORE INTO ImageSchema VALUES(11);
            UPDATE ChannelProfiles SET Payload=json_object(
                'SelectedId',coalesce(json_extract(Payload,'$.ChannelId'),0),
                'Revision',coalesce(json_extract(Payload,'$.Revision'),0),
                'Lore',coalesce(json_extract(Payload,'$.Lore'),''),
                'Channels',json(CASE WHEN json_extract(Payload,'$.ChannelId')<0
                    THEN json_array(json_remove(Payload,'$.Lore')) ELSE '[]' END))
            WHERE json_type(Payload,'$.Channels') IS NULL;
            INSERT OR IGNORE INTO ImageSchema VALUES(12);
            """;
        command.ExecuteNonQuery();
        tx.Commit();
    }
    private static readonly string[] Tables = ["ImageSessions", "ImageActiveSessions", "ImageGenerations", "ImageAssets",
        "ImageTelegramMessages", "ImageJobs", "ImageUsage", "ImageDrafts", "ImageUpdates", "ImageAccessGrants", "ImagePromptReplies", "ImageAccessRequests", "ImageChats", "ImageChatRequests", "ImageUploads"];

    // Reserve one closed prompt without loading or rewriting chat history on every cleanup tick.
    public PromptReply? ClaimClosedPrompt(Actor? actor, string? promptId, DateTimeOffset now)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE ImagePromptReplies SET Payload=json_set(Payload,'$.RetryRemovalAt',$lease)
            WHERE Id=(
                SELECT Id FROM ImagePromptReplies
                WHERE coalesce(json_extract(Payload,'$.Removed'),0)=0
                  AND coalesce(json_extract(Payload,'$.RemovalUnavailable'),0)=0
                  AND julianday(json_extract(Payload,'$.ExpiresAt'))<=julianday($now)
                  AND coalesce(julianday(json_extract(Payload,'$.RetryRemovalAt')),0)<=julianday($now)
                  AND ($id IS NULL OR Id=$id)
                  AND ($chat IS NULL OR (json_extract(Payload,'$.Owner.ChatId')=$chat AND json_extract(Payload,'$.Owner.UserId')=$user))
                  AND ($id IS NOT NULL OR julianday(coalesce(json_extract(Payload,'$.SentAt'),json_extract(Payload,'$.ExpiresAt'))) > julianday($now)-2)
                ORDER BY julianday(json_extract(Payload,'$.ExpiresAt')) DESC LIMIT 1
            ) RETURNING Payload
            """;
        cmd.Parameters.AddWithValue("$now", now.ToString("O"));
        cmd.Parameters.AddWithValue("$lease", now.AddMinutes(2).ToString("O"));
        cmd.Parameters.AddWithValue("$id", (object?)promptId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$chat", (object?)actor?.ChatId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$user", (object?)actor?.UserId ?? DBNull.Value);
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<PromptReply>(json) : null;
    }
    public T Run<T>(Func<DatabaseState, T> action)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var tx = connection.BeginTransaction(deferred: false);
        List<TItem> Read<TItem>(string table)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT Payload FROM {table}";
            using var reader = cmd.ExecuteReader();
            var result = new List<TItem>();
            while (reader.Read()) result.Add(JsonSerializer.Deserialize<TItem>(reader.GetString(0))!);
            return result;
        }
        var state = new DatabaseState
        {
            Sessions = Read<ImageSession>(Tables[0]), Active = Read<ActiveSession>(Tables[1]),
            Generations = Read<ImageGeneration>(Tables[2]), Assets = Read<StoredAsset>(Tables[3]),
            Messages = Read<TelegramMessage>(Tables[4]), Jobs = Read<ImageJob>(Tables[5]),
            Usage = Read<UsageRecord>(Tables[6]), Drafts = Read<Draft>(Tables[7]), Updates = Read<HandledUpdate>(Tables[8]),
            AccessGrants = Read<AccessGrant>(Tables[9]), Prompts = Read<PromptReply>(Tables[10]), AccessRequests = Read<AccessRequest>(Tables[11]),
            Chats = Read<ChatConversation>(Tables[12]), ChatRequests = Read<ChatRequest>(Tables[13]), Uploads = Read<ImageUpload>(Tables[14])
        };
        var result = action(state);
        void Write<TItem>(string table, IEnumerable<TItem> items, Func<TItem, string> key)
        {
            foreach (var item in items)
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"INSERT INTO {table}(Id,Payload) VALUES($id,$payload) ON CONFLICT(Id) DO UPDATE SET Payload=excluded.Payload";
                cmd.Parameters.AddWithValue("$id", key(item));
                cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(item));
                cmd.ExecuteNonQuery();
            }
        }
        Write(Tables[0], state.Sessions, x => x.Id.ToString()); Write(Tables[1], state.Active, x => x.Id);
        Write(Tables[2], state.Generations, x => x.Id.ToString()); Write(Tables[3], state.Assets, x => x.Id.ToString());
        Write(Tables[4], state.Messages, x => x.Id); Write(Tables[5], state.Jobs, x => x.Id.ToString());
        Write(Tables[6], state.Usage, x => x.Id.ToString()); Write(Tables[7], state.Drafts, x => x.Id);
        Write(Tables[8], state.Updates, x => x.Id);
        Write(Tables[9], state.AccessGrants, x => x.Id);
        Write(Tables[10], state.Prompts, x => x.Id);
        Write(Tables[11], state.AccessRequests, x => x.Id.ToString());
        Write(Tables[12], state.Chats, x => x.Id);
        Write(Tables[13], state.ChatRequests, x => x.Id);
        foreach (var upload in state.Uploads.Where(x => x.ExpiresAt <= DateTimeOffset.UtcNow &&
                     !state.Generations.Any(g => g.UploadKey == x.Id && state.Jobs.Any(j => j.GenerationId == g.Id &&
                         j.Status is JobStatus.Queued or JobStatus.Generating))).ToList())
        {
            using var delete = connection.CreateCommand();
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM ImageUploads WHERE Id=$id";
            delete.Parameters.AddWithValue("$id", upload.Id);
            delete.ExecuteNonQuery();
            state.Uploads.Remove(upload);
        }
        Write(Tables[14], state.Uploads, x => x.Id);
        tx.Commit();
        return result;
    }
}
