#Requires -Version 5.1
# Offline checks. No IIS, repository access, credentials or admin rights needed.
$ErrorActionPreference = 'Stop'
foreach ($name in 'Install-ItemEyez.ps1','Update-ItemEyez.ps1','Install-ItemEyezSql.ps1','Test-SqlExpress.ps1') {
    $errors = $null
    $scriptAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $name), [ref]$null, [ref]$errors)
    if ($errors) { throw ($errors -join [Environment]::NewLine) }
    if ($name -eq 'Install-ItemEyez.ps1') {
        $hostParameter = $scriptAst.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq 'HostName' }
        $siteHost = $hostParameter.DefaultValue.Value
        if ($siteHost -cne 'itemeyez.us') { throw 'Unexpected default IIS hostname.' }
    }
}
. "$PSScriptRoot\Update-ItemEyez.ps1"
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression

function Assert-DeploymentFailure([scriptblock]$Operation, [string]$Pattern) {
    try { & $Operation }
    catch {
        if ($_.Exception.Message -notlike $Pattern) { throw }
        return
    }
    throw "Expected failure matching $Pattern"
}

function Get-OrSwitchSitePath([string]$Expected, [string]$NewPath) {
    if (!$NewPath) { return $script:currentPath }
    if ($Expected -ne $script:currentPath) { throw 'Unexpected previous site path.' }
    $script:currentPath = $NewPath
}

function Test-SiteResponse([string]$Path, [string]$ExpectedText) {
    if ($Path -eq 'itemeyez-revision.txt') { return $ExpectedText -ceq $sha }
    if ($Path -eq 'health') { return $healthy -and $ExpectedText -ceq 'OK' }
    throw "Unexpected request for $Path"
}

$temp = [IO.Path]::GetTempPath()
$folder = 'ItemEyez-' + [Guid]::NewGuid().ToString('N')
$webRoot = (New-Item -ItemType Directory -Path (Join-Path $temp $folder)).FullName
try {
    $zip = Join-Path $webRoot $assetName
    $archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
    try {
        foreach ($name in 'web.config', 'ItemEyez.Web.exe', 'wwwroot/index.html') {
            $null = $archive.CreateEntry($name)
        }
    } finally { $archive.Dispose() }
    $releaseRoot = (New-Item -ItemType Directory -Path (Join-Path $webRoot 'releases')).FullName
    $sha = 'a' * 40
    $target = Join-Path $releaseRoot $sha
    [IO.File]::WriteAllText("$zip.sha256", ('0' * 64))
    Assert-DeploymentFailure { Expand-Release $zip $target } 'Checksum verification failed*'
    [IO.File]::WriteAllText("$zip.sha256", (Get-FileHash -LiteralPath $zip).Hash)
    Expand-Release $zip $target
    Assert-SitePath $target
    Assert-DeploymentFailure { Assert-SitePath (Join-Path $webRoot $sha) } 'Unexpected IIS physical path*'
    $archive = [IO.Compression.ZipFile]::Open($zip, 'Update')
    try { $null = $archive.CreateEntry('../escape') } finally { $archive.Dispose() }
    [IO.File]::WriteAllText("$zip.sha256", (Get-FileHash -LiteralPath $zip).Hash)
    Assert-DeploymentFailure { Expand-Release $zip (Join-Path $webRoot 'invalid') } '*unsafe Windows path*'

    $pendingPath = Join-Path $webRoot 'pending.json'
    $rejectedPath = Join-Path $webRoot 'rejected-sha.txt'
    $logPath = Join-Path $webRoot 'update.log'
    $previous = (New-Item -ItemType Directory -Path (Join-Path $releaseRoot ('b' * 40))).FullName
    $pending = @{ Sha = $sha; Previous = $previous }
    $currentPath = $target
    $healthy = $false
    [IO.File]::WriteAllText($pendingPath, ($pending | ConvertTo-Json))
    Assert-DeploymentFailure { Complete-Cutover $pending 1 } 'Site check failed*'
    if ($currentPath -ne $previous -or [IO.File]::ReadAllText($rejectedPath) -cne $sha -or (Test-Path $pendingPath)) {
        throw 'Failure did not restore the previous site and mark the failed revision.'
    }
    Remove-Item -LiteralPath $rejectedPath
    $currentPath = $target
    $healthy = $true
    [IO.File]::WriteAllText($pendingPath, ($pending | ConvertTo-Json))
    Complete-Cutover $pending 1
    if ($currentPath -ne $target -or (Test-Path $pendingPath) -or !(Test-Path $previous) -or !(Test-Path $target)) {
        throw 'Successful deployment failed to retain the current and previous releases.'
    }
    Write-Output 'Offline deployment checks passed.'
} finally {
    $resolved = (Resolve-Path -LiteralPath $webRoot).Path
    if ($resolved -eq [IO.Path]::GetFullPath((Join-Path $temp $folder)) -and $folder -cmatch '^ItemEyez-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
