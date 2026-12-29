using System.Data;
using System.Text.Json;
using Item_eyez.Database;
using Microsoft.Data.SqlClient;

namespace ItemEyez.Web;

internal sealed class SqlServerInventoryStore : InventoryStore
{
    private readonly string connectionString;

    public SqlServerInventoryStore(string connectionString)
    {
        // A missing catalog can silently route a Windows login to its default database.
        var options = new SqlConnectionStringBuilder(connectionString);
        var catalog = options.InitialCatalog;
        const string testPrefix = "ItemEyezTest_";
        bool scratch = catalog.StartsWith(testPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(catalog.AsSpan(testPrefix.Length), "N", out _);
        if (options.AttachDBFilename.Length != 0 ||
            (!string.Equals(catalog, "ITEMEYEZ", StringComparison.OrdinalIgnoreCase) && !scratch))
            throw new InvalidOperationException("The ItemEyez SQL connection must specify the dedicated ITEMEYEZ database.");
        this.connectionString = connectionString;
    }

    // Serialize creation and reads of a single account with the version change in Replace.
    // The range lock also covers the first concurrent requests for a new account.
    private const string EnsureAccount = """
        DECLARE @account bigint, @version uniqueidentifier;
        SELECT @account = AccountId, @version = InventoryVersion
          FROM dbo.Accounts WITH (UPDLOCK, HOLDLOCK)
         WHERE Provider = @provider AND [Subject] = @subject;
        IF @account IS NULL
        BEGIN
            SET @version = NEWID();
            INSERT dbo.Accounts (Provider, [Subject], InventoryVersion)
            VALUES (@provider, @subject, @version);
            SET @account = SCOPE_IDENTITY();
        END;
        """;

    public override void Initialize()
    {
        // The IIS identity has only data permissions. Schema setup belongs to the installer.
        using var db = new SqlConnection(connectionString);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            IF ISNULL((SELECT [Version] FROM dbo.ItemEyezSchema), 0) <> 1
                THROW 50001, 'Unsupported ItemEyez schema version.', 1;

            -- Validate the required tables, read permissions and OPENJSON support without loading data.
            SELECT TOP (0) a.InventoryVersion, r.ParentRoomId, i.[Value], c.Id,
                           ic.ChildContainerId, ir.ChildContainerId, s.ExpiresUtc
              FROM dbo.Accounts a, dbo.Rooms r, dbo.Items i, dbo.Containers c,
                   dbo.ItemContainers ic, dbo.ItemRooms ir, dbo.DesktopSessions s, OPENJSON(N'[]') j;
            """;
        command.ExecuteNonQuery();
    }

    public override bool Healthy()
    {
        try
        {
            Initialize();
            return true;
        }
        catch (SqlException)
        {
            return false;
        }
    }

    public override (string Version, string Json) Read(Account owner)
    {
        using var db = new SqlConnection(connectionString);
        db.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        BindAccount(command, owner);
        command.CommandText = EnsureAccount + """

            SELECT @version;
            SELECT Id, [Name], [Description], ParentRoomId
              FROM dbo.Rooms WHERE AccountId = @account ORDER BY Ordinal;
            SELECT Id, [Name], [Description]
              FROM dbo.Containers WHERE AccountId = @account ORDER BY Ordinal;
            SELECT Id, [Name], [Description], [Value], Categories
              FROM dbo.Items WHERE AccountId = @account ORDER BY Ordinal;
            SELECT COALESCE(ItemId, ChildContainerId), ContainerId
              FROM dbo.ItemContainers WHERE AccountId = @account ORDER BY Ordinal;
            SELECT COALESCE(ItemId, ChildContainerId), RoomId
              FROM dbo.ItemRooms WHERE AccountId = @account ORDER BY Ordinal;
            """;

        var inventory = new DatabaseExportModel();
        using var rows = command.ExecuteReader();
        rows.Read();
        string version = rows.GetGuid(0).ToString("N");
        rows.NextResult();
        while (rows.Read())
            inventory.Rooms.Add(new()
            {
                Id = rows.GetGuid(0), Name = rows.GetString(1), Description = Text(rows, 2),
                ParentRoomId = rows.IsDBNull(3) ? null : rows.GetGuid(3),
            });
        rows.NextResult();
        while (rows.Read())
            inventory.Containers.Add(new()
            {
                Id = rows.GetGuid(0), Name = rows.GetString(1), Description = Text(rows, 2),
            });
        rows.NextResult();
        while (rows.Read())
            inventory.Items.Add(new()
            {
                Id = rows.GetGuid(0), Name = rows.GetString(1), Description = Text(rows, 2),
                Value = rows.IsDBNull(3) ? null : rows.GetDecimal(3), Categories = Text(rows, 4),
            });
        rows.NextResult();
        while (rows.Read())
            inventory.ItemContainers.Add(new() { ItemId = rows.GetGuid(0), ContainerId = rows.GetGuid(1) });
        rows.NextResult();
        while (rows.Read())
            inventory.ItemRooms.Add(new() { ItemId = rows.GetGuid(0), RoomId = rows.GetGuid(1) });
        rows.Close();
        transaction.Commit();
        return (version, JsonSerializer.Serialize(inventory, JsonSerializerOptions.Web));
    }

    public override string? Replace(Account owner, string expected, string json)
    {
        if (!Guid.TryParseExact(expected, "N", out var previous) || expected != previous.ToString("N"))
            return null;

        using var db = new SqlConnection(connectionString);
        db.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        BindAccount(command, owner);
        command.Parameters.Add("@expected", SqlDbType.UniqueIdentifier).Value = previous;
        command.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = json;
        // The conditional UPDATE takes the account lock before touching any child rows.
        // A stale write changes nothing. Any failed insert rolls back both rows and version.
        command.CommandText = """
            SET XACT_ABORT ON;
            -- Strict OPENJSON can reject empty arrays on SQL Express. Check each collection
            -- before removing any rows, then let OPENJSON return zero rows for [].
            IF JSON_QUERY(@json, '$.rooms') IS NULL OR JSON_QUERY(@json, '$.containers') IS NULL
                OR JSON_QUERY(@json, '$.items') IS NULL OR JSON_QUERY(@json, '$.itemContainers') IS NULL
                OR JSON_QUERY(@json, '$.itemRooms') IS NULL
                THROW 50002, 'The inventory is missing a collection.', 1;
            DECLARE @account bigint, @next uniqueidentifier = NEWID();
            UPDATE dbo.Accounts SET @account = AccountId, InventoryVersion = @next
             WHERE Provider = @provider AND [Subject] = @subject AND InventoryVersion = @expected;
            IF @account IS NULL RETURN;

            DELETE dbo.ItemContainers WHERE AccountId = @account;
            DELETE dbo.ItemRooms WHERE AccountId = @account;
            DELETE dbo.Items WHERE AccountId = @account;
            DELETE dbo.Containers WHERE AccountId = @account;
            DELETE dbo.Rooms WHERE AccountId = @account;

            INSERT dbo.Rooms (AccountId, Ordinal, Id, [Name], [Description], ParentRoomId)
            SELECT @account, j.[key], x.Id, x.[Name], x.[Description], x.ParentRoomId
              FROM OPENJSON(@json, '$.rooms') j
              CROSS APPLY OPENJSON(j.[value]) WITH (
                Id uniqueidentifier '$.id', [Name] nvarchar(255) '$.name',
                [Description] nvarchar(max) '$.description', ParentRoomId uniqueidentifier '$.parentRoomId'
              ) x;

            INSERT dbo.Containers (AccountId, Ordinal, Id, [Name], [Description])
            SELECT @account, j.[key], x.Id, x.[Name], x.[Description]
              FROM OPENJSON(@json, '$.containers') j
              CROSS APPLY OPENJSON(j.[value]) WITH (
                Id uniqueidentifier '$.id', [Name] nvarchar(255) '$.name', [Description] nvarchar(max) '$.description'
              ) x;

            INSERT dbo.Items (AccountId, Ordinal, Id, [Name], [Description], [Value], Categories)
            SELECT @account, j.[key], x.Id, x.[Name], x.[Description], x.[Value], x.Categories
              FROM OPENJSON(@json, '$.items') j
              CROSS APPLY OPENJSON(j.[value]) WITH (
                Id uniqueidentifier '$.id', [Name] nvarchar(255) '$.name', [Description] nvarchar(max) '$.description',
                [Value] decimal(10,2) '$.value', Categories nvarchar(max) '$.categories'
              ) x;

            INSERT dbo.ItemContainers (AccountId, Ordinal, ItemId, ChildContainerId, ContainerId)
            SELECT @account, j.[key], i.Id, CASE WHEN i.Id IS NULL THEN x.ItemId END, x.ContainerId
              FROM OPENJSON(@json, '$.itemContainers') j
              CROSS APPLY OPENJSON(j.[value]) WITH (
                ItemId uniqueidentifier '$.itemId', ContainerId uniqueidentifier '$.containerId'
              ) x
              LEFT JOIN dbo.Items i ON i.AccountId = @account AND i.Id = x.ItemId;

            INSERT dbo.ItemRooms (AccountId, Ordinal, ItemId, ChildContainerId, RoomId)
            SELECT @account, j.[key], i.Id, CASE WHEN i.Id IS NULL THEN x.ItemId END, x.RoomId
              FROM OPENJSON(@json, '$.itemRooms') j
              CROSS APPLY OPENJSON(j.[value]) WITH (
                ItemId uniqueidentifier '$.itemId', RoomId uniqueidentifier '$.roomId'
              ) x
              LEFT JOIN dbo.Items i ON i.AccountId = @account AND i.Id = x.ItemId;

            SELECT @next;
            """;

        var result = command.ExecuteScalar();
        transaction.Commit();
        return result is Guid next ? next.ToString("N") : null;
    }

    public override string CreateSession(Account owner)
    {
        string token = RandomToken();
        using var db = new SqlConnection(connectionString);
        db.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        BindAccount(command, owner);
        command.Parameters.Add("@digest", SqlDbType.Char, 43).Value = Digest(token);
        command.Parameters.Add("@name", SqlDbType.NVarChar, -1).Value = owner.Name;
        command.Parameters.Add("@duration", SqlDbType.Int).Value = SessionSeconds;
        command.CommandText = EnsureAccount + """

            DELETE dbo.DesktopSessions WHERE ExpiresUtc <= SYSUTCDATETIME();
            INSERT dbo.DesktopSessions (Digest, AccountId, DisplayName, ExpiresUtc)
            VALUES (@digest, @account, @name, DATEADD(second, @duration, SYSUTCDATETIME()));
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
        return token;
    }

    public override Account? Lookup(string token)
    {
        using var db = new SqlConnection(connectionString);
        db.Open();
        using var command = db.CreateCommand();
        command.Parameters.Add("@digest", SqlDbType.Char, 43).Value = Digest(token);
        command.CommandText = """
            SELECT a.Provider, a.[Subject], s.DisplayName
              FROM dbo.DesktopSessions s JOIN dbo.Accounts a ON a.AccountId = s.AccountId
             WHERE s.Digest = @digest AND s.ExpiresUtc > SYSUTCDATETIME();
            """;
        using var row = command.ExecuteReader();
        return row.Read() ? new Account(row.GetString(0), row.GetString(1), row.GetString(2)) : null;
    }

    public override void Revoke(string token)
    {
        using var db = new SqlConnection(connectionString);
        db.Open();
        using var command = db.CreateCommand();
        command.Parameters.Add("@digest", SqlDbType.Char, 43).Value = Digest(token);
        command.CommandText = "DELETE dbo.DesktopSessions WHERE Digest = @digest";
        command.ExecuteNonQuery();
    }

    private static string? Text(SqlDataReader row, int column) => row.IsDBNull(column) ? null : row.GetString(column);

    private static void BindAccount(SqlCommand command, Account owner)
    {
        // SQL Server pads string comparisons. Reject trailing spaces and oversize
        // identities before binding so neither padding nor truncation can alias users.
        if (owner.Provider.Length is 0 or > 32 || owner.Subject.Length is 0 or > 400 ||
            owner.Provider.EndsWith(' ') || owner.Subject.EndsWith(' '))
            throw new ArgumentException("Invalid provider identity.", nameof(owner));
        command.Parameters.Add("@provider", SqlDbType.NVarChar, 32).Value = owner.Provider;
        command.Parameters.Add("@subject", SqlDbType.NVarChar, 400).Value = owner.Subject;
    }
}
