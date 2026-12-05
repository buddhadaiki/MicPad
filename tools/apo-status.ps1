# Mostra o estado do efeito do MicPad no microfone, só lendo (não muda nada):
#   - a DLL instalada e o registro COM do efeito
#   - as listas de efeitos do microfone (stream / modo / endpoint) e os modos de cada uma
#   - (como administrador) se o audiodg.exe carregou a MicPadApo.dll
#   - o fim do log do efeito
#
# Uso:  .\tools\apo-status.ps1 [-Mic <id do microfone>]
# Rode num PowerShell "como administrador" para ver os módulos do audiodg.exe. É o único jeito
# confiável de saber se a DLL foi carregada (tentar abrir o arquivo com exclusividade NÃO serve).
param([string]$Mic)
$ErrorActionPreference = 'Stop'

$clsid = '{BB6DD259-C6E6-406E-8D61-222D6CE86900}'
if (-not $Mic) {
    . (Join-Path $PSScriptRoot 'Get-MicPadMic.ps1')
    $Mic = Get-MicPadMic
    if (-not $Mic) { throw 'Passe -Mic <id do microfone>.' }
}
$endpoint = ($Mic -split '\.')[-1]
$fxKey = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture\$endpoint\FxProperties"
$devKey = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture\$endpoint\Properties"

$modeNames = @{
    'C18E2F7E' = 'padrão'; 'FC1CFC9B' = 'fala'; '98951333' = 'comunicação'; '9E90EA20' = 'raw'
    '4780004E' = 'mídia'; 'B26FEB0D' = 'filme'; '9CF2A70B' = 'notificação'
}
function Get-ModeName([string]$g) {
    $name = $modeNames[$g.Trim('{').Substring(0, 8).ToUpper()]
    if ($name) { $name } else { $g }
}
function Get-EffectName([string]$c) {
    $c = $c.Trim()
    if ($c -eq $clsid) { return "$c  MicPad" }
    $apo = Get-ItemProperty "Registry::HKEY_CLASSES_ROOT\AudioEngine\AudioProcessingObjects\$c" -ErrorAction SilentlyContinue
    $dll = (Get-ItemProperty "Registry::HKEY_CLASSES_ROOT\CLSID\$c\InprocServer32" -ErrorAction SilentlyContinue).'(default)'
    "$c  $($apo.FriendlyName)  $(if ($dll) { Split-Path $dll -Leaf })"
}

$devProps = Get-ItemProperty $devKey -ErrorAction SilentlyContinue
$friendly = "$($devProps.'{a45c254e-df1c-4efd-8020-67d146a850e0},2') ($($devProps.'{b3f8fa53-0004-438e-9003-51a46e139bfc},6'))"
Write-Host "Microfone: $friendly  $Mic"
$dllPath = Join-Path $env:ProgramFiles 'MicPad\MicPadApo.dll'
Write-Host "DLL instalada: $(if (Test-Path $dllPath) { "$dllPath ($((Get-Item $dllPath).LastWriteTime))" } else { 'NÃO' })"
$reg = (Get-ItemProperty "Registry::HKEY_CLASSES_ROOT\CLSID\$clsid\InprocServer32" -ErrorAction SilentlyContinue).'(default)'
Write-Host "Registro COM: $(if ($reg) { $reg } else { 'NÃO' })"

