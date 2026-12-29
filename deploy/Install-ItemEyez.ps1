#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [ValidatePattern('^(?:[a-zA-Z0-9-]+\.)+[a-zA-Z0-9-]+$')]
    [string]$HostName = 'itemeyez.us',
    [ValidatePattern('^[0-9a-fA-F]{40}$')]
    [string]$CertificateThumbprint,
    [switch]$DeferSignIn,
    [switch]$RefreshToken,
    [switch]$RefreshProviders
)

$ErrorActionPreference = 'Stop'
if ($DeferSignIn -and $RefreshProviders) { throw 'Choose either -DeferSignIn or -RefreshProviders.' }
$siteName = 'ItemEyez'
$repository = 'death-scripts/item-eyez'
$dataRoot = 'C:\ProgramData\ItemEyez'
$appRoot = Join-Path $dataRoot 'app'
$appSettings = Join-Path $appRoot 'settings.json'
$appData = Join-Path $appRoot 'data'
$webRoot = 'C:\inetpub\ItemEyez'
$taskName = 'ItemEyez-PullProduction'
$settingsFile = Join-Path $dataRoot 'settings.json'
$tokenFile = Join-Path $dataRoot 'github-token.txt'
$updater = Join-Path $dataRoot 'Update-ItemEyez.ps1'
$source = Join-Path $PSScriptRoot 'Update-ItemEyez.ps1'

if (!$DeferSignIn -and ($RefreshProviders -or !(Test-Path -LiteralPath $appSettings)) -and
    !(Test-Path -LiteralPath (Join-Path $appRoot 'sqlserver.json') -PathType Leaf)) {
    throw 'Install with -DeferSignIn, run Install-ItemEyezSql.ps1, then return with -RefreshProviders.'
}

if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) {
    throw 'Run this installer with 64-bit Windows PowerShell (powershell.exe).'
}
if ([Uri]::CheckHostName($HostName) -ne 'Dns') { throw 'Enter the public DNS hostname without https:// or a port.' }
$HostName = $HostName.ToLowerInvariant()
if ($CertificateThumbprint) {
    $certificate = Get-Item -LiteralPath "Cert:\LocalMachine\My\$CertificateThumbprint"
    if (!$certificate.HasPrivateKey -or $certificate.NotAfter -le (Get-Date) -or $certificate.NotBefore -gt (Get-Date)) {
        throw 'Specify a currently valid server certificate with a private key.'
    }
}
if (!(Get-Module -ListAvailable WebAdministration)) {
    $result = Install-WindowsFeature -Name Web-Scripting-Tools
    if (!$result.Success) { throw 'Unable to install the IIS management scripting tools.' }
}
Import-Module WebAdministration
Add-Type -AssemblyName System.Security
if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw 'Extract both setup scripts into the same folder.' }
if (!(Get-WebGlobalModule -Name AspNetCoreModuleV2)) {
    throw 'IIS needs the ASP.NET Core Module V2. Install the .NET Hosting Bundle, then rerun setup.'
}

