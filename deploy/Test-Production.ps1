#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[a-f0-9]{40}$')]
    [string]$Revision,
    [ValidateRange(0, 900)]
    [int]$WaitSeconds = 0,
    [ValidateSet('Google', 'Facebook')]
    [string[]]$RequireProvider = @(),
    [switch]$RequireSqlServer
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$handler.UseCookies = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.BaseAddress = [uri]'https://itemeyez.us/'
$client.Timeout = [TimeSpan]::FromSeconds(10)
$client.DefaultRequestHeaders.Add('Cache-Control', 'no-cache')

function Read-PublicEndpoint([string]$Path, [int]$Expected = 200) {
    # Never read or log the body if a protected endpoint unexpectedly allows access.
    $response = $client.GetAsync($Path, [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
    try {
        $status = [int]$response.StatusCode
        if ($status -ne $Expected) { throw "$Path returned $status. Expected $Expected." }
        if ($Path -eq '/health') {
            if ($response.Headers.Contains('X-ItemEyez-Sqlite-Empty')) { throw 'Unexpected internal setup header.' }
            $script:database = $response.Headers.GetValues('X-ItemEyez-Database') -join ','
            if ($script:database -notin 'SqlServer','Sqlite') { throw 'Unexpected database provider.' }
            if ($RequireSqlServer -and $script:database -ne 'SqlServer') { throw 'Waiting for SQL Express activation.' }
        }
        if ($Expected -eq 200) { return $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() }
    } finally { $response.Dispose() }
}

try {
    $deadline = [DateTime]::UtcNow.AddSeconds($WaitSeconds)
    while ($true) {
        try {
            if ((Read-PublicEndpoint '/itemeyez-revision.txt') -cne $Revision) { throw 'The requested revision is not live.' }
            if ((Read-PublicEndpoint '/health') -cne 'OK') { throw 'Database health check failed.' }
            if ((Read-PublicEndpoint '/') -notmatch '<title>ItemEyez') { throw 'Missing ItemEyez landing page.' }
            break
        } catch {
            if ([DateTime]::UtcNow -ge $deadline) { throw }
            # A newer push supersedes this release even if the VM never downloads it.
            if ($env:GITHUB_ACTIONS -eq 'true' -and $env:GH_TOKEN) {
                $head = gh api "repos/$env:GITHUB_REPOSITORY/git/ref/heads/master" --jq '.object.sha'
                if ($LASTEXITCODE -eq 0 -and $head -cmatch '^[a-f0-9]{40}$' -and $head -cne $Revision) {
                    Write-Output "Superseded by $head. Its workflow will verify production."
                    return
                }
            }
            Write-Output "Waiting for IIS. $($_.Exception.Message)"
            Start-Sleep -Seconds 15
        }
    }

    Read-PublicEndpoint '/api/inventory' 401
    Read-PublicEndpoint '/auth/login/Development' 404
    $session = Read-PublicEndpoint '/api/session' | ConvertFrom-Json
    if ($null -eq $session.providers -or $null -ne $session.user -or
        @($session.providers | Where-Object { $_ -cnotin 'Google','Facebook' }).Count) {
        throw 'Unexpected anonymous session or login provider.'
    }
    foreach ($provider in $RequireProvider) {
        if ($provider -notin $session.providers) { throw "$provider is not configured." }
    }
    $providers = if ($session.providers.Count) { $session.providers -join ', ' } else { 'pending registration' }
    if ($session.providers.Count -and $script:database -ne 'SqlServer') {
        throw 'Production sign-in requires SQL Server.'
    }
    Write-Output "Verified $Revision at $($client.BaseAddress) with a healthy $script:database database and private inventory. Sign-in providers are $providers."
} finally { $client.Dispose() }
