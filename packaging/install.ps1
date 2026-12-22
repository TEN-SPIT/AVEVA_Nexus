<#
  install.ps1 - installs Nexus for this Windows user, from the unzipped package. No administrator rights needed.

    .\install.ps1                      install (or update) into %LOCALAPPDATA%\Programs\Nexus
    .\install.ps1 -WhatIf              show what it would do, change nothing

  What it does:
    1. copies app\ (the Nexus window), manager\ (nexus.exe), addin\, claude-plugin\ and the README to -Destination;
    2. the runtime folder (projects, launch scripts, the add-in for background sessions): keeps the one already set
       for this user (nexus runtime), or creates <Destination>\runtime; adds this add-in version to it;
    3. adds <Destination>\manager to the user PATH, so Claude Code finds `nexus`;
    4. installs the Claude Code plugin from <Destination>\claude-plugin if `claude` is on PATH;
    5. creates a Start-menu shortcut "Nexus".
  It never edits E3D, the project's files, setuser.bat or CAF_ADDINS_PATH: loading the add-in in E3D is up to
  whoever administers the project (see LEEME.md). Every step is recorded in <Destination>\install.json for
  uninstall.ps1.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$Destination = (Join-Path $env:LOCALAPPDATA 'Programs\Nexus'),
    [string]$Runtime,                 # use this runtime folder instead of the configured one / <Destination>\runtime
    [string]$StartMenu = (Join-Path ([Environment]::GetFolderPath('Programs')) 'Nexus'),
    [switch]$NoPath,
    [switch]$NoPlugin,
    [switch]$NoShortcut
)
$ErrorActionPreference = 'Stop'
# Runs claude.exe; its messages on stderr are text, not errors (Windows PowerShell 5.1 would stop on them).
function Invoke-Claude {
    $ErrorActionPreference = 'Continue'
    $out = & claude @args 2>&1 | ForEach-Object { "$_" }
    $global:ClaudeExit = $LASTEXITCODE
    $out
}
$package = $PSScriptRoot
$version = (Get-Content (Join-Path $package 'VERSION.txt') -TotalCount 1).Trim()
foreach ($part in 'app\NexusApp.exe', 'manager\nexus.exe', 'claude-plugin\.claude-plugin\marketplace.json') {
    if (-not (Test-Path (Join-Path $package $part))) { throw "Paquete incompleto: falta $part. Descomprime el zip entero y ejecuta install.ps1 desde ahí." }
}
$Destination = [IO.Path]::GetFullPath($Destination)
if ($Destination.TrimEnd('\') -eq $package.TrimEnd('\')) { throw 'Ejecuta install.ps1 desde el paquete descomprimido, no desde la carpeta instalada.' }

# A running window or nexus.exe from the destination locks its files.
$busy = Get-Process NexusApp, nexus -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($Destination, [StringComparison]::OrdinalIgnoreCase) }
if ($busy) {
    throw ("Cierra antes la ventana de Nexus y Claude Code (usan esta instalación): " +
           (($busy | ForEach-Object { "$($_.ProcessName) PID $($_.Id)" }) -join ', '))
}

$record = [ordered]@{ version = $version; destination = $Destination; installedAt = (Get-Date).ToString('s');
                      pathAdded = $false; plugin = $false; marketplaceAdded = $false; shortcut = $null;
                      runtime = $null; runtimeCreated = $false; runtimeSet = $false }
if (Test-Path (Join-Path $Destination 'install.json')) {   # an update keeps what the first install did, so uninstall still reverses it
    $prev = Get-Content (Join-Path $Destination 'install.json') -Raw | ConvertFrom-Json
    foreach ($k in 'pathAdded', 'marketplaceAdded', 'runtimeCreated', 'runtimeSet') { if ($prev.$k) { $record[$k] = $true } }
}

$old = Join-Path $Destination 'install.json'
# Saved after every step, so uninstall.ps1 can undo a run that stopped half way.
function Save-Record {
    if ($WhatIfPreference) { return }
    New-Item -ItemType Directory -Force $Destination | Out-Null
    $record | ConvertTo-Json | Set-Content -Path $old -Encoding utf8
}

# 1. Files
foreach ($dir in 'app', 'manager', 'addin', 'claude-plugin') {
    $to = Join-Path $Destination $dir
    if ($PSCmdlet.ShouldProcess($to, "copiar $dir")) {
        New-Item -ItemType Directory -Force $to | Out-Null
        & robocopy (Join-Path $package $dir) $to /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "No se ha podido copiar $dir (robocopy $LASTEXITCODE)" }
    }
}
foreach ($file in 'LEEME.md', 'VERSION.txt', 'uninstall.ps1') {
    if ($PSCmdlet.ShouldProcess((Join-Path $Destination $file), 'copiar')) { Copy-Item (Join-Path $package $file) $Destination -Force }
}
$nexus = Join-Path $package 'manager\nexus.exe'   # same config file as the installed copy; works with -WhatIf

