#Requires -Version 5.1
#Requires -RunAsAdministrator
# Run on the IIS VM as a Windows administrator with SQL provisioning rights.
# Use -Instance '.\SQLEXPRESS' for a named instance or -Instance '.' for the default.
[CmdletBinding()]
param(
    [Alias('Server', 'ServerInstance')]
    [ValidateNotNullOrEmpty()]
    [string]$Instance
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Use 64-bit Windows PowerShell (powershell.exe) on the ItemEyez VM.'
}
Import-Module WebAdministration
Add-Type -AssemblyName System.Data
$root = 'C:\ProgramData\ItemEyez'
$appRoot = Join-Path $root 'app'
$sqlFile = Join-Path $appRoot 'sqlserver.json'
$poolName = 'ItemEyez'
$poolAccount = 'IIS APPPOOL\ItemEyez'

function Resolve-ExpressInstance([string]$Name) {
    if (!$Name) {
        $registry = 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server'
        $mapping = Get-Item -LiteralPath "$registry\Instance Names\SQL"
        $express = @(foreach ($key in $mapping.GetValueNames()) {
            $setup = Get-ItemProperty -LiteralPath "$registry\$($mapping.GetValue($key))\Setup"
            if ($setup.Edition -like 'Express*') { $key }
        })
        if ($express.Count -ne 1) {
            throw 'Expected one local SQL Express instance. Specify the intended local Express instance with -Instance.'
        }
        $Name = ".\$($express[0])"
    }
    $parts = $Name.Split('\')
    if ($parts.Count -gt 2 -or $parts[0] -notin '.', '(local)', 'localhost', '127.0.0.1', $env:COMPUTERNAME) {
        throw 'Only a local SQL Express instance is supported. Example: .\SQLEXPRESS'
    }
    if ($parts.Count -eq 1 -or $parts[1] -eq 'MSSQLSERVER') { return '.' }
    if ($parts[1] -notmatch '^[a-z_][a-z0-9_$]{0,15}$') { throw 'Invalid local SQL instance name.' }
    return ".\$($parts[1])"
}

function Test-InventoryHealth([string]$Database) {
    $request = [Net.HttpWebRequest]::Create('http://127.0.0.1/health')
    $request.Host = $siteHost
    $request.Proxy = $null
    $request.AllowAutoRedirect = $false
    $request.KeepAlive = $false
    $request.Timeout = 4000
    $request.ReadWriteTimeout = 4000
    $response = $null
    try {
        $response = $request.GetResponse()
        if ([int]$response.StatusCode -ne 200 -or $response.Headers['X-ItemEyez-Database'] -ne $Database) { return $false }
        if ($Database -eq 'Sqlite' -and $response.Headers['X-ItemEyez-Sqlite-Empty'] -ne 'true') { return $false }
        $reader = [IO.StreamReader]::new($response.GetResponseStream())
        try { return $reader.ReadToEnd() -ceq 'OK' } finally { $reader.Dispose() }
    } catch [Net.WebException] {
        if ($_.Exception.Response) { $_.Exception.Response.Close() }
        return $false
    } finally {
        if ($response) { $response.Close() }
    }
}

function Assert-EmptyInventory {
    $settings = Get-Content -LiteralPath "$appRoot\settings.json" -Raw | ConvertFrom-Json
    $auth = $settings.Authentication
    if ($settings.PublicOrigin -ne "https://$siteHost" -or $auth.PendingRegistration -isnot [bool] -or
        !$auth.PendingRegistration -or @($auth.PSObject.Properties).Count -ne 1 -or
        !(Test-InventoryHealth 'Sqlite')) {
        throw 'Switch cancelled. Sign-in must be pending and the running site must confirm an empty SQLite database with no sessions. Migrate any existing inventory separately.'
    }
}

function Invoke-SetupSql([string]$Text, [byte[]]$PoolSid) {
    $command = $db.CreateCommand()
    try {
        $command.CommandText = $Text
        $command.CommandTimeout = 60
        if ($PoolSid) {
            $command.Parameters.Add('@poolSid', [Data.SqlDbType]::VarBinary, 85).Value = $PoolSid
        }
        return $command.ExecuteScalar()
    } finally { $command.Dispose() }
}

function Install-InventorySchema([string]$Schema) {
    $identity = [Security.Principal.NTAccount]::new($poolAccount).Translate([Security.Principal.SecurityIdentifier])
    $sid = [byte[]]::new($identity.BinaryLength)
    $identity.GetBinaryForm($sid, 0)
    $db = [System.Data.SqlClient.SqlConnection]::new("Data Source=$server;Initial Catalog=master;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Pooling=False;Connect Timeout=10")
    try {
        $db.Open()
        # Confirm the actual engine before making changes, even for a local SQL alias.
        $machine = Invoke-SetupSql "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('MachineName'))"
        $name = Invoke-SetupSql "SELECT ISNULL(CONVERT(nvarchar(128), SERVERPROPERTY('InstanceName')), N'MSSQLSERVER')"
        $expected = if ($server -eq '.') { 'MSSQLSERVER' } else { $server.Substring(2) }
        if ($machine -ne $env:COMPUTERNAME -or $name -ne $expected -or
            (Invoke-SetupSql "SELECT CONVERT(int, SERVERPROPERTY('EngineEdition'))") -ne 4) {
            throw 'The connected server is not the requested local SQL Server Express instance.'
        }

        $exists = Invoke-SetupSql "SELECT COUNT(*) FROM sys.databases WHERE name = N'ITEMEYEZ'"
        if ($exists) {
            $db.ChangeDatabase('ITEMEYEZ')
            $marked = Invoke-SetupSql @'
SELECT COUNT(*) FROM sys.columns
WHERE object_id = OBJECT_ID(N'dbo.ItemEyezSchema', N'U') AND name = N'Version' AND system_type_id = TYPE_ID(N'int')
'@
            if ($marked -ne 1 -or (Invoke-SetupSql 'SELECT COUNT(*) FROM dbo.ItemEyezSchema') -ne 1 -or
                (Invoke-SetupSql 'SELECT [Version] FROM dbo.ItemEyezSchema') -ne 1) {
                throw 'Existing ITEMEYEZ is unmarked or incompatible. No changes made. Use a dedicated Express instance.'
            }
        } else {
            if ($configured) { throw 'The configured database is missing. Restore its backup before proceeding.' }
            # CREATE DATABASE must run outside a transaction. Never drop a database on error.
            $null = Invoke-SetupSql 'CREATE DATABASE [ITEMEYEZ]'
            $db.ChangeDatabase('ITEMEYEZ')
        }
        if ((Invoke-SetupSql 'SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID()') -lt 130) {
            throw 'ITEMEYEZ requires SQL Server compatibility level 130 or higher for OPENJSON.'
        }
        # SqlServer.sql is a single, transactional batch from the reviewed setup package.
        $null = Invoke-SetupSql $Schema
        $db.ChangeDatabase('master')
        $null = Invoke-SetupSql -PoolSid $sid -Text @'
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'IIS APPPOOL\ItemEyez')
    CREATE LOGIN [IIS APPPOOL\ItemEyez] FROM WINDOWS;
IF NOT EXISTS (
    SELECT 1 FROM sys.server_principals AS p WHERE p.name = N'IIS APPPOOL\ItemEyez'
    AND p.type IN ('U', 'G') AND p.sid = @poolSid AND p.is_disabled = 0
    AND NOT EXISTS (SELECT 1 FROM sys.server_role_members WHERE member_principal_id = p.principal_id)
    AND NOT EXISTS (SELECT 1 FROM sys.server_permissions WHERE grantee_principal_id = p.principal_id
                    AND (permission_name <> N'CONNECT SQL' OR state <> 'G')))
    THROW 50010, 'Unexpected or privileged ItemEyez server login.', 1;
USE [ITEMEYEZ];
IF DATABASE_PRINCIPAL_ID(N'IIS APPPOOL\ItemEyez') IS NULL
    CREATE USER [IIS APPPOOL\ItemEyez] FOR LOGIN [IIS APPPOOL\ItemEyez] WITH DEFAULT_SCHEMA = dbo;
IF NOT EXISTS (
    SELECT 1 FROM sys.database_principals AS p WHERE p.name = N'IIS APPPOOL\ItemEyez'
    AND p.type IN ('U', 'G') AND p.sid = @poolSid
    AND NOT EXISTS (SELECT 1 FROM sys.database_role_members WHERE member_principal_id = p.principal_id)
    AND NOT EXISTS (SELECT 1 FROM sys.database_permissions WHERE grantee_principal_id = p.principal_id
                    AND NOT (state = 'G' AND (
                        (class = 0 AND permission_name = N'CONNECT')
                        OR (class = 1 AND minor_id = 0 AND OBJECT_SCHEMA_NAME(major_id) = N'dbo' AND (
                            (OBJECT_NAME(major_id) = N'ItemEyezSchema' AND permission_name = N'SELECT')
                            OR (OBJECT_NAME(major_id) = N'Accounts' AND permission_name IN (N'SELECT',N'INSERT',N'UPDATE'))
                            OR (OBJECT_NAME(major_id) IN (N'Rooms',N'Containers',N'Items',N'ItemContainers',N'ItemRooms',N'DesktopSessions')
                                AND permission_name IN (N'SELECT',N'INSERT',N'DELETE'))
                        ))
                    ))))
    THROW 50011, 'Unexpected or privileged ItemEyez database user.', 1;
GRANT SELECT ON OBJECT::dbo.ItemEyezSchema TO [IIS APPPOOL\ItemEyez];
GRANT SELECT, INSERT, UPDATE ON OBJECT::dbo.Accounts TO [IIS APPPOOL\ItemEyez];
GRANT SELECT, INSERT, DELETE ON OBJECT::dbo.Rooms TO [IIS APPPOOL\ItemEyez];
GRANT SELECT, INSERT, DELETE ON OBJECT::dbo.Containers TO [IIS APPPOOL\ItemEyez];
GRANT SELECT, INSERT, DELETE ON OBJECT::dbo.Items TO [IIS APPPOOL\ItemEyez];
GRANT SELECT, INSERT, DELETE ON OBJECT::dbo.ItemContainers TO [IIS APPPOOL\ItemEyez];
GRANT SELECT, INSERT, DELETE ON OBJECT::dbo.ItemRooms TO [IIS APPPOOL\ItemEyez];
GRANT SELECT, INSERT, DELETE ON OBJECT::dbo.DesktopSessions TO [IIS APPPOOL\ItemEyez];
COMMIT;
'@
    } finally { $db.Dispose() }
}

