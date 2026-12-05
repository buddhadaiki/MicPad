# Atalho de desenvolvimento: instala (ou atualiza) o MicPad no PC com o instalador gerado pelo
# .\build.ps1 -Installer (o release\MicPad-Setup-*.exe mais novo), em modo /SILENT.
#
# Uso:  .\install-app.ps1             -> instala e abre o MicPad
#       .\install-app.ps1 -Desktop    -> também cria atalho na Área de Trabalho
#       .\install-app.ps1 -NoLaunch   -> não abre o MicPad no final
#
# O instalador pede administrador (o Windows mostra o pedido; quem aprova é você). Ele instala
# em C:\Program Files\MicPad, cria o atalho no Menu Iniciar, atualiza o efeito no microfone se
# ele já estiver instalado e for diferente, e remove a instalação antiga por usuário
# (%LOCALAPPDATA%\Programs\MicPad). Seus sons e pastas em %APPDATA%\MicPad não mudam.
param(
    [switch]$Desktop,
    [switch]$NoLaunch
)
$ErrorActionPreference = 'Stop'

$release = Join-Path $PSScriptRoot 'release'
$setup = Get-ChildItem -LiteralPath $release -Filter 'MicPad-Setup-*.exe' -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -notlike 'MicPad-Setup-Teste-*' } |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $setup) { throw "Não achei $release\MicPad-Setup-*.exe. Gere com: .\build.ps1 -Installer" }

$setupArgs = @('/SILENT', '/NORESTART')
if ($Desktop) { $setupArgs += '/MERGETASKS="desktopicon"' }

Write-Host "Instalando com $($setup.Name). O Windows vai pedir permissão de administrador."
try {
    $p = Start-Process -FilePath $setup.FullName -ArgumentList $setupArgs -PassThru
} catch {
    throw "Não consegui iniciar o instalador (o pedido de administrador foi recusado?): $($_.Exception.Message)"
}
$null = $p.Handle   # guarda o handle para conseguir ler o código de saída
$p.WaitForExit()
$code = $p.ExitCode
if ($code -ne 0) {
    Write-Host "O instalador terminou com o código $code (0 = certo). Log do instalador: %TEMP%\Setup Log *.txt"
    exit $code
}
Write-Host 'O instalador terminou com o código 0 (certo).'

$dir = $null
foreach ($view in 'Registry64', 'Registry32') {
    try {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', $view)
        $key = $base.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{6F3A1C52-9B7E-4D0A-8E21-5C4B7A9D3F10}_is1')
        if ($key) { $dir = $key.GetValue('InstallLocation'); $key.Close() }
        $base.Close()
    } catch { }
    if ($dir) { break }
}
if (-not $dir) { $dir = Join-Path $env:ProgramFiles 'MicPad' }
$exe = Join-Path $dir 'MicPad.exe'
Write-Host "MicPad instalado em $dir"
if ($Desktop) { Write-Host 'Atalho na Área de Trabalho criado.' }
Write-Host 'Para desinstalar: Configurações > Aplicativos > Aplicativos instalados > MicPad > Desinstalar'

# O código 0 do Setup não cobre a troca do efeito: se o "--update" falhar, a instalação segue
# (de propósito) e só uma caixa de erro avisa. Aqui a conferência é pelo resultado: a DLL
# registrada no COM (InprocServer32, a mesma fonte do app) tem de ser igual à do pacote.
$effectOutdated = $false
$registered = $null
try {
    $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64')
    # CLSID do MicPad (ApoInstaller.Clsid).
    $key = $base.OpenSubKey('SOFTWARE\Classes\CLSID\{BB6DD259-C6E6-406E-8D61-222D6CE86900}\InprocServer32')
    if ($key) { $registered = $key.GetValue(''); $key.Close() }
    $base.Close()
} catch { }
$bundled = Join-Path $dir 'apo\MicPadApo.dll'
if ($registered -and (Test-Path -LiteralPath $registered) -and (Test-Path -LiteralPath $bundled)) {
    if ((Get-FileHash -LiteralPath $registered).Hash -ne (Get-FileHash -LiteralPath $bundled).Hash) {
        $effectOutdated = $true
        Write-Host ''
        Write-Host 'ATENÇÃO: o app foi instalado, mas o efeito no microfone continua com a versão anterior.' -ForegroundColor Yellow
        Write-Host '  Abra o MicPad e clique em "Atualizar efeito". Log: C:\ProgramData\MicPad\install.log' -ForegroundColor Yellow
    } else {
        Write-Host 'Efeito no microfone: igual ao do pacote.'
    }
} elseif ($registered) {
    Write-Host "Não consegui conferir o efeito no microfone (registrado em $registered)."
}

if (-not $NoLaunch) {
    if (-not (Test-Path -LiteralPath $exe)) { throw "Não achei $exe" }
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    if ($admin) {
        # Num PowerShell elevado, abre pelo Explorer para o MicPad não rodar como administrador.
        Start-Process -FilePath (Join-Path $env:SystemRoot 'explorer.exe') -ArgumentList "`"$exe`""
    } else {
        Remove-Item Env:MICPAD_DATA_DIR, Env:MICPAD_SHM_NAME -ErrorAction SilentlyContinue
        Start-Process -FilePath $exe -WorkingDirectory $dir
    }
}
if ($effectOutdated) { exit 3 }