# 2. Runtime folder
$configured = (& $nexus runtime 2>$null | Select-Object -First 1)
if ($configured -notmatch '^[A-Za-z]:\\|^\\\\') { $configured = $null }   # "(not set)"
if (-not $Runtime) { $Runtime = if ($configured) { $configured.Trim() } else { Join-Path $Destination 'runtime' } }
$record.runtime = $Runtime
Save-Record
if (-not (Test-Path (Join-Path $Runtime 'Start-Nexus.ps1'))) {
    if ($PSCmdlet.ShouldProcess($Runtime, 'crear la carpeta de ejecución')) {
        New-Item -ItemType Directory -Force (Join-Path $Runtime 'config'), (Join-Path $Runtime 'versions'), (Join-Path $Runtime 'run') | Out-Null
        $record.runtimeCreated = $true
        Save-Record
    }
}
if ($PSCmdlet.ShouldProcess($Runtime, 'poner los scripts de arranque y los ejemplos')) {
    Get-ChildItem (Join-Path $package 'runtime') -File | ForEach-Object {
        $to = Join-Path $Runtime $_.Name
        if (-not (Test-Path $to)) { Copy-Item $_.FullName $to }
        elseif ((Get-FileHash $to).Hash -ne (Get-FileHash $_.FullName).Hash) { Copy-Item $to "$to.bak" -Force; Copy-Item $_.FullName $to -Force }
    }
    Get-ChildItem (Join-Path $package 'runtime\config') -File | ForEach-Object {
        $to = Join-Path $Runtime "config\$($_.Name)"
        # projects.json is the person's own list: only written when there is none yet.
        if ($_.Name -like '*.example.json' -or -not (Test-Path $to)) { Copy-Item $_.FullName $to -Force }
    }
    # An empty list, so the window and Claude start without an error; projects are added from the window.
    $projects = Join-Path $Runtime 'config\projects.json'
    if (-not (Test-Path $projects)) { Set-Content -Path $projects -Value '{}' -Encoding ascii }
}
$addinVersion = (Get-ChildItem (Join-Path $package 'addin') -Directory | Select-Object -First 1).Name
$versionDir = Join-Path $Runtime "versions\$addinVersion"
if ($PSCmdlet.ShouldProcess($versionDir, 'add-in para las sesiones en segundo plano')) {
    New-Item -ItemType Directory -Force $versionDir | Out-Null
    Copy-Item (Join-Path $package "addin\$addinVersion\*.dll") $versionDir -Force
    $current = Join-Path $Runtime 'current.txt'
    if ((Test-Path $current) -and (Get-Content $current -TotalCount 1) -ne $addinVersion) { Copy-Item $current "$current.prev" -Force }
    Set-Content -Path $current -Value $addinVersion -Encoding ascii
}
if (-not $configured -or $configured.Trim() -ne $Runtime) {
    if ($PSCmdlet.ShouldProcess($Runtime, 'nexus runtime')) { & $nexus runtime $Runtime | Out-Null; $record.runtimeSet = $true; Save-Record }
}

# 3. User PATH
$bin = Join-Path $Destination 'manager'
if (-not $NoPath) {
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    if (($userPath -split ';') -notcontains $bin) {
        if ($PSCmdlet.ShouldProcess('PATH de usuario', "añadir $bin")) {
            [Environment]::SetEnvironmentVariable('Path', (($userPath.TrimEnd(';'), $bin) -join ';').TrimStart(';'), 'User')
            $record.pathAdded = $true
            Save-Record
        }
    }
}

# 4. Claude Code plugin
$market = Join-Path $Destination 'claude-plugin'
$claude = Get-Command claude -ErrorAction SilentlyContinue
if ($NoPlugin) { }
elseif (-not $claude) {
    Write-Host "Claude Code no está en el PATH. Cuando lo instales, ejecuta:"
    Write-Host "  claude plugin marketplace add `"$market`""
    Write-Host "  claude plugin install nexus@aveva-nexus"
}
elseif ($PSCmdlet.ShouldProcess('Claude Code', 'instalar el plugin nexus')) {
    $list = (Invoke-Claude plugin marketplace list) -join "`n"
    if ($list -match 'aveva-nexus') { Invoke-Claude plugin marketplace remove aveva-nexus | Out-Null }
    Invoke-Claude plugin marketplace add $market | Out-Host
    if ($ClaudeExit -eq 0) { $record.marketplaceAdded = $true }
    Save-Record
    Invoke-Claude plugin install nexus@aveva-nexus | Out-Host
    if ($ClaudeExit -eq 0) { $record.plugin = $true }
    Save-Record
    # An MCP server called "nexus" added by hand before the plugin would run a second Manager.
    $mcp = (Invoke-Claude mcp get nexus) -join "`n"
    if ($mcp -match 'Command:') {
        Write-Warning "Tienes además un MCP 'nexus' añadido a mano. Quítalo para no tener dos: claude mcp remove nexus -s user"
    }
}

# 5. Start menu
if (-not $NoShortcut -and $PSCmdlet.ShouldProcess($StartMenu, 'acceso directo Nexus')) {
    New-Item -ItemType Directory -Force $StartMenu | Out-Null
    $lnk = Join-Path $StartMenu 'Nexus.lnk'
    $shell = New-Object -ComObject WScript.Shell
    $s = $shell.CreateShortcut($lnk)
    $s.TargetPath = Join-Path $Destination 'app\NexusApp.exe'
    $s.WorkingDirectory = Join-Path $Destination 'app'
    $s.Description = 'Nexus: sesiones de E3D para Claude'
    $s.Save()
    $record.shortcut = $lnk
    Save-Record
}

Save-Record
Write-Host ""
Write-Host "Nexus $version instalado en $Destination"
Write-Host "Carpeta de ejecución (proyectos): $Runtime"
Write-Host "Abre Nexus desde el menú Inicio. Reinicia Claude Code para que lea el PATH y el plugin."
