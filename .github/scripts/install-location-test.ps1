<#
.SYNOPSIS
  Installs the packaged zip outside Program Files, and checks that only this program's own folders are locked.
.DESCRIPTION
  Runs in CI in Windows PowerShell 5.1 and PowerShell 7. Any signed-in account can change a new folder at the top of a
  drive, so this is what installing to a folder such as D:\Application\PowerwallUploader is like. Uses made-up
  credentials, unreachable .invalid addresses and dry-run mode, so nothing is sent to PVOutput or a gateway.
#>
param([Parameter(Mandatory)][string]$ZipPath)
$ErrorActionPreference = 'Stop'

function Assert-That([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "FAILED: $Message" }
    Write-Host "OK: $Message"
}
function Invoke-Icacls {
    $output = icacls @args 2>&1
    if ($LASTEXITCODE -ne 0) { throw "icacls $args failed: $output" }
}
function New-Link([string]$Kind, [string]$Link, [string]$Target) {
    $output = cmd /c "mklink $Kind `"$Link`" `"$Target`"" 2>&1
    if ($LASTEXITCODE -ne 0) { throw "mklink failed: $output" }
}

Write-Host "PowerShell $($PSVersionTable.PSVersion), as $([System.Security.Principal.WindowsIdentity]::GetCurrent().Name)"
$apps = "C:\Application $($PSVersionTable.PSVersion.Major)"
$app = Join-Path $apps 'PowerwallUploader'
$exe = Join-Path $app 'PowerwallUploader.exe'
$config = Join-Path $app 'pvoutput.json'
$logs = Join-Path $apps 'Powerwall logs'
$otherApp = Join-Path $apps 'Other app'
$otherFile = Join-Path $otherApp 'settings.txt'
$utf8 = New-Object System.Text.UTF8Encoding $false
$rights = [System.Security.AccessControl.FileSystemRights]
$write = [int]($rights::WriteData -bor $rights::AppendData -bor $rights::Delete -bor $rights::DeleteSubdirectoriesAndFiles -bor $rights::ChangePermissions -bor $rights::TakeOwnership)
$read = [int]$rights::ReadData
$trusted = 'S-1-5-32-544', 'S-1-5-18'

# Whether an account other than Administrators and SYSTEM has any of these rights (or owns it, so could take them).
function Test-Open([string]$Path, [int]$Rights, [switch]$IgnoreOwner, [string[]]$Except = @()) {
    $sid = [System.Security.Principal.SecurityIdentifier]
    $acl = Get-Acl -LiteralPath $Path
    (-not $IgnoreOwner -and $acl.GetOwner($sid).Value -notin $trusted) -or @($acl.GetAccessRules($true, $true, $sid) | Where-Object {
        $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin ($trusted + $Except) -and ([int]$_.FileSystemRights -band $Rights) }).Count -gt 0
}
function Get-Sddl([string]$Path) { (Get-Acl -LiteralPath $Path).Sddl }
function Get-TreeSddl([string]$Path) { (@(Get-Sddl $Path) + @(Get-ChildItem -LiteralPath $Path -Recurse -Force | Sort-Object FullName | ForEach-Object { "$($_.FullName) $(Get-Sddl $_.FullName)" })) -join "`n" }

function Write-Config([string]$LogDirectory) {
    $c = Get-Content -LiteralPath (Join-Path $app 'pvoutput.sample.json') -Raw | ConvertFrom-Json
    $c.PvOutput.ApiKey = 'ci-key'
    $c.PvOutput.ServiceUrl = 'https://pvoutput.invalid'
    $c.PvOutput.DryRun = $true
    $c.LogDirectory = $LogDirectory
    $c.CheckForUpdates = $false
    $c.Powerwall.Url = 'https://gateway.invalid/api/meters/aggregates'
    $c.Powerwall.LoginUrl = 'https://gateway.invalid/api/login/Basic'
    $c.Powerwall.SocUrl = 'https://gateway.invalid/api/system_status/soe'
    $c.Powerwall.LoginPassword = 'ci-password'
    $c.Powerwall.CertificateThumbprint = 'A1B2C3D4E5F60718293A4B5C6D7E8F9012345678'
    [System.IO.File]::WriteAllText($config, ($c | ConvertTo-Json -Depth 5), $utf8)
}

