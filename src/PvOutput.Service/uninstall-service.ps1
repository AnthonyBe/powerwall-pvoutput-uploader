#Requires -RunAsAdministrator
param([string]$ServiceName = 'PowerwallUploader')
$ErrorActionPreference = 'Stop'
if (Get-Service $ServiceName -ErrorAction SilentlyContinue) {
    Stop-Service $ServiceName
    sc.exe delete $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Removing the service failed (exit code $LASTEXITCODE)." }
    Write-Host "Removed service $ServiceName. Config and logs were left in place."
} else {
    Write-Host "Service $ServiceName is not installed."
}
