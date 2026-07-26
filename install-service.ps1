[CmdletBinding()]
param(
    [string]$ServiceName = "OfficeConverter",
    [string]$ServiceAccount = "NT AUTHORITY\NetworkService"
)

$ErrorActionPreference = "Stop"
$root = [IO.Path]::GetFullPath($PSScriptRoot)
$executable = Join-Path $root "OfficeConverter.exe"
if (!(Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "OfficeConverter.exe was not found beside this script."
}
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this script from an elevated PowerShell session."
}
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    throw "A service named '$ServiceName' already exists."
}

$data = Join-Path $root "data"
New-Item -ItemType Directory -Force -Path $data | Out-Null
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetAccessRuleProtection($true, $false)
foreach ($principal in @(
        @{ Identity = "BUILTIN\Administrators"; Rights = "FullControl" },
        @{ Identity = "NT AUTHORITY\SYSTEM"; Rights = "FullControl" },
        @{ Identity = $ServiceAccount; Rights = "Modify" }
    )) {
    $rule = [Security.AccessControl.FileSystemAccessRule]::new(
        $principal.Identity,
        [Security.AccessControl.FileSystemRights]$principal.Rights,
        [Security.AccessControl.InheritanceFlags]"ContainerInherit, ObjectInherit",
        [Security.AccessControl.PropagationFlags]::None,
        [Security.AccessControl.AccessControlType]::Allow)
    $acl.AddAccessRule($rule)
}
Set-Acl -LiteralPath $data -AclObject $acl

if ($ServiceAccount -eq "NT AUTHORITY\NetworkService") {
    New-Service -Name $ServiceName -BinaryPathName "`"$executable`"" `
        -DisplayName "Office Converter" -Description "Authenticated document conversion server." `
        -StartupType Automatic
    & sc.exe config $ServiceName obj= "NT AUTHORITY\NetworkService" password= ""
} else {
    $credential = Get-Credential -UserName $ServiceAccount `
        -Message "Enter the Windows service-account credentials."
    New-Service -Name $ServiceName -BinaryPathName "`"$executable`"" `
        -DisplayName "Office Converter" -Description "Authenticated document conversion server." `
        -StartupType Automatic -Credential $credential
}

& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/15000/none/0
Start-Service -Name $ServiceName
Write-Host "Installed and started '$ServiceName'. Open http://localhost/admin.html on this server."