# Runs the installer, and returns the error it stopped with ('' if it finished).
function Invoke-Installer([string]$Folder = $app) {
    try { & (Join-Path $Folder 'install-service.ps1') -WarningVariable script:warned | Out-Host; '' }
    catch { "$_" }
}
function Assert-Installed([string]$What) {
    $problem = Invoke-Installer
    Assert-That ($problem -eq '') "installing works $What $problem"
    Start-Sleep -Seconds 8
    Assert-That ((Get-Service PowerwallUploader).Status -eq 'Running') "the service is running $What"
}
function Get-StartCount([string]$LogDirectory) {
    @(Get-ChildItem -LiteralPath (Join-Path $LogDirectory 'service-logs') -Filter 'pvoutput-*.log' | Get-Content -Encoding UTF8 | Select-String 'Starting Powerwall').Count
}

New-Item -ItemType Directory -Force -Path $otherApp | Out-Null
Set-Content -LiteralPath $otherFile -Value 'not ours'
Expand-Archive -LiteralPath $ZipPath -DestinationPath $app -Force
Assert-That (Test-Open $exe $write) 'before installing, other accounts can replace the exe (so this test means something)'
$appsBefore = Get-Sddl $apps
$otherBefore = Get-Sddl $otherApp
$fileBefore = Get-Sddl $otherFile

# --- The README's commands for locking the folder before the first use, with a right that isn't inherited
Invoke-Icacls $app /grant '*S-1-5-11:(OI)(CI)M'
Invoke-Icacls $app /setowner '*S-1-5-32-544' /T
Invoke-Icacls $app /reset /T
Invoke-Icacls $app /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX'
foreach ($path in $app, $exe) { Assert-That (-not (Test-Open $path $write)) "the README's commands lock $path" }
Invoke-Icacls $app /reset /T   # back to how it was unzipped
Assert-That (Test-Open $exe $write) 'and it is open again for the tests below'

# --- import-ini writes secrets, so nobody else may read the file from the start
$ini = Join-Path $apps 'conf'
New-Item -ItemType Directory -Path $ini | Out-Null
Set-Content -LiteralPath (Join-Path $ini 'pvoutput.ini') -Value 'key=ci-key', 'sid=1', 'format=powerwall', "dir=$($logs.Replace('\', '/'))"
Set-Content -LiteralPath (Join-Path $ini 'powerwall.ini') -Value 'url=https://gateway.invalid/api/meters/aggregates', 'login-pass=ci-password'
& $exe import-ini $ini | Out-Host
Assert-That ($LASTEXITCODE -eq 0 -and (Get-Content -LiteralPath $config -Raw) -match 'ci-password') 'import-ini writes the settings'
Assert-That (-not (Test-Open $config $read -IgnoreOwner)) 'which only administrators can read'
Remove-Item -LiteralPath $config

# --- Things that aren't this program's: refused, with nothing changed
Write-Config $logs
$secondName = Join-Path $app 'pvoutput.old.json'
foreach ($case in @{ Name = 'another program'; Path = (Join-Path $app 'Another program\tool.txt'); Make = { New-Item -ItemType File -Force -Path (Join-Path $app 'Another program\tool.txt') | Out-Null }; Undo = { Remove-Item -LiteralPath (Join-Path $app 'Another program') -Recurse } },
                  @{ Name = 'a hard link'; Path = $secondName; Make = { New-Link '/H' $secondName $otherFile }; Undo = { Remove-Item -LiteralPath $secondName } },
                  @{ Name = 'a symbolic link'; Path = $secondName; Make = { New-Link '' $secondName $otherFile }; Undo = { Remove-Item -LiteralPath $secondName } }) {
    & $case.Make
    $before = Get-TreeSddl $app
    $problem = Invoke-Installer
    Assert-That ($problem.Contains($case.Path)) "the installer stops at $($case.Name): $problem"
    Assert-That ((Get-TreeSddl $app) -eq $before -and (Get-Sddl $otherFile) -eq $fileBefore) 'and changes nothing'
    & $case.Undo
}
# Run through a link that another account could point somewhere else
$version = $PSVersionTable.PSVersion.Major
$programLink = "C:\powerwall-program-$version"
New-Link '/J' $programLink $app
$before = Get-TreeSddl $app
$problem = Invoke-Installer $programLink
Assert-That ($problem.Contains("is a link to $app") -and (Get-TreeSddl $app) -eq $before) "the installer stops when it's run through a link: $problem"
[System.IO.Directory]::Delete($programLink)   # the link only

