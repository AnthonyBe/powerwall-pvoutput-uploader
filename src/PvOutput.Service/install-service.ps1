#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs PowerwallUploader.exe as an auto-start Windows service.
.DESCRIPTION
  If PVOutputService is installed, which is what this program was called before version 3.0.0, its settings are copied and
  the new service replaces it. If the new service can't be started, the old one is put back.
.EXAMPLE
  .\install-service.ps1                       # uses pvoutput.json next to the exe
  .\install-service.ps1 -StopJavaService      # also stops + disables the old Java service (PVOutputSvc)
#>
param([switch]$StopJavaService)
$ErrorActionPreference = 'Stop'
$ServiceName = 'PowerwallUploader'

function Invoke-Native([string]$What, [scriptblock]$Command) {
    & $Command | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)." }
}

# Only Administrators and SYSTEM, whatever access the file had before. SIDs work on every Windows language.
function Protect-File([string]$Path) {
    $administrators = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'
    $system = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($rule in @($acl.Access)) { [void]$acl.RemoveAccessRuleAll($rule) }
    foreach ($id in $administrators, $system) {
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule $id, 'FullControl', 'Allow'))
    }
    $acl.SetOwner($administrators)   # an owner can always change a file's permissions
    Set-Acl -LiteralPath $Path -AclObject $acl
}

$exe = Join-Path $PSScriptRoot 'PowerwallUploader.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "PowerwallUploader.exe not found in $PSScriptRoot" }

# The service only sees the computer's own environment variables, not this user's or this window's, so use the same ones.
Get-ChildItem Env:PVOUTPUT_* | Remove-Item
$computer = [Environment]::GetEnvironmentVariables('Machine')
foreach ($name in @($computer.Keys) -like 'PVOUTPUT_*') { Set-Item "Env:$name" $computer[$name] }
$config = $env:PVOUTPUT_CONFIG
if ($config -and $config -notmatch '^([A-Za-z]:\\|\\\\)') { throw "PVOUTPUT_CONFIG must be a full path, but it's $config" }
if (-not $config) { $config = Join-Path $PSScriptRoot 'pvoutput.json' }

# The program's name before version 3.0.0. Found by its path, because the service itself can have another name.
$old = @(Get-CimInstance Win32_Service | Where-Object { $_.PathName -match '\\PVOutputService\.exe' })
if ($old.Count -gt 1 -or @($old | ForEach-Object { $_.Name }) -contains $ServiceName) {
    throw "These services run PVOutputService.exe: $(@($old | ForEach-Object { $_.Name }) -join ', '). Only one can be replaced, and not one called $ServiceName. Remove the others with the old uninstall-service.ps1 -ServiceName <name>, then run this script again."
}
$old = $old | Select-Object -First 1
if ($old) {
    $null = $old.PathName -match '^"?(?<exe>.+?\\PVOutputService\.exe)"?\s*(?<arguments>.*)$'
    $oldExe = $Matches.exe
    $oldArguments = $Matches.arguments
    $oldConfig = Join-Path (Split-Path $oldExe) 'pvoutput.json'
    if ($old.StartName -ne 'LocalSystem') {
        # Not switched silently: LocalSystem can do more, and may not have access to the same files.
        throw "The $($old.Name) service runs as $($old.StartName), but $ServiceName runs as LocalSystem. In services.msc, set $($old.Name) to 'Local System account' on its Log On tab, restart it and check that it still works, then run this script again. You can change the account of $ServiceName afterwards."
    }
    if (Test-Path -LiteralPath $config) {
        Write-Host "Using the settings file that's already there, so nothing is copied from the old service: $config"
    } else {
        if ($oldArguments) {
            throw "The $($old.Name) service was set up with $oldArguments. Copy the settings file it uses to $config, then run this script again."
        }
        if (Test-Path -LiteralPath $oldConfig) {
            try {
                # Nobody else can open the file ("None") until it's protected and written. Protecting it doesn't affect
                # anyone who already has it open.
                $bytes = [IO.File]::ReadAllBytes($oldConfig)
                $file = [IO.File]::Open($config, 'CreateNew', 'Write', 'None')
                try {
                    Protect-File $config
                    $file.Write($bytes, 0, $bytes.Length)
                } finally {
                    $file.Dispose()
                }
            } catch {
                Remove-Item -LiteralPath $config -Force -ErrorAction SilentlyContinue   # not half a file for the next try
                throw
            }
            Write-Host "Copied your settings from $oldConfig"
        }
    }

    # How to put the old service back. It's also kept with the service until it's replaced: if the power fails once it's
    # stopped, the next run would otherwise take "stopped and disabled" for how it should be.
    $oldKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$($old.Name)"
    $before = "$($old.State),$($old.StartMode),$($old.DelayedAutoStart)"
    $saved = (Get-ItemProperty -LiteralPath $oldKey).BeforePowerwallUploader
    if ($saved -and $old.State -ne 'Running') { $before = $saved }
    $oldState, $oldStartMode, $oldDelayed = $before -split ','
}

