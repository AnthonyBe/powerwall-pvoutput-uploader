#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs PowerwallUploader.exe as an auto-start Windows service.
.DESCRIPTION
  If PVOutputService is installed, which is what this program was called before version 3.0.0, its settings are copied and
  the new service replaces it. If the new service can't be started, the old one is put back.

  The service runs with full rights, so whoever can replace its program gets them too. The program can be in any folder on
  an NTFS or ReFS drive in this PC, as long as it's a folder of its own: this script locks it, so that only Administrators
  and SYSTEM can change it, and everyone else can only open the program's own files. Only they can open the settings and
  the log folder, which shows when people are home. A log folder that's also used for something else is left as it is, with
  a warning. If the service was set to another account, that account keeps the access it needs.
.EXAMPLE
  .\install-service.ps1                       # uses pvoutput.json next to the exe
  .\install-service.ps1 -StopJavaService      # also stops + disables the old Java service (PVOutputSvc)
#>
[CmdletBinding()]
param([switch]$StopJavaService)
$ErrorActionPreference = 'Stop'
$ServiceName = 'PowerwallUploader'

function Invoke-Native([string]$What, [scriptblock]$Command) {
    & $Command | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)." }
}

$AdministratorsSid = 'S-1-5-32-544'   # SIDs work on every Windows language
$SystemSid = 'S-1-5-18'
$UsersSid = 'S-1-5-32-545'
$TrustedInstallerSid = 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'

# Only Administrators and SYSTEM, whatever access the file or folder had before. A folder passes that on to what's in it.
# -UsersCanRead lets everyone else open this file or folder too. That isn't passed on, so what's made there later stays
# private. -AccountSid gets $AccountRights as well, and those are passed on.
function Protect-Path([string]$Path, [switch]$UsersCanRead, [string]$AccountSid, [string]$AccountRights) {
    $inherit = if (Test-Path -LiteralPath $Path -PathType Container) { 'ContainerInherit,ObjectInherit' } else { 'None' }
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($rule in @($acl.Access)) { [void]$acl.RemoveAccessRuleAll($rule) }
    $allowed = @(@($AdministratorsSid, 'FullControl'), @($SystemSid, 'FullControl'))
    if ($AccountSid) { $allowed += , @($AccountSid, $AccountRights) }
    foreach ($entry in $allowed) {
        $id = New-Object System.Security.Principal.SecurityIdentifier $entry[0]
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule $id, $entry[1], $inherit, 'None', 'Allow'))
    }
    if ($UsersCanRead) {
        $id = New-Object System.Security.Principal.SecurityIdentifier $UsersSid
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule $id, 'ReadAndExecute', 'Allow'))
    }
    $acl.SetOwner((New-Object System.Security.Principal.SecurityIdentifier $AdministratorsSid))   # an owner can always change permissions
    Set-Acl -LiteralPath $Path -AclObject $acl
}

