using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;

namespace ItemEyez.Web;

internal sealed record Account(string Provider, string Subject, string Name);

/// <summary>
/// A single VM owns the database. The account key always comes from the authenticated
/// principal. Conditional updates prevent one client overwriting another's newer work.
/// </summary>
internal sealed class InventoryStore(string directory)
{
    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(directory, "inventory.sqlite"),
        ForeignKeys = true,
        DefaultTimeout = 5,
    }.ToString();

    public const int SessionSeconds = 8 * 60 * 60;

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    public void Initialize()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS inventories (
                provider TEXT NOT NULL,
                subject TEXT NOT NULL,
                version TEXT NOT NULL,
                payload TEXT NOT NULL,
                PRIMARY KEY (provider, subject)
            );
            CREATE TABLE IF NOT EXISTS desktop_sessions (
                digest TEXT PRIMARY KEY,
                provider TEXT NOT NULL,
                subject TEXT NOT NULL,
                name TEXT NOT NULL,
                expires INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS session_expiry ON desktop_sessions (expires);
            """;
        command.ExecuteNonQuery();
    }

    public bool Healthy()
    {
        // An empty table is healthy. Opening the schema and reading a row must succeed.
        try
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT 1 FROM inventories LIMIT 1";
            command.ExecuteScalar();
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    public (string Version, string Json) Read(Account owner)
    {
        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT version, payload FROM inventories WHERE provider = $provider AND subject = $subject
            """;
        BindAccount(query, owner);
        using (var row = query.ExecuteReader())
        {
            if (row.Read()) return (row.GetString(0), row.GetString(1));
        }

        // Even empty inventories have distinct ETags so switching accounts in
        // another browser tab cannot direct a stale PUT into the new account.
        using var create = db.CreateCommand();
        create.CommandText = """
            INSERT INTO inventories (provider, subject, version, payload)
            VALUES ($provider, $subject, $version, '{"rooms":[],"containers":[],"items":[],"itemContainers":[],"itemRooms":[]}')
            ON CONFLICT(provider, subject) DO NOTHING
            """;
        BindAccount(create, owner);
        create.Parameters.AddWithValue("$version", Guid.NewGuid().ToString("N"));
        create.ExecuteNonQuery();
        using var created = query.ExecuteReader();
        created.Read();
        return (created.GetString(0), created.GetString(1));
    }

    public string? Replace(Account owner, string expected, string json)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE inventories SET payload = $payload, version = $version
            WHERE provider = $provider AND subject = $subject AND version = $expected
            """;
        string version = Guid.NewGuid().ToString("N");
        BindAccount(command, owner);
        command.Parameters.AddWithValue("$payload", json);
        command.Parameters.AddWithValue("$version", version);
        command.Parameters.AddWithValue("$expected", expected);
        return command.ExecuteNonQuery() == 1 ? version : null;
    }

    private static void BindAccount(SqliteCommand command, Account owner)
    {
        command.Parameters.AddWithValue("$provider", owner.Provider);
        command.Parameters.AddWithValue("$subject", owner.Subject);
    }

    public static string RandomToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static string Digest(string token) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    public string CreateSession(Account owner)
    {
        string token = RandomToken();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            DELETE FROM desktop_sessions WHERE expires <= unixepoch();
            INSERT INTO desktop_sessions (digest, provider, subject, name, expires)
            VALUES ($digest, $provider, $subject, $name, unixepoch() + $duration)
            """;
        BindAccount(command, owner);
        command.Parameters.AddWithValue("$digest", Digest(token));
        command.Parameters.AddWithValue("$name", owner.Name);
        command.Parameters.AddWithValue("$duration", SessionSeconds);
        command.ExecuteNonQuery();
        return token;
    }

    public Account? Lookup(string token)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT provider, subject, name FROM desktop_sessions
            WHERE digest = $digest AND expires > unixepoch()
            """;
        command.Parameters.AddWithValue("$digest", Digest(token));
        using var row = command.ExecuteReader();
        return row.Read() ? new Account(row.GetString(0), row.GetString(1), row.GetString(2)) : null;
    }

    public void Revoke(string token)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM desktop_sessions WHERE digest = $digest";
        command.Parameters.AddWithValue("$digest", Digest(token));
        command.ExecuteNonQuery();
    }
}
