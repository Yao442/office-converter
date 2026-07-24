[CmdletBinding()]
param([string]$ServiceName = "OfficeConverter")

$ErrorActionPreference = "Stop"
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this script from an elevated PowerShell session."
}

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (!$service) {
    Write-Host "Service '$ServiceName' is not installed."
    return
}
if ($service.Status -ne "Stopped") {
    Stop-Service -Name $ServiceName
}
& sc.exe delete $ServiceName
Write-Host "Removed '$ServiceName'. Application files and audit data were retained."
