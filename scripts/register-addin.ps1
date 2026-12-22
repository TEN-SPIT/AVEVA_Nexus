# Makes E3D load the Nexus add-in in every Design and Paragon session it starts, without touching the E3D installation.
#
# E3D loads the add-ins listed in every <Module>*Addins.xml of the folders in CAF_ADDINS_PATH (separated by ";") and of
# its own folder. This writes DesignNexusAddins.xml and ParagonNexusAddins.xml, which name the DLL of the runtime's
# current version, into one of those folders. Run it again after each deploy-local.ps1; E3D reads them when it starts.
#
#   .\scripts\register-addin.ps1 -Runtime <runtime dir> -AddinsDir <folder in CAF_ADDINS_PATH>
#   .\scripts\register-addin.ps1 -AddinsDir <folder> -Unregister
param(
    [Alias('Target')][string]$Runtime,
    [Parameter(Mandatory = $true)][string]$AddinsDir,
    [switch]$Unregister
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $AddinsDir -PathType Container)) { throw "Folder not found: $AddinsDir" }
$files = 'DesignNexusAddins.xml', 'ParagonNexusAddins.xml' | ForEach-Object { Join-Path $AddinsDir $_ }

if ($Unregister) {
    foreach ($file in $files) { if (Test-Path $file) { Remove-Item $file; "Removed $file" } }
    return
}

if (-not $Runtime) { throw 'Pass -Runtime <runtime dir>' }
$Runtime = (Resolve-Path $Runtime).Path
$version = (Get-Content (Join-Path $Runtime 'current.txt') -TotalCount 1).Trim()
$addin = Join-Path $Runtime "versions\$version\AVEVA_Nexux_Addin"
if (-not (Test-Path "$addin.dll")) { throw "DLL not found: $addin.dll" }
# Without the extension, as E3D's own lists do.
$xml = @"
<?xml version="1.0" encoding="utf-8"?>
<ArrayOfString xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <string>$([Security.SecurityElement]::Escape($addin))</string>
</ArrayOfString>
"@
foreach ($file in $files) {
    [IO.File]::WriteAllText($file, $xml, (New-Object Text.UTF8Encoding $false))
    "Wrote $file -> $version"
}
