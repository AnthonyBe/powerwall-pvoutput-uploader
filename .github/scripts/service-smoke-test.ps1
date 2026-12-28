<#
.SYNOPSIS
  Installs the packaged zip the way the README does, and checks that the Windows service starts and keeps running.
.DESCRIPTION
  Runs in CI in Windows PowerShell 5.1, on x64 and on Windows 11 on Arm (where the x64 exe runs under emulation).
  Uses made-up credentials, unreachable .invalid addresses and dry-run mode, so nothing is sent to PVOutput. Two
  readings written beforehand check that the service reads its files and prepares uploads.
  Then installs version 2.0.2, which had another name, and checks that this version takes over from it.
#>
param([Parameter(Mandatory)][string]$ZipPath, [Parameter(Mandatory)][string]$OldZipPath, [int]$WaitSeconds = 30)
$ErrorActionPreference = 'Stop'

function Assert-That([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "FAILED: $Message" }
    Write-Host "OK: $Message"
}

$app = 'C:\Program Files\PowerwallUploader'
$data = 'C:\ProgramData\PowerwallUploader'
$exe = Join-Path $app 'PowerwallUploader.exe'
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
$config.CheckForUpdates = $false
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

& (Join-Path $app 'install-service.ps1') -WarningVariable warned
Assert-That (-not ($warned -match 'may be able to')) "nothing about a normal install is open to other accounts $warned"
Start-Sleep -Seconds $WaitSeconds

# All the daily files are read as one, oldest first, so crossing midnight doesn't matter.
function Get-ServiceLog {
    Get-ChildItem -LiteralPath (Join-Path $data 'service-logs') -Filter 'pvoutput-*.log' -ErrorAction SilentlyContinue |
        Sort-Object Name | Get-Content -Encoding UTF8
}
$started = 'Starting Powerwall PVOutput Uploader'
$log = @(Get-ServiceLog)
Write-Host '--- service log ---'
$log | Write-Host
Write-Host '-------------------'

Assert-That ((Get-Service PowerwallUploader).Status -eq 'Running') "the service is still running after $WaitSeconds seconds"
Assert-That (@($log -match $started).Count -eq 1) 'it started once'
Assert-That (@($log -match 'FATAL').Count -eq 0) 'nothing fatal was logged'
Assert-That (@($log -match '>>> \d{8},\d\d:\d\d,-1,-1,-1\.0,3422,').Count -ge 1) 'it read the saved readings and prepared an upload'
Assert-That (@($log -match 'Dry run: \d+ status').Count -ge 1) 'dry run sent nothing'
Assert-That (@($log -match 'ci-key|ci-password').Count -eq 0) 'no secrets were logged'

function Get-Reader([string]$Path) {
    @((Get-Acl -LiteralPath $Path).Access | ForEach-Object {
        $_.IdentityReference.Translate([System.Security.Principal.SecurityIdentifier]).Value } | Sort-Object -Unique) -join ','
}
$onlyAdmins = 'S-1-5-18,S-1-5-32-544'
Assert-That ((Get-Reader $configPath) -eq $onlyAdmins) 'only Administrators and SYSTEM can read pvoutput.json'
Assert-That ((Get-Reader $data) -eq $onlyAdmins) 'only Administrators and SYSTEM can read the log folder'