$site = Get-Website | Where-Object Name -eq $siteName
$pool = "IIS:\AppPools\$siteName"
foreach ($path in $dataRoot, $webRoot, $appRoot, $appData) {
    if (!(Test-Path -LiteralPath $path)) { continue }
    $item = Get-Item -LiteralPath $path -Force
    $owner = (Get-Acl -LiteralPath $path).GetOwner([Security.Principal.SecurityIdentifier]).Value
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $owner -notin 'S-1-5-18','S-1-5-32-544') {
        throw "The existing directory $path is not owned by this installer. Check it before continuing."
    }
}
$isInstalled = Test-Path -LiteralPath $settingsFile
if (!$isInstalled -and ($site -or (Test-Path $pool) -or (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue))) {
    throw 'An existing IIS site, pool or task already uses the ItemEyez name. Check its ownership before installing.'
}
if (!$isInstalled -and (Test-Path -LiteralPath $webRoot)) {
    throw "$webRoot already exists. Check its ownership before installing."
}
if ($isInstalled) {
    $old = Get-Content -LiteralPath $settingsFile -Raw | ConvertFrom-Json
    if ($old.HostName -ne $HostName -or $old.Repository -ne $repository) {
        throw 'The existing installation has different settings. Use its original hostname when rerunning setup.'
    }
}
if ($site -and ($site.applicationPool -ne $siteName -or !$site.physicalPath.StartsWith("$webRoot\", [StringComparison]::OrdinalIgnoreCase))) {
    throw 'The existing ItemEyez IIS site points to an unexpected pool or directory.'
}
foreach ($other in Get-Website | Where-Object Name -ne $siteName) {
    foreach ($binding in $other.bindings.Collection) {
        if (($binding.protocol -eq 'http' -and $binding.bindingInformation -like "*:80:$HostName") -or
            ($binding.protocol -eq 'https' -and $binding.bindingInformation -like "*:443:$HostName")) {
            throw "The hostname already belongs to IIS site '$($other.Name)'."
        }
    }
    if ($other.applicationPool -eq $siteName) { throw "Site '$($other.Name)' also uses the ItemEyez pool." }
}
if (Get-WebApplication | Where-Object applicationPool -eq $siteName) {
    throw 'An IIS application already uses the ItemEyez pool. This site requires a dedicated pool.'
}

function Set-DeploymentDirectoryAcl([string]$Path, [string]$PoolRights) {
    # Only administrators and SYSTEM may replace the privileged updater or release files.
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
        $identity = [Security.Principal.SecurityIdentifier]::new($sid)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identity, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    if ($PoolRights) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new("IIS AppPool\$siteName", $PoolRights, 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    if (!(Test-Path -LiteralPath $Path)) {
        [void][IO.Directory]::CreateDirectory($Path, $acl)
    } else {
        Set-Acl -LiteralPath $Path -AclObject $acl
    }
}

function Read-HiddenText([string]$Prompt) {
    $secret = Read-Host -Prompt $Prompt -AsSecureString
    try { return [Net.NetworkCredential]::new('', $secret).Password.Trim() }
    finally { $secret.Dispose() }
}

function Set-RepositoryAccess {
    $plain = ''
    if (!$DeferSignIn -or $RefreshToken) {
        Write-Host "Enter a fine-grained GitHub token for $repository with Contents read access. Leave blank for a public repository."
        $plain = Read-HiddenText 'GitHub token (hidden)'
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes($plain)
    try {
        $headers = @{ 'User-Agent' = 'ItemEyez-Setup' }
        if ($plain) { $headers.Authorization = "Bearer $plain" }
        $null = Invoke-RestMethod "https://api.github.com/repos/$repository/git/ref/heads/master" -Headers $headers -UseBasicParsing -TimeoutSec 30
        if ($plain) {
            $encrypted = [Security.Cryptography.ProtectedData]::Protect($bytes, $null, 'LocalMachine')
            [IO.File]::WriteAllText($tokenFile, [Convert]::ToBase64String($encrypted))
        } elseif (Test-Path -LiteralPath $tokenFile) {
            Remove-Item -LiteralPath $tokenFile
        }
    } finally {
        [Array]::Clear($bytes, 0, $bytes.Length)
    }
}

function Read-ProviderSettings {
    Write-Host "Register these exact web redirect addresses for the enabled providers:"
    Write-Host "Google   https://$HostName/signin-google"
    Write-Host "Facebook https://$HostName/signin-facebook"
    $authentication = @{}
    $googleId = (Read-Host 'Google web client ID (blank to disable Google)').Trim()
    if ($googleId) {
        $googleSecret = Read-HiddenText 'Google client secret (hidden)'
        if (!$googleSecret) { throw 'The Google client secret is required.' }
        $authentication.Google = @{ ClientId = $googleId; ClientSecret = $googleSecret }
    }
    $facebookId = (Read-Host 'Facebook app ID (blank to disable Facebook)').Trim()
    if ($facebookId) {
        $facebookSecret = Read-HiddenText 'Facebook app secret (hidden)'
        if (!$facebookSecret) { throw 'The Facebook app secret is required.' }
        $authentication.Facebook = @{ AppId = $facebookId; AppSecret = $facebookSecret }
    }
    if (!$authentication.Count) { throw 'Configure at least one sign-in provider.' }
    return @{ PublicOrigin = "https://$HostName"; Authentication = $authentication } | ConvertTo-Json -Depth 4
}

Set-DeploymentDirectoryAcl $dataRoot
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
if ($RefreshToken -or !$isInstalled) { Set-RepositoryAccess }
$configureProviders = $RefreshProviders -or !(Test-Path -LiteralPath $appSettings -PathType Leaf)
if ($configureProviders) {
    if ($DeferSignIn) {
        # Allow HTTPS setup before provider registration. Never replace a configured provider in this mode.
        $providerSettings = @{ PublicOrigin = "https://$HostName"; Authentication = @{ PendingRegistration = $true } } | ConvertTo-Json -Depth 4
        Write-Warning 'Sign-in is disabled. Run Install-ItemEyezSql.ps1 before returning with -RefreshProviders.'
    } else {
        $providerSettings = Read-ProviderSettings
    }
}

@{ Repository = $repository; HostName = $HostName } | ConvertTo-Json | Set-Content -LiteralPath $settingsFile -Encoding UTF8
Copy-Item -LiteralPath $source -Destination $updater -Force

if (!(Test-Path $pool)) { $null = New-WebAppPool -Name $siteName }
Set-ItemProperty $pool -Name managedRuntimeVersion -Value ''
Set-ItemProperty $pool -Name enable32BitAppOnWin64 -Value $false
Set-ItemProperty $pool -Name processModel.identityType -Value ApplicationPoolIdentity
Set-DeploymentDirectoryAcl $webRoot 'ReadAndExecute'
Set-DeploymentDirectoryAcl $appRoot 'ReadAndExecute'
Set-DeploymentDirectoryAcl $appData 'Modify'
if ($configureProviders) {
    [IO.File]::WriteAllText($appSettings, $providerSettings)
    Remove-Variable providerSettings
    if ($site -and (Get-WebAppPoolState -Name $siteName).Value -eq 'Started') {
        Restart-WebAppPool -Name $siteName
    }
}
$releases = Join-Path $webRoot 'releases'
$waiting = Join-Path $webRoot 'waiting'
$null = New-Item -ItemType Directory -Path $releases, $waiting -Force
if (!$site) {
    $null = New-Website -Name $siteName -Port 80 -HostHeader $HostName -PhysicalPath $waiting -ApplicationPool $siteName
} elseif (!(Get-WebBinding -Name $siteName -Protocol http -Port 80 -HostHeader $HostName)) {
    New-WebBinding -Name $siteName -Protocol http -Port 80 -HostHeader $HostName
}
if ($CertificateThumbprint) {
    $binding = Get-WebBinding -Name $siteName -Protocol https -Port 443 -HostHeader $HostName
    if (!$binding) {
        New-WebBinding -Name $siteName -Protocol https -Port 443 -HostHeader $HostName -SslFlags 1
        $binding = Get-WebBinding -Name $siteName -Protocol https -Port 443 -HostHeader $HostName
    }
    if ($binding.sslFlags -ne 1) { throw 'Expected a dedicated HTTPS binding with SNI enabled.' }
    $binding.AddSslCertificate($CertificateThumbprint, 'my')
} elseif (!(Get-WebBinding -Name $siteName -Protocol https -Port 443 -HostHeader $HostName)) {
    Write-Warning "Set up HTTPS with a certificate for $HostName using the VM certificate manager before signing in."
}
Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $siteName -Filter 'system.webServer/security/authentication/anonymousAuthentication' -Name userName -Value ''
if ((Get-WebsiteState -Name $siteName).Value -ne 'Started') { Start-Website -Name $siteName }

$action = New-ScheduledTaskAction -Execute "$PSHOME\powershell.exe" -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$updater`""
$poll = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(2) -RepetitionInterval (New-TimeSpan -Minutes 2)
$onBoot = New-ScheduledTaskTrigger -AtStartup
$taskSettings = New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 20)
$null = Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $poll, $onBoot -Settings $taskSettings -User 'SYSTEM' -RunLevel Highest -Force

Write-Host "Installed $siteName. Looking for the first production release now..."
& $updater
Write-Host "Site address: https://$HostName/   Deployment log: $dataRoot\update.log"
