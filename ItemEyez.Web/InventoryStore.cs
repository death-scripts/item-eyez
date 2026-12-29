using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;

namespace ItemEyez.Web;

internal sealed record Account(string Provider, string Subject, string Name);

/// <summary>
/// The account key comes from the authenticated principal. Every provider must
/// check the version and save the entire inventory in one transaction.
/// </summary>
internal abstract class InventoryStore
{
    public const int SessionSeconds = 8 * 60 * 60;
    public static string RandomToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    public static string Digest(string token) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    public abstract void Initialize();
    public abstract bool Healthy();
    public abstract (string Version, string Json) Read(Account owner);
    public abstract string? Replace(Account owner, string expected, string json);
    public abstract string CreateSession(Account owner);
    public abstract Account? Lookup(string token);
    public abstract void Revoke(string token);
}

// Development previews and the initial IIS landing page before SQL provisioning.
internal sealed class SqliteInventoryStore(string directory) : InventoryStore
{
    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(directory, "inventory.sqlite"),
        ForeignKeys = true,
        DefaultTimeout = 5,
    }.ToString();

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    public override void Initialize()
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

    public bool IsEmpty()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT NOT EXISTS (SELECT 1 FROM inventories) AND NOT EXISTS (SELECT 1 FROM desktop_sessions)";
        return (long)command.ExecuteScalar()! == 1;
    }

    public override bool Healthy()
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

    public override (string Version, string Json) Read(Account owner)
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

    public override string? Replace(Account owner, string expected, string json)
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

    public override string CreateSession(Account owner)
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

    public override Account? Lookup(string token)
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

    public override void Revoke(string token)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM desktop_sessions WHERE digest = $digest";
        command.Parameters.AddWithValue("$digest", Digest(token));
        command.ExecuteNonQuery();
    }
}
