[CmdletBinding()]
param(
    [string]$SiteName = "OfficeConverter",
    [string]$AppPoolName = "OfficeConverter",
    [string]$PhysicalPath = $PSScriptRoot,
    [string]$HostName = "",
    [int]$HttpPort = 80
)

$ErrorActionPreference = "Stop"

$principal = [Security.Principal.WindowsPrincipal]::new(
    [Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this script from an elevated PowerShell session."
}
if ($HttpPort -lt 1 -or $HttpPort -gt 65535) {
    throw "HttpPort must be between 1 and 65535."
}

$resolvedPath = [IO.Path]::GetFullPath($PhysicalPath)
$executablePath = Join-Path $resolvedPath "OfficeConverter.exe"
$webConfigPath = Join-Path $resolvedPath "web.config"
if (!(Test-Path -LiteralPath $executablePath -PathType Leaf)) {
    throw "OfficeConverter.exe was not found in '$resolvedPath'. Run this script from a published package."
}
if (!(Test-Path -LiteralPath $webConfigPath -PathType Leaf)) {
    throw "web.config was not found in '$resolvedPath'. Publish the application with IIS support first."
}

$ancmPath = Join-Path $env:ProgramFiles "IIS\Asp.Net Core Module\V2\aspnetcorev2.dll"
if (!(Test-Path -LiteralPath $ancmPath -PathType Leaf)) {
    throw "The ASP.NET Core Hosting Bundle is not installed. Install the .NET 8 Hosting Bundle, then run this script again."
}

Import-Module WebAdministration

if (!(Test-Path "IIS:\AppPools\$AppPoolName")) {
    New-WebAppPool -Name $AppPoolName | Out-Null
}
Set-ItemProperty "IIS:\AppPools\$AppPoolName" -Name managedRuntimeVersion -Value ""
Set-ItemProperty "IIS:\AppPools\$AppPoolName" -Name managedPipelineMode -Value "Integrated"
Set-ItemProperty "IIS:\AppPools\$AppPoolName" -Name processModel.identityType -Value "ApplicationPoolIdentity"
Set-ItemProperty "IIS:\AppPools\$AppPoolName" -Name processModel.loadUserProfile -Value $true
Set-ItemProperty "IIS:\AppPools\$AppPoolName" -Name processModel.idleTimeout -Value ([TimeSpan]::Zero)
Set-ItemProperty "IIS:\AppPools\$AppPoolName" -Name recycling.periodicRestart.time -Value ([TimeSpan]::Zero)
Set-ItemProperty "IIS:\AppPools\$AppPoolName" -Name startMode -Value "AlwaysRunning"

$appPoolIdentity = "IIS AppPool\$AppPoolName"
$dataPath = Join-Path $resolvedPath "data"
New-Item -ItemType Directory -Path $dataPath -Force | Out-Null
& icacls.exe $resolvedPath /grant:r "${appPoolIdentity}:(OI)(CI)(RX)" /T /C | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to grant the IIS application pool read and execute access."
}
& icacls.exe $dataPath /grant:r "${appPoolIdentity}:(OI)(CI)(M)" /T /C | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to grant the IIS application pool write access to the data directory."
}

$existingSite = Get-Website -Name $SiteName -ErrorAction SilentlyContinue
if (!$existingSite) {
    New-Website `
        -Name $SiteName `
        -PhysicalPath $resolvedPath `
        -ApplicationPool $AppPoolName `
        -Port $HttpPort `
        -HostHeader $HostName | Out-Null
}
else {
    Set-ItemProperty "IIS:\Sites\$SiteName" -Name physicalPath -Value $resolvedPath
    Set-ItemProperty "IIS:\Sites\$SiteName" -Name applicationPool -Value $AppPoolName
}

$legacyWindowsLoginLocation = Get-WebConfigurationLocation `
    -PSPath "IIS:\" `
    -Name "$SiteName/api/windows-login" `
    -ErrorAction SilentlyContinue
if ($legacyWindowsLoginLocation) {
    Remove-WebConfigurationLocation `
        -PSPath "IIS:\" `
        -Name "$SiteName/api/windows-login" `
        -Confirm:$false
}

Set-WebConfigurationProperty `
    -PSPath "IIS:\" `
    -Location $SiteName `
    -Filter "system.webServer/security/authentication/anonymousAuthentication" `
    -Name enabled `
    -Value $true
Set-WebConfigurationProperty `
    -PSPath "IIS:\" `
    -Location $SiteName `
    -Filter "system.webServer/security/authentication/windowsAuthentication" `
    -Name enabled `
    -Value $true
Set-WebConfigurationProperty `
    -PSPath "IIS:\" `
    -Location $SiteName `
    -Filter "system.webServer/security/requestFiltering/requestLimits" `
    -Name maxAllowedContentLength `
    -Value 210763776
Set-ItemProperty "IIS:\Sites\$SiteName" -Name serverAutoStart -Value $true

Start-WebAppPool -Name $AppPoolName -ErrorAction SilentlyContinue
Start-Website -Name $SiteName

Write-Host "IIS site '$SiteName' is configured at http://localhost:$HttpPort/"
Write-Host "Anonymous access is enabled for the converter; the app challenges Windows authentication only for admin sign-in."
Write-Host "Configure HTTPS with an IIS certificate binding after port 443 is available."