$fx = Get-ItemProperty $fxKey -ErrorAction SilentlyContinue
$lists = [ordered]@{
    'Efeitos de stream (SFX)'   = @('{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},13', '{d3993a3f-99c2-4402-b5ec-a92a0367664b},5')
    'Efeitos de modo (MFX)'     = @('{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},14', '{d3993a3f-99c2-4402-b5ec-a92a0367664b},6')
    'Efeitos de endpoint (EFX)' = @('{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},15', '{d3993a3f-99c2-4402-b5ec-a92a0367664b},7')
}
foreach ($title in $lists.Keys) {
    $listKey, $modesKey = $lists[$title]
    Write-Host ""
    Write-Host "$title"
    $effects = @($fx.$listKey)
    if (-not $fx -or -not $fx.$listKey) { Write-Host '  (vazia)' } else { $effects | ForEach-Object { Write-Host "  $(Get-EffectName $_)" } }
    if ($fx -and $fx.$modesKey) { Write-Host "  modos: $((@($fx.$modesKey) | ForEach-Object { Get-ModeName $_ }) -join ', ')" }
}
$in = @{}
foreach ($title in $lists.Keys) { $in[$title] = $fx -and (@($fx.($lists[$title][0])) -contains $clsid) }
Write-Host ''
if ($in['Efeitos de endpoint (EFX)'] -and -not $in['Efeitos de modo (MFX)'] -and -not $in['Efeitos de stream (SFX)']) {
    Write-Host 'MicPad: efeito de endpoint. Entra em todo stream do microfone, inclusive raw (navegadores).'
} elseif ($in.Values -contains $true) {
    Write-Host 'MicPad: posição ANTIGA (efeito de stream/modo, ou em mais de uma lista). Programas que abrem o'
    Write-Host '        microfone em modo raw (navegadores) não recebem os sons. No app: "Atualizar efeito".'
} else {
    Write-Host 'MicPad: NÃO está em nenhuma lista de efeitos deste microfone.'
}
if ($fx -and $fx.'{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5' -eq 1) {
    Write-Host ''
    Write-Host 'ATENÇÃO: "Desativar todos os efeitos" (Disable_SysFx) está ligado neste microfone.'
}
# "Aprimoramentos de áudio" (Configurações > Som > propriedades do microfone): um pacote de
# efeitos como o Voice Clarity faz o audiodg ignorar as listas acima e o MicPad fica de fora sem
# erro nenhum. Mesma regra do app (EndpointEffects.SelectedEffectsPack): o valor aponta para um
# GUID registrado em MMDevices\EffectsPacks.
$packId = $devProps.'{c876062a-a276-4ed6-b15b-3962e69007f8},2'
$packsKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\EffectsPacks'
if ($packId -and (Test-Path "$packsKey\$packId")) {
    $instance = (Get-ItemProperty "$packsKey\$packId" -ErrorAction SilentlyContinue).'{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},27'
    $dev = if ($instance) { Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Enum\$instance" -ErrorAction SilentlyContinue }
    # "@oem65.inf,%apo.componentdesc%;Voice Clarity": o texto depois do último ';'.
    $packName = @($dev.FriendlyName, $dev.DeviceDesc) | Where-Object { $_ } |
        ForEach-Object { ($_ -split ';')[-1].Trim() } | Where-Object { $_ -and -not $_.StartsWith('@') } |
        Select-Object -First 1
    if (-not $packName) { $packName = $packId }
    Write-Host ''
    Write-Host "ATENÇÃO: os aprimoramentos de áudio deste microfone estão em `"$packName`". O Windows ignora as"
    Write-Host '         listas acima e o MicPad não roda. Para voltar: "Efeitos Padrão do Dispositivo".'
}

Write-Host ''
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($admin) {
    $probeDir = Join-Path $PSScriptRoot 'out\MicProbe'
    dotnet build (Join-Path $PSScriptRoot 'MicProbe\MicProbe.csproj') -c Release -o $probeDir --nologo -v:q | Out-Null
    # Mantém o microfone em uso para o Windows criar o efeito.
    $p = Start-Process -FilePath (Join-Path $probeDir 'MicProbe.exe') -ArgumentList "`"$Mic`"", 5, 'other' -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 2
    $mods = @((Get-Process audiodg).Modules | Where-Object { $_.FileName -notmatch '^C:\\Windows\\System32\\[^\\]+$' -or $_.FileName -match 'apo|fx|micpad|unite' } | ForEach-Object FileName)
    $p.WaitForExit(10000) | Out-Null
    $loaded = $mods | Where-Object { $_ -match 'MicPadApo' }
    Write-Host "audiodg.exe com o microfone em uso: MicPadApo.dll $(if ($loaded) { 'CARREGADA' } else { 'NÃO carregada' })"
    $mods | ForEach-Object { Write-Host "  $_" }
} else {
    Write-Host 'Módulos do audiodg.exe: rode como administrador para ver se a MicPadApo.dll está carregada.'
}

$log = 'C:\ProgramData\MicPad\apo\apo.log'
Write-Host ''
if (Test-Path $log) {
    Write-Host "Fim do log do efeito ($log):"
    Get-Content $log -Tail 15 | ForEach-Object { Write-Host "  $_" }
} else {
    Write-Host "Sem log do efeito em $log (o Windows ainda não criou o efeito desde a instalação)."
}
