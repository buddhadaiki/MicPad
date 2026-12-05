; Instalador do MicPad (Inno Setup 6.7). Gerado pelo installer\build.ps1, que publica o app
; self-contained em build\setup\app e chama:
;
;   ISCC.exe /DAppVersion=1.2.3 /DAppDir=<app publicado> /O<saída> installer\MicPad.iss
;
; Instala por máquina, em C:\Program Files\MicPad, com administrador: o MicPad.exe é elevado
; pelo UAC para instalar o efeito, e a DLL do efeito vai para dentro do audiodg.exe; nada disso
; pode sair de uma pasta gravável pelo usuário.
;
; A DLL REGISTRADA do efeito ({app}\MicPadApo.dll, na raiz) NÃO pertence a este Setup: quem
; copia, registra e apaga é o próprio MicPad.exe em modo auxiliar (--update / --uninstall), com
; o serviço de áudio parado, porque o audiodg.exe a mantém carregada. O pacote leva só a cópia
; em {app}\apo\MicPadApo.dll. O Setup não escolhe microfone: numa instalação nova, o app guia o
; usuário pelo botão "Instalar no microfone" na primeira abertura.
;
; Variante de teste (instala sem administrador, numa pasta temporária, e nunca chama o modo
; auxiliar nem fecha um MicPad de fora dessa pasta; as etapas do efeito viram linhas no log):
;
;   ISCC.exe /DTestBuild /DTestDir=<pasta> /DAppVersion=... /DAppDir=... installer\MicPad.iss
;     /DTestRegisteredDll=<arquivo>  finge que o efeito está instalado com essa DLL registrada
;     /DTestHelperExitCode=<n>       código que o modo auxiliar "devolve" (padrão 0)
;     /DHelperWaitSeconds=<n>        espera máxima pelo mutex do auxiliar (padrão 90)

#ifndef AppVersion
  #error Passe /DAppVersion=x.y.z (o installer\build.ps1 faz isso).
#endif
#ifndef AppDir
  #define AppDir AddBackslash(SourcePath) + "..\build\setup\app"
#endif
#ifndef OutputDir
  #define OutputDir AddBackslash(SourcePath) + "..\release"
#endif
#ifndef HelperWaitSeconds
  #define HelperWaitSeconds 90
#endif

#if !FileExists(AppDir + "\MicPad.exe")
  #error Falta MicPad.exe no app publicado (AppDir). Rode o installer\build.ps1.
#endif
#if !FileExists(AppDir + "\apo\MicPadApo.dll")
  #error Falta apo\MicPadApo.dll no app publicado (AppDir).
#endif
#if FileExists(AppDir + "\MicPadApo.dll")
  #error Há MicPadApo.dll na raiz do app publicado; ela pertence ao MicPad.exe e não pode ir no pacote.
#endif

; Hash da DLL do efeito que vai no pacote, calculado agora; o da DLL registrada é calculado na
; hora da instalação, para decidir se a tarefa "Atualizar o efeito" aparece.
#define ApoSha256 LowerCase(GetSHA256OfFile(AppDir + "\apo\MicPadApo.dll"))

#ifdef TestBuild
  #ifndef TestDir
    #error A variante de teste precisa de /DTestDir=<pasta temporária>.
  #endif
  #ifndef TestRegisteredDll
    #define TestRegisteredDll ""
  #endif
  #ifndef TestHelperExitCode
    #define TestHelperExitCode 0
  #endif
  #define MyAppName "MicPad Teste"
  #define HelperMutex "Global\MicPadInstallerTeste"
  #define AppGuid "0E9C4C7B-2D7F-4C11-9A43-7A1F5E0B6D21"
#else
  #define MyAppName "MicPad"
  #define HelperMutex "Global\MicPadInstaller"
  #define AppGuid "6F3A1C52-9B7E-4D0A-8E21-5C4B7A9D3F10"
#endif

