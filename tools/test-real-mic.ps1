# Teste no microfone de verdade: o MicPad toca um tom de 440 Hz (2 s, amplitude 0,5) e três
# gravações do microfone, feitas ao mesmo tempo, conferem onde ele chegou:
#   other (normal) e comms -> o tom TEM que aparecer: a440 ~ 0,50 por ~2 s
#   raw                    -> o tom NÃO pode aparecer (é de onde o "Ouvir meu mic" lê a voz)
#
# Uso:  .\tools\test-real-mic.ps1 [-Mic <id do microfone>] [-Exe <MicPad.exe>]
#
# ATENÇÃO: o tom entra no microfone de verdade, então quem estiver ouvindo seu mic (Discord,
# OBS...) escuta o bipe. Não rode durante uma chamada.
# Precisa do efeito já instalado no microfone. Usa uma biblioteca de teste (MICPAD_DATA_DIR) com
# "No fone" em 0%. Se o MicPad estiver aberto, ele é fechado durante o teste e reaberto no fim.
param(
    [string]$Mic,
    [string]$Exe = (Join-Path (Split-Path $PSScriptRoot) 'dist\MicPad.exe'),
    [int]$Seconds = 9
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$out = Join-Path $PSScriptRoot 'out\real-mic'
$probeDir = Join-Path $PSScriptRoot 'out\MicProbe'
$probe = Join-Path $probeDir 'MicProbe.exe'

if (-not $Mic) {
    $userLib = Join-Path $env:APPDATA 'MicPad\library.json'
    if (Test-Path $userLib) { $Mic = (Get-Content $userLib -Raw | ConvertFrom-Json).MicDeviceId }
    if (-not $Mic) { throw 'Passe -Mic <id do microfone> (não achei MicDeviceId em %APPDATA%\MicPad\library.json).' }
}
if (-not (Test-Path $Exe)) { throw "Não achei $Exe. Rode .\build.ps1 antes." }

dotnet build (Join-Path $PSScriptRoot 'MicProbe\MicProbe.csproj') -c Release -o $probeDir --nologo -v:q | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Falhou ao compilar o MicProbe' }

# Biblioteca de teste: uma pasta "Teste" com o som "tom440".
Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
$data = Join-Path $out 'data'
New-Item -ItemType Directory -Force $data | Out-Null
$wav = Join-Path $out 'tom440.wav'
$rate = 48000
$n = 2 * $rate
$bytes = New-Object byte[] (44 + 2 * $n)
$ascii = [Text.Encoding]::ASCII
$ascii.GetBytes('RIFF').CopyTo($bytes, 0);  [BitConverter]::GetBytes([int](36 + 2 * $n)).CopyTo($bytes, 4)
$ascii.GetBytes('WAVEfmt ').CopyTo($bytes, 8); [BitConverter]::GetBytes([int]16).CopyTo($bytes, 16)
[BitConverter]::GetBytes([int16]1).CopyTo($bytes, 20); [BitConverter]::GetBytes([int16]1).CopyTo($bytes, 22)
[BitConverter]::GetBytes([int]$rate).CopyTo($bytes, 24); [BitConverter]::GetBytes([int](2 * $rate)).CopyTo($bytes, 28)
[BitConverter]::GetBytes([int16]2).CopyTo($bytes, 32); [BitConverter]::GetBytes([int16]16).CopyTo($bytes, 34)
$ascii.GetBytes('data').CopyTo($bytes, 36); [BitConverter]::GetBytes([int](2 * $n)).CopyTo($bytes, 40)
$k = 2 * [Math]::PI * 440 / $rate
for ($i = 0; $i -lt $n; $i++) {
    $v = [int16][Math]::Round(16383 * [Math]::Sin($k * $i))
    $bytes[44 + 2 * $i] = $v -band 0xFF
    $bytes[45 + 2 * $i] = ($v -shr 8) -band 0xFF
}
[IO.File]::WriteAllBytes($wav, $bytes)
$library = @{
    Folders          = @(@{ Id = [guid]::NewGuid().ToString('N'); Name = 'Teste'
                            Sounds = @(@{ Id = [guid]::NewGuid().ToString('N'); Name = 'tom440'; Path = $wav }) })
    SelectedFolderId = $null
    MicDeviceId      = $Mic
    MicVolume        = 1.0
    PhoneVolume      = 0.0
    MonitorEnabled   = $false
    MonitorVolume    = 0.0
}
[IO.File]::WriteAllText((Join-Path $data 'library.json'), ($library | ConvertTo-Json -Depth 6))

# Só pode haver um MicPad aberto: fecha o do usuário e lembra de reabrir.
$userApp = @(Get-Process MicPad -ErrorAction SilentlyContinue | ForEach-Object { $_.Path }) | Select-Object -First 1
foreach ($p in @(Get-Process MicPad -ErrorAction SilentlyContinue)) {
    $p.CloseMainWindow() | Out-Null
    if (-not $p.WaitForExit(5000)) { $p.Kill(); $p.WaitForExit(5000) | Out-Null }
}

$modes = 'other', 'comms', 'raw'
$probes = foreach ($m in $modes) {
    $probeArgs = @("`"$Mic`"", $Seconds, $m)
    if ($m -eq 'other') { $probeArgs += "`"$(Join-Path $out 'other.wav')`"" }
    Start-Process -FilePath $probe -ArgumentList $probeArgs -PassThru -NoNewWindow `
        -RedirectStandardOutput (Join-Path $out "$m.txt") -RedirectStandardError (Join-Path $out "$m.err.txt")
}

$env:MICPAD_DATA_DIR = $data
Remove-Item Env:MICPAD_SHM_NAME -ErrorAction SilentlyContinue
$app = Start-Process -FilePath $Exe -PassThru
Remove-Item Env:MICPAD_DATA_DIR
try {
    for ($i = 0; $i -lt 50; $i++) {
        Start-Sleep -Milliseconds 200
        $app.Refresh()
        if ($app.HasExited) { throw "O MicPad fechou sozinho (código $($app.ExitCode))" }
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) { break }
    }
    Start-Sleep -Milliseconds 2500   # o app liga no anel do efeito (tenta a cada 1 s)
    $win = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    $status = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition) |
        Where-Object { $_.Current.ControlType.ProgrammaticName -eq 'ControlType.Text' } |
        Select-Object -First 1 | ForEach-Object { $_.Current.Name }
    Write-Host "status do MicPad: $status"
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'tom440')
    $tile = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
    if (-not $tile) { throw 'Não achei o som tom440 na janela' }
    $tile.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Write-Host "$(Get-Date -Format 'HH:mm:ss.fff') tocou tom440"
    foreach ($p in $probes) { $p.WaitForExit(($Seconds + 10) * 1000) | Out-Null }
}
finally {
    if (-not $app.HasExited) {
        $app.CloseMainWindow() | Out-Null
        if (-not $app.WaitForExit(5000)) { $app.Kill() }
    }
    if ($userApp) { Start-Process -FilePath $userApp }
}

$failed = $false
foreach ($m in $modes) {
    $err = Get-Content (Join-Path $out "$m.err.txt") -Raw -ErrorAction SilentlyContinue
    $line = Get-Content (Join-Path $out "$m.txt") | Where-Object { $_ -like 'RESUMO*' }
    if (-not $line) { Write-Host "[$m] FALHOU: sem resultado. $err"; $failed = $true; continue }
    $r = @{}
    foreach ($kv in ($line -split ' ' | Select-Object -Skip 1)) {
        $key, $val = $kv -split '=', 2
        $num = 0.0
        if ([double]::TryParse($val, [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref]$num)) { $r[$key] = $num }
    }
    $ok = if ($m -eq 'raw') { $r.a440_max -lt 0.05 }
          else { $r.a440_max -gt 0.4 -and $r.a440_max -lt 0.6 -and $r.segundos_com_tom -ge 1.75 -and $r.segundos_com_tom -le 2.5 }
    $expect = if ($m -eq 'raw') { 'sem tom' } else { 'tom ~0,50 por ~2 s' }
    Write-Host ("[{0,-5}] {1}  a440_max={2:F4} segundos_com_tom={3:F2} rms_total={4:F4}  (esperado: {5})" -f `
        $m, $(if ($ok) { 'PASSOU' } else { 'FALHOU' }), $r.a440_max, $r.segundos_com_tom, $r.rms_total, $expect)
    if (-not $ok) { $failed = $true }
}
Write-Host "Detalhes (tabela a cada 250 ms) em $out"
if ($failed) { exit 1 }
