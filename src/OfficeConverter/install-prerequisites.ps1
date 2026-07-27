[CmdletBinding()]
param(
    [string]$HostingBundleVersion = "8.0.27",
    [switch]$ForceHostingBundleInstall,
    [string]$VCRedistUrl = "https://aka.ms/vs/17/release/vc_redist.x64.exe",
    [switch]$ForceVCRedistInstall
)

$ErrorActionPreference = "Stop"

$principal = [Security.Principal.WindowsPrincipal]::new(
    [Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this script from an elevated PowerShell session."
}
if ($HostingBundleVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "HostingBundleVersion must be a three-part numeric version."
}

$restartRequired = $false
$serverFeatureCommand = Get-Command Install-WindowsFeature -ErrorAction SilentlyContinue
if ($serverFeatureCommand) {
    $serverFeatures = @(
        "Web-Server",
        "Web-WebServer",
        "Web-Common-Http",
        "Web-Default-Doc",
        "Web-Static-Content",
        "Web-Http-Errors",
        "Web-Http-Logging",
        "Web-Stat-Compression",
        "Web-Filtering",
        "Web-Windows-Auth",
        "Web-Mgmt-Tools",
        "Web-Mgmt-Console"
    )
    Write-Host "Installing IIS and Windows Authentication role services..."
    $featureResult = Install-WindowsFeature -Name $serverFeatures -IncludeManagementTools -Restart:$false
    if (!$featureResult.Success) {
        throw "One or more Windows Server IIS role services failed to install."
    }
    $restartRequired = $featureResult.RestartNeeded -eq "Yes"
}
else {
    $clientFeatures = @(
        "IIS-WebServerRole",
        "IIS-WebServer",
        "IIS-CommonHttpFeatures",
        "IIS-DefaultDocument",
        "IIS-StaticContent",
        "IIS-HttpErrors",
        "IIS-HttpLogging",
        "IIS-HttpCompressionStatic",
        "IIS-RequestFiltering",
        "IIS-WindowsAuthentication",
        "IIS-ManagementConsole"
    )
    Write-Host "Enabling IIS and Windows Authentication Windows features..."
    foreach ($feature in $clientFeatures) {
        $state = Get-WindowsOptionalFeature -Online -FeatureName $feature
        if ($state.State -eq "Enabled") {
            continue
        }
        $featureResult = Enable-WindowsOptionalFeature `
            -Online `
            -FeatureName $feature `
            -All `
            -NoRestart
        if ($featureResult.RestartNeeded) {
            $restartRequired = $true
        }
    }
}

$ancmPath = Join-Path $env:ProgramFiles "IIS\Asp.Net Core Module\V2\aspnetcorev2.dll"
if (!(Test-Path -LiteralPath $ancmPath -PathType Leaf) -or $ForceHostingBundleInstall) {
    $downloadUrl = "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/$HostingBundleVersion/dotnet-hosting-$HostingBundleVersion-win.exe"
    $installerPath = Join-Path $env:TEMP "OfficeConverter-dotnet-hosting-$HostingBundleVersion-win.exe"
    try {
        Write-Host "Downloading the Microsoft .NET $HostingBundleVersion Hosting Bundle..."
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $downloadUrl -OutFile $installerPath -UseBasicParsing

        $signature = Get-AuthenticodeSignature -LiteralPath $installerPath
        if ($signature.Status -ne "Valid" -or
            $signature.SignerCertificate.Subject -notlike "CN=Microsoft Corporation,*") {
            throw "The Hosting Bundle does not have a valid Microsoft Corporation signature."
        }

        Write-Host "Installing the Microsoft .NET Hosting Bundle..."
        $installer = Start-Process `
            -FilePath $installerPath `
            -ArgumentList "/install", "/quiet", "/norestart" `
            -Wait `
            -PassThru `
            -WindowStyle Hidden
        if ($installer.ExitCode -notin @(0, 1641, 3010)) {
            throw "The Hosting Bundle installer failed with exit code $($installer.ExitCode)."
        }
        if ($installer.ExitCode -in @(1641, 3010)) {
            $restartRequired = $true
        }
    }
    finally {
        if (Test-Path -LiteralPath $installerPath -PathType Leaf) {
            Remove-Item -LiteralPath $installerPath -Force
        }
    }
}
else {
    Write-Host "The ASP.NET Core IIS Hosting Module is already installed."
}

if (!(Test-Path -LiteralPath $ancmPath -PathType Leaf)) {
    throw "The ASP.NET Core IIS Hosting Module was not found after installation."
}

$vcRuntimeDllPath = Join-Path $env:WINDIR "System32\vcruntime140.dll"
$vcRuntimeDll1Path = Join-Path $env:WINDIR "System32\msvcp140.dll"
if (!(Test-Path -LiteralPath $vcRuntimeDllPath -PathType Leaf) -or
    !(Test-Path -LiteralPath $vcRuntimeDll1Path -PathType Leaf) -or
    $ForceVCRedistInstall) {
    $vcInstallerPath = Join-Path $env:TEMP "OfficeConverter-vc_redist.x64.exe"
    try {
        Write-Host "Downloading the Microsoft Visual C++ Redistributable (required by the bundled LibreOffice conversion engine)..."
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $VCRedistUrl -OutFile $vcInstallerPath -UseBasicParsing

        $signature = Get-AuthenticodeSignature -LiteralPath $vcInstallerPath
        if ($signature.Status -ne "Valid" -or
            $signature.SignerCertificate.Subject -notlike "CN=Microsoft Corporation,*") {
            throw "The Visual C++ Redistributable installer does not have a valid Microsoft Corporation signature."
        }

        Write-Host "Installing the Microsoft Visual C++ Redistributable..."
        $vcInstaller = Start-Process `
            -FilePath $vcInstallerPath `
            -ArgumentList "/install", "/quiet", "/norestart" `
            -Wait `
            -PassThru `
            -WindowStyle Hidden
        # 1638/5100: a newer or equal version is already installed - treat as success.
        if ($vcInstaller.ExitCode -notin @(0, 1638, 3010, 5100)) {
            throw "The Visual C++ Redistributable installer failed with exit code $($vcInstaller.ExitCode)."
        }
        if ($vcInstaller.ExitCode -eq 3010) {
            $restartRequired = $true
        }
    }
    finally {
        if (Test-Path -LiteralPath $vcInstallerPath -PathType Leaf) {
            Remove-Item -LiteralPath $vcInstallerPath -Force
        }
    }
}
else {
    Write-Host "The Visual C++ Redistributable is already installed."
}

Set-Service -Name W3SVC -StartupType Automatic
if ((Get-Service -Name W3SVC).Status -ne "Running") {
    Start-Service -Name W3SVC
}

Write-Host ""
Write-Host "All Office Converter prerequisites are installed."
if ($restartRequired) {
    Write-Warning "Windows reports that a server reboot is required before deployment."
}
else {
    Write-Host "No reboot is currently required. Run .\install-iis.ps1 to deploy the application."
}

[pscustomobject]@{
    IISInstalled = $true
    WindowsAuthenticationInstalled = $true
    AspNetCoreHostingModuleInstalled = $true
    VCRedistInstalled = $true
    RestartRequired = $restartRequired
}