$handle = [System.IO.File]::Open($config, 'Open', 'ReadWrite', 'ReadWrite')
$problem = Invoke-Installer
$handle.Dispose()
Assert-That ($problem -match 'in use by another program') "the installer stops while another program can change the settings: $problem"

# --- A program folder and a log folder of their own, with a file that belongs to a standard account in each
$backup = Join-Path $app 'PowerwallUploader.exe.previous'
Copy-Item -LiteralPath $exe -Destination $backup
$copies = 'pvoutput - Copy.json', 'PowerwallUploader.json.bak', 'README my settings.txt' | ForEach-Object { Join-Path $app $_ }
foreach ($copy in $copies) { Copy-Item -LiteralPath $config -Destination $copy }
New-Item -ItemType Directory -Force -Path $logs | Out-Null
$oldReadings = Join-Path $logs 'PW0-2026-12-01.log'
Set-Content -LiteralPath $oldReadings -Value 'DATE;TIME'
foreach ($path in $backup, $oldReadings) {
    Invoke-Icacls $path /grant '*S-1-5-32-545:F'
    Invoke-Icacls $path /setowner '*S-1-5-32-545'
}
foreach ($run in 'the first time', 'again') {
    Assert-Installed $run
    Assert-That ("$script:warned" -match [regex]::Escape($apps)) "it warns that other accounts could rename $apps"
    foreach ($path in @($app) + @(Get-ChildItem -LiteralPath $app -Force).FullName) { Assert-That (-not (Test-Open $path $write)) "only administrators can change $path" }
    foreach ($path in $exe, (Join-Path $app 'README.md')) { Assert-That (Test-Open $path $read) "everyone can still read $path" }
    foreach ($path in @($config, $logs) + $copies + @(Get-ChildItem -LiteralPath $logs -Recurse -Force).FullName) {
        Assert-That (-not (Test-Open $path ($write -bor $read))) "only administrators can open $path"
    }
    Assert-That ((Get-Sddl $apps) -eq $appsBefore -and (Get-Sddl $otherApp) -eq $otherBefore) 'the folders around it are unchanged'
}

