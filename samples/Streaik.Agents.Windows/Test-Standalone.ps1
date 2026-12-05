param([Parameter(Mandatory)][string]$Executable)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path $Executable).Path
$scratch = Join-Path ([System.IO.Path]::GetTempPath()) "streaik-agents-$([Guid]::NewGuid())"
$appDirectory = New-Item -ItemType Directory -Path (Join-Path $scratch 'app')
$workingDirectory = New-Item -ItemType Directory -Path (Join-Path $scratch 'cwd')
$binary = Join-Path $appDirectory.FullName (Split-Path $source -Leaf)
$stdout = Join-Path $scratch 'stdout.txt'
$stderr = Join-Path $scratch 'stderr.txt'
$baseUrl = 'http://localhost:5001'
$origin = 'https://local.streaik.com'
$process = $null

function Request([string]$Path, [hashtable]$Headers = @{}, [string]$Method = 'GET') {
    Invoke-WebRequest -Uri ($baseUrl + $Path) -Headers $Headers -Method $Method `
        -TimeoutSec 10 -NoProxy -SkipHttpErrorCheck
}

try {
    # Run the executable alone and outside its own directory, without a gateway or Azure credentials.
    Copy-Item $source $binary
    $process = Start-Process $binary -WorkingDirectory $workingDirectory.FullName -PassThru `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr -Environment @{
            DOTNET_ROOT = (Join-Path $scratch 'no-dotnet')
            DOTNET_ROOT_X64 = (Join-Path $scratch 'no-dotnet')
            DOTNET_BUNDLE_EXTRACT_BASE_DIR = (Join-Path $scratch 'bundle')
            Local__Port = $null
            StreaikAgents__GatewayEndpoint = $null
        }

    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        if ($process.HasExited) { throw "Executable exited ($($process.ExitCode))." }
        $ready = $false
        try { $ready = (Request '/healthz').StatusCode -eq 200 } catch { }
        if (!$ready) { Start-Sleep -Milliseconds 250 }
    } until ($ready -or [DateTime]::UtcNow -ge $deadline)
    if (!$ready) { throw "Executable did not start at $baseUrl." }

    $preflight = Request '/v1/responses' @{
        Origin = $origin
        'Access-Control-Request-Method' = 'POST'
        'Access-Control-Request-Headers' = 'authorization,content-type,x-openai-key'
        'Access-Control-Request-Private-Network' = 'true'
    } 'OPTIONS'
    if ($preflight.StatusCode -ne 204 -or $preflight.Headers['Access-Control-Allow-Origin'] -ne $origin `
        -or $preflight.Headers['Access-Control-Allow-Private-Network'] -ne 'true') {
        throw 'Local web preflight failed.'
    }
    if ((Request '/healthz' @{ Origin = $baseUrl }).StatusCode -ne 200 `
        -or (Request '/healthz' @{ 'Sec-Fetch-Site' = 'none'; 'Sec-Fetch-Mode' = 'navigate' }).StatusCode -ne 200) {
        throw 'Same-origin or direct browser access failed.'
    }
    foreach ($untrusted in @(@{ Origin = 'https://untrusted.example' }, @{ Origin = 'null' },
            @{ 'Sec-Fetch-Site' = 'cross-site' }, @{ Host = 'untrusted.example' })) {
        if ((Request '/healthz' $untrusted).StatusCode -ne 403) { throw 'Untrusted request was not rejected.' }
    }

    $models = Request '/v1/models' @{ Origin = $origin }
    if ($models.StatusCode -ne 200 -or !$models.Headers['Access-Control-Allow-Origin'] `
        -or !(($models.Content | ConvertFrom-Json).data.id -contains 'OpenAIAgent')) {
        throw 'Bundled agent catalog failed.'
    }
    $openapi = Request '/openapi/v1.json'
    if ($openapi.StatusCode -ne 200) { throw 'Agents OpenAPI failed.' }
    Write-Host "Standalone agents passed smoke tests on $baseUrl."
} catch {
    foreach ($log in @($stdout, $stderr)) { if (Test-Path $log) { Get-Content $log } }
    throw
} finally {
    if ($process -and !$process.HasExited) { Stop-Process -Id $process.Id; $process.WaitForExit() }
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
