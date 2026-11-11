# Instala o MicPad no seu usuário do Windows:
#   - copia o app para %LOCALAPPDATA%\Programs\MicPad
#   - cria o atalho no Menu Iniciar (é o que faz ele aparecer na pesquisa do Windows)
#   - registra em Configurações > Aplicativos > Aplicativos instalados, com "Desinstalar"
#
# Uso:  .\install-app.ps1             -> instala (ou atualiza) e abre o MicPad
#       .\install-app.ps1 -Desktop    -> também cria atalho na Área de Trabalho
#       .\install-app.ps1 -NoLaunch   -> não abre o MicPad no final
#
# Não precisa de administrador. O efeito no microfone continua sendo instalado pelo próprio
# MicPad (botão "Instalar no microfone"); seus sons e pastas ficam em %APPDATA%\MicPad.
param(
    [switch]$Desktop,
    [switch]$NoLaunch,
    [string]$Source = (Join-Path $PSScriptRoot 'dist')
)
$ErrorActionPreference = 'Stop'

$dest = Join-Path $env:LOCALAPPDATA 'Programs\MicPad'
$exe = Join-Path $dest 'MicPad.exe'
$startLnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'MicPad.lnk'
$deskLnk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'MicPad.lnk'
$uninstKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MicPad'

foreach ($f in 'MicPad.exe', 'MicPad.dll', 'MicPadApo.dll') {
    if (-not (Test-Path (Join-Path $Source $f))) { throw "Falta $f em $Source. Rode .\build.ps1 antes." }
}

# Fecha qualquer MicPad aberto: os arquivos ficariam presos, e só pode haver um aberto.
foreach ($p in @(Get-Process MicPad -ErrorAction SilentlyContinue)) {
    $p.CloseMainWindow() | Out-Null
    if (-not $p.WaitForExit(5000)) { $p.Kill(); $p.WaitForExit(5000) | Out-Null }
}

New-Item -ItemType Directory -Force $dest | Out-Null
Get-ChildItem $dest -Force | Remove-Item -Recurse -Force
Copy-Item (Join-Path $Source '*') $dest -Recurse -Force
Copy-Item (Join-Path $PSScriptRoot 'installer\uninstall.ps1') $dest -Force

function New-MicPadShortcut([string]$path) {
    $shell = New-Object -ComObject WScript.Shell
    $lnk = $shell.CreateShortcut($path)
    $lnk.TargetPath = $exe
    $lnk.WorkingDirectory = $dest
    $lnk.IconLocation = "$exe,0"
    $lnk.Description = 'Soundboard que toca sons direto no microfone'
    $lnk.Save()
}
New-MicPadShortcut $startLnk
if ($Desktop) { New-MicPadShortcut $deskLnk }

$version = ((Get-Item $exe).VersionInfo.ProductVersion -split '\+')[0]
$sizeKb = [int]((Get-ChildItem $dest -Recurse -File | Measure-Object Length -Sum).Sum / 1KB)
$powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
New-Item $uninstKey -Force | Out-Null
Set-ItemProperty $uninstKey -Name DisplayName -Value 'MicPad'
Set-ItemProperty $uninstKey -Name DisplayIcon -Value "$exe,0"
Set-ItemProperty $uninstKey -Name DisplayVersion -Value $version
Set-ItemProperty $uninstKey -Name InstallLocation -Value $dest
Set-ItemProperty $uninstKey -Name InstallDate -Value (Get-Date -Format 'yyyyMMdd')
Set-ItemProperty $uninstKey -Name UninstallString `
    -Value "`"$powershell`" -NoProfile -ExecutionPolicy Bypass -File `"$dest\uninstall.ps1`""
Set-ItemProperty $uninstKey -Name EstimatedSize -Value $sizeKb -Type DWord
Set-ItemProperty $uninstKey -Name NoModify -Value 1 -Type DWord
Set-ItemProperty $uninstKey -Name NoRepair -Value 1 -Type DWord

Write-Host "MicPad $version instalado em $dest"
Write-Host "Atalho no Menu Iniciar: $startLnk"
if ($Desktop) { Write-Host "Atalho na Área de Trabalho: $deskLnk" }
Write-Host 'Para desinstalar: Configurações > Aplicativos > Aplicativos instalados > MicPad > Desinstalar'

if (-not $NoLaunch) {
    Remove-Item Env:MICPAD_DATA_DIR, Env:MICPAD_SHM_NAME -ErrorAction SilentlyContinue
    Start-Process -FilePath $exe -WorkingDirectory $dest
}