function Restart-InventoryPool([string]$Database) {
    if ((Get-WebAppPoolState -Name $poolName).Value -eq 'Stopped') { Start-WebAppPool -Name $poolName }
    else { Restart-WebAppPool -Name $poolName }
    for ($i = 0; $i -lt 15; $i++) {
        if (Test-InventoryHealth $Database) { return }
        Start-Sleep -Seconds 2
    }
    throw "ItemEyez failed its $Database health check."
}

function Enable-InventorySql {
    $temporary = Join-Path $appRoot ("sqlserver-{0}.tmp" -f [Guid]::NewGuid().ToString('N'))
    try {
        $json = @{ ConnectionStrings = @{ ItemEyez = $connectionString } } | ConvertTo-Json
        [IO.File]::WriteAllText($temporary, $json)
        $acl = [Security.AccessControl.FileSecurity]::new()
        $acl.SetAccessRuleProtection($true, $false)
        $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
        foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
            $identity = [Security.Principal.SecurityIdentifier]::new($sid)
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identity, 'FullControl', 'Allow'))
        }
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($poolAccount, 'Read', 'Allow'))
        Set-Acl -LiteralPath $temporary -AclObject $acl
        # Check again immediately before the atomic rename. Move never overwrites an existing file.
        Assert-EmptyInventory
        [IO.File]::Move($temporary, $sqlFile)
        try {
            Restart-InventoryPool 'SqlServer'
        } catch {
            [IO.File]::Move($sqlFile, $temporary)
            Write-Warning 'SQL activation failed. Restoring the original SQLite configuration.'
            Restart-InventoryPool 'Sqlite'
            throw
        }
    } finally {
        if ([IO.File]::Exists($temporary)) { Remove-Item -LiteralPath $temporary -Force }
    }
}

