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
param(
    [string]$ServiceName = 'PowerwallUploader',
    [switch]$StopJavaService
)
$ErrorActionPreference = 'Stop'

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

# The service only sees the computer's own environment variables, so use the same settings file as it will.
$config = [Environment]::GetEnvironmentVariable('PVOUTPUT_CONFIG', 'Machine')
if ($config -and -not [IO.Path]::IsPathRooted($config)) { throw "PVOUTPUT_CONFIG must be a full path, but it's $config" }
$env:PVOUTPUT_CONFIG = $config
if (-not $config) { $config = Join-Path $PSScriptRoot 'pvoutput.json' }

# The service's name before version 3.0.0. Checking its program too, in case something else has that name.
$old = Get-CimInstance Win32_Service -Filter "Name='PVOutputService'" |
    Where-Object { $_.PathName -match '\\PVOutputService\.exe' }
$oldWasRunning = $old -and $old.State -eq 'Running'
if ($old -and -not (Test-Path -LiteralPath $config)) {
    $oldConfig = Join-Path (Split-Path ($old.PathName -replace '^"?(.+?\\PVOutputService\.exe).*$', '$1')) 'pvoutput.json'
    if (Test-Path -LiteralPath $oldConfig) {
        # Protected while it's still empty, so that nobody else can read the secrets even for a moment.
        New-Item -ItemType File -Path $config | Out-Null
        Protect-File $config
        [IO.File]::WriteAllBytes($config, [IO.File]::ReadAllBytes($oldConfig))
        Write-Host "Copied your settings from $oldConfig"
    }
}

if (-not (Test-Path -LiteralPath $config)) {
    throw "$config not found. Create it with:`n  .\PowerwallUploader.exe import-ini `"C:\Program Files (x86)\PVOutput\conf`"`nor copy pvoutput.sample.json and edit it."
}

if ($old -and -not [Environment]::GetEnvironmentVariable('PVOUTPUT_LogDirectory', 'Machine') -and
    -not (Select-String -LiteralPath $config -Pattern '"LogDirectory"\s*:' -Quiet)) {
    throw "$config has no LogDirectory, and the default has changed. To keep using your existing files, add this line after the first {, then run this script again:`n  `"LogDirectory`": `"C:\\ProgramData\\PVOutputService`","
}

& $exe validate
if ($LASTEXITCODE -ne 0) { throw 'Fix the configuration errors above, then run this script again.' }

# The config holds the PVOutput API key and gateway password: restrict it to Administrators and SYSTEM.
Protect-File $config

if ($StopJavaService -and (Get-Service PVOutputSvc -ErrorAction SilentlyContinue)) {
    Write-Host 'Stopping and disabling the Java PVOutputSvc service...'
    Stop-Service PVOutputSvc -Force
    Set-Service PVOutputSvc -StartupType Disabled
}

$isNew = -not (Get-Service $ServiceName -ErrorAction SilentlyContinue)
try {
    if ($old) {
        # Never both at once: they'd send the same statuses. Disabled too, in case the computer restarts halfway.
        Write-Host 'Replacing the PVOutputService service...'
        Stop-Service PVOutputService
        Set-Service PVOutputService -StartupType Disabled
    }

    $binPath = "`"$exe`""
    if ($isNew) {
        # -StartupType AutomaticDelayedStart only exists in PowerShell 7; Windows PowerShell 5.1 (the default
        # powershell.exe) rejects it. Create as Automatic, then switch to delayed start with sc.exe below.
        New-Service -Name $ServiceName -BinaryPathName $binPath -DisplayName 'Powerwall PVOutput Uploader' `
            -Description 'Uploads Tesla Powerwall data to pvoutput.org' -StartupType Automatic | Out-Null
    } else {
        Write-Host "Service $ServiceName already exists; updating it."
        Stop-Service $ServiceName
        # Not sc.exe: Windows PowerShell 5.1 drops the quotes inside $binPath when passing it to a program.
        $result = Get-CimInstance -ClassName Win32_Service | Where-Object { $_.Name -eq $ServiceName } |
            Invoke-CimMethod -MethodName Change -Arguments @{ PathName = $binPath }
        if ($result.ReturnValue -ne 0) { throw "Updating the service failed (error $($result.ReturnValue))." }
    }
    Invoke-Native 'Setting delayed automatic start' { sc.exe config $ServiceName start= delayed-auto }
    # Restart automatically after a crash: 1 min, 1 min, 5 min; reset the count after a day.
    Invoke-Native 'Setting restart-on-failure' { sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/300000 }

    Start-Service $ServiceName
    Start-Sleep -Seconds 5
    if ((Get-Service $ServiceName).Status -ne 'Running') { throw "$ServiceName started, but stopped again." }
} catch {
    if ($old) {
        Write-Host "$ServiceName couldn't be installed, so PVOutputService is being put back."
        if ($isNew -and (Get-Service $ServiceName -ErrorAction SilentlyContinue)) {
            Stop-Service $ServiceName -ErrorAction SilentlyContinue
            sc.exe delete $ServiceName | Out-Null
        }
        sc.exe config PVOutputService start= delayed-auto | Out-Null
        if ($oldWasRunning) { Start-Service PVOutputService }
    }
    throw
}

if ($old) {
    Invoke-Native 'Removing the old service' { sc.exe delete PVOutputService }
    Write-Host "Removed the PVOutputService service. Once you're happy with the new one, you can delete its folder, but not your LogDirectory."
}
Get-Service $ServiceName | Format-Table Name, Status, StartType