if (-not (Test-Path -LiteralPath $config)) {
    throw "$config not found. Create it with:`n  .\PowerwallUploader.exe import-ini `"C:\Program Files (x86)\PVOutput\conf`"`nor copy pvoutput.sample.json and edit it."
}

$checked = @(& $exe validate)
$valid = $LASTEXITCODE -eq 0
$checked | Write-Host
if (-not $valid) { throw 'Fix the configuration errors above, then run this script again.' }

if ($old -and $checked -contains "LogDirectory isn't set, so that's the default.") {
    # The default has changed twice, and the wrong one would leave the history behind.
    $oldVersion = if (Test-Path -LiteralPath $oldExe) { [version](Get-Item -LiteralPath $oldExe).VersionInfo.FileVersion }
    $oldDefault = if ($oldVersion -and $oldVersion -lt [version]'2.0.2') { 'D:\\Applications\\PVOutput' } else { 'C:\\ProgramData\\PVOutputService' }
    throw "$config has no LogDirectory, and the default has changed. To keep using your existing files, add this line after the first {, then run this script again:`n  `"LogDirectory`": `"$oldDefault`","
}

# The config holds the PVOutput API key and gateway password: restrict it to Administrators and SYSTEM.
Protect-File $config

if ($StopJavaService -and (Get-Service PVOutputSvc -ErrorAction SilentlyContinue)) {
    Write-Host 'Stopping and disabling the Java PVOutputSvc service...'
    Stop-Service PVOutputSvc -Force
    Set-Service PVOutputSvc -StartupType Disabled
}

$isNew = -not (Get-Service $ServiceName -ErrorAction SilentlyContinue)
$done = $false
try {
    $binPath = "`"$exe`""
    if ($isNew) {
        # Disabled until the old one is stopped. -StartupType AutomaticDelayedStart only exists in PowerShell 7, not in
        # Windows PowerShell 5.1 (the default powershell.exe), so sc.exe sets that below.
        New-Service -Name $ServiceName -BinaryPathName $binPath -DisplayName 'Powerwall PVOutput Uploader' `
            -Description 'Uploads Tesla Powerwall data to pvoutput.org' -StartupType Disabled | Out-Null
    } else {
        Write-Host "Service $ServiceName already exists; updating it."
        Stop-Service $ServiceName
        # Not sc.exe: Windows PowerShell 5.1 drops the quotes inside $binPath when passing it to a program.
        $result = Get-CimInstance -ClassName Win32_Service | Where-Object { $_.Name -eq $ServiceName } |
            Invoke-CimMethod -MethodName Change -Arguments @{ PathName = $binPath }
        if ($result.ReturnValue -ne 0) { throw "Updating the service failed (error $($result.ReturnValue))." }
    }
    # Restart automatically after a crash: 1 min, 1 min, 5 min; reset the count after a day.
    Invoke-Native 'Setting restart-on-failure' { sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/300000 }

    if ($old) {
        # Never both at once: they'd send the same statuses.
        Write-Host "Replacing the $($old.Name) service..."
        Set-ItemProperty -LiteralPath $oldKey -Name BeforePowerwallUploader -Value $before
        Stop-Service $old.Name
        Set-Service $old.Name -StartupType Disabled
    }
    Invoke-Native 'Setting delayed automatic start' { sc.exe config $ServiceName start= delayed-auto }
    Start-Service $ServiceName
    Start-Sleep -Seconds 5
    if ((Get-Service $ServiceName).Status -ne 'Running') { throw "$ServiceName started, but stopped again." }
    $done = $true
} finally {
    # In "finally", not "catch", so that Ctrl+C puts the old service back too.
    if ($old -and -not $done) {
        Write-Host "$ServiceName couldn't be installed, so $($old.Name) is being put back."
        Stop-Service $ServiceName -ErrorAction SilentlyContinue
        if ($isNew) { sc.exe delete $ServiceName | Out-Null } else { sc.exe config $ServiceName start= disabled | Out-Null }
        sc.exe config $old.Name start= demand | Out-Null   # a disabled service can't be started
        if ($oldState -eq 'Running') { Start-Service $old.Name -ErrorAction Continue }
        $startMode = switch ($oldStartMode) {
            'Auto' { if ($oldDelayed -eq 'True') { 'delayed-auto' } else { 'auto' } }
            'Manual' { 'demand' }
            default { 'disabled' }
        }
        sc.exe config $old.Name start= $startMode | Out-Null
        if ($LASTEXITCODE -eq 0 -and ($oldState -ne 'Running' -or (Get-Service $old.Name).Status -eq 'Running')) {
            Remove-ItemProperty -LiteralPath $oldKey -Name BeforePowerwallUploader -ErrorAction SilentlyContinue
        } else {
            Write-Host "$($old.Name) couldn't be put back completely. Check it in services.msc, because nothing may be uploading now."
        }
    }
}

if ($old) {
    Invoke-Native 'Removing the old service' { sc.exe delete $old.Name }
    Write-Host "Removed the $($old.Name) service. Its program and settings are still in $(Split-Path $oldExe)"
}
Get-Service $ServiceName | Format-Table Name, Status, StartType