# The production updater takes the same exclusive lock before changing IIS.
$lock = [IO.File]::Open("$root\update.lock", 'OpenOrCreate', 'ReadWrite', 'None')
try {
    $deployment = Get-Content -LiteralPath "$root\settings.json" -Raw | ConvertFrom-Json
    $siteHost = $deployment.HostName
    $site = Get-Website -Name $poolName
    $pool = Get-Item "IIS:\AppPools\$poolName"
    if ($deployment.Repository -ne 'death-scripts/item-eyez' -or [Uri]::CheckHostName($siteHost) -ne 'Dns' -or
        (Test-Path -LiteralPath "$root\pending.json") -or $site.state -ne 'Started' -or
        $site.applicationPool -ne $poolName -or [string]$pool.processModel.identityType -notin 'ApplicationPoolIdentity', '4' -or
        $site.physicalPath -notmatch '^C:\\inetpub\\ItemEyez\\releases\\[a-f0-9]{40}$' -or
        (Get-Website | Where-Object { $_.name -ne $poolName -and $_.applicationPool -eq $poolName }) -or
        (Get-WebApplication | Where-Object applicationPool -eq $poolName)) {
        throw 'Expected an active, dedicated ItemEyez IIS installation with no pending deployment.'
    }
    $source = Join-Path $PSScriptRoot 'SqlServer.sql'
    $deployed = Join-Path $site.physicalPath 'SqlServer.sql'
    if ((Get-FileHash -LiteralPath $source).Hash -ne (Get-FileHash -LiteralPath $deployed).Hash) {
        throw 'Use the VM setup ZIP matching the currently deployed SQL-capable release.'
    }
    $configured = Test-Path -LiteralPath $sqlFile -PathType Leaf
    if ($configured) {
        $existing = (Get-Content -LiteralPath $sqlFile -Raw | ConvertFrom-Json).ConnectionStrings.ItemEyez
        if (!$Instance) { $Instance = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($existing).DataSource }
    } else {
        Assert-EmptyInventory
    }
    $server = Resolve-ExpressInstance $Instance
    $connectionString = "Data Source=$server;Initial Catalog=ITEMEYEZ;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Application Name=ItemEyez"
    if ($configured -and $existing -ne $connectionString) {
        throw 'Existing SQL settings differ. Refusing to replace or redirect a configured inventory.'
    }
    Install-InventorySchema ([IO.File]::ReadAllText($source))
    if (!$configured) { Enable-InventorySql }
    elseif (!(Test-InventoryHealth 'SqlServer')) { Restart-InventoryPool 'SqlServer' }
    Write-Host "Verified ItemEyez on SQL Server Express $server, database ITEMEYEZ."
} finally {
    $lock.Dispose()
}
