[CmdletBinding()]
param(
    [string]$SiteName = "OfficeConverter",
    [string]$AppPoolName = "OfficeConverter",
    [string]$PhysicalPath = $PSScriptRoot,
    [string]$HostName = "",
    [int]$HttpsPort = 443,
    [string]$WorkerServiceName = "OfficeConverterWorker",
    [Parameter(Mandatory = $true)]
    [string]$CertificateThumbprint
)

$ErrorActionPreference = "Stop"

$principal = [Security.Principal.WindowsPrincipal]::new(
    [Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this script from an elevated PowerShell session."
}
if ($HttpsPort -lt 1 -or $HttpsPort -gt 65535) {
    throw "HttpsPort must be between 1 and 65535."
}
if ($WorkerServiceName -notmatch '^[A-Za-z0-9_.-]{1,80}$') {
    throw "WorkerServiceName contains unsupported characters."
}
$normalizedThumbprint = $CertificateThumbprint -replace '[^0-9A-Fa-f]', ''
if ($normalizedThumbprint.Length -ne 40) {
    throw "CertificateThumbprint must be a 40-character SHA-1 certificate thumbprint."
}
$certificatePath = "Cert:\LocalMachine\My\$normalizedThumbprint"
$certificate = Get-Item -LiteralPath $certificatePath -ErrorAction SilentlyContinue
if (!$certificate) {
    throw "The HTTPS certificate was not found in Local Computer/Personal."
}
if (!$certificate.HasPrivateKey) {
    throw "The HTTPS certificate does not have a private key."
}
$now = Get-Date
if ($now -lt $certificate.NotBefore -or $now -gt $certificate.NotAfter) {
    throw "The HTTPS certificate is not currently valid."
}
$ekuExtension = $certificate.Extensions |
    Where-Object { $_.Oid.Value -eq "2.5.29.37" } |
    Select-Object -First 1
if ($ekuExtension -and
    !($certificate.EnhancedKeyUsageList.ObjectId.Value -contains "1.3.6.1.5.5.7.3.1")) {
    throw "The HTTPS certificate is not valid for TLS server authentication."
}

$resolvedPath = [IO.Path]::GetFullPath($PhysicalPath)
$executablePath = Join-Path $resolvedPath "OfficeConverter.exe"
$workerExecutablePath = Join-Path $resolvedPath "OfficeConverter.Worker.exe"
$appSettingsPath = Join-Path $resolvedPath "appsettings.json"
$webConfigPath = Join-Path $resolvedPath "web.config"
if (!(Test-Path -LiteralPath $executablePath -PathType Leaf)) {
    throw "OfficeConverter.exe was not found in '$resolvedPath'. Run this script from a published package."
}
if (!(Test-Path -LiteralPath $workerExecutablePath -PathType Leaf)) {
    throw "OfficeConverter.Worker.exe was not found in '$resolvedPath'. Publish the isolated worker first."
}
if (!(Test-Path -LiteralPath $appSettingsPath -PathType Leaf)) {
    throw "appsettings.json was not found in '$resolvedPath'."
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
$workPath = Join-Path $resolvedPath "work"
New-Item -ItemType Directory -Path $dataPath -Force | Out-Null
New-Item -ItemType Directory -Path $workPath -Force | Out-Null
& icacls.exe $resolvedPath /grant:r "${appPoolIdentity}:(OI)(CI)(RX)" /T /C | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to grant the IIS application pool read and execute access."
}
& icacls.exe $dataPath /inheritance:r /T /C | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to remove inherited access from the data directory."
}
& icacls.exe $dataPath `
    /grant:r `
    "*S-1-5-32-544:(OI)(CI)(F)" `
    "*S-1-5-18:(OI)(CI)(F)" `
    "${appPoolIdentity}:(OI)(CI)(M)" `
    /T /C | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to secure the data directory."
}

$workerService = Get-Service -Name $WorkerServiceName -ErrorAction SilentlyContinue
if ($workerService -and $workerService.Status -ne "Stopped") {
    Stop-Service -Name $WorkerServiceName -Force
}
$workerCommand = "`"$workerExecutablePath`" --Worker:ClientIdentity=`"$appPoolIdentity`" --Worker:ServerIdentity=`"NT SERVICE\$WorkerServiceName`" --Worker:ServiceName=`"$WorkerServiceName`" --Worker:WorkDirectory=`"$workPath`""
if (!$workerService) {
    & sc.exe create $WorkerServiceName `
        "binPath= $workerCommand" `
        "start= auto" `
        "obj= NT AUTHORITY\LocalService" | Out-Null
}
else {
    & sc.exe config $WorkerServiceName `
        "binPath= $workerCommand" `
        "start= auto" `
        "obj= NT AUTHORITY\LocalService" | Out-Null
}
if ($LASTEXITCODE -ne 0) {
    throw "Failed to create or update the isolated conversion-worker service."
}
& sc.exe sidtype $WorkerServiceName unrestricted | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to enable the conversion worker's service SID."
}
& sc.exe failure $WorkerServiceName `
    "reset= 86400" `
    "actions= restart/5000/restart/15000/restart/60000" | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to configure conversion-worker recovery."
}
if (![Diagnostics.EventLog]::SourceExists($WorkerServiceName)) {
    [Diagnostics.EventLog]::CreateEventSource($WorkerServiceName, "Application")
}

