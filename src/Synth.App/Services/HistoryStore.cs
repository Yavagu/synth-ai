using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Synth.Services;

internal sealed record Turn(string Question, string Answer, string Model, string Endpoint, DateTimeOffset Time);
internal sealed record ChatItem(long Id, Turn Turn, byte[]? Image);
internal sealed record ChatHeader(string Id, string Title);
internal sealed record Page(List<ChatItem> Items, bool HasOlder);

internal sealed class HistoryStore
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(Preferences.Folder, "history.db"),
        Pooling = true,
        DefaultTimeout = 5
    }.ToString();

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    public Task InitializeAsync() => Task.Run(() =>
    {
        Directory.CreateDirectory(Preferences.Folder);
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS chats(id TEXT PRIMARY KEY, title BLOB NOT NULL, updated INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS turns(id INTEGER PRIMARY KEY, chat TEXT NOT NULL, body BLOB NOT NULL, image BLOB);
            CREATE INDEX IF NOT EXISTS by_chat ON turns(chat, id);
            CREATE INDEX IF NOT EXISTS by_date ON chats(updated);
            """;
        cmd.ExecuteNonQuery();
    });

    public Task<List<ChatHeader>> ListAsync(int skip = 0) => Task.Run(() =>
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id,title FROM chats ORDER BY updated DESC LIMIT 50 OFFSET $skip";
        cmd.Parameters.AddWithValue("$skip", skip);
        using var reader = cmd.ExecuteReader();
        List<ChatHeader> result = [];
        while (reader.Read())
        {
            string title;
            try { title = Encoding.UTF8.GetString(AccountData.Unprotect((byte[])reader[1])); }
            catch (System.Security.Cryptography.CryptographicException) { title = "Locked conversation"; }
            result.Add(new(reader.GetString(0), title));
        }
        return result;
    });

    public Task AppendAsync(string id, Turn turn, byte[]? image) => Task.Run(() =>
    {
        var title = string.Join(' ', turn.Question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (title.Length > 90) title = title[..90] + "â€¦";
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO chats VALUES ($id,$title,$now)
                ON CONFLICT(id) DO UPDATE SET updated=excluded.updated;
            INSERT INTO turns(chat,body,image) VALUES ($id,$body,$image);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$now", turn.Time.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$title", AccountData.Protect(Encoding.UTF8.GetBytes(title)));
        cmd.Parameters.AddWithValue("$body", AccountData.Protect(JsonSerializer.SerializeToUtf8Bytes(turn)));
        cmd.Parameters.AddWithValue("$image", image is null ? DBNull.Value : AccountData.Protect(image));
        cmd.ExecuteNonQuery();
        transaction.Commit();
    });

    public Task<Page> LoadAsync(string chat, long before = long.MaxValue) => Task.Run(() =>
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        const int limit = 12;
        cmd.CommandText = "SELECT id,body,image FROM turns WHERE chat=$id AND id<$before ORDER BY id DESC LIMIT 13";
        cmd.Parameters.AddWithValue("$id", chat);
        cmd.Parameters.AddWithValue("$before", before);
        using var reader = cmd.ExecuteReader();
        List<ChatItem> items = [];
        while (items.Count < limit && reader.Read())
        {
            var body = AccountData.Unprotect((byte[])reader[1]);
            var turn = JsonSerializer.Deserialize<Turn>(body) ?? throw new InvalidDataException();
            var image = reader.IsDBNull(2) ? null : AccountData.Unprotect((byte[])reader[2]);
            items.Add(new(reader.GetInt64(0), turn, image));
        }
        items.Reverse();
        return new Page(items, reader.Read());
    });

    public Task DeleteAsync(string? chat) => Task.Run(() =>
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "DELETE FROM turns WHERE $id IS NULL OR chat=$id; DELETE FROM chats WHERE $id IS NULL OR id=$id;";
        cmd.Parameters.AddWithValue("$id", (object?)chat ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        transaction.Commit();
    });
}