[Setup]
#ifdef TestBuild
AppId={{{#AppGuid}}
PrivilegesRequired=lowest
DefaultDirName={#TestDir}\MicPad
OutputBaseFilename=MicPad-Setup-Teste-{#AppVersion}
SetupMutex=MicPadSetupTeste
#else
; Fixo para sempre: é por ele que o Windows e as próximas versões acham esta instalação.
AppId={{{#AppGuid}}
PrivilegesRequired=admin
DefaultDirName={autopf}\MicPad
OutputBaseFilename=MicPad-Setup-{#AppVersion}
SetupMutex=MicPadSetup,Global\MicPadSetup
; O [Code] mexe de propósito em áreas do usuário ({userprograms}, {userdesktop}, HKCU) só para
; apagar a instalação antiga por usuário (install-app.ps1 antigo). Como o Setup roda elevado,
; essas áreas são as da conta que aprovou o UAC; normalmente é o próprio usuário, e isso é aceito.
; O app em si não grava nada por usuário na instalação.
UsedUserAreasWarning=no
#endif
AppName={#MyAppName}
AppVersion={#AppVersion}
AppVerName={#MyAppName} {#AppVersion}
; Não há nome de autor no projeto; o registro do efeito usa "MicPad (open source)".
AppPublisher=MicPad
AppCopyright=MicPad (open source)
VersionInfoVersion={#AppVersion}
VersionInfoProductName=MicPad
VersionInfoDescription=Instalador do MicPad
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\MicPad.exe
DisableDirPage=yes
DisableProgramGroupPage=yes
MinVersion=10.0.22000
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern dynamic
SetupIconFile=..\app\MicPad.ico
Compression=lzma2/max
SolidCompression=yes
OutputDir={#OutputDir}
SetupLogging=yes
; O desinstalador também: quando ele se recusa a seguir (efeito que não saiu do microfone), o
; motivo fica num "Uninstall Log" em %TEMP%, e não só no install.log do modo auxiliar.
UninstallLogging=yes
; O PrepareToInstall já fecha o MicPad do jeito certo; o Restart Manager fica só de reserva e
; nunca reabre nada (reaberto pelo Setup, o app rodaria como administrador).
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Messages]
UninstalledAll=O %1 foi removido do seu computador.%n%nSeus sons e pastas continuam em %%APPDATA%%\MicPad. Apague essa pasta se não quiser mais.

[Tasks]
; Só aparece quando o efeito está instalado e a DLL registrada difere da que vem no pacote.
Name: "updateeffect"; Description: "Atualizar o efeito no microfone (o som do PC reinicia por alguns segundos)"; GroupDescription: "Efeito no microfone:"; Check: ShouldOfferEffectUpdate
#ifndef TestBuild
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
#endif

[InstallDelete]
; O [Files] só copia por cima. O runtime .NET embutido traz um arquivo com a versão no nome, e
; cada atualização do .NET deixaria o da versão anterior para trás. Só padrões conhecidos aqui:
; nunca "*.dll" na raiz, que levaria junto a DLL registrada do efeito ({app}\MicPadApo.dll).
Type: files; Name: "{app}\mscordaccore_*.dll"

[Files]
; Tudo do app publicado, com subpastas. "\MicPadApo.dll" (só a da raiz) fica de fora por garantia:
; a da raiz de {app} é a DLL registrada e pertence ao MicPad.exe.
Source: "{#AppDir}\*"; DestDir: "{app}"; Excludes: "*.pdb,\MicPadApo.dll"; Flags: ignoreversion recursesubdirs createallsubdirs

#ifndef TestBuild
[Icons]
Name: "{autoprograms}\MicPad"; Filename: "{app}\MicPad.exe"; WorkingDir: "{app}"; Comment: "Soundboard que toca sons direto no microfone"
Name: "{autodesktop}\MicPad"; Filename: "{app}\MicPad.exe"; WorkingDir: "{app}"; Comment: "Soundboard que toca sons direto no microfone"; Tasks: desktopicon

[Run]
; Abre como o usuário original (sem elevação) e não espera.
Filename: "{app}\MicPad.exe"; WorkingDir: "{app}"; Description: "Abrir o MicPad"; Flags: postinstall nowait skipifsilent runasoriginaluser
#endif

[Code]
const
  EffectClsidKey = 'SOFTWARE\Classes\CLSID\{BB6DD259-C6E6-406E-8D61-222D6CE86900}\InprocServer32';
  PackagedApoSha256 = '{#ApoSha256}';
  HelperMutex = '{#HelperMutex}';
  AppWindowMutex = 'Local\MicPadSingleInstance';
  HelperWaitSeconds = {#HelperWaitSeconds};
  AppCloseWaitSeconds = 10;
  OldUninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\MicPad';

var
  EffectUpdateChecked: Boolean;
  EffectUpdateOffered: Boolean;

{ ---------- Versão instalada ---------- }

{ Recusa instalar uma versão mais velha por cima de uma mais nova. Cada versão sabe onde ela
  mesma põe o efeito no microfone, não onde as seguintes põem: a 1.0.x, por exemplo, não vê o
  MicPad na lista de efeitos de endpoint (1.1) e o poria também na de modo, somando os sons em
  dobro. Para voltar de versão: desinstalar primeiro (o que tira o efeito) e então instalar. }
function InitializeSetup: Boolean;
var
  Installed: String;
  InstalledVer, ThisVer: Int64;
begin
  Result := True;
  if not RegQueryStringValue(HKA, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{{#AppGuid}}_is1',
                             'DisplayVersion', Installed) then
    Exit;
  if not StrToVersion(Installed, InstalledVer) or not StrToVersion('{#AppVersion}', ThisVer) then
  begin
    Log('Versão instalada ilegível: "' + Installed + '"; a instalação segue.');
    Exit;
  end;
  if ComparePackedVersion(InstalledVer, ThisVer) > 0 then
  begin
    Log('A versão instalada (' + Installed + ') é mais nova que esta ({#AppVersion}); nada foi feito.');
    SuppressibleMsgBox('O {#MyAppName} ' + Installed + ' já está instalado, e ele é mais novo que este instalador ({#AppVersion}).' + #13#10#13#10 +
                       'Para voltar a esta versão, desinstale o {#MyAppName} primeiro (o que tira o efeito do microfone) e então rode este instalador.',
                       mbError, MB_OK, IDOK);
    Result := False;
  end;
end;

{ ---------- Efeito no microfone ---------- }

function HelperLogPath: String;
begin
  Result := ExpandConstant('{commonappdata}\MicPad\install.log');
end;

{ Caminho da DLL registrada do efeito, se o efeito estiver instalado (valor padrão de
  InprocServer32 do CLSID, na visão de 64 bits, apontando para um arquivo que existe). }
function GetRegisteredEffectDll(var Path: String): Boolean;
begin
#ifdef TestBuild
  Path := '{#TestRegisteredDll}';
  Log('[teste] DLL registrada simulada: "' + Path + '"');
#else
  if not RegQueryStringValue(HKLM64, EffectClsidKey, '', Path) then
    Path := '';
#endif
  Path := Trim(RemoveQuotes(Trim(Path)));
  Result := (Path <> '') and FileExists(Path);
end;

function EffectInstalled: Boolean;
var
  Path: String;
begin
  Result := GetRegisteredEffectDll(Path);
  if Result then
    Log('Efeito instalado; DLL registrada: ' + Path)
  else
    Log('Efeito não instalado.');
end;

{ O CLSID do efeito continua registrado, ainda que a DLL tenha sumido (apagada à mão, antivírus).
  O MicPad pode continuar na lista de efeitos do mic: a desinstalação precisa do --uninstall
  para limpar o registro e a lista. }
function EffectRegistered: Boolean;
begin
#ifdef TestBuild
  Result := Trim('{#TestRegisteredDll}') <> '';
#else
  Result := RegKeyExists(HKLM64, EffectClsidKey);
#endif
  if Result then
    Log('O CLSID do efeito está registrado.');
end;

{ Check da tarefa "updateeffect". Calculado uma vez só. }
function ShouldOfferEffectUpdate: Boolean;
var
  Path, Hash: String;
begin
  if not EffectUpdateChecked then
  begin
    EffectUpdateChecked := True;
    EffectUpdateOffered := False;
    if GetRegisteredEffectDll(Path) then
    begin
      try
        Hash := GetSHA256OfFile(Path);
        EffectUpdateOffered := not SameText(Hash, PackagedApoSha256);
        Log(Format('Efeito instalado. SHA-256 registrada=%s, pacote=%s', [Hash, PackagedApoSha256]));
      except
        { Sem conseguir ler, oferece: o --update compara de novo e não faz nada se for igual. }
        EffectUpdateOffered := True;
        Log('Não consegui calcular o hash da DLL registrada: ' + GetExceptionMessage);
      end;
    end
    else
      Log('Efeito não instalado; a tarefa de atualizar o efeito não aparece.');
    if EffectUpdateOffered then
      Log('Tarefa "Atualizar o efeito no microfone" oferecida.');
  end;
  Result := EffectUpdateOffered;
end;

{ Roda o MicPad.exe em modo auxiliar (o Setup já está elevado) e espera terminar. }
function RunHelper(const Params: String; var ExitCode: Integer): Boolean;
var
  Exe: String;
begin
  Exe := ExpandConstant('{app}\MicPad.exe');
#ifdef TestBuild
  Log(Format('[teste] Rodaria "%s" %s e esperaria; código simulado %d.', [Exe, Params, {#TestHelperExitCode}]));
  ExitCode := {#TestHelperExitCode};
  Result := True;
#else
  Log(Format('Rodando "%s" %s', [Exe, Params]));
  Result := Exec(Exe, Params, ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ExitCode);
  if Result then
    Log(Format('Modo auxiliar terminou com código %d.', [ExitCode]))
  else
    Log(Format('Não consegui rodar o modo auxiliar: %s', [SysErrorMessage(ExitCode)]));
#endif
end;

{ ---------- Esperar o auxiliar e fechar o app ---------- }

{ Espera o mutex do modo auxiliar sumir (alguém instalando ou removendo o efeito agora). }
function WaitForInstallerHelper: Boolean;
var
  I: Integer;
begin
  Result := not CheckForMutexes(HelperMutex);
  if Result then
    exit;
  Log('O modo auxiliar do MicPad está rodando; esperando terminar...');
  for I := 1 to HelperWaitSeconds * 2 do
  begin
    Sleep(500);
    if not CheckForMutexes(HelperMutex) then
    begin
      Log('O modo auxiliar terminou.');
      Result := True;
      exit;
    end;
  end;
  Log(Format('O modo auxiliar continua rodando depois de %d s.', [HelperWaitSeconds]));
end;

#ifdef TestBuild
{ Variante de teste: só mexe em MicPad.exe que rode de dentro da pasta de teste. }
procedure CloseMicPad;
var
  Dir, Script: String;
  ResultCode: Integer;
begin
  Dir := AddBackslash(ExpandConstant('{app}'));
  Script :=
    '$d = ''' + Dir + '''; ' +
    '$ps = @(Get-Process MicPad -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($d, [StringComparison]::OrdinalIgnoreCase) }); ' +
    'foreach ($p in $ps) { [void]$p.CloseMainWindow() }; ' +
    'foreach ($p in $ps) { if (-not $p.WaitForExit(' + IntToStr(AppCloseWaitSeconds * 1000) + ')) { $p.Kill() } }; ' +
    'exit $ps.Count';
  Log('[teste] Fechando MicPad.exe só de dentro de ' + Dir);
  if Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
          '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' + Script + '"',
          '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Log(Format('[teste] MicPad.exe fechados na pasta de teste: %d', [ResultCode]))
  else
    Log('[teste] Não consegui rodar o PowerShell: ' + SysErrorMessage(ResultCode));
end;
#else
function MicPadProcessRunning: Boolean;
var
  ResultCode, I: Integer;
  Output: TExecOutput;
begin
  Result := False;
  try
    if ExecAndCaptureOutput(ExpandConstant('{sys}\tasklist.exe'), '/FI "IMAGENAME eq MicPad.exe" /FO CSV /NH',
                            '', SW_HIDE, ewWaitUntilTerminated, ResultCode, Output) then
      for I := 0 to GetArrayLength(Output.StdOut) - 1 do
        if Pos('"micpad.exe"', Lowercase(Output.StdOut[I])) = 1 then
        begin
          Result := True;
          exit;
        end;
  except
    Log('tasklist falhou: ' + GetExceptionMessage);
  end;
end;

{ Fecha o MicPad aberto, em qualquer pasta (inclusive a instalação antiga por usuário): pede o
  fechamento normal (o app salva tudo ao fechar a janela), espera a janela sumir e só então força. }
procedure CloseMicPad;
var
  ResultCode, I: Integer;
  Taskkill: String;
begin
  if not CheckForMutexes(AppWindowMutex) and not MicPadProcessRunning then
    exit;
  Log('MicPad aberto; pedindo para fechar.');
  Taskkill := ExpandConstant('{sys}\taskkill.exe');
  Exec(Taskkill, '/IM MicPad.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  for I := 1 to AppCloseWaitSeconds * 4 do
  begin
    Sleep(250);
    if not CheckForMutexes(AppWindowMutex) and not MicPadProcessRunning then
    begin
      Log('MicPad fechado.');
      exit;
    end;
  end;
  Log('O MicPad não fechou sozinho; forçando.');
  Exec(Taskkill, '/F /IM MicPad.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  for I := 1 to 20 do
  begin
    if not MicPadProcessRunning then
      break;
    Sleep(250);
  end;
end;
#endif

{ ---------- Instalação ---------- }

var
  TasksPreset: Boolean;

{ Marca as tarefas que não podem herdar o "desmarcado" de uma instalação anterior. Só funciona
  com a página de tarefas já montada: chamado no InitializeWizard, o Inno aplicava depois o
  UsePreviousTasks por cima e a marcação se perdia (medido: uma instalação com
  /MERGETASKS="!updateeffect" fazia todas as seguintes pularem a troca do efeito, em silêncio). }
procedure PresetTasks;
var
  Tail: String;
begin
  Tail := Lowercase(GetCmdTail);
  { A tarefa do efeito volta a vir marcada (o UsePreviousTasks lembraria um "desmarcado" de
    uma atualização feita durante uma chamada), a não ser que a linha de comando diga algo. }
  if Pos('updateeffect', Tail) = 0 then
    WizardSelectTasks('updateeffect');
#ifndef TestBuild
  { Quem tinha atalho na Área de Trabalho na instalação antiga continua tendo. }
  if (Pos('desktopicon', Tail) = 0) and RegKeyExists(HKCU, OldUninstallKey) and
     FileExists(ExpandConstant('{userdesktop}\MicPad.lnk')) then
  begin
    Log('A instalação antiga tinha atalho na Área de Trabalho; a tarefa começa marcada.');
    WizardSelectTasks('desktopicon');
  end;
#endif
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  { Uma vez só: voltar à página não pode desfazer o que o usuário desmarcou nela. }
  if (CurPageID = wpSelectTasks) and not TasksPreset then
  begin
    TasksPreset := True;
    PresetTasks;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not WaitForInstallerHelper then
  begin
    Result := 'O MicPad está instalando ou removendo o efeito do microfone agora e não terminou a tempo. ' +
              'Espere alguns instantes e rode o instalador de novo.';
    exit;
  end;
  CloseMicPad;
end;

procedure UpdateEffect;
var
  ResultCode: Integer;
begin
  if not WizardIsTaskSelected('updateeffect') then
  begin
    Log('Atualizar o efeito: não selecionado.');
    exit;
  end;
  WizardForm.StatusLabel.Caption := 'Atualizando o efeito no microfone (o som do PC reinicia por alguns segundos)...';
  if RunHelper('--update --quiet', ResultCode) and (ResultCode = 0) then
    Log('Efeito atualizado.')
  else
  begin
    Log(Format('O efeito não foi atualizado (código %d).', [ResultCode]));
    SuppressibleMsgBox(
      Format('O MicPad foi instalado, mas o efeito no microfone não foi atualizado (código %d).', [ResultCode]) + #13#10#13#10 +
      'Abra o MicPad e atualize o efeito por lá (botão "Atualizar efeito").' + #13#10#13#10 +
      'Log: ' + HelperLogPath,
      mbError, MB_OK, IDOK);
  end;
end;

#ifndef TestBuild
// Remove a instalação antiga por usuário (install-app.ps1 antigo, em
// %LOCALAPPDATA%\Programs\MicPad). Melhor esforço: nada aqui falha a instalação.
// NUNCA roda o uninstall.ps1 antigo: ele tiraria o efeito do microfone.
// Como o Setup roda elevado, HKCU, {userprograms} e {userdesktop} são os da conta que aprovou
// o UAC (normalmente o próprio usuário; aceito). O InstallLocation vem de HKCU, que qualquer
// programa do usuário pode alterar, e este Setup roda elevado: por isso só apaga a pasta se ela
// for exatamente o lugar onde o install-app.ps1 antigo instalava
// (%LOCALAPPDATA%\Programs\MicPad), tiver MicPad.exe e não for a pasta nova.
procedure MigrateOldPerUserInstall;
var
  Loc, Expected: String;
begin
  if not RegKeyExists(HKCU, OldUninstallKey) then
    exit;
  Log('Instalação antiga por usuário encontrada; removendo.');
  try
    if RegQueryStringValue(HKCU, OldUninstallKey, 'InstallLocation', Loc) then
    begin
      Loc := RemoveBackslashUnlessRoot(Trim(RemoveQuotes(Trim(Loc))));
      Expected := ExpandConstant('{localappdata}\Programs\MicPad');
      if (Loc <> '') and PathSame(Loc, Expected) and DirExists(Loc) and
         FileExists(AddBackslash(Loc) + 'MicPad.exe') and not PathSame(Loc, ExpandConstant('{app}')) then
      begin
        if DelTree(Loc, True, True, True) then
          Log('Pasta antiga apagada: ' + Loc)
        else
          Log('Não consegui apagar toda a pasta antiga: ' + Loc);
      end
      else
        Log('Pasta antiga não apagada (não é ' + Expected + ', não existe, não tem MicPad.exe ou é a pasta nova): ' + Loc);
    end;
    if DeleteFile(ExpandConstant('{userprograms}\MicPad.lnk')) then
      Log('Atalho antigo do Menu Iniciar apagado.');
    if DeleteFile(ExpandConstant('{userdesktop}\MicPad.lnk')) then
      Log('Atalho antigo da Área de Trabalho apagado.');
    if RegDeleteKeyIncludingSubkeys(HKCU, OldUninstallKey) then
      Log('Entrada antiga em "Aplicativos instalados" apagada.');
  except
    Log('Falha ao remover a instalação antiga: ' + GetExceptionMessage);
  end;
end;
#endif

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    UpdateEffect;
#ifdef TestBuild
    Log('[teste] Migração da instalação antiga pulada.');
#else
    MigrateOldPerUserInstall;
#endif
  end;
end;

{ ---------- Desinstalação ---------- }

procedure FailUninstall(const Text: String);
begin
  Log('Desinstalação cancelada: ' + Text);
  SuppressibleMsgBox(Text, mbCriticalError, MB_OK, IDOK);
  Abort;
end;

{ usUninstall: depois da confirmação do usuário e antes de apagar qualquer coisa; é um dos
  pontos em que Abort encerra a desinstalação deixando tudo como está. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  case CurUninstallStep of
    usUninstall:
      begin
        UninstallProgressForm.StatusLabel.Caption := 'Fechando o MicPad e tirando o efeito do microfone...';
        if not WaitForInstallerHelper then
          FailUninstall('O MicPad está instalando ou removendo o efeito do microfone agora e não terminou a tempo. ' +
                        'Nada foi removido. Espere alguns instantes e tente desinstalar de novo.');
        CloseMicPad;
        if EffectInstalled or EffectRegistered then
        begin
          if not FileExists(ExpandConstant('{app}\MicPad.exe')) then
            FailUninstall('O efeito do MicPad está instalado no microfone, mas não achei o MicPad.exe para tirá-lo. ' +
                          'A desinstalação foi cancelada para não deixar o efeito no microfone sem ferramenta para remover.' + #13#10#13#10 +
                          'Instale o MicPad de novo e então desinstale.');
          if not RunHelper('--uninstall --quiet', ResultCode) or (ResultCode <> 0) then
            FailUninstall(Format('Não consegui tirar o efeito do microfone (código %d). ', [ResultCode]) +
                          'A desinstalação foi cancelada e o MicPad continua instalado; ' +
                          'abra o MicPad e use "Remover efeito do microfone", ou tente de novo.' + #13#10#13#10 +
                          'Log: ' + HelperLogPath);
          Log('Efeito removido do microfone.');
        end;
      end;
    usPostUninstall:
      begin
#ifdef TestBuild
        Log('[teste] Apagaria ' + ExpandConstant('{commonappdata}\MicPad'));
#else
        { Logs do auxiliar e do efeito. Os sons do usuário (%APPDATA%\MicPad) ficam. }
        if DirExists(ExpandConstant('{commonappdata}\MicPad')) then
          if DelTree(ExpandConstant('{commonappdata}\MicPad'), True, True, True) then
            Log('C:\ProgramData\MicPad apagada.')
          else
            Log('Não consegui apagar tudo em C:\ProgramData\MicPad.');
#endif
      end;
  end;
end;
