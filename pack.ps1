[CmdletBinding()]
param(
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release",
    [string]$LibreOfficeRoot = "E:\lo-core\instdir"
)

$ErrorActionPreference = "Stop"
if ($Runtime -notmatch '^[a-z0-9][a-z0-9.-]*$') {
    throw "Runtime contains unsupported characters."
}

$projectRoot = $PSScriptRoot
$projectFile = Join-Path $projectRoot "OfficeConverter.csproj"
$artifactsRoot = Join-Path $projectRoot "artifacts"
$publishRoot = Join-Path $artifactsRoot "publish"

$dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
if ($dotnetCommand) {
    $dotnet = $dotnetCommand.Source
}
elseif (Test-Path -LiteralPath "C:\Program Files\dotnet\dotnet.exe") {
    $dotnet = "C:\Program Files\dotnet\dotnet.exe"
}
else {
    throw "The .NET SDK was not found. Install the .NET 8 SDK or newer."
}

$versionXml = Select-Xml -LiteralPath $projectFile -XPath "/Project/PropertyGroup/Version"
$version = $versionXml.Node.InnerText
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "The project does not define a Version."
}

$packageName = "OfficeConverter-$version-$Runtime"
$resolvedPublishRoot = [IO.Path]::GetFullPath($publishRoot)
$publishDirectory = [IO.Path]::GetFullPath((Join-Path $resolvedPublishRoot $packageName))
if (!$publishDirectory.StartsWith(
        $resolvedPublishRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase)) {
    throw "The publish directory resolved outside the expected artifacts directory."
}

$zipPath = Join-Path $artifactsRoot "$packageName.zip"
$checksumPath = "$zipPath.sha256"

if (Test-Path -LiteralPath $publishDirectory) {
    Remove-Item -LiteralPath $publishDirectory -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDirectory -Force | Out-Null

& $dotnet publish $projectFile `
    --configuration $Configuration `
    --runtime $Runtime `
    --self-contained true `
    --output $publishDirectory `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

foreach ($unwantedName in @("appsettings.Development.json", "NuGet.Config", "web.config")) {
    $unwantedPath = Join-Path $publishDirectory $unwantedName
    if (Test-Path -LiteralPath $unwantedPath) {
        Remove-Item -LiteralPath $unwantedPath -Force
    }
}

if (Get-ChildItem -LiteralPath $publishDirectory -Filter "*.pdb" -File) {
    throw "Debug symbols were found in the release output."
}

$resolvedLibreOfficeRoot = [IO.Path]::GetFullPath($LibreOfficeRoot)
$sofficePath = Join-Path $resolvedLibreOfficeRoot "program\soffice.exe"
if (!(Test-Path -LiteralPath $sofficePath -PathType Leaf)) {
    throw "The custom LibreOffice runtime was not found at '$resolvedLibreOfficeRoot'. Build it first or pass -LibreOfficeRoot."
}
$bundledLibreOffice = Join-Path $publishDirectory "libreoffice"
Copy-Item -LiteralPath $resolvedLibreOfficeRoot -Destination $bundledLibreOffice -Recurse

$autogenInput = Join-Path (Split-Path $resolvedLibreOfficeRoot -Parent) "autogen.input"
if (Test-Path -LiteralPath $autogenInput -PathType Leaf) {
    Copy-Item -LiteralPath $autogenInput -Destination (Join-Path $publishDirectory "libreoffice-autogen.input")
}

if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
Compress-Archive -LiteralPath $publishDirectory -DestinationPath $zipPath -CompressionLevel Optimal

$hash = Get-FileHash -LiteralPath $zipPath -Algorithm SHA256
"$($hash.Hash.ToLowerInvariant())  $([IO.Path]::GetFileName($zipPath))" |
    Set-Content -LiteralPath $checksumPath -Encoding ascii

Write-Host "Created $zipPath"
Write-Host "Created $checksumPath"
