<#
.SYNOPSIS
  Installs the packaged zip the way the README does, and checks that the Windows service starts and keeps running.
.DESCRIPTION
  Runs in CI in Windows PowerShell 5.1, on x64 and on Windows 11 on Arm (where the x64 exe runs under emulation).
  Uses made-up credentials, unreachable .invalid addresses and dry-run mode, so nothing is sent to PVOutput. Two
  readings written beforehand check that the service reads its files and prepares uploads.
#>
param([Parameter(Mandatory)][string]$ZipPath, [int]$WaitSeconds = 30)
$ErrorActionPreference = 'Stop'

function Assert-That([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "FAILED: $Message" }
    Write-Host "OK: $Message"
}

$app = 'C:\Program Files\PVOutputService'
$data = 'C:\ProgramData\PVOutputService'
$exe = Join-Path $app 'PVOutputService.exe'
$configPath = Join-Path $app 'pvoutput.json'
$utf8 = New-Object System.Text.UTF8Encoding $false   # no BOM
Write-Host "OS architecture: $((Get-CimInstance Win32_OperatingSystem).OSArchitecture)"

Expand-Archive -LiteralPath $ZipPath -DestinationPath $app -Force

$config = Get-Content -LiteralPath (Join-Path $app 'pvoutput.sample.json') -Raw | ConvertFrom-Json
$config.PvOutput.ApiKey = 'ci-key'
$config.PvOutput.ServiceUrl = 'https://pvoutput.invalid'
$config.PvOutput.DryRun = $true
$config.LogDirectory = $data
$config.TimeZone = $null
$config.Powerwall.Url = 'https://gateway.invalid/api/meters/aggregates'
$config.Powerwall.LoginUrl = 'https://gateway.invalid/api/login/Basic'
$config.Powerwall.LoginPassword = 'ci-password'
$config.Powerwall.SocUrl = 'https://gateway.invalid/api/system_status/soe'
$config.Powerwall.CertificateThumbprint = 'A1B2C3D4E5F60718293A4B5C6D7E8F9012345678'
[System.IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json -Depth 5), $utf8)
# The README's command for protecting the file before typing secrets into it.
icacls $configPath /inheritance:r /grant:r '*S-1-5-32-544:F' '*S-1-5-18:F' | Out-Null
Assert-That ($LASTEXITCODE -eq 0) "the README's icacls command works"
# An extra permission that the installer must remove, because the file holds secrets.
icacls $configPath /grant '*S-1-5-32-545:R' | Out-Null   # Users
if ($LASTEXITCODE -ne 0) { throw "Adding a permission for the test failed (exit code $LASTEXITCODE)." }

# Half an hour apart, so at least one is outside the few minutes around midnight that are never uploaded.
New-Item -ItemType Directory -Force -Path $data | Out-Null
foreach ($minutesAgo in 60, 30) {
    $time = (Get-Date).AddMinutes(-$minutesAgo)
    $line = $time.ToString('yyyyMMdd;HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture) +
        ';-1000.0;236.4;3422;-1.000;-1.000;NaN;NaN;NaN;NaN;NaN;NaN'
    [System.IO.File]::AppendAllText((Join-Path $data "PW0-$($time.ToString('yyyy-MM-dd')).log"), "$line`r`n", $utf8)
}

& (Join-Path $app 'install-service.ps1')
Start-Sleep -Seconds $WaitSeconds

# All the daily files are read as one, oldest first, so crossing midnight doesn't matter.
function Get-ServiceLog {
    Get-ChildItem -LiteralPath (Join-Path $data 'service-logs') -Filter 'pvoutput-*.log' -ErrorAction SilentlyContinue |
        Sort-Object Name | Get-Content -Encoding UTF8
}
$started = 'Starting PVOutput Integration Service'
$log = @(Get-ServiceLog)
Write-Host '--- service log ---'
$log | Write-Host
Write-Host '-------------------'

Assert-That ((Get-Service PVOutputService).Status -eq 'Running') "the service is still running after $WaitSeconds seconds"
Assert-That (@($log -match $started).Count -eq 1) 'it started once'
Assert-That (@($log -match 'FATAL').Count -eq 0) 'nothing fatal was logged'
Assert-That (@($log -match '>>> \d{8},\d\d:\d\d,-1,-1,-1\.0,3422,').Count -ge 1) 'it read the saved readings and prepared an upload'
Assert-That (@($log -match 'Dry run: \d+ status').Count -ge 1) 'dry run sent nothing'
Assert-That (@($log -match 'ci-key|ci-password').Count -eq 0) 'no secrets were logged'

$readers = @((Get-Acl -LiteralPath $configPath).Access |
    ForEach-Object { $_.IdentityReference.Translate([System.Security.Principal.SecurityIdentifier]).Value } | Sort-Object -Unique)
Assert-That (($readers -join ',') -eq 'S-1-5-18,S-1-5-32-544') 'only Administrators and SYSTEM can read pvoutput.json'

foreach ($restart in @{ Name = 'a restart'; Run = { Restart-Service PVOutputService } },
                     @{ Name = 'running the installer again'; Run = { & (Join-Path $app 'install-service.ps1') } }) {
    $before = @(Get-ServiceLog)
    & $restart.Run
    Start-Sleep -Seconds 10
    $after = @(Get-ServiceLog)
    $kept = $after.Count -ge $before.Count -and -not (Compare-Object $before $after[0..($before.Count - 1)] -SyncWindow 0)
    Assert-That $kept "$($restart.Name) kept everything already in the log"
    Assert-That (@($after -match $started).Count -eq @($before -match $started).Count + 1) "$($restart.Name) started the service once more"
    Assert-That ((Get-Service PVOutputService).Status -eq 'Running') "the service is running after $($restart.Name)"
    $path = (Get-CimInstance Win32_Service -Filter "Name='PVOutputService'").PathName
    Assert-That ($path -eq "`"$exe`"") "the service's command line is right after $($restart.Name): $path"
}

& (Join-Path $app 'uninstall-service.ps1')
Start-Sleep -Seconds 3
Assert-That (-not (Get-Service PVOutputService -ErrorAction SilentlyContinue)) 'the service was removed'