# --- The service set to another account in services.msc: it keeps the access it needs, and nobody else gets any
$localService = 'S-1-5-19'
$result = Get-CimInstance Win32_Service -Filter "Name='PowerwallUploader'" | Invoke-CimMethod -MethodName Change -Arguments @{ StartName = 'NT AUTHORITY\LocalService'; StartPassword = '' }
Assert-That ($result.ReturnValue -eq 0) 'the service is set to another account'
$starts = Get-StartCount $logs
Assert-Installed 'with another account'
Assert-That ((Get-CimInstance Win32_Service -Filter "Name='PowerwallUploader'").StartName -match 'LocalService') 'which it still runs as'
Assert-That ((Get-StartCount $logs) -eq $starts + 1) 'and it can write its log'
foreach ($path in $config, $logs) { Assert-That (-not (Test-Open $path ($write -bor $read) -Except $localService)) "only it and administrators can open $path" }
Assert-That (-not (Test-Open $config $write)) 'and it cannot change the settings'
# While it's running as that account, locking could take away the access it's using
$before = (Get-TreeSddl $app) + (Get-TreeSddl $logs)
$problem = Invoke-Installer
Assert-That ($problem -match 'Stop it first' -and ((Get-TreeSddl $app) + (Get-TreeSddl $logs)) -eq $before) "the installer asks to stop the service first, and changes nothing: $problem"
Stop-Service PowerwallUploader
# In the program folder: refused, because that account could then change what's there. Also through a link further up
$alias = "C:\powerwall-alias-$version"
New-Link '/J' $alias $apps
foreach ($inside in $app, (Join-Path $app 'data\logs'), (Join-Path $alias 'PowerwallUploader\data\logs')) {
    Write-Config $inside
    $before = Get-TreeSddl $app
    $problem = Invoke-Installer
    Assert-That ($problem -match "the logs can't be in it" -and (Get-TreeSddl $app) -eq $before) "the installer refuses logs in $inside, and changes nothing: $problem"
}
# Old logs in the program folder, which that account could still open
$inside = Join-Path $app 'data\logs'
New-Item -ItemType Directory -Force -Path $inside | Out-Null
$insideLog = Join-Path $inside 'status.log'
Set-Content -LiteralPath $insideLog -Value 'x'
Invoke-Icacls (Join-Path $app 'data') /grant "*${localService}:(OI)(CI)M"
Write-Config $logs
Assert-Installed 'with another account and old logs in the program folder'
foreach ($path in $inside, $insideLog) { Assert-That (-not (Test-Open $path ($write -bor $read))) "and only administrators can open $path" }
Stop-Service PowerwallUploader
# The settings in the log folder: that account must never be able to change them
$settingsInLogs = Join-Path $logs 'PW0-2026-12-02.log'
Copy-Item -LiteralPath $config -Destination $settingsInLogs
$before = Get-Sddl $logs
try {
    foreach ($chosen in $settingsInLogs, (Join-Path $alias 'Powerwall logs\PW0-2026-12-02.log')) {
        [Environment]::SetEnvironmentVariable('PVOUTPUT_CONFIG', $chosen, 'Machine')
        $problem = Invoke-Installer
        Assert-That ($problem -eq '') "installing works with the settings in the log folder, as $chosen $problem"
        Assert-That ("$script:warned" -match 'is in it.* may not be able to write its logs' -and (Get-Sddl $logs) -eq $before) 'that folder is left alone with a warning'
        Assert-That (-not (Test-Open $settingsInLogs $write)) 'and the service cannot change the settings'
        Stop-Service PowerwallUploader
    }
} finally {
    # In PowerShell 7 this leaves an empty variable, so the rest also tests that it counts as not set.
    [Environment]::SetEnvironmentVariable('PVOUTPUT_CONFIG', $null, 'Machine')
    $env:PVOUTPUT_CONFIG = $null
}
Remove-Item -LiteralPath $settingsInLogs
[System.IO.Directory]::Delete($alias)   # the link only
Write-Config $app
# The same with what the program allows but Windows PowerShell 5.1's ConvertFrom-Json doesn't: a comment and a last comma
$plain = [System.IO.File]::ReadAllText($config)
[System.IO.File]::WriteAllText($config, "// See https://pvoutput.org`r`n" + ($plain.TrimEnd().TrimEnd('}').TrimEnd() + ", /* the end */ }"), $utf8)
$before = Get-TreeSddl $app
$problem = Invoke-Installer
Assert-That ($problem -match "the logs can't be in it" -and (Get-TreeSddl $app) -eq $before) "also with a comment in the settings: $problem"
[System.IO.File]::WriteAllText($config, '{ "LogDirectory": ', $utf8)
$problem = Invoke-Installer
Assert-That ($problem -match "Can't read" -and (Get-TreeSddl $app) -eq $before) "and it changes nothing if it can't read the settings: $problem"
Write-Config $logs
& (Join-Path $app 'uninstall-service.ps1')
Start-Sleep -Seconds 3

# --- A closed folder with another file in it, but an exe that others can still change: not safe to leave as it is
$notes = Join-Path $app 'test.txt'
Set-Content -LiteralPath $notes -Value 'output of test'
Invoke-Icacls $exe /grant '*S-1-5-32-545:F'
Assert-That (-not (Test-Open $app $write)) 'the folder itself is closed'
$before = Get-TreeSddl $app
$problem = Invoke-Installer
Assert-That ($problem.Contains($notes) -and (Get-TreeSddl $app) -eq $before) "the installer stops when others can change the exe: $problem"
Remove-Item -LiteralPath $notes

