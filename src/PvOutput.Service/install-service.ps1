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

# The same for a folder and everything in it. $Known is what may be in it. That's checked again once nobody else can add
# anything, because a link put there after an earlier check would lead the changes to another file.
function Protect-Tree([string]$Path, [string]$Known, [string]$AccountSid) {
    if ($AccountSid) { Protect-Path $Path -AccountSid $AccountSid -AccountRights 'Modify' } else { Protect-Path $Path }
    $added = Get-UnrelatedItem $Path $Known $config | Select-Object -First 1
    if ($added) { throw "$added was added while this script was running. Remove it, then run this script again." }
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
        elseif ($item.FullName -notin $ConfigPath, $realConfig -and $item.Name -notmatch $Known) { $item.FullName }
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

# Where a junction or symbolic link leads. The path itself if it isn't one, or if that can't be told (a drive mounted as a
# folder, for example). Without a backslash at the end, unless it's a drive.
function Resolve-Link([string]$Path) {
    if ($Path -ne [IO.Path]::GetPathRoot($Path)) { $Path = $Path.TrimEnd('\') }
    $item = Get-Item -LiteralPath $Path -Force
    $target = @($item.Target)[0]
    if ($item.LinkType -notin 'Junction', 'SymbolicLink' -or -not $target) { return $item.FullName }
    $target = [IO.Path]::GetFullPath([IO.Path]::Combine([IO.Path]::GetDirectoryName($item.FullName), $target))
    if (Test-Path -LiteralPath $target) { $target } else { $item.FullName }
}

# The same, but also for links in the folders above it, so that two ways to write the same path can be compared.
function Resolve-AllLinks([string]$Path) {
    $Path = [IO.Path]::GetFullPath($Path)
    if ($Path -ne [IO.Path]::GetPathRoot($Path)) { $Path = $Path.TrimEnd('\') }
    for ($count = 0; $count -lt 40; $count++) {   # links can lead to each other
        $before = $Path
        for ($folder = New-Object IO.DirectoryInfo $Path; $folder; $folder = $folder.Parent) {
            if (-not (Test-Path -LiteralPath $folder.FullName)) { continue }
            try { $target = Resolve-Link $folder.FullName } catch { continue }   # no access to that folder, for example
            if ($target -ne $folder.FullName) {
                $Path = [IO.Path]::Combine($target, $Path.Substring($folder.FullName.Length).TrimStart('\'))
                break
            }
        }
        if ($Path -eq $before) { break }
    }
    $Path
}

function Test-LogsInProgram([string]$Path) {
    $Path -and [IO.Path]::IsPathRooted($Path) -and (Test-SameOrInside (Resolve-AllLinks $Path) (Resolve-AllLinks $PSScriptRoot))
}

# Whether an account other than Administrators, SYSTEM and Windows' own installer has any of these rights to a folder, or
# owns it. -ToNew asks about the rights that a new folder in it gets.
function Test-OpenToOthers([string]$Path, [int]$Mask, [switch]$ToNew) {
    $trusted = @($AdministratorsSid, $SystemSid, $TrustedInstallerSid)
    if ($ToNew) { $trusted += 'S-1-3-0' }   # CREATOR OWNER: whoever makes it
    $sidType = [System.Security.Principal.SecurityIdentifier]
    $acl = Get-Acl -LiteralPath $Path
    if (-not $ToNew -and $acl.GetOwner($sidType).Value -notin $trusted) { return $true }
    @($acl.GetAccessRules($true, $true, $sidType) | Where-Object {
        $applies = if ($ToNew) { $_.InheritanceFlags -band [System.Security.AccessControl.InheritanceFlags]::ContainerInherit }
                   else { -not ($_.PropagationFlags -band [System.Security.AccessControl.PropagationFlags]::InheritOnly) }
        $applies -and $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $trusted -and ([int]$_.FileSystemRights -band $Mask)
    }).Count -gt 0
}
$fileRights = [System.Security.AccessControl.FileSystemRights]
$takeOver = [int]$fileRights::DeleteSubdirectoriesAndFiles -bor [int]$fileRights::ChangePermissions -bor [int]$fileRights::TakeOwnership -bor 0x10000000   # GENERIC_ALL
$replace = $takeOver -bor [int]$fileRights::Delete
$change = $replace -bor [int]$fileRights::WriteData -bor [int]$fileRights::AppendData -bor 0x40000000   # GENERIC_WRITE

# Folders above $Path, and links on the way, that other accounts may be able to rename or replace.
function Get-OpenParent([string]$Path) {
    $Path = [IO.Path]::GetFullPath($Path)
    if ($Path -ne [IO.Path]::GetPathRoot($Path)) { $Path = $Path.TrimEnd('\') }   # as Resolve-Link does, to compare them
    for ($folder = New-Object IO.DirectoryInfo $Path; $folder; $folder = $folder.Parent) {
        if ((Get-Item -LiteralPath $folder.FullName -Force).LinkType -in 'Junction', 'SymbolicLink') {
            $target = Resolve-Link $folder.FullName
            if ($target -ne $folder.FullName) { Get-OpenParent $target }   # the folders above where it leads count too
            # Get-Acl shows the target's permissions, not the link's. A link normally has what new folders there get.
            if (Test-OpenToOthers $folder.Parent.FullName $replace -ToNew) { $folder.FullName }
        } elseif ($folder.FullName -ne $Path) {
            # A drive itself can't be renamed, so there only the right to delete what's in it matters.
            if (Test-OpenToOthers $folder.FullName $(if ($folder.Parent) { $replace } else { $takeOver })) { $folder.FullName }
        }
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
$realConfig = Resolve-AllLinks $config

# The program's name before version 3.0.0. Found by its path, because the service itself can have another name.
$old = @(Get-CimInstance Win32_Service | Where-Object { $_.PathName -match '\\PVOutputService\.exe' })
if ($old.Count -gt 1 -or @($old | ForEach-Object { $_.Name }) -contains $ServiceName) {
    throw "These services run PVOutputService.exe: $(@($old | ForEach-Object { $_.Name }) -join ', '). Only one can be replaced, and not one called $ServiceName. Remove the others with the old uninstall-service.ps1 -ServiceName <name>, then run this script again."
}
$old = $old | Select-Object -First 1
$copyFrom = $null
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
            $copyFrom = $oldConfig   # copied below, once it's clear that the program can stay in this folder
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

if (-not $copyFrom -and -not (Test-Path -LiteralPath $config)) {
    throw "$config not found. Create it with:`n  .\PowerwallUploader.exe import-ini `"C:\Program Files (x86)\PVOutput\conf`"`nor copy pvoutput.sample.json and edit it."
}

# --- Lock the program folder, before running the program as administrator ---
# The account the service runs as, if it was changed from LocalSystem in services.msc.
$accountSid = $null
$current = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
if ($current -and $current.StartName -and $current.StartName -ne 'LocalSystem') {
    $accountSid = (New-Object System.Security.Principal.NTAccount ($current.StartName -replace '^\.\\', "$env:COMPUTERNAME\")).Translate([System.Security.Principal.SecurityIdentifier]).Value
}

# What's needed from the settings before the program can check them. The program allows comments and a comma after the last
# item, but Windows PowerShell 5.1 doesn't, so they're removed first (never inside quotes). If this still can't read them,
# "validate" says why later.
$settings = $null
$settingsFile = if ($copyFrom) { $copyFrom } else { $config }
try {
    $json = [IO.File]::ReadAllText($settingsFile)   # UTF-8, also without a byte order mark
    $json = [regex]::Replace($json, '("(?:\\.|[^"\\])*")|//[^\r\n]*|/\*[\s\S]*?\*/', '$1')
    $json = [regex]::Replace($json, '("(?:\\.|[^"\\])*")|,(?=\s*[}\]])', '$1')
    $settings = $json | ConvertFrom-Json
} catch {
    # A mistake here could take away that account's access to its logs, or let it change the program.
    if ($accountSid) { throw "Can't read $settingsFile, so it isn't clear which folder $($current.StartName) needs for the logs. Close any program that has it open and check it for mistakes, then run this script again. Nothing was changed. $_" }
    Write-Verbose "$_"
}
$prefix = @($env:PVOUTPUT_Powerwall__LogFilePrefix, $settings.Powerwall.LogFilePrefix, 'PW0') | Where-Object { $_ } | Select-Object -First 1
$logs = @($env:PVOUTPUT_LogDirectory, $settings.LogDirectory, 'C:\ProgramData\PowerwallUploader') | Where-Object { $_ } | Select-Object -First 1

# What this program's folders can hold. Only the program's own files are for everyone to read. A backup of the settings can
# have any name, so whatever else is recognised stays private.
$publicFile = '^(PowerwallUploader.*\.exe(\.(previous|old|bak|real))?|PVOutputService\.exe(\.previous)?|PowerwallUploader-.*\.zip|pvoutput\.sample\.json|(un)?install-service\.ps1|README\.md|LICENSE|NOTICE|CHANGELOG\.md|desktop\.ini|thumbs\.db)$'
$logNames = "(PW\d+|$([regex]::Escape($prefix)))-\d{4}-\d\d-\d\d\.log|status\.log(\.tmp)?|update-check\.json(\.tmp)?|write-test-[0-9a-f]{32}\.tmp|pvoutput-\d{4}-\d\d-\d\d\.log"
$logFile = "^($logNames)$"
$programItem = "^((PowerwallUploader|PVOutputService|pvoutput|README|LICENSE|NOTICE|CHANGELOG|install-service|uninstall-service).*|desktop\.ini|thumbs\.db|$logNames)$"

$linkType = (Get-Item -LiteralPath $PSScriptRoot -Force).LinkType
if ($linkType) {
    throw "$PSScriptRoot is a link to $(Resolve-Link $PSScriptRoot), or a drive mounted as a folder. Someone could point it somewhere else, so run this script from the program's real folder instead, and one that isn't a whole drive. Nothing was changed."
}
if (-not (Test-LocalNtfs $PSScriptRoot) -or $PSScriptRoot -eq [IO.Path]::GetPathRoot($PSScriptRoot)) {
    throw "$PSScriptRoot can't be locked. Put the program in a folder of its own, on an NTFS or ReFS drive in this PC such as C:, then run this script again from there. Nothing was changed."
}
$logsInProgram = "$ServiceName runs as $($current.StartName), which must not be able to change anything in the program folder, so the logs can't be in it. Set LogDirectory in $config to another folder and move the logs there, then run this script again."
if ($accountSid -and (Test-LogsInProgram $logs)) { throw "$logsInProgram Nothing was changed." }
if ($current -and $current.ProcessId) {
    # The account it's running as now, which can differ from the one it's set to. Locking the folders could take away that
    # account's access to its logs, and a status that PVOutput accepts then could be sent again later.
    $process = Get-CimInstance Win32_Process -Filter "ProcessId=$($current.ProcessId)"
    $owner = if ($process) { ($process | Invoke-CimMethod -MethodName GetOwnerSid).Sid }   # nothing if it has just ended
    if ($owner -and $owner -ne $SystemSid) {
        throw "$ServiceName is running as another account than LocalSystem. Stop it first with: Stop-Service $ServiceName. Then run this script again. Nothing was changed."
    }
}
$unrelated = @(Get-UnrelatedItem $PSScriptRoot $programItem $config | Select-Object -First 3)
# A closed folder isn't enough to leave everything as it is: someone may still have rights to a file that runs with full
# rights, Windows loads a .dll next to a program too, and the README's steps for a failed update put .exe.previous back.
$canChange = $unrelated -and ((Test-OpenToOthers $PSScriptRoot $change) -or @(Get-ChildItem -LiteralPath $PSScriptRoot -Force -File | Where-Object {
    ($_.Name -match '^PowerwallUploader\.exe(\.previous)?$|\.(ps1|dll)$') -and ($_.LinkType -or (Test-OpenToOthers $_.FullName $change))
}).Count -gt 0)
if ($canChange) {
    throw "$PSScriptRoot also holds things that aren't part of this program: $($unrelated -join ', '). Other accounts can change that folder or the program in it, so this script has to lock it, but not with other things in it. Give the program a folder of its own, or move those things out. Then run this script again. Nothing was changed."
}
if ($copyFrom) {
    try {
        # Nobody else can open the file ("None") until it's protected and written. Protecting it doesn't affect
        # anyone who already has it open.
        $bytes = [IO.File]::ReadAllBytes($copyFrom)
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
    Write-Host "Copied your settings from $copyFrom"
}
if ($unrelated) {
    # In C:\Program Files, for example. No reason to stop a service that works.
    Write-Warning "The permissions of $PSScriptRoot weren't changed, because it also holds things that aren't part of this program: $($unrelated -join ', '). Other accounts already can't change the program, but they may be able to read any logs or copies of the settings there."
} else {
    # The folder itself first, so nobody else can add anything. What's in it only loses access by that, because it doesn't
    # pass on what everyone may do. Then a second look, for what was added in the meantime.
    Protect-Path $PSScriptRoot -UsersCanRead
    $added = Get-UnrelatedItem $PSScriptRoot $programItem $config | Select-Object -First 1
    if ($added) { throw "$added was added while this script was running. Remove it, then run this script again. Only the permissions of $PSScriptRoot itself were changed." }
    foreach ($item in Get-ChildItem -LiteralPath $PSScriptRoot -Force) {
        if ($item.PSIsContainer) { Protect-Tree $item.FullName $programItem }
        elseif ($item.FullName -ne $config -and $item.Name -match $publicFile) { Protect-Path $item.FullName -UsersCanRead }
        elseif ($item.FullName -eq $config -and $accountSid) { Protect-Path $config -AccountSid $accountSid -AccountRights 'Read' }
        else { Protect-Path $item.FullName }
    }
    Write-Host "Locked $PSScriptRoot so that only administrators can change it."
}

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

# --- Lock the log folder, if it's only used by this program. Never a reason to stop: 3.0.0 didn't lock it ---
$logs = $checked | Where-Object { $_ -match '^LogDirectory: (.+)$' } | ForEach-Object { $Matches[1] } | Select-Object -First 1
if ($accountSid -and (Test-LogsInProgram $logs)) { throw $logsInProgram }   # in case the script read the settings differently
$places = @($PSScriptRoot, $config)
$why = $null
try {
    if (-not $logs -or -not (Test-Path -LiteralPath $logs -PathType Container)) { $why = "it can't be found" }
    else {
        $places += $logs
        $folder = Resolve-AllLinks $logs
        $java = Get-CimInstance Win32_Service -Filter "Name='PVOutputSvc'"
        if ($folder -eq [IO.Path]::GetPathRoot($folder) -or (Get-Item -LiteralPath $folder -Force).LinkType) { $why = "it's a whole drive" }
        elseif (-not (Test-LocalNtfs $folder)) { $why = "it isn't on an NTFS or ReFS drive in this PC" }
        elseif ($folder -ne (Resolve-AllLinks $PSScriptRoot)) {
            if ($java -and $java.StartName -ne 'LocalSystem' -and -not (Test-SameOrInside $folder (Resolve-AllLinks $PSScriptRoot))) { $why = "the Java service may use it too, as $($java.StartName)" }
            elseif ($accountSid -and (Test-SameOrInside $realConfig $folder)) {
                Write-Warning "The permissions of the log folder $logs weren't changed, because $config is in it, and $($current.StartName) must not be able to change that. So the service may not be able to write its logs, or other accounts may be able to open them. Move the settings to another folder, change PVOUTPUT_CONFIG if you use it, then run this script again. The installation continues."
            }
            else {
                $unrelated = @(Get-UnrelatedItem $folder $logFile $config | Select-Object -First 3)
                if ($unrelated) { $why = "it also holds other things: $($unrelated -join ', ')" }
                else {
                    Protect-Tree $folder $logFile $accountSid
                    Write-Host "Locked $folder so that only administrators can open it."
                }
            }
        }
    }
} catch { $why = "of this problem: $_" }
if ($why) {
    Write-Warning "The log folder $logs isn't locked, or not completely, because $why. Other accounts on this PC may be able to read your energy use there, which shows when people are home, or change it. To have it locked, set LogDirectory to a folder of its own, then run this script again. The installation continues."
}

# A warning, not a refusal: people can keep the program, its settings and its logs where they like.
$openParents = @()
foreach ($place in $places) {
    try { if (Test-LocalNtfs $place) { $openParents += @(Get-OpenParent $place) } }
    catch { Write-Warning "Couldn't check whether other accounts on this PC can change the folders above ${place}: $_ The installation continues." }
}
if ($openParents) {
    Write-Warning ("Other accounts on this PC may be able to rename or replace things in $(($openParents | Select-Object -Unique) -join ' and '), and so put another program, settings " +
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
