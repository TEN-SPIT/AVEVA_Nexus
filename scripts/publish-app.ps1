# Publishes the Nexus program (NexusApp.exe) with the E3D add-in inside it, ready to copy or run:
#   <Out>\NexusApp.exe ...
#   <Out>\addin\<version>\AVEVA_Nexux_Addin.dll, Newtonsoft.Json.dll
# The program registers that add-in for a project (Proyectos y contraseñas, or when it opens one) by copying it to
# %LOCALAPPDATA%\Nexus\addin\<version>\ and naming it in DesignNexusAddins.xml / ParagonNexusAddins.xml.
#
#   .\scripts\publish-app.ps1 -Out out\app-6
#   .\scripts\publish-app.ps1 -Out out\app-6 -AddinFrom <folder with AVEVA_Nexux_Addin.dll>   (skips the add-in build)
param(
    [Parameter(Mandatory = $true)][string]$Out,
    [string]$AddinFrom,
    [string]$E3dDir = 'C:\Program Files (x86)\AVEVA\Everything3D3.1'
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (-not [IO.Path]::IsPathRooted($Out)) { $Out = Join-Path $repo $Out }

& dotnet publish (Join-Path $repo 'manager\Nexus.App') -c Release -r win-x64 --self-contained -o $Out -nologo -v:q -p:DebugType=none -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

if (-not $AddinFrom) {
    $AddinFrom = Join-Path ([IO.Path]::GetTempPath()) ('nexus-addin-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    & (Join-Path $PSScriptRoot 'build.ps1') -E3dDir $E3dDir -Out $AddinFrom | Out-Host
}
$dll = Join-Path $AddinFrom 'AVEVA_Nexux_Addin.dll'
if (-not (Test-Path $dll)) { throw "Add-in not found: $dll" }
$version = (Get-Item $dll).VersionInfo.ProductVersion
if (-not $version) { throw "The add-in has no product version: $dll" }
$name = $version -replace '[^A-Za-z0-9._+-]', '_'
$target = Join-Path $Out "addin\$name"
New-Item -ItemType Directory -Force $target | Out-Null
Copy-Item (Join-Path $AddinFrom '*.dll') $target -Force
"Published $Out with the add-in $name"