# --- Log folders that aren't only this program's: left as they are, with a warning
foreach ($shared in $otherApp, 'C:\ProgramData') {
    $before = Get-Sddl $shared
    Write-Config $shared
    Assert-Installed "with the logs in $shared"
    Assert-That ("$script:warned" -match "isn't locked, or not completely, because it also holds other things") 'it warns that the log folder is shared'
    Assert-That ((Get-Sddl $shared) -eq $before -and (Get-Sddl $otherFile) -eq $fileBefore) 'and leaves it alone'
}

# --- Logs in the program folder, and in a folder in it
foreach ($inside in $app, (Join-Path $app 'data\logs')) {
    Write-Config $inside
    Assert-Installed "with the logs in $inside"
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $inside 'service-logs') -Force) { Assert-That (-not (Test-Open $file.FullName ($write -bor $read))) "only administrators can open $($file.FullName)" }
    Assert-That (Test-Open $exe $read) 'everyone can still read the exe'
}

# --- A log folder that's really somewhere else
$real = Join-Path $apps 'linked\logs'
$junction = "C:\ProgramData\powerwall-link-$($PSVersionTable.PSVersion.Major)"
New-Item -ItemType Directory -Path $real | Out-Null
New-Link '/J' $junction $real
Write-Config $junction
Assert-Installed 'with the logs behind a junction'
Assert-That (-not (Test-Open $real ($write -bor $read))) 'the folder it leads to is locked'
Assert-That ("$script:warned" -match [regex]::Escape((Join-Path $apps 'linked'))) 'and it warns about the folder above that one'
$openJunction = "C:\powerwall-link-$version"   # any account can change a new folder here, so also this link
New-Link '/J' $openJunction $real
Write-Config $openJunction
Assert-Installed 'with the logs behind a junction that others can change'
Assert-That ("$script:warned" -match [regex]::Escape($openJunction)) 'and it warns about the junction'

# --- Readings files with another prefix
$home2 = Join-Path $apps "Caf$([char]0xE9) logs"   # not a plain letter, because Windows PowerShell 5.1 can misread those
New-Item -ItemType Directory -Path $home2 | Out-Null
Set-Content -LiteralPath (Join-Path $home2 'HOME-2026-12-01.log') -Value 'DATE;TIME'
Write-Config $home2
$c = [System.IO.File]::ReadAllText($config) | ConvertFrom-Json
$c.Powerwall.LogFilePrefix = 'HOME'
[System.IO.File]::WriteAllText($config, ($c | ConvertTo-Json -Depth 5), $utf8)
Assert-Installed 'with another LogFilePrefix'
Assert-That (-not (Test-Open $home2 ($write -bor $read))) 'and its log folder is locked'

# --- A backslash at the end isn't a link
$slash = "C:\powerwall-logs-$version"
Write-Config "$slash\"
Assert-Installed 'with a backslash after the log folder'
Assert-That ("$script:warned" -notmatch [regex]::Escape($slash)) 'and there is no warning about it'
Assert-That (-not (Test-Open $slash ($write -bor $read))) 'and it is locked'

# --- Logs on a drive that's mounted as a folder. Windows doesn't say where that leads, which must not stop anything
$mounted = "C:\powerwall-mounted-$version"
New-Item -ItemType Directory -Path $mounted | Out-Null
$volume = (mountvol C:\ /L | Out-String).Trim()
mountvol $mounted $volume
if ($LASTEXITCODE -ne 0) { throw "mountvol $mounted $volume failed (exit code $LASTEXITCODE)" }
Write-Config (Join-Path $mounted "powerwall-behind-$version")
Assert-Installed 'with the logs on a mounted drive'
Assert-That (-not (Test-Open "C:\powerwall-behind-$version" ($write -bor $read))) 'and they are locked'
Assert-That ("$script:warned" -match [regex]::Escape($mounted)) 'and it warns that others may be able to replace the mounted folder'

& (Join-Path $app 'uninstall-service.ps1')
mountvol $mounted /D
