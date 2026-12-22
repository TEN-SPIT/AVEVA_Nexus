<#
  package.ps1 - builds the installation package Nexus-<version>-win-x64.zip:

    app\            the Nexus window (NexusApp.exe, self-contained .NET), with the add-in inside it
    manager\        nexus.exe, the Manager and MCP server for Claude Code (self-contained)
    addin\<ver>\    the E3D add-in (AVEVA_Nexux_Addin.dll + Newtonsoft.Json.dll) for the project administrator,
                    with example DesignNexusAddins.xml / ParagonNexusAddins.xml next to it
    runtime\        launch scripts and config examples for the runtime folder
    claude-plugin\  the Claude Code plugin (marketplace aveva-nexus, plugin nexus) with its skills
    install.ps1, uninstall.ps1, LEEME.md, VERSION.txt

  Usage (on a PC with E3D, which the add-in build needs):
    .\scripts\package.ps1
    .\scripts\package.ps1 -AddinFrom <folder with AVEVA_Nexux_Addin.dll>        skip the add-in build
    .\scripts\package.ps1 -Projects <projects.json>    ship your organisation's project list (no passwords: they
                                                       never go in projects.json) as the starting list
  Output: out\package\Nexus-<version>-win-x64\ and out\Nexus-<version>-win-x64.zip
#>
param(
    [string]$AddinFrom,
    [string]$Projects,
    [string]$Out = 'out',
    [string]$E3dDir = 'C:\Program Files (x86)\AVEVA\Everything3D3.1'
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (-not [IO.Path]::IsPathRooted($Out)) { $Out = Join-Path $repo $Out }

if (-not $AddinFrom) {
    $AddinFrom = Join-Path ([IO.Path]::GetTempPath()) ('nexus-addin-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    & (Join-Path $PSScriptRoot 'build.ps1') -E3dDir $E3dDir -Out $AddinFrom | Out-Host
}
$dll = Join-Path $AddinFrom 'AVEVA_Nexux_Addin.dll'
if (-not (Test-Path $dll)) { throw "Add-in not found: $dll" }
$version = (Get-Item $dll).VersionInfo.ProductVersion
if (-not $version) { throw "The add-in has no product version: $dll" }
$folderVersion = $version -replace '[^A-Za-z0-9._+-]', '_'
$fileVersion = $version -replace '[^A-Za-z0-9.-]', '-'
$name = "Nexus-$fileVersion-win-x64"
$stage = Join-Path $Out "package\$name"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

# The window, with the add-in inside it (it registers it per project when asked).
& (Join-Path $PSScriptRoot 'publish-app.ps1') -Out (Join-Path $stage 'app') -AddinFrom $AddinFrom | Out-Host
# The Manager for Claude Code, with the same add-in so it reports the same version.
& dotnet publish (Join-Path $repo 'manager\Nexus.Manager') -c Release -r win-x64 --self-contained -o (Join-Path $stage 'manager') -nologo -v:q -p:DebugType=none -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
Copy-Item (Join-Path $stage 'app\addin') (Join-Path $stage 'manager\addin') -Recurse

# The add-in as plain files for the administrator.
$addin = Join-Path $stage "addin\$folderVersion"
New-Item -ItemType Directory -Force $addin | Out-Null
Copy-Item (Join-Path $AddinFrom '*.dll') $addin
foreach ($module in 'Design', 'Paragon') {
    @"
<?xml version="1.0" encoding="utf-8"?>
<!-- Copia este fichero a una carpeta de CAF_ADDINS_PATH y cambia la ruta por la carpeta donde dejes
     AVEVA_Nexux_Addin.dll y Newtonsoft.Json.dll (sin la extensión .dll). -->
<ArrayOfString xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <string>CARPETA_DEL_ADDIN\AVEVA_Nexux_Addin</string>
</ArrayOfString>
"@ | Set-Content -Path (Join-Path $stage "addin\${module}NexusAddins.xml") -Encoding utf8
}

# Runtime folder template.
$runtime = Join-Path $stage 'runtime'
New-Item -ItemType Directory -Force (Join-Path $runtime 'config') | Out-Null
Get-ChildItem (Join-Path $repo 'launcher') -File | Copy-Item -Destination $runtime
Copy-Item (Join-Path $repo 'launcher\config\*.example.json') (Join-Path $runtime 'config')
if ($Projects) {
    $list = Get-Content $Projects -Raw | ConvertFrom-Json
    foreach ($p in $list.PSObject.Properties) {
        if ($p.Value.PSObject.Properties.Name -contains 'password') { throw "$Projects has a password in '$($p.Name)': passwords never go in projects.json." }
    }
    Copy-Item $Projects (Join-Path $runtime 'config\projects.json')
}

# Claude Code plugin, installable from the folder (claude plugin marketplace add <folder>).
$plugin = Join-Path $stage 'claude-plugin'
New-Item -ItemType Directory -Force (Join-Path $plugin '.claude-plugin') | Out-Null
Copy-Item (Join-Path $repo '.claude-plugin\marketplace.json') (Join-Path $plugin '.claude-plugin')
Copy-Item (Join-Path $repo 'plugin') (Join-Path $plugin 'plugin') -Recurse

foreach ($f in 'install.ps1', 'uninstall.ps1', 'LEEME.md') { Copy-Item (Join-Path $repo "packaging\$f") $stage }
Set-Content -Path (Join-Path $stage 'VERSION.txt') -Value $folderVersion -Encoding ascii

$zip = Join-Path $Out "$name.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal
"Package: $zip ($([math]::Round((Get-Item $zip).Length / 1MB)) MB)"
