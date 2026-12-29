#Requires -Version 5.1
[CmdletBinding()]
param(
    [string] $OutputPath = (Join-Path $env:LOCALAPPDATA "ItemEyez\migration\itemeyez-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss').json"),
    [string] $Instance = '.\SQLEXPRESS'
)
$ErrorActionPreference = 'Stop'
$settings = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$settings['Data Source'] = $Instance
$settings['Initial Catalog'] = 'ITEMEYEZ'
$settings['Integrated Security'] = $true
$settings['Encrypt'] = $true
$settings['TrustServerCertificate'] = $Instance -in '.\SQLEXPRESS', 'localhost\SQLEXPRESS'
$connection = New-Object System.Data.SqlClient.SqlConnection $settings.ConnectionString
try {
    $connection.Open()
    $command = $connection.CreateCommand()
    # Use the same snapshot format as the original desktop Export command.
    # Serializable isolation keeps the five result sets consistent during edits.
    $command.CommandText = @'
SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
SELECT
    (SELECT id AS Id, name AS Name, description AS Description, parent_room_id AS ParentRoomId
        FROM dbo.room ORDER BY id FOR JSON PATH, INCLUDE_NULL_VALUES) AS Rooms,
    (SELECT id AS Id, name AS Name, description AS Description
        FROM dbo.container ORDER BY id FOR JSON PATH, INCLUDE_NULL_VALUES) AS Containers,
    (SELECT id AS Id, name AS Name, description AS Description, value AS Value, categories AS Categories
        FROM dbo.item ORDER BY id FOR JSON PATH, INCLUDE_NULL_VALUES) AS Items,
    (SELECT item_id AS ItemId, container_id AS ContainerId
        FROM dbo.isContainedIn ORDER BY item_id FOR JSON PATH) AS ItemContainers,
    (SELECT item_id AS ItemId, room_id AS RoomId
        FROM dbo.isStoredIn ORDER BY item_id FOR JSON PATH) AS ItemRooms
FOR JSON PATH, WITHOUT_ARRAY_WRAPPER;
COMMIT;
'@
    $reader = $command.ExecuteReader()
    $json = New-Object System.Text.StringBuilder
    while ($reader.Read()) { [void]$json.Append($reader.GetString(0)) }
    [void]$reader.NextResult()
    $reader.Close()
} finally {
    $connection.Dispose()
}
$snapshot = ConvertFrom-Json -InputObject $json.ToString()
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
$bytes = [Text.Encoding]::UTF8.GetBytes($json.ToString())
$stream = [IO.File]::Open($destination, 'CreateNew', 'Write', 'None')
try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
$import = $destination
$movable = @{}
foreach ($entry in $snapshot.Items + $snapshot.Containers) { $movable[$entry.Id] = $true }
$removed = 0
foreach ($key in 'ItemRooms', 'ItemContainers') {
    # Older versions could leave links to deleted containers. Keep all rows in
    # the raw backup and filter references only in the separate import file.
    $links = @($snapshot.$key | Where-Object { $movable.ContainsKey($_.ItemId) })
    $removed += $snapshot.$key.Count - $links.Count
    $snapshot.$key = $links
}
if ($removed) {
    $import = [IO.Path]::ChangeExtension($destination, 'import.json')
    $bytes = [Text.Encoding]::UTF8.GetBytes(($snapshot | ConvertTo-Json -Depth 6 -Compress))
    $stream = [IO.File]::Open($import, 'CreateNew', 'Write', 'None')
    try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
    Write-Warning "Skipped $removed link(s) to deleted records in the import file. The raw backup is unchanged."
}
[PSCustomObject]@{
    RawBackup = $destination
    ImportFile = $import
    Rooms = $snapshot.Rooms.Count
    Containers = $snapshot.Containers.Count
    Items = $snapshot.Items.Count
    ContainerLinks = $snapshot.ItemContainers.Count
    RoomLinks = $snapshot.ItemRooms.Count
}