$workerServiceIdentity = "NT SERVICE\$WorkerServiceName"
& icacls.exe $resolvedPath /grant:r "${workerServiceIdentity}:(RX)" /C | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to grant the conversion worker access to the installation directory."
}
& icacls.exe $workerExecutablePath /grant:r "${workerServiceIdentity}:(RX)" /C | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to grant execute access to the conversion worker."
}
& icacls.exe $appSettingsPath /grant:r "${workerServiceIdentity}:(R)" /C | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to grant the conversion worker access to baseline settings."
}
$libreOfficePath = Join-Path $resolvedPath "libreoffice"
if (!(Test-Path -LiteralPath (Join-Path $libreOfficePath "program\soffice.exe") -PathType Leaf)) {
    throw "The bundled LibreOffice runtime was not found."
}
& icacls.exe $libreOfficePath `
    /grant:r "${workerServiceIdentity}:(OI)(CI)(RX)" `
    /T /C | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to grant the conversion worker access to LibreOffice."
}
$blockedPrograms = @(
    (Join-Path $libreOfficePath "program\soffice.exe"),
    (Join-Path $libreOfficePath "program\soffice.bin")
) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }
foreach ($blockedProgram in $blockedPrograms) {
    $programName = [IO.Path]::GetFileName($blockedProgram)
    $programRuleName = $programName -replace '[^A-Za-z0-9_-]', '-'
    $ruleName = "OfficeConverter-$WorkerServiceName-Block-$programRuleName-Outbound"
    $existingRule = Get-NetFirewallRule -Name $ruleName -ErrorAction SilentlyContinue
    if ($existingRule) {
        Remove-NetFirewallRule -Name $ruleName
    }
    New-NetFirewallRule `
        -Name $ruleName `
        -DisplayName "Office Converter: block $programName outbound network access" `
        -Direction Outbound `
        -Program $blockedProgram `
        -Action Block `
        -Profile Any | Out-Null
}
& icacls.exe $workPath /inheritance:r /T /C | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to remove inherited access from the conversion work directory."
}
& icacls.exe $workPath `
    /grant:r `
    "*S-1-5-32-544:(OI)(CI)(F)" `
    "*S-1-5-18:(OI)(CI)(F)" `
    "${appPoolIdentity}:(OI)(CI)(M)" `
    "${workerServiceIdentity}:(OI)(CI)(M)" `
    /T /C | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Failed to secure the conversion work directory."
}

$existingSite = Get-Website -Name $SiteName -ErrorAction SilentlyContinue
if (!$existingSite) {
    New-Website `
        -Name $SiteName `
        -PhysicalPath $resolvedPath `
        -ApplicationPool $AppPoolName `
        -Port $HttpsPort `
        -HostHeader $HostName `
        -Ssl | Out-Null
}
else {
    Set-ItemProperty "IIS:\Sites\$SiteName" -Name physicalPath -Value $resolvedPath
    Set-ItemProperty "IIS:\Sites\$SiteName" -Name applicationPool -Value $AppPoolName
}

$sslFlags = if ([string]::IsNullOrWhiteSpace($HostName)) { 0 } else { 1 }
$httpsBinding = Get-WebBinding -Name $SiteName -Protocol "https" |
    Where-Object { $_.bindingInformation -eq "*:${HttpsPort}:${HostName}" } |
    Select-Object -First 1
if (!$httpsBinding) {
    New-WebBinding `
        -Name $SiteName `
        -Protocol "https" `
        -Port $HttpsPort `
        -HostHeader $HostName `
        -SslFlags $sslFlags
    $httpsBinding = Get-WebBinding -Name $SiteName -Protocol "https" |
        Where-Object { $_.bindingInformation -eq "*:${HttpsPort}:${HostName}" } |
        Select-Object -First 1
}
Set-WebBinding `
    -Name $SiteName `
    -BindingInformation $httpsBinding.bindingInformation `
    -PropertyName sslFlags `
    -Value $sslFlags
$httpsBinding = Get-WebBinding -Name $SiteName -Protocol "https" |
    Where-Object { $_.bindingInformation -eq "*:${HttpsPort}:${HostName}" } |
    Select-Object -First 1
$httpsBinding.AddSslCertificate($normalizedThumbprint, "My")

# This site accepts sensitive document uploads. Remove every plaintext binding so
# an old HTTP URL cannot bypass TLS after the certificate has been installed.
if (Get-WebBinding -Name $SiteName -Protocol "http") {
    Remove-WebBinding -Name $SiteName -Protocol "http"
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
Start-Service -Name $WorkerServiceName

$certificateDnsName = $certificate.GetNameInfo(
    [System.Security.Cryptography.X509Certificates.X509NameType]::DnsName,
    $false)
$displayHost = if (![string]::IsNullOrWhiteSpace($HostName)) {
    $HostName
}
elseif (![string]::IsNullOrWhiteSpace($certificateDnsName)) {
    $certificateDnsName
}
else {
    [Environment]::MachineName
}
Write-Host "IIS site '$SiteName' is configured at https://${displayHost}:$HttpsPort/"
Write-Host "Anonymous access is enabled for the converter; the app challenges Windows authentication only for admin sign-in."
Write-Host "Plaintext HTTP bindings were removed; IIS owns the HTTPS certificate and binding."
Write-Host "LibreOffice runs in the isolated '$WorkerServiceName' service with access only to the work directory."
