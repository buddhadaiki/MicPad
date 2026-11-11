# Compila tudo: o efeito de áudio (APO, C++), roda os testes e publica o app em .\dist
#
# Uso:  .\build.ps1                     -> compila + testa o APO e o app, publica o app em .\dist
#       .\build.ps1 -SkipTests          -> pula os testes
#       .\build.ps1 -Installer          -> depois, gera o instalador em .\release (Inno Setup)
#       .\build.ps1 -Version 1.2.3      -> outra versão (padrão: <Version> em app\MicPad.csproj)
#
# .\dist é a publicação de desenvolvimento: depende do .NET 8 instalado. O instalador leva o app
# self-contained (com o .NET embutido); veja installer\build.ps1.
param([switch]$SkipTests, [switch]$Installer, [string]$Version)
$ErrorActionPreference = 'Stop'

& "$PSScriptRoot\apo\build.ps1" -Test:(-not $SkipTests)

if (-not $SkipTests) {
    dotnet run --project "$PSScriptRoot\tests\MicPad.Tests" -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Testes do app falharam' }
}

# Pasta limpa: arquivos que saíram do projeto não podem ficar para trás.
$dist = Join-Path $PSScriptRoot 'dist'
if (Test-Path -LiteralPath $dist) {
    try { Remove-Item -LiteralPath $dist -Recurse -Force }
    catch { throw "Não consegui limpar $dist (o MicPad de lá está aberto?): $($_.Exception.Message)" }
}
$publishArgs = @("$PSScriptRoot\app\MicPad.csproj", '-c', 'Release', '-o', $dist, '--nologo', '-v:q')
if ($Version) { $publishArgs += "-p:Version=$Version" }
dotnet publish @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish falhou ($LASTEXITCODE)" }
if (-not (Test-Path -LiteralPath "$dist\apo\MicPadApo.dll")) { throw 'apo\MicPadApo.dll não foi copiado para dist' }

if ($Installer) {
    $installerArgs = @{}
    if ($Version) { $installerArgs.Version = $Version }
    & "$PSScriptRoot\installer\build.ps1" @installerArgs
}

Write-Host ""
Write-Host "Pronto: $dist\MicPad.exe (desenvolvimento, usa o .NET 8 instalado)"
if ($Installer) {
    Write-Host "Para instalar no PC (pede administrador): .\install-app.ps1"
} else {
    Write-Host "Para gerar o instalador: .\build.ps1 -Installer   (depois: .\install-app.ps1)"
}
