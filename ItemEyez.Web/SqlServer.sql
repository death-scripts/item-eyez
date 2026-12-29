-- Do not run this file in SSMS. Run Install-ItemEyezSql.ps1 in Windows PowerShell.
-- The installer creates ITEMEYEZ, selects it and grants the IIS identity access.
SET XACT_ABORT ON;
IF DB_ID() <= 4 OR (DB_NAME() <> N'ITEMEYEZ' AND
   (LEN(DB_NAME()) <> 45 OR LEFT(DB_NAME(), 13) <> N'ItemEyezTest_'
    OR RIGHT(DB_NAME(), 32) COLLATE Latin1_General_100_BIN2 LIKE N'%[^0-9a-fA-F]%'))
    THROW 50003, 'Wrong database. Run Install-ItemEyezSql.ps1 in Windows PowerShell on the IIS server.', 1;
IF OBJECT_ID(N'dbo.ItemEyezSchema', N'U') IS NULL AND EXISTS (SELECT 1 FROM sys.tables WHERE is_ms_shipped = 0)
    THROW 50004, 'This database already contains unrelated tables. No changes made.', 1;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.ItemEyezSchema', N'U') IS NULL
    CREATE TABLE dbo.ItemEyezSchema ([Version] int NOT NULL PRIMARY KEY);

IF EXISTS (SELECT 1 FROM dbo.ItemEyezSchema WHERE [Version] <> 1)
    THROW 50001, 'Unsupported ItemEyez schema version.', 1;

IF OBJECT_ID(N'dbo.Accounts', N'U') IS NULL
    CREATE TABLE dbo.Accounts (
        AccountId bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Provider nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [Subject] nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        InventoryVersion uniqueidentifier NOT NULL DEFAULT NEWID(),
        UNIQUE (Provider, [Subject])
    );

-- IDs are unique within an account. Two users can independently import the same backup.
IF OBJECT_ID(N'dbo.Rooms', N'U') IS NULL
    CREATE TABLE dbo.Rooms (
        AccountId bigint NOT NULL REFERENCES dbo.Accounts(AccountId),
        Id uniqueidentifier NOT NULL,
        Ordinal int NOT NULL,
        [Name] nvarchar(255) NOT NULL,
        [Description] nvarchar(max) NULL,
        ParentRoomId uniqueidentifier NULL,
        PRIMARY KEY (AccountId, Id),
        FOREIGN KEY (AccountId, ParentRoomId) REFERENCES dbo.Rooms(AccountId, Id),
        CHECK (Id <> ParentRoomId)
    );

IF OBJECT_ID(N'dbo.Containers', N'U') IS NULL
    CREATE TABLE dbo.Containers (
        AccountId bigint NOT NULL REFERENCES dbo.Accounts(AccountId),
        Id uniqueidentifier NOT NULL,
        Ordinal int NOT NULL,
        [Name] nvarchar(255) NOT NULL,
        [Description] nvarchar(max) NULL,
        PRIMARY KEY (AccountId, Id)
    );

IF OBJECT_ID(N'dbo.Items', N'U') IS NULL
    CREATE TABLE dbo.Items (
        AccountId bigint NOT NULL REFERENCES dbo.Accounts(AccountId),
        Id uniqueidentifier NOT NULL,
        Ordinal int NOT NULL,
        [Name] nvarchar(255) NOT NULL,
        [Description] nvarchar(max) NULL,
        [Value] decimal(10,2) NULL,
        Categories nvarchar(max) NULL,
        PRIMARY KEY (AccountId, Id)
    );

-- The legacy JSON itemId can name an item or a nested container. Separate child
-- columns keep both cases protected by account-scoped foreign keys.
IF OBJECT_ID(N'dbo.ItemContainers', N'U') IS NULL
    CREATE TABLE dbo.ItemContainers (
        AccountId bigint NOT NULL,
        Ordinal int NOT NULL,
        ItemId uniqueidentifier NULL,
        ChildContainerId uniqueidentifier NULL,
        ContainerId uniqueidentifier NOT NULL,
        PRIMARY KEY (AccountId, Ordinal),
        FOREIGN KEY (AccountId, ItemId) REFERENCES dbo.Items(AccountId, Id),
        FOREIGN KEY (AccountId, ChildContainerId) REFERENCES dbo.Containers(AccountId, Id),
        FOREIGN KEY (AccountId, ContainerId) REFERENCES dbo.Containers(AccountId, Id),
        CHECK ((ItemId IS NOT NULL AND ChildContainerId IS NULL) OR
               (ItemId IS NULL AND ChildContainerId IS NOT NULL AND ChildContainerId <> ContainerId))
    );

IF OBJECT_ID(N'dbo.ItemRooms', N'U') IS NULL
    CREATE TABLE dbo.ItemRooms (
        AccountId bigint NOT NULL,
        Ordinal int NOT NULL,
        ItemId uniqueidentifier NULL,
        ChildContainerId uniqueidentifier NULL,
        RoomId uniqueidentifier NOT NULL,
        PRIMARY KEY (AccountId, Ordinal),
        FOREIGN KEY (AccountId, ItemId) REFERENCES dbo.Items(AccountId, Id),
        FOREIGN KEY (AccountId, ChildContainerId) REFERENCES dbo.Containers(AccountId, Id),
        FOREIGN KEY (AccountId, RoomId) REFERENCES dbo.Rooms(AccountId, Id),
        CHECK ((ItemId IS NOT NULL AND ChildContainerId IS NULL) OR
               (ItemId IS NULL AND ChildContainerId IS NOT NULL))
    );

IF OBJECT_ID(N'dbo.DesktopSessions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DesktopSessions (
        Digest char(43) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY,
        AccountId bigint NOT NULL REFERENCES dbo.Accounts(AccountId),
        DisplayName nvarchar(max) NOT NULL,
        ExpiresUtc datetime2(3) NOT NULL
    );
    CREATE INDEX IX_DesktopSessions_Expiry ON dbo.DesktopSessions(ExpiresUtc);
END;

IF NOT EXISTS (SELECT 1 FROM dbo.ItemEyezSchema)
    INSERT dbo.ItemEyezSchema ([Version]) VALUES (1);

COMMIT;
