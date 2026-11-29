#requires -Version 5.1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'KeiBuild'
$binary = Join-Path $project 'bin\Release\net10.0\KeiBuild.exe'
$port = 5117
$url = "http://localhost:$port"
try {
    $listener = Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($listener) {
        $server = Get-Process -Id $listener.OwningProcess
        if ($server.Path -ne $binary) { throw "Port $port is used by another program. Close it or use the Research page in Visual Studio." }
    } else {
        if (!(Get-Command dotnet.exe -ErrorAction SilentlyContinue) -or !(& dotnet --list-sdks | Select-String '^10\.')) {
            throw 'Install the .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0, then double-click again.'
        }
        if (!(Get-Command docker.exe -ErrorAction SilentlyContinue)) {
            Write-Host 'Install Docker Desktop for local PostgreSQL, or configure an external research database.'
        }
        & dotnet build (Join-Path $project 'KeiBuild.csproj') -c Release -v:q --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Web build failed. Check the .NET SDK and restore connectivity.' }
        $env:ASPNETCORE_ENVIRONMENT = 'Development'
        $env:Research__LocalAdmin = 'true'
        $logs = Join-Path $root '.local\research\launcher'
        [IO.Directory]::CreateDirectory($logs) | Out-Null
        $server = Start-Process -FilePath $binary -ArgumentList '--urls',$url -WorkingDirectory $project -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $logs 'web.log') -RedirectStandardError (Join-Path $logs 'web-error.log')
    }
    $ready = $false
    for ($n=0; $n -lt 45; $n++) {
        if ($server.HasExited) { throw 'The web host exited. Check .local\research\launcher\web-error.log.' }
        try {
            $response = Invoke-WebRequest -UseBasicParsing "$url/research/access" -TimeoutSec 2
            if ($response.StatusCode -eq 200) { $ready = $true; break }
        } catch { Start-Sleep -Milliseconds 500 }
    }
    if (!$ready) { throw "The local website did not become ready on port $port." }
    # Only hand the local browser a single-use pairing code for our verified web executable.
    $owner = Get-NetTCPConnection -State Listen -LocalPort $port | Where-Object OwningProcess -eq $server.Id
    if (!$owner) { throw 'The local listener changed during startup.' }
    $key = [IO.File]::ReadAllText((Join-Path $env:LOCALAPPDATA "KeiBuild\dashboard-$($server.Id).key"))
    if ($key -notmatch '^[a-f0-9]{48}$') { throw 'Local pairing is unavailable. Open the Research page to pair manually.' }
    Start-Process "$url/research/access#$key"
} catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}

