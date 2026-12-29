#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$siteName = 'ItemEyez'
$dataRoot = 'C:\ProgramData\ItemEyez'
$webRoot = 'C:\inetpub\ItemEyez'
$releaseRoot = Join-Path $webRoot 'releases'
$logPath = Join-Path $dataRoot 'update.log'
$pendingPath = Join-Path $dataRoot 'pending.json'
$rejectedPath = Join-Path $dataRoot 'rejected-sha.txt'
$assetName = 'ItemEyez.Web-win-x64.zip'

function Write-UpdateLog([string]$Message) {
    if ((Test-Path $logPath) -and (Get-Item $logPath).Length -gt 1MB) {
        Move-Item -LiteralPath $logPath -Destination "$logPath.1" -Force
    }
    $line = "$(Get-Date -Format o) $Message"
    Add-Content -LiteralPath $logPath -Value $line
    Write-Output $line
}

function Get-ProductionRevision {
    $ref = Invoke-RestMethod "$api/git/ref/heads/master" -Headers $headers -UseBasicParsing -TimeoutSec 30
    if ($ref.object.type -ne 'commit' -or $ref.object.sha -cnotmatch '^[a-f0-9]{40}$') {
        throw 'GitHub did not return a commit for the master branch.'
    }
    return $ref.object.sha
}