foreach ($restart in @{ Name = 'a restart'; Run = { Restart-Service PowerwallUploader } },
                     @{ Name = 'running the installer again'; Run = { & (Join-Path $app 'install-service.ps1') } }) {
    $before = @(Get-ServiceLog)
    & $restart.Run
    Start-Sleep -Seconds 10
    $after = @(Get-ServiceLog)
    $kept = $after.Count -ge $before.Count -and -not (Compare-Object $before $after[0..($before.Count - 1)] -SyncWindow 0)
    Assert-That $kept "$($restart.Name) kept everything already in the log"
    Assert-That (@($after -match $started).Count -eq @($before -match $started).Count + 1) "$($restart.Name) started the service once more"
    Assert-That ((Get-Service PowerwallUploader).Status -eq 'Running') "the service is running after $($restart.Name)"
    $path = (Get-CimInstance Win32_Service -Filter "Name='PowerwallUploader'").PathName
    Assert-That ($path -eq "`"$exe`"") "the service's command line is right after $($restart.Name): $path"
}

& (Join-Path $app 'uninstall-service.ps1')
Start-Sleep -Seconds 3
Assert-That (-not (Get-Service PowerwallUploader -ErrorAction SilentlyContinue)) 'the service was removed'

# --- A settings file somewhere else, chosen with PVOUTPUT_CONFIG for the whole computer ---
$elsewhere = Join-Path $data 'elsewhere.json'
Copy-Item -LiteralPath $configPath -Destination $elsewhere
icacls $elsewhere /grant '*S-1-5-32-545:R' | Out-Null   # Users
if ($LASTEXITCODE -ne 0) { throw "Adding a permission for the test failed (exit code $LASTEXITCODE)." }
[Environment]::SetEnvironmentVariable('PVOUTPUT_CONFIG', $elsewhere, 'Machine')
try {
    & (Join-Path $app 'install-service.ps1')
    Assert-That ((Get-Reader $elsewhere) -eq $onlyAdmins) 'a settings file chosen with PVOUTPUT_CONFIG is protected too'
    & (Join-Path $app 'uninstall-service.ps1')
} finally {
    [Environment]::SetEnvironmentVariable('PVOUTPUT_CONFIG', $null, 'Machine')
    $env:PVOUTPUT_CONFIG = $null
}
Remove-Item -LiteralPath $elsewhere
Start-Sleep -Seconds 3

# --- Another file in C:\Program Files, which is safe already, and a secret in a variable: warnings only ---
$notes = Join-Path $app 'test.txt'
Set-Content -LiteralPath $notes -Value 'output of test'
$notesBefore = (Get-Acl -LiteralPath $notes).Sddl
[Environment]::SetEnvironmentVariable('PVOUTPUT_PvOutput__ApiKey', 'ci-key', 'Machine')
try {
    & (Join-Path $app 'install-service.ps1') -WarningVariable warned
    Assert-That ((Get-Service PowerwallUploader).Status -eq 'Running') 'another file in C:\Program Files stops nothing'
    Assert-That ("$warned" -match 'test\.txt' -and (Get-Acl -LiteralPath $notes).Sddl -eq $notesBefore) 'it gives a warning, and the file is unchanged'
    Assert-That ("$warned" -match 'can read the PVOUTPUT_PvOutput__ApiKey variable') 'an API key in a variable gives a warning'
    & (Join-Path $app 'uninstall-service.ps1')
} finally {
    [Environment]::SetEnvironmentVariable('PVOUTPUT_PvOutput__ApiKey', $null, 'Machine')
    $env:PVOUTPUT_PvOutput__ApiKey = $null
}
Remove-Item -LiteralPath $notes

# --- Taking over from version 2.0.2 ---
$oldApp = 'C:\Program Files\PVOutputService'
$oldConfig = Join-Path $oldApp 'pvoutput.json'
$oldStarted = 'Starting PVOutput Integration Service'
Start-Sleep -Seconds 3
Expand-Archive -LiteralPath $OldZipPath -DestinationPath $oldApp -Force
icacls $data /reset /T /Q | Out-Null   # as version 2 left it
if ($LASTEXITCODE -ne 0) { throw "Resetting the log folder's permissions failed (exit code $LASTEXITCODE)." }
Assert-That ((Get-Reader $data) -ne $onlyAdmins) 'the log folder is open, as version 2 left it'
Move-Item -LiteralPath $configPath -Destination $oldConfig
& (Join-Path $oldApp 'install-service.ps1')
Start-Sleep -Seconds 15
Assert-That (@(@(Get-ServiceLog) -match $oldStarted).Count -eq 1) 'version 2.0.2 is running'

$link = 'C:\powerwall-smoke-link'
New-Item -ItemType Junction -Path $link -Target $app | Out-Null
$message = ''
try { & (Join-Path $link 'install-service.ps1') } catch { $message = "$_"; Write-Host "Stopped, as it should: $_" }
Assert-That ($message -match 'is a link to' -and -not (Test-Path -LiteralPath $configPath)) 'the installer copies no settings to a folder it refuses'
[System.IO.Directory]::Delete($link)   # the link only

[System.IO.File]::WriteAllText($configPath, '{ "LogDirectory": "C:\\ProgramData", "PvOutput": { "ApiKey": "" } }', $utf8)
$failed = $false
try { & (Join-Path $app 'install-service.ps1') } catch { $failed = $true; Write-Host "Stopped, as it should: $_" }
Assert-That $failed 'the installer stops when the settings are wrong'
Assert-That ((Get-Service PVOutputService).Status -eq 'Running') 'and leaves the old service running'
Assert-That (-not (Get-Service PowerwallUploader -ErrorAction SilentlyContinue)) 'and installs nothing'
Remove-Item -LiteralPath $configPath

$noFolder = Get-Content -LiteralPath $oldConfig -Raw | ConvertFrom-Json
$noFolder.PSObject.Properties.Remove('LogDirectory')
[System.IO.File]::WriteAllText($configPath, ($noFolder | ConvertTo-Json -Depth 5), $utf8)
$message = ''
try { & (Join-Path $app 'install-service.ps1') } catch { $message = "$_"; Write-Host "Stopped, as it should: $_" }
Assert-That ($message -match [regex]::Escape('"LogDirectory": "C:\\ProgramData\\PVOutputService",')) 'without a LogDirectory, the installer says which one to add'
Assert-That ((Get-Service PVOutputService).Status -eq 'Running') 'and leaves the old service running'
Remove-Item -LiteralPath $configPath

# A program that passes validate but can't run as a service: the old service must come back.
$real = "$exe.real"
Move-Item -LiteralPath $exe -Destination $real
Add-Type -OutputAssembly $exe -OutputType ConsoleApplication -TypeDefinition 'class P { static int Main(string[] a) { return a.Length == 0 ? 1 : 0; } }'
$oldKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\PVOutputService'
foreach ($try in 'the first time', 'after a try that was cut short') {
    if ($try -ne 'the first time') {
        # What a power failure leaves behind once the old service is stopped and disabled.
        Set-ItemProperty -LiteralPath $oldKey -Name BeforePowerwallUploader -Value 'Running,Auto,True'
        Stop-Service PVOutputService
        Set-Service PVOutputService -StartupType Disabled
    }
    $failed = $false
    try { & (Join-Path $app 'install-service.ps1') } catch { $failed = $true; Write-Host "Stopped, as it should: $_" }
    Assert-That $failed "the installer stops when the new service can't start, $try"
    $back = Get-CimInstance Win32_Service -Filter "Name='PVOutputService'"
    Assert-That ($back.State -eq 'Running' -and $back.StartMode -eq 'Auto' -and $back.DelayedAutoStart) 'and puts the old service back'
    Assert-That (-not (Get-ItemProperty -LiteralPath $oldKey).BeforePowerwallUploader) 'and leaves no note with it'
    Assert-That (-not (Get-CimInstance Win32_Service -Filter "Name='PowerwallUploader'")) 'and removes the new one'
    Assert-That ((Get-FileHash $configPath).Hash -eq (Get-FileHash $oldConfig).Hash) 'and the settings were copied in full'
    Assert-That ((Get-Reader $configPath) -eq $onlyAdmins) 'for Administrators and SYSTEM only'
}
Move-Item -LiteralPath $real -Destination $exe -Force
Remove-Item -LiteralPath $configPath   # copied by that try

$before = @(Get-ServiceLog)
& (Join-Path $app 'install-service.ps1')
Start-Sleep -Seconds 15
$after = @(Get-ServiceLog)
Assert-That (-not (Get-Service PVOutputService -ErrorAction SilentlyContinue)) 'the old service was removed'
Assert-That ((Get-Service PowerwallUploader).Status -eq 'Running') 'the new service took over'
Assert-That (@($after -match $started).Count -eq @($before -match $started).Count + 1) 'and logs in the same folder'
Assert-That ((Get-FileHash $configPath).Hash -eq (Get-FileHash $oldConfig).Hash) 'with the same settings'
Assert-That ((Get-Reader $configPath) -eq $onlyAdmins) 'which only Administrators and SYSTEM can read'
Assert-That ((Get-Reader $data) -eq $onlyAdmins) 'and so is the log folder it took over'
& (Join-Path $app 'uninstall-service.ps1')
