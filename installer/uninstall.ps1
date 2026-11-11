# Desinstala o MicPad (é o que roda em Configurações > Aplicativos > MicPad > Desinstalar).
#   1. Tira o efeito do microfone, se estiver instalado (o Windows pede administrador).
#   2. Apaga o app, os atalhos e o registro em "Aplicativos instalados".
# Seus sons e pastas em %APPDATA%\MicPad ficam guardados.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework
function Show-Message([string]$text, [string]$icon = 'Information') {
    [System.Windows.MessageBox]::Show($text, 'MicPad', 'OK', $icon) | Out-Null
}

$dir = $PSScriptRoot
$exe = Join-Path $dir 'MicPad.exe'
Set-Location $env:TEMP

foreach ($p in @(Get-Process MicPad -ErrorAction SilentlyContinue)) {
    $p.CloseMainWindow() | Out-Null
    if (-not $p.WaitForExit(5000)) { $p.Kill(); $p.WaitForExit(5000) | Out-Null }
}

$effectInstalled = (Test-Path (Join-Path $env:ProgramFiles 'MicPad\MicPadApo.dll')) -or
                   (Test-Path 'HKLM:\SOFTWARE\MicPad\Backup')
if ($effectInstalled -and (Test-Path $exe)) {
    try {
        $p = Start-Process -FilePath $exe -ArgumentList '--uninstall' -Verb RunAs -PassThru
    } catch {
        Show-Message 'Desinstalação cancelada. O efeito continua no microfone e o MicPad continua instalado.' 'Warning'
        exit 1
    }
    $null = $p.Handle   # guarda o handle para conseguir ler o código de saída
    $p.WaitForExit()
    if ($p.ExitCode -ne 0) {
        Show-Message "Não consegui tirar o efeito do microfone (código $($p.ExitCode)). O MicPad continua instalado.`n`nLog: C:\ProgramData\MicPad\install.log" 'Error'
        exit 1
    }
}

Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'MicPad.lnk') -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('Desktop')) 'MicPad.lnk') -ErrorAction SilentlyContinue
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MicPad' -Recurse -ErrorAction SilentlyContinue
Remove-Item $dir -Recurse -Force

Show-Message "MicPad desinstalado.`n`nSeus sons e pastas continuam em $env:APPDATA\MicPad. Apague essa pasta se não quiser mais."
