#Requires -Version 5.1
# Windows PowerShell. Only creates and disposes a new randomly named test database.
[CmdletBinding()]
param(
    [ValidateSet('.\SQLEXPRESS', '(localdb)\MSSQLLocalDB')]
    [string]$Instance = '.\SQLEXPRESS',
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\ItemEyez.Web.Tests\ItemEyez.Web.Tests.csproj'
$schema = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\ItemEyez.Web\SqlServer.sql'))
$name = 'ItemEyezTest_' + [guid]::NewGuid().ToString('N')
$original = $env:ITEMEYEZ_TEST_SQLSERVER
# LocalDB's private local pipe does not support TLS. The named Express instance does.
$encrypt = $Instance -eq '.\SQLEXPRESS'
$connection = "Data Source=$Instance;Integrated Security=True;Encrypt=$encrypt;TrustServerCertificate=True;Connect Timeout=30"
$master = [System.Data.SqlClient.SqlConnection]::new("$connection;Initial Catalog=master;Pooling=False")
$created = $false
try {
    $master.Open()
    $command = $master.CreateCommand()
    $command.CommandText = "SELECT CONVERT(int, SERVERPROPERTY('EngineEdition'))"
    if ($command.ExecuteScalar() -ne 4) { throw 'Tests require SQL Server Express or LocalDB.' }
    $command.CommandText = "CREATE DATABASE [$name]"
    $null = $command.ExecuteNonQuery()
    $created = $true
    $master.ChangeDatabase($name)
    # Reproduce an accidental schema run in a populated database, only in this test database.
    $command.CommandText = 'CREATE TABLE dbo.UnrelatedTable (Id int NOT NULL)'
    $null = $command.ExecuteNonQuery()
    $command.CommandText = $schema
    try {
        $null = $command.ExecuteNonQuery()
        throw 'The schema accepted a database with unrelated tables.'
    } catch {
        if ($_.Exception.GetBaseException().Number -ne 50004) { throw }
    }
    $command.CommandText = 'SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped = 0'
    if ($command.ExecuteScalar() -ne 1) { throw 'The rejected schema created tables.' }
    $command.CommandText = 'DROP TABLE dbo.UnrelatedTable'
    $null = $command.ExecuteNonQuery()
    $command.CommandText = $schema
    $null = $command.ExecuteNonQuery()
    # A provisioning retry must leave the schema intact.
    $null = $command.ExecuteNonQuery()
    $master.ChangeDatabase('master')
    $env:ITEMEYEZ_TEST_SQLSERVER = "$connection;Initial Catalog=$name"
    & $Dotnet test $project -c Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'The SQL Express integration tests failed.' }
} finally {
    $env:ITEMEYEZ_TEST_SQLSERVER = $original
    try {
        if ($created -and $name -cmatch '^ItemEyezTest_[0-9a-f]{32}$') {
            $master.ChangeDatabase('master')
            $command.CommandText = "DROP DATABASE [$name]"
            $null = $command.ExecuteNonQuery()
        }
    } finally { $master.Dispose() }
}