function Get-ReleaseAsset($Release, [string]$Name, [string]$Destination) {
    $assets = @($Release.assets | Where-Object { $_.name -ceq $Name -and $_.state -eq 'uploaded' })
    if ($assets.Count -ne 1 -or [string]$assets[0].id -notmatch '^\d+$') {
        throw "The release is missing the uploaded asset $Name."
    }
    $downloadHeaders = $headers.Clone()
    $downloadHeaders.Accept = 'application/octet-stream'
    $null = Invoke-WebRequest "$api/releases/assets/$($assets[0].id)" -Headers $downloadHeaders `
        -UseBasicParsing -OutFile $Destination -TimeoutSec 600
}

function Expand-Release([string]$ZipPath, [string]$Destination) {
    $checksum = [IO.File]::ReadAllText("$ZipPath.sha256").Trim()
    if ($checksum -notmatch '^[0-9a-f]{64}$' -or
        (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash -ne $checksum) {
        throw "Checksum verification failed for $assetName."
    }
    $archive = [IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            # Windows normalizes trailing dots and spaces and interprets colons as data streams.
            if ([IO.Path]::IsPathRooted($name) -or $name.Contains(':') -or
                $name -match '(?:[. ](?:[/\\]|$)|(?:^|[/\\])(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:[./\\]|$))') {
                throw 'The release ZIP contains an unsafe Windows path.'
            }
        }
    } finally {
        $archive.Dispose()
    }
    [IO.Compression.ZipFile]::ExtractToDirectory($ZipPath, $Destination)
    foreach ($name in @('web.config', 'ItemEyez.Web.exe', 'wwwroot\index.html')) {
        if (-not [IO.File]::Exists((Join-Path $Destination $name))) {
            throw "The release ZIP is missing $name at its root."
        }
    }
}

function Assert-SitePath([string]$Path) {
    if ($Path -eq (Join-Path $webRoot 'waiting')) { return }
    if ($Path -notmatch ('^' + [regex]::Escape($releaseRoot) + '\\[a-f0-9]{40}$')) {
        throw "Unexpected IIS physical path for $siteName."
    }
}

# Read fresh IIS configuration each time. Commit only the new physical path and recycle this pool.
function Get-OrSwitchSitePath([string]$Expected, [string]$NewPath) {
    $manager = New-Object Microsoft.Web.Administration.ServerManager
    try {
        $site = $manager.Sites[$siteName]
        $pool = $manager.ApplicationPools[$siteName]
        if (-not $site -or -not $pool -or $site.Applications['/'].ApplicationPoolName -ne $siteName) {
            throw "IIS site $siteName must use its own application pool named $siteName."
        }
        $bindings = @($site.Bindings | Where-Object {
            $_.Protocol -eq 'http' -and $_.BindingInformation -in @("*:80:$siteHost", "127.0.0.1:80:$siteHost")
        })
        if (-not $bindings) { throw "Missing HTTP host binding for $siteHost on $siteName." }
        $vdir = $site.Applications['/'].VirtualDirectories['/']
        $current = $vdir.PhysicalPath
        Assert-SitePath $current
        if (-not $NewPath) { return $current }
        Assert-SitePath $NewPath
        if ($current -ne $Expected) { throw 'The IIS physical path changed during this deployment.' }
        foreach ($otherSite in $manager.Sites) {
            foreach ($app in $otherSite.Applications) {
                if ($app.ApplicationPoolName -eq $siteName -and ($otherSite.Name -ne $siteName -or $app.Path -ne '/')) {
                    throw "Another IIS application shares the $siteName pool."
                }
            }
        }
        $vdir.PhysicalPath = $NewPath
        $manager.CommitChanges()
        if ($pool.State -eq 'Stopped') { $null = $pool.Start() }
        else { $null = $pool.Recycle() }
    } finally {
        $manager.Dispose()
    }
}

function Test-SiteResponse([string]$Path, [string]$ExpectedText) {
    $request = [Net.HttpWebRequest]::Create("http://127.0.0.1/$Path")
    $request.Host = $siteHost
    $request.Proxy = $null
    $request.AllowAutoRedirect = $false
    $request.Timeout = 4000
    $request.ReadWriteTimeout = 4000
    $response = $null
    try {
        $response = $request.GetResponse()
        if ([int]$response.StatusCode -ne 200) { return $false }
        $stream = $response.GetResponseStream()
        $reader = New-Object IO.StreamReader($stream)
        try { return ($reader.ReadToEnd() -ceq $ExpectedText) } finally { $reader.Dispose() }
    } catch [Net.WebException] {
        if ($_.Exception.Response) { $_.Exception.Response.Close() }
        return $false
    } finally {
        if ($response) { $response.Close() }
    }
}

function Complete-Cutover($Pending, [int]$Attempts = 15) {
    $target = Join-Path $releaseRoot $Pending.Sha
    if ((Get-OrSwitchSitePath) -eq $target) {
        for ($i = 0; $i -lt $Attempts; $i++) {
            if ($i) { Start-Sleep -Seconds 2 }
            if ((Test-SiteResponse 'itemeyez-revision.txt' $Pending.Sha) -and (Test-SiteResponse 'health' 'OK')) {
                Remove-Item -LiteralPath $pendingPath
                Write-UpdateLog "Deployed $($Pending.Sha) to $siteHost."
                # Only delete our SHA-named directories. Keep the immediate rollback release.
                Get-ChildItem -LiteralPath $releaseRoot -Directory | Where-Object {
                    $_.Name -cmatch '^[0-9a-f]{40}$' -and $_.FullName -notin @($target, $Pending.Previous) -and
                    -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
                } | Remove-Item -Recurse -Force
                return
            }
        }
        Get-OrSwitchSitePath $target $Pending.Previous
        [IO.File]::WriteAllText($rejectedPath, $Pending.Sha)
        Remove-Item -LiteralPath $pendingPath
        throw "Site check failed for $($Pending.Sha). Restored $($Pending.Previous). Merge a fix or remove $rejectedPath to retry."
    }
    # A previous run could have stopped just before changing IIS, or just after rolling back.
    if ((Get-OrSwitchSitePath) -ne $Pending.Previous) { throw 'IIS was changed outside the pending deployment.' }
    Remove-Item -LiteralPath $pendingPath
}

# Dot sourcing lets the offline deployment tests exercise these functions without touching IIS.
if ($MyInvocation.InvocationName -eq '.') { return }

$lock = $null
$work = $null
$staging = $null
try {
    try {
        $lock = [IO.File]::Open((Join-Path $dataRoot 'update.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    } catch [IO.IOException] {
        if (($_.Exception.HResult -band 65535) -eq 32) { return }
        throw
    }
    $settings = Get-Content -Raw -LiteralPath (Join-Path $dataRoot 'settings.json') | ConvertFrom-Json
    $siteHost = [string]$settings.HostName
    if ([Uri]::CheckHostName($siteHost) -ne 'Dns' -or
        $settings.Repository -ne 'death-scripts/item-eyez') {
        throw 'settings.json must contain a DNS HostName and the ItemEyez repository.'
    }
    if (!(Test-Path -LiteralPath (Join-Path $dataRoot 'app\settings.json') -PathType Leaf)) {
        throw 'The application settings file is missing. Rerun Install-ItemEyez.ps1.'
    }
    Add-Type -Path "$env:windir\System32\inetsrv\Microsoft.Web.Administration.dll"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (Test-Path $pendingPath) {
        $pending = Get-Content -LiteralPath $pendingPath -Raw | ConvertFrom-Json
        if ($pending.Sha -cnotmatch '^[0-9a-f]{40}$' -or -not $pending.Previous) { throw 'Invalid pending deployment record.' }
        Complete-Cutover $pending
    }
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $api = "https://api.github.com/repos/$($settings.Repository)"
    $headers = @{ Accept = 'application/vnd.github+json' }
    $tokenPath = Join-Path $dataRoot 'github-token.txt'
    if (Test-Path $tokenPath) {
        Add-Type -AssemblyName System.Security
        $cipher = [Convert]::FromBase64String(([IO.File]::ReadAllText($tokenPath)).Trim())
        $bytes = [Security.Cryptography.ProtectedData]::Unprotect($cipher, $null, 'LocalMachine')
        try { $headers.Authorization = 'Bearer ' + [Text.Encoding]::UTF8.GetString($bytes).Trim() }
        finally { [Array]::Clear($bytes, 0, $bytes.Length) }
    }
    $sha = Get-ProductionRevision
    if ([IO.File]::Exists($rejectedPath)) {
        if ([IO.File]::ReadAllText($rejectedPath).Trim() -ceq $sha) { return }
        Remove-Item -LiteralPath $rejectedPath
    }
    $target = Join-Path $releaseRoot $sha
    $previous = Get-OrSwitchSitePath
    if ($previous -eq $target) { return }
    if (-not [IO.Directory]::Exists($target)) {
        try {
            $release = Invoke-RestMethod "$api/releases/tags/production-$sha" -Headers $headers -UseBasicParsing -TimeoutSec 30
        } catch {
            # The master push usually reaches the API before Actions has published its release.
            if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 404) { return }
            throw
        }
        if ($release.draft -or $release.prerelease -or $release.tag_name -cne "production-$sha") { return }
        $id = [Guid]::NewGuid().ToString('N')
        $work = [IO.Directory]::CreateDirectory((Join-Path $dataRoot "download-$id")).FullName
        $zip = Join-Path $work $assetName
        Get-ReleaseAsset $release $assetName $zip
        Get-ReleaseAsset $release "$assetName.sha256" "$zip.sha256"
        $staging = Join-Path $releaseRoot "stage-$id"
        Expand-Release $zip $staging
        $staticRoot = [IO.Directory]::CreateDirectory((Join-Path $staging 'wwwroot')).FullName
        [IO.File]::WriteAllText((Join-Path $staticRoot 'itemeyez-revision.txt'), $sha)
        [IO.Directory]::Move($staging, $target)
    }
    if ((Get-ProductionRevision) -ne $sha) { return }
    $pending = @{ Previous = $previous; Sha = $sha }
    # Save rollback information before modifying IIS, including across restarts of the scheduled task.
    [IO.File]::WriteAllText("$pendingPath.tmp", ($pending | ConvertTo-Json -Compress))
    [IO.File]::Move("$pendingPath.tmp", $pendingPath)
    try {
        Get-OrSwitchSitePath $previous $target
    } catch {
        # A pool operation can fail after IIS has already committed the path.
        if ((Get-OrSwitchSitePath) -eq $target) { Get-OrSwitchSitePath $target $previous }
        throw
    }
    Complete-Cutover $pending
} catch {
    Write-UpdateLog "Update failed. $($_.Exception.Message)"
    throw
} finally {
    foreach ($path in @($work, $staging)) {
        if ($path -and [IO.Directory]::Exists($path)) { Remove-Item -LiteralPath $path -Recurse -Force }
    }
    if ($lock) { $lock.Dispose() }
}