# The same for a folder and everything in it. Check it with Get-UnrelatedItem first, which also finds links.
function Protect-Tree([string]$Path, [string]$AccountSid) {
    if ($AccountSid) { Protect-Path $Path -AccountSid $AccountSid -AccountRights 'Modify' } else { Protect-Path $Path }
    if (Get-ChildItem -LiteralPath $Path -Force | Select-Object -First 1) {
        # /L: a link itself, never what it leads to.
        $children = Join-Path $Path '*'
        foreach ($change in @('/setowner', "*$AdministratorsSid"), @('/reset')) {
            $output = icacls $children @change /T /C /L /Q 2>&1
            if ($LASTEXITCODE -ne 0) { throw "Changing permissions in $Path failed (exit code $LASTEXITCODE):`n$($output -join "`n")" }
        }
    }
}

# What's in a folder, at any depth, that doesn't belong to this program. Links always count, hard links too: changing their
# permissions would change a file somewhere else.
function Get-UnrelatedItem([string]$Folder, [string]$Known, [string]$ConfigPath) {
    foreach ($item in Get-ChildItem -LiteralPath $Folder -Force) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.LinkType) { "$($item.FullName) (a link)" }
        elseif ($item.PSIsContainer) { Get-UnrelatedItem $item.FullName $Known $ConfigPath }
        elseif ($item.FullName -ne $ConfigPath -and $item.Name -notmatch $Known) { $item.FullName }
    }
}

function Test-SameOrInside([string]$Path, [string]$Folder) {
    ([IO.Path]::GetFullPath($Path).TrimEnd('\') + '\').StartsWith([IO.Path]::GetFullPath($Folder).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
}

# Whether permissions work there: not on FAT or exFAT, and a network folder's belong to another computer.
function Test-LocalNtfs([string]$Path) {
    $drive = [IO.Path]::GetPathRoot($Path)
    if ($drive -notmatch '^[A-Za-z]:\\$') { return $false }
    $info = New-Object IO.DriveInfo $drive
    $info.DriveType -ne 'Network' -and $info.IsReady -and $info.DriveFormat -in 'NTFS', 'ReFS'
}

# Where a junction or symbolic link leads, or the path itself. Without a backslash at the end, unless it's a drive.
function Resolve-Link([string]$Path) {
    if ($Path -ne [IO.Path]::GetPathRoot($Path)) { $Path = $Path.TrimEnd('\') }
    $item = Get-Item -LiteralPath $Path -Force
    $target = @($item.Target)[0]
    if ($item.LinkType -notin 'Junction', 'SymbolicLink' -or -not $target) { return $item.FullName }
    [IO.Path]::GetFullPath([IO.Path]::Combine([IO.Path]::GetDirectoryName($item.FullName), $target))
}

# Folders above $Path that other accounts may be able to rename, and so swap for one of their own.
function Get-OpenParent([string]$Path) {
    $rights = [System.Security.AccessControl.FileSystemRights]
    $takeOver = [int]$rights::DeleteSubdirectoriesAndFiles -bor [int]$rights::ChangePermissions -bor [int]$rights::TakeOwnership -bor 0x10000000   # GENERIC_ALL
    $sidType = [System.Security.Principal.SecurityIdentifier]
    for ($parent = [IO.Directory]::GetParent($Path); $parent; $parent = $parent.Parent) {
        $target = Resolve-Link $parent.FullName
        if ($target -ne $parent.FullName) { Get-OpenParent (Join-Path $target 'x') }   # the folders above where it leads count too
        $acl = Get-Acl -LiteralPath $parent.FullName
        # A drive itself can't be renamed, so there only the right to delete what's in it matters.
        $mask = if ($parent.Parent) { $takeOver -bor [int]$rights::Delete } else { $takeOver }
        $open = @($acl.GetAccessRules($true, $true, $sidType) | Where-Object {
            $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $AdministratorsSid, $SystemSid, $TrustedInstallerSid -and
            -not ($_.PropagationFlags -band [System.Security.AccessControl.PropagationFlags]::InheritOnly) -and ([int]$_.FileSystemRights -band $mask) })
        if ($open -or $acl.GetOwner($sidType).Value -notin $AdministratorsSid, $SystemSid, $TrustedInstallerSid) { $parent.FullName }
    }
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
                    Protect-Path $config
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

# --- Lock the program folder, before running the program as administrator ---
# The account the service runs as, if it was changed from LocalSystem in services.msc.
$accountSid = $null
$current = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
if ($current -and $current.StartName -and $current.StartName -ne 'LocalSystem') {
    $accountSid = (New-Object System.Security.Principal.NTAccount ($current.StartName -replace '^\.\\', "$env:COMPUTERNAME\")).Translate([System.Security.Principal.SecurityIdentifier]).Value
}

# The readings files can have another prefix. If this can't read the settings, "validate" says what's wrong with them.
$prefix = $env:PVOUTPUT_Powerwall__LogFilePrefix
if (-not $prefix) { try { $prefix = (Get-Content -LiteralPath $config -Raw | ConvertFrom-Json).Powerwall.LogFilePrefix } catch { Write-Verbose "$_" } }
if (-not $prefix) { $prefix = 'PW0' }
$publicFile = 'PowerwallUploader.*|PVOutputService\.exe.*|pvoutput\.sample\.json|(un)?install-service.*\.ps1|(README|LICENSE|NOTICE|CHANGELOG).*|desktop\.ini|thumbs\.db'
$logFile = "(PW\d+|$([regex]::Escape($prefix)))-\d{4}-\d\d-\d\d\.log|status\.log(\.tmp)?|update-check\.json(\.tmp)?|write-test-[0-9a-f]{32}\.tmp|pvoutput-\d{4}-\d\d-\d\d\.log"

if (-not (Test-LocalNtfs $PSScriptRoot) -or $PSScriptRoot -eq [IO.Path]::GetPathRoot($PSScriptRoot)) {
    throw "$PSScriptRoot can't be locked. Put the program in a folder of its own, on an NTFS or ReFS drive in this PC such as C:, then run this script again from there."
}
$unrelated = @(Get-UnrelatedItem $PSScriptRoot "^($publicFile|pvoutput.*\.json.*|$logFile)$" $config | Select-Object -First 3)
if ($unrelated) {
    throw "$PSScriptRoot also holds things that aren't part of this program: $($unrelated -join ', '). This script locks that folder, so give the program a folder of its own, or move those things out. Then run this script again. No permissions were changed."
}
# Everything private first, because the folder's own permissions would otherwise reach it.
$public = @()
foreach ($item in Get-ChildItem -LiteralPath $PSScriptRoot -Force) {
    if ($item.PSIsContainer) { Protect-Tree $item.FullName }
    elseif ($item.FullName -ne $config -and $item.Name -match "^($publicFile)$") { $public += $item.FullName }
    else { Protect-Path $item.FullName }
}
Protect-Path $PSScriptRoot -UsersCanRead
foreach ($file in $public) { Protect-Path $file -UsersCanRead }
Write-Host "Locked $PSScriptRoot so that only administrators can change it."

# The settings hold the PVOutput API key and the gateway password. They're kept open while they're locked and checked, so
# that nothing can change them in between, not even a program that opened them earlier.
try { $held = [IO.File]::Open($config, 'Open', 'Read', 'Read') }
catch { throw "$config is in use by another program. Close that program, then run this script again. $_" }
try {
    if ($accountSid) { Protect-Path $config -AccountSid $accountSid -AccountRights 'Read' } else { Protect-Path $config }
    $checked = @(& $exe validate)
    $valid = $LASTEXITCODE -eq 0
} finally {
    $held.Dispose()
}
$checked | Write-Host
if (-not $valid) { throw 'Fix the configuration errors above, then run this script again.' }

if ($old -and $checked -contains "LogDirectory isn't set, so that's the default.") {
    # The default has changed twice, and the wrong one would leave the history behind.
    $oldVersion = if (Test-Path -LiteralPath $oldExe) { [version](Get-Item -LiteralPath $oldExe).VersionInfo.FileVersion }
    $oldDefault = if ($oldVersion -and $oldVersion -lt [version]'2.0.2') { 'D:\\Applications\\PVOutput' } else { 'C:\\ProgramData\\PVOutputService' }
    throw "$config has no LogDirectory, and the default has changed. To keep using your existing files, add this line after the first {, then run this script again:`n  `"LogDirectory`": `"$oldDefault`","
}

# --- Lock the log folder, if it's only used by this program ---
$logs = $checked | Where-Object { $_ -match '^LogDirectory: (.+)$' } | ForEach-Object { $Matches[1] } | Select-Object -First 1
$why = $null
if (-not $logs -or -not (Test-Path -LiteralPath $logs -PathType Container)) { $why = "it can't be found" }
else {
    $logs = Resolve-Link $logs
    $java = Get-CimInstance Win32_Service -Filter "Name='PVOutputSvc'"
    if ($logs -eq [IO.Path]::GetPathRoot($logs)) { $why = "it's a whole drive" }
    elseif (-not (Test-LocalNtfs $logs)) { $why = "it isn't on an NTFS or ReFS drive in this PC" }
    elseif ($logs -eq $PSScriptRoot) {
        if ($accountSid) { throw "$ServiceName runs as $($current.StartName), which may not change the program folder, so the logs can't be in it. Set LogDirectory in $config to another folder, then run this script again." }
    }
    elseif ($java -and $java.StartName -ne 'LocalSystem' -and -not (Test-SameOrInside $logs $PSScriptRoot)) { $why = "the Java service may use it too, as $($java.StartName)" }
    else {
        try {
            $unrelated = @(Get-UnrelatedItem $logs "^($logFile)$" $config | Select-Object -First 3)
            if ($unrelated) { $why = "it also holds other things: $($unrelated -join ', ')" }
        } catch { $why = "what's in it can't be checked: $_" }
    }
}
if ($why) {
    Write-Warning "The permissions of the log folder $logs weren't changed, because $why. Other accounts on this PC may be able to read your energy use there, which shows when people are home, or change it. To have it locked, set LogDirectory to a folder of its own, then run this script again."
} elseif ($logs -ne $PSScriptRoot) {
    Protect-Tree $logs $accountSid
    Write-Host "Locked $logs so that only administrators can open it."
}

# A warning, not a refusal: people can keep the program, its settings and its logs where they like.
$openParents = @($PSScriptRoot, $config, $logs | Where-Object { $_ -and (Test-LocalNtfs $_) } | ForEach-Object { Get-OpenParent $_ } | Select-Object -Unique)
if ($openParents) {
    Write-Warning ("Other accounts on this PC may be able to rename or replace things in $($openParents -join ' and '), and so put another program, settings " +
        'file or log folder in place of this one while the service is stopped. That only matters if you share this PC or are worried about malware. To avoid it, keep ' +
        'them in folders that only administrators can change, such as C:\Program Files. The installation continues.')
}
foreach ($name in 'PVOUTPUT_PvOutput__ApiKey', 'PVOUTPUT_Powerwall__LoginPassword') {
    if (Test-Path "Env:$name") { Write-Warning "Every account on this PC can read the $name variable. Put its value in $config instead, which is locked, then delete the variable and restart the PC." }
}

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
