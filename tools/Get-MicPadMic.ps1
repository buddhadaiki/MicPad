# O microfone escolhido no MicPad (MicDeviceId do library.json), para os scripts de tools\.
# Uso (dot-source):  . (Join-Path $PSScriptRoot 'Get-MicPadMic.ps1'); $Mic = Get-MicPadMic
#
# Cuidado com %APPDATA%: um processo aberto de dentro de um app empacotado (o Claude Desktop, por
# exemplo) pode ver em %APPDATA%\MicPad uma CÓPIA PRIVADA do pacote
# (%LOCALAPPDATA%\Packages\<pacote>\LocalCache\Roaming\MicPad), antiga, e não a biblioteca do
# usuário. Nesse caso o microfone vem da biblioteca real, lida pelo compartilhamento local
# (\\localhost\C$\...); se nem isso der, o script pede -Mic em vez de adivinhar (o
# test-real-mic.ps1 toca um bipe no microfone que receber).
function Get-MicPadMic {
    $seen = Join-Path $env:APPDATA 'MicPad\library.json'
    if (-not (Test-Path -LiteralPath $seen)) { return $null }
    $file = $seen
    $hash = (Get-FileHash -LiteralPath $seen).Hash
    $private = Get-ChildItem "$env:LOCALAPPDATA\Packages\*\LocalCache\Roaming\MicPad\library.json" -ErrorAction SilentlyContinue |
        Where-Object { (Get-FileHash -LiteralPath $_.FullName).Hash -eq $hash } | Select-Object -First 1
    if ($private) {
        $real = $null
        if ($env:APPDATA -match '^([A-Za-z]):(\\.*)$') {
            $real = "\\localhost\$($Matches[1])`$$($Matches[2])\MicPad\library.json"
        }
        if (-not $real -or -not (Test-Path -LiteralPath $real)) {
            throw "%APPDATA%\MicPad mostra a cópia privada de um app empacotado ($($private.DirectoryName)), " +
                  'não a biblioteca do MicPad. Passe -Mic <id do microfone>.'
        }
        Write-Host "(%APPDATA% é redirecionado neste processo; lendo a biblioteca real em $real)"
        $file = $real
    }
    (Get-Content -LiteralPath $file -Raw | ConvertFrom-Json).MicDeviceId
}
