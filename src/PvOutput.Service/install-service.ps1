#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs PVOutputService.exe as an auto-start Windows service.
.EXAMPLE
  .\install-service.ps1                       # uses pvoutput.json next to the exe
  .\install-service.ps1 -StopJavaService      # also stops + disables the old Java service (PVOutputSvc)
#>
param(
    [string]$ServiceName = 'PVOutputService',
    [switch]$StopJavaService
)
$ErrorActionPreference = 'Stop'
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

$exe = Join-Path $PSScriptRoot 'PVOutputService.exe'
$config = Join-Path $PSScriptRoot 'pvoutput.json'

if (-not (Test-Path $exe)) { throw "PVOutputService.exe not found in $PSScriptRoot" }
if (-not (Test-Path $config)) {
    throw "pvoutput.json not found. Create it with:`n  .\PVOutputService.exe import-ini `"C:\Program Files (x86)\PVOutput\conf`"`nor copy pvoutput.sample.json and edit it."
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

if (Get-Service $ServiceName -ErrorAction SilentlyContinue) {
    Write-Host "Service $ServiceName already exists; updating binary path."
    Stop-Service $ServiceName -ErrorAction SilentlyContinue
    sc.exe config $ServiceName binPath= "`"$exe`"" | Out-Null
} else {
    # -StartupType AutomaticDelayedStart only exists in PowerShell 7; Windows PowerShell 5.1 (the default
    # powershell.exe) rejects it. Create as Automatic, then switch to delayed start with sc.exe below.
    New-Service -Name $ServiceName -BinaryPathName "`"$exe`"" -DisplayName 'PVOutput Integration Service (.NET)' `
        -Description 'Uploads Tesla Powerwall data to pvoutput.org' -StartupType Automatic | Out-Null
}
sc.exe config $ServiceName start= delayed-auto | Out-Null
if ($LASTEXITCODE -ne 0) { throw "sc.exe could not set delayed start for $ServiceName (exit $LASTEXITCODE)." }
# Restart automatically after a crash: 1 min, 1 min, 5 min; reset the count after a day.
sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/300000 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "sc.exe could not set the restart-on-failure policy (exit $LASTEXITCODE)." }

Start-Service $ServiceName
Get-Service $ServiceName | Format-Table Name, Status, StartType
