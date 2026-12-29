# Gera o instalador do MicPad: release\MicPad-Setup-<versão>.exe (Inno Setup).
#
# Uso:  .\installer\build.ps1                 -> versão de <Version> em app\MicPad.csproj
#       .\installer\build.ps1 -Version 1.2.3  -> outra versão (vai no app e no Setup)
#
# Publica o app self-contained (win-x64, com o .NET embutido) numa pasta limpa,
# build\setup\app, e compila installer\MicPad.iss. Precisa do Inno Setup 6
# (winget install JRSoftware.InnoSetup) e de build\apo\MicPadApo.dll (se faltar, chama
# apo\build.ps1). Também grava release\SHA256SUMS.txt.
param([string]$Version)
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $root 'app\MicPad.csproj'

if (-not $Version) {
    [xml]$proj = Get-Content -LiteralPath $csproj -Raw -Encoding UTF8
    $Version = @($proj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
    if (-not $Version) { throw "Não achei <Version> em $csproj. Passe -Version." }
}
$Version = $Version.Trim()
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') {
    throw "Versão inválida: '$Version'. Use números, como 1.2.3 (o Windows exige isso na versão do Setup)."
}

# Efeito (C++). Normalmente o build.ps1 da raiz já compilou.
$apoDll = Join-Path $root 'build\apo\MicPadApo.dll'
if (-not (Test-Path -LiteralPath $apoDll)) {
    Write-Host 'build\apo\MicPadApo.dll não existe; compilando o efeito...'
    & (Join-Path $root 'apo\build.ps1')
    if (-not (Test-Path -LiteralPath $apoDll)) { throw "apo\build.ps1 não gerou $apoDll" }
}

# Inno Setup
$iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -First 1).Source
if (-not $iscc) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
        $(if (${env:ProgramFiles(x86)}) { Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe' })
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    )
    $iscc = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
}
if (-not $iscc) { throw 'Inno Setup 6 não encontrado. Instale com: winget install JRSoftware.InnoSetup' }

# App publicado self-contained, numa pasta limpa.
$appDir = Join-Path $root 'build\setup\app'
if (Test-Path -LiteralPath $appDir) { Remove-Item -LiteralPath $appDir -Recurse -Force }
Write-Host "Publicando o MicPad $Version (self-contained, win-x64)..."
dotnet publish $csproj -c Release -r win-x64 --self-contained true "-p:Version=$Version" -o $appDir --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish falhou ($LASTEXITCODE)" }

foreach ($f in 'MicPad.exe', 'apo\MicPadApo.dll', 'THIRD-PARTY-NOTICES.txt') {
    if (-not (Test-Path -LiteralPath (Join-Path $appDir $f))) { throw "Falta $f em $appDir" }
}
if (Test-Path -LiteralPath (Join-Path $appDir 'MicPadApo.dll')) {
    throw "Há MicPadApo.dll na raiz de $appDir. Ela tem que ir em apo\ (a da raiz da pasta instalada pertence ao MicPad.exe)."
}

# Setup
$release = Join-Path $root 'release'
New-Item -ItemType Directory -Force $release | Out-Null
$setup = Join-Path $release "MicPad-Setup-$Version.exe"
Write-Host "Compilando o instalador com $iscc..."
$watch = [Diagnostics.Stopwatch]::StartNew()
# No Windows PowerShell 5.1, stderr de programa externo com 'Stop' vira exceção; aqui o que vale
# é o código de saída.
$ErrorActionPreference = 'Continue'
# Sem /Q: no modo quieto o ISCC esconde os avisos. A saída inteira só aparece se falhar.
$output = & $iscc "/DAppVersion=$Version" "/DAppDir=$appDir" "/O$release" (Join-Path $PSScriptRoot 'MicPad.iss') 2>&1
$code = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
$watch.Stop()
$output | Where-Object { "$_" -match '(?i)\bwarning\b|\berror\b' } | ForEach-Object { Write-Warning "$_" }
if ($code -ne 0) {
    $output | ForEach-Object { Write-Host "$_" }
    throw "ISCC falhou ($code)"
}
if (-not (Test-Path -LiteralPath $setup)) { throw "ISCC não gerou $setup" }

# SHA256SUMS.txt de todos os Setups da pasta release (formato do sha256sum).
$sums = Get-ChildItem -LiteralPath $release -Filter 'MicPad-Setup-*.exe' | Sort-Object Name | ForEach-Object {
    "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"
}
[IO.File]::WriteAllLines((Join-Path $release 'SHA256SUMS.txt'), [string[]]$sums, (New-Object Text.UTF8Encoding($false)))

$sizeMb = (Get-Item -LiteralPath $setup).Length / 1MB
Write-Host ''
Write-Host ("Pronto: {0} ({1:N1} MB, compilado em {2:N0} s)" -f $setup, $sizeMb, $watch.Elapsed.TotalSeconds)
Write-Host "SHA-256: $(Join-Path $release 'SHA256SUMS.txt')"
