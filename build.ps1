# Compila tudo: o efeito de áudio (APO, C++), roda os testes e publica o app em .\dist
#
# Uso:  .\build.ps1              -> compila + testa o APO e o app, publica o app em .\dist
#       .\build.ps1 -SkipTests   -> pula os testes
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'

& "$PSScriptRoot\apo\build.ps1" -Test:(-not $SkipTests)

if (-not $SkipTests) {
    dotnet run --project "$PSScriptRoot\tests\MicPad.Tests" -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Testes do app falharam' }
}

$dist = Join-Path $PSScriptRoot 'dist'
dotnet publish "$PSScriptRoot\app\MicPad.csproj" -c Release -o $dist --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish falhou ($LASTEXITCODE)" }
if (-not (Test-Path "$dist\MicPadApo.dll")) { throw 'MicPadApo.dll não foi copiado para dist' }

Write-Host ""
Write-Host "Pronto: $dist\MicPad.exe"
Write-Host "Para instalar no PC (Menu Iniciar / pesquisa do Windows): .\install-app.ps1"
