<#
  uninstall.ps1 - removes what install.ps1 did, using <install folder>\install.json.

    & "$env:LOCALAPPDATA\Programs\Nexus\uninstall.ps1"            keep the runtime folder (your projects list)
    & "$env:LOCALAPPDATA\Programs\Nexus\uninstall.ps1" -RemoveRuntime
    -WhatIf shows what it would do.

  Never touched: passwords in the Windows Credential Manager (NexusMCP/...), add-in registrations made from the
  window ("Quitar add-in" undoes those), and anything the project administrator set up in E3D.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$Destination = $PSScriptRoot,
    [switch]$RemoveRuntime
)
$ErrorActionPreference = 'Stop'
$file = Join-Path $Destination 'install.json'
if (-not (Test-Path $file)) { throw "No hay install.json en $Destination: no parece una instalación de Nexus." }
$r = Get-Content $file -Raw | ConvertFrom-Json
$busy = Get-Process NexusApp, nexus -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($Destination, [StringComparison]::OrdinalIgnoreCase) }
if ($busy) { throw ("Cierra antes la ventana de Nexus y Claude Code: " + (($busy | ForEach-Object { "$($_.ProcessName) PID $($_.Id)" }) -join ', ')) }

$claude = Get-Command claude -ErrorAction SilentlyContinue
if ($claude -and ($r.plugin -or $r.marketplaceAdded) -and $PSCmdlet.ShouldProcess('Claude Code', 'quitar el plugin nexus')) {
    & claude plugin uninstall nexus@aveva-nexus 2>&1 | Out-Host
    if ($r.marketplaceAdded) { & claude plugin marketplace remove aveva-nexus 2>&1 | Out-Host }
}
if ($r.pathAdded) {
    $bin = Join-Path $Destination 'manager'
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    if ($PSCmdlet.ShouldProcess('PATH de usuario', "quitar $bin")) {
        [Environment]::SetEnvironmentVariable('Path', (($userPath -split ';') | Where-Object { $_ -and $_ -ne $bin }) -join ';', 'User')
    }
}
if ($r.shortcut -and (Test-Path $r.shortcut) -and $PSCmdlet.ShouldProcess($r.shortcut, 'borrar')) {
    Remove-Item $r.shortcut -Force
    $dir = Split-Path $r.shortcut
    if (-not (Get-ChildItem $dir -Force)) { Remove-Item $dir -Force }
}
if ($r.runtimeSet -and $PSCmdlet.ShouldProcess('config de Nexus', 'olvidar la carpeta de ejecución')) {
    $config = Join-Path $env:LOCALAPPDATA 'Nexus\config.json'
    if ($env:NEXUS_CONFIG) { $config = $env:NEXUS_CONFIG }
    if (Test-Path $config) {
        $c = Get-Content $config -Raw | ConvertFrom-Json
        if ($c.runtime -eq $r.runtime) { $c.PSObject.Properties.Remove('runtime'); $c | ConvertTo-Json | Set-Content $config -Encoding utf8 }
    }
}
Set-Location $env:TEMP
foreach ($dir in 'app', 'manager', 'addin', 'claude-plugin') {
    $p = Join-Path $Destination $dir
    if ((Test-Path $p) -and $PSCmdlet.ShouldProcess($p, 'borrar')) { Remove-Item $p -Recurse -Force }
}
$inside = $r.runtime -and ([IO.Path]::GetFullPath($r.runtime)).StartsWith($Destination, [StringComparison]::OrdinalIgnoreCase)
if ($RemoveRuntime -and $r.runtimeCreated -and $r.runtime -and (Test-Path $r.runtime) -and $PSCmdlet.ShouldProcess($r.runtime, 'borrar la carpeta de ejecución')) {
    Remove-Item $r.runtime -Recurse -Force
    $inside = $false
}
foreach ($f in 'LEEME.md', 'VERSION.txt', 'install.json', 'uninstall.ps1') {
    $p = Join-Path $Destination $f
    if ((Test-Path $p) -and $PSCmdlet.ShouldProcess($p, 'borrar')) { Remove-Item $p -Force }
}
if (-not $inside -and (Test-Path $Destination) -and -not (Get-ChildItem $Destination -Force) -and $PSCmdlet.ShouldProcess($Destination, 'borrar')) {
    Remove-Item $Destination -Force
}
$note = if ($inside) { " La carpeta de ejecución sigue en $($r.runtime) (tus proyectos); bórrala con -RemoveRuntime." } else { "" }
Write-Host ("Nexus desinstalado." + $note)
