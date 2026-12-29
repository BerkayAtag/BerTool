#define MyAppName "BerTool"
#define MyAppVersion "1.7.0"
#define MyAppPublisher "Berkay Atağ"
#define MyAppExeName "BerTool.TrayAgent.exe"
#define MyAppTaskName "BerTool BitLocker Cache"

[Setup]
AppId={{7AB5C8B2-9181-453C-B827-30EA3CDFDEE1}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\BerTool\TrayAgent
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; Tıkla-kur: klasör/grup sayfası sorulmaz; tek "Kur" onayı ve bitiş sayfası kalır.
DisableDirPage=yes
DisableWelcomePage=yes
UsePreviousAppDir=yes
OutputDir=.
OutputBaseFilename=BerToolSetup
SetupIconFile=..\src\BerTool.TrayAgent\Branding\BerToolBrand.ico
WizardSmallImageFile=..\docs\assets\setup-small.png
; Programlar ve Özellikler (appwiz.cpl) simgesi ayrı bir .ico dosyasından okunur.
UninstallDisplayIcon={app}\BerTool.ico
UninstallDisplayName={#MyAppName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
UsedUserAreasWarning=no
CloseApplications=no
RestartApplications=no
VersionInfoVersion=1.7.0.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Kurulum
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
#ifdef SIGN
; build-installer.cmd, sertifika tanımlıysa /DSIGN ve /Sbertool=... ile çağırır.
SignTool=bertool
SignedUninstaller=yes
#endif

[Languages]
Name: "turkish"; MessagesFile: "compiler:Languages\Turkish.isl"

[Files]
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\src\BerTool.TrayAgent\bin\Release\net10.0-windows\win-x64\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\src\BerTool.TrayAgent\Branding\BerToolBrand.ico"; DestDir: "{app}"; DestName: "BerTool.ico"; Flags: ignoreversion

[Icons]
; "--show": kısayol durum penceresini açar. Ajan zaten çalışıyorsa çalışan örnek
; pencereyi gösterir; aksi halde ikinci başlatma sessizce kapanır ve kullanıcı
; hiçbir şey görmezdi.
Name: "{autoprograms}\BerTool"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--show"; IconFilename: "{app}\BerTool.ico"; Comment: "BerTool cihaz durumunu gösterir"

[InstallDelete]
; Yalnizca istemciye ait kesin adlar temizlenir. "BerTool*.lnk" gibi joker
; desenler sunucunun "BerTool Sunucu.lnk" kisayolunu da siliyordu.
Type: files; Name: "{commondesktop}\BerTool.lnk"
Type: files; Name: "{userdesktop}\BerTool.lnk"
Type: files; Name: "{commonstartup}\BerTool.lnk"
Type: files; Name: "{userstartup}\BerTool.lnk"
Type: filesandordirs; Name: "{commonprograms}\BerTool"
Type: filesandordirs; Name: "{userprograms}\BerTool"

[Registry]
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "BerTool"; ValueData: """{app}\{#MyAppExeName}"""; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--update-bitlocker-cache"; StatusMsg: "BitLocker önbelleği güncelleniyor..."; Flags: runhidden waituntilterminated
Filename: "{app}\{#MyAppExeName}"; Parameters: "--register-bitlocker-task"; StatusMsg: "BitLocker önbellek görevi oluşturuluyor..."; Flags: runhidden waituntilterminated
; Etkileşimli kurulumda durum penceresi açılır ki kullanıcı ajanın çalıştığını
; görsün; sessiz kurulumda yalnızca tray simgesi başlar.
; SCCM/Intune/BigFix gibi araçlar kurulumu SYSTEM olarak çalıştırır. Bu durumda
; "asıl kullanıcı" da SYSTEM'dir; runasoriginaluser ajanı oturum 0'da görünmez bir
; kopya olarak başlatıyordu. SYSTEM kurulumunda ajan, açık kullanıcı oturumlarının
; her birinde o oturumun kullanıcısı olarak başlatılır (--start-in-user-sessions);
; güncelleme öncesinde kapatılan ajanlar böylece hemen geri gelir.
Filename: "{app}\{#MyAppExeName}"; Parameters: "--show"; Flags: nowait runasoriginaluser; Check: (not WizardSilent) and (not IsSystemAccount)
Filename: "{app}\{#MyAppExeName}"; Flags: nowait runasoriginaluser; Check: WizardSilent and (not IsSystemAccount)
Filename: "{app}\{#MyAppExeName}"; Parameters: "--start-in-user-sessions"; StatusMsg: "BerTool kullanıcı oturumlarında başlatılıyor..."; Flags: runhidden waituntilterminated; Check: IsSystemAccount

[UninstallRun]
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""{#MyAppTaskName}"" /F"; Flags: runhidden; RunOnceId: "DeleteBitLockerCacheTask"
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM {#MyAppExeName}"; Flags: runhidden; RunOnceId: "StopBerToolTrayAgent"

[UninstallDelete]
; {commonappdata}\BerTool altındaki agent-settings.json kullanıcı verisidir;
; kaldırma sırasında silinmez. Yalnızca kısayollar ve boş klasörler temizlenir.
Type: filesandordirs; Name: "{commonprograms}\BerTool"
Type: filesandordirs; Name: "{userprograms}\BerTool"
; Yalnizca istemciye ait kesin adlar temizlenir. "BerTool*.lnk" gibi joker
; desenler sunucunun "BerTool Sunucu.lnk" kisayolunu da siliyordu.
Type: files; Name: "{commondesktop}\BerTool.lnk"
Type: files; Name: "{userdesktop}\BerTool.lnk"
Type: files; Name: "{commonstartup}\BerTool.lnk"
Type: files; Name: "{userstartup}\BerTool.lnk"
Type: dirifempty; Name: "{commonappdata}\BerTool"
Type: dirifempty; Name: "{commonappdata}\BerToolUninstallBackup"

[Code]
function ValidateAgentParameters(): String; forward;

function GetFileAttributesW(lpFileName: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';

// Sessiz kurulumda (/SUPPRESSMSGBOXES) gösterilmeyen, ama kurulum günlüğüne
// (/LOG) her zaman yazılan hata bildirimi. Eskiden MsgBox kullanıldığından
// SYSTEM olarak sessiz çalışan dağıtımda görünmez bir pencere kurulumu
// sonsuza kadar bekletiyordu.
procedure ReportError(const Message: string);
begin
  Log('HATA: ' + Message);
  SuppressibleMsgBox(Message, mbError, MB_OK, IDOK);
end;

function IsSystemAccount(): Boolean;
var
  UserName: string;
begin
  UserName := GetUserNameString();
  Result :=
    (CompareText(UserName, 'SYSTEM') = 0) or
    ((Length(UserName) > 0) and (UserName[Length(UserName)] = '$'));
end;

procedure StopAgentProcess();
var
  ResultCode: Integer;
begin
  Exec(
    ExpandConstant('{sys}\taskkill.exe'),
    '/F /IM {#MyAppExeName}',
    '',
    SW_HIDE,
    ewWaitUntilTerminated,
    ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  // Ajan ayar parametreleri dosyalar kopyalanmadan önce doğrulanır. Eskiden
  // doğrulama kurulumdan sonra yapılıyor; hatalı parametrede kurulum "başarılı"
  // (çıkış kodu 0) bitiyor ama ayar yazılmıyordu. Artık kurulum hiçbir şey
  // değiştirmeden durur ve çıkış kodu 7 ile hatayı bildirir.
  Result := ValidateAgentParameters();
  if Result <> '' then
  begin
    Log('HATA: ' + Result);
    Exit;
  end;

  // Eski ajan çalışıyorsa dosyaları kilitlemesini engelle.
  StopAgentProcess();
end;

function TrimTrailingSlashes(const Value: string): string;
var
  ResultValue: string;
begin
  ResultValue := Trim(Value);
  while (Length(ResultValue) > 0) and (ResultValue[Length(ResultValue)] = '/') do
    Delete(ResultValue, Length(ResultValue), 1);
  Result := ResultValue;
end;

function JsonEscape(const Value: string): string;
var
  Index: Integer;
  Character: Char;
begin
  Result := '';
  for Index := 1 to Length(Value) do
  begin
    Character := Value[Index];
    if Character = '"' then
      Result := Result + '\"'
    else if Character = '\' then
      Result := Result + '\\'
    else if Character = #13 then
      Result := Result + '\r'
    else if Character = #10 then
      Result := Result + '\n'
    else if Ord(Character) < 32 then
      Result := Result + '\u' + Format('%.4x', [Ord(Character)])
    else
      Result := Result + Character;
  end;
end;

function ExtractHttpHost(const Value: string): string;
var
  LowerValue: string;
  Tail: string;
  CutPos: Integer;
  Index: Integer;
begin
  Result := '';
  LowerValue := Lowercase(Trim(Value));

  if Pos('http://', LowerValue) <> 1 then
    Exit;

  Tail := Copy(LowerValue, 8, Length(LowerValue));

  // IPv6 adresleri köşeli parantez içinde gelir; bağlantı noktası ayrımı
  // köşeli parantezden sonra yapılır.
  if Length(Tail) > 0 then
  begin
    if Tail[1] = '[' then
    begin
      CutPos := Pos(']', Tail);
      if CutPos > 0 then
        Result := Copy(Tail, 1, CutPos)
      else
        Result := Tail;
      Exit;
    end;
  end;

  CutPos := Length(Tail) + 1;
  Index := 1;
  while Index <= Length(Tail) do
  begin
    if (Tail[Index] = '/') or (Tail[Index] = ':') or
       (Tail[Index] = '?') or (Tail[Index] = '#') then
    begin
      CutPos := Index;
      Index := Length(Tail) + 1;
    end
    else
      Index := Index + 1;
  end;

  Result := Copy(Tail, 1, CutPos - 1);
end;

function IsLoopbackHost(const Host: string): Boolean;
begin
  Result :=
    (Host = 'localhost') or
    (Host = '127.0.0.1') or
    (Host = '[::1]');
end;

function IsLoopbackHttpUrl(const Value: string): Boolean;
begin
  Result := IsLoopbackHost(ExtractHttpHost(Value));
end;

function IsInsecureLanUrl(const Value: string): Boolean;
var
  LowerValue: string;
begin
  LowerValue := Lowercase(Trim(Value));
  Result :=
    (Pos('http://', LowerValue) = 1) and
    (not IsLoopbackHttpUrl(LowerValue));
end;

function ExtractServerUrl(const Json: string): string;
var
  KeyPos: Integer;
  ColonPos: Integer;
  QuoteStart: Integer;
  QuoteEnd: Integer;
  Tail: string;
begin
  Result := '';
  KeyPos := Pos('"serverurl"', Lowercase(Json));
  if KeyPos = 0 then
    Exit;

  Tail := Copy(Json, KeyPos + Length('"serverUrl"'), Length(Json));
  ColonPos := Pos(':', Tail);
  if ColonPos = 0 then
    Exit;

  Tail := Copy(Tail, ColonPos + 1, Length(Tail));
  QuoteStart := Pos('"', Tail);
  if QuoteStart = 0 then
    Exit;

  Tail := Copy(Tail, QuoteStart + 1, Length(Tail));
  QuoteEnd := Pos('"', Tail);
  if QuoteEnd = 0 then
    Exit;

  Result := Trim(Copy(Tail, 1, QuoteEnd - 1));
end;

procedure HardenAgentSettingsFile(const SettingsPath: string);
var
  ResultCode: Integer;
  AclArguments: string;
begin
  // Ayarlar dosyası yalnızca SYSTEM ve Administrators tarafından yazılabilir,
  // standart kullanıcılar (tray ajanı) yalnızca okuyabilir olmalıdır.
  AclArguments :=
    '"' + SettingsPath + '" /inheritance:r' +
    ' /grant:r "*S-1-5-18:(F)"' +
    ' "*S-1-5-32-544:(F)"' +
    ' "*S-1-5-32-545:(R)"';

  if (not Exec(
        ExpandConstant('{sys}\icacls.exe'),
        AclArguments,
        '',
        SW_HIDE,
        ewWaitUntilTerminated,
        ResultCode)) or (ResultCode <> 0) then
  begin
    ReportError(
      'Ajan ayar dosyasının izinleri sıkılaştırılamadı. ' +
      'Dosyayı yalnızca yöneticilerin değiştirebildiğinden emin olun:' + #13#10 +
      SettingsPath);
  end;
end;

// Komutu görünmez çalıştırır; yalnızca çıkış kodu 0 ise True döner.
function RunSystemTool(const FileName, Arguments: string): Boolean;
var
  ResultCode: Integer;
begin
  Result :=
    Exec(ExpandConstant('{sys}\') + FileName, Arguments, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and
    (ResultCode = 0);
end;

function IsReparsePoint(const Path: string): Boolean;
begin
  Result := FileOrDirExists(Path) and ((GetFileAttributesW(Path) and $400) <> 0);
end;

// Dosya veya klasörün sahibi SYSTEM ya da Administrators mı. Standart kullanıcı
// ProgramData altında klasör ve dosya açabilir ama bu sahipliği veremez.
function HasTrustedOwner(const Path: string): Boolean;
begin
  Result := RunSystemTool(
    'WindowsPowerShell\v1.0\powershell.exe',
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' +
    '$owner = (Get-Acl -LiteralPath ''' + Path + ''').GetOwner([Security.Principal.SecurityIdentifier]).Value; ' +
    'if (@(''S-1-5-18'', ''S-1-5-32-544'') -contains $owner) { exit 0 } else { exit 3 }"');
end;

// ProgramData altındaki klasörü SYSTEM/Administrators tam yetki, Users okuma
// olacak şekilde kilitler. İzin eklemek yetmez: klasörü kurulumdan önce standart
// bir kullanıcı oluşturduysa sahibi odur ve izinleri geri değiştirebilir; klasör
// başka yere yönlendirilmiş de olabilir. Bu yüzden önce sahiplik alınır,
// içindekilerin özel izinleri de sıfırlanır.
procedure SecureDataDirectory(const Directory: string);
begin
  if IsReparsePoint(Directory) then
  begin
    Log('UYARI: Klasör bir bağlantı noktası, kaldırılıyor: ' + Directory);
    if not RemoveDir(Directory) then
      Log('UYARI: Bağlantı noktası kaldırılamadı: ' + Directory);
  end;

  ForceDirectories(Directory);
  RunSystemTool('takeown.exe', '/F "' + Directory + '" /A');
  RunSystemTool('icacls.exe', '"' + Directory + '" /reset /L /Q');
  if not RunSystemTool(
    'icacls.exe',
    '"' + Directory + '" /inheritance:r' +
    ' /grant:r "*S-1-5-18:(OI)(CI)(F)"' +
    ' "*S-1-5-32-544:(OI)(CI)(F)"' +
    ' "*S-1-5-32-545:(OI)(CI)(RX)"') then
    Log('UYARI: Klasör izinleri sıkılaştırılamadı: ' + Directory);

  // Klasör boşsa bu iki komut hata döndürür; önemsizdir.
  RunSystemTool('takeown.exe', '/F "' + Directory + '\*" /A');
  RunSystemTool('icacls.exe', '"' + Directory + '\*" /reset /T /C /L /Q');
end;

procedure HardenAgentDataDirectory();
var
  SettingsPath: string;
begin
  // İlk kurulumdan önce standart bir kullanıcının bıraktığı ayar dosyası, ajanı
  // başka bir sunucuya yönlendirebilirdi; kullanılmaz, yanına taşınır. Mevcut
  // kurulum güncellenirken dosya korunur.
  SettingsPath := ExpandConstant('{commonappdata}\BerTool\agent-settings.json');
  if FileExists(SettingsPath) and
     (not FileExists(ExpandConstant('{app}\{#MyAppExeName}'))) and
     (IsReparsePoint(SettingsPath) or (not HasTrustedOwner(SettingsPath))) then
  begin
    Log('UYARI: Yönetici tarafından oluşturulmamış ajan ayar dosyası kullanılmadı: ' + SettingsPath);
    DeleteFile(SettingsPath + '.guvenilmeyen');
    if not RenameFile(SettingsPath, SettingsPath + '.guvenilmeyen') then
      DeleteFile(SettingsPath);
  end;

  SecureDataDirectory(ExpandConstant('{commonappdata}\BerTool'));
end;

function GetAgentBackupDir(): string;
begin
  Result := ExpandConstant('{commonappdata}\BerToolUninstallBackup');
end;

procedure BackupAgentFile(const FileName: string);
var
  SourcePath: string;
  BackupPath: string;
begin
  SourcePath := ExpandConstant('{commonappdata}\BerTool\') + FileName;
  BackupPath := GetAgentBackupDir() + '\' + FileName;

  if not FileExists(SourcePath) then
  begin
    if FileExists(BackupPath) then
      DeleteFile(BackupPath);
    Exit;
  end;

  if not CopyFile(SourcePath, BackupPath, False) then
    Exit;

  if FileName = 'agent-settings.json' then
    HardenAgentSettingsFile(BackupPath);
end;

procedure BackupAgentData();
begin
  // Klasör varsayılan izinlerle açılırsa standart kullanıcı içine dosya
  // bırakabilir; bir sonraki kurulum bunları geri yüklerdi.
  SecureDataDirectory(GetAgentBackupDir());
  BackupAgentFile('agent-settings.json');
  BackupAgentFile('bitlocker-cache.json');
end;

procedure RestoreAgentFile(const FileName: string);
var
  BackupPath: string;
  TargetPath: string;
begin
  BackupPath := GetAgentBackupDir() + '\' + FileName;
  TargetPath := ExpandConstant('{commonappdata}\BerTool\') + FileName;
  if (not FileExists(BackupPath)) or FileExists(TargetPath) then
    Exit;

  if IsReparsePoint(GetAgentBackupDir()) or IsReparsePoint(BackupPath) or
     (not HasTrustedOwner(GetAgentBackupDir())) or (not HasTrustedOwner(BackupPath)) then
  begin
    Log('UYARI: Yönetici tarafından oluşturulmamış yedek geri yüklenmedi: ' + BackupPath);
    Exit;
  end;

  CopyFile(BackupPath, TargetPath, False);
end;

procedure RestoreAgentData();
var
  SettingsPath: string;
begin
  SettingsPath := ExpandConstant('{commonappdata}\BerTool\agent-settings.json');
  ForceDirectories(ExpandConstant('{commonappdata}\BerTool'));
  RestoreAgentFile('agent-settings.json');
  RestoreAgentFile('bitlocker-cache.json');

  if FileExists(SettingsPath) then
    HardenAgentSettingsFile(SettingsPath);
end;

// Ayar dosyasını yalnızca doğrulama için okur. UTF-8 (BOM'lu/BOM'suz) ve
// UTF-16 (Windows PowerShell 5.1'in Out-File varsayılanı) desteklenir;
// 1.5.0 UTF-16 dosyaları kabul ediyordu ve ajan da (BOM'dan) okuyabiliyor.
// Alan adları ve adres ASCII olduğundan UTF-16'da sıfır baytları atmak
// denetim için yeterlidir; dosya ajana olduğu gibi kopyalanır.
function ReadTextFile(const FileName: string; var Content: string): Boolean;
var
  Raw: AnsiString;
begin
  Content := '';
  Result := LoadStringFromFile(FileName, Raw);
  if not Result then
    Exit;

  if (Length(Raw) >= 2) and
     (((Ord(Raw[1]) = $FF) and (Ord(Raw[2]) = $FE)) or
      ((Ord(Raw[1]) = $FE) and (Ord(Raw[2]) = $FF))) then
  begin
    Delete(Raw, 1, 2);
    Content := String(Raw);
    StringChangeEx(Content, #0, '', True);
  end
  else
  begin
    if (Length(Raw) >= 3) and (Ord(Raw[1]) = $EF) and (Ord(Raw[2]) = $BB) and (Ord(Raw[3]) = $BF) then
      Delete(Raw, 1, 3);
    Content := String(Raw);
  end;
end;

// Kurulum parametrelerini dosyalar kopyalanmadan önce doğrular. Boş dönüş:
// parametre yok veya geçerli. Dolu dönüş: kurulumu durduran hata mesajı.
function ValidateAgentParameters(): String;
var
  ServerUrl: string;
  ApiKey: string;
  SettingsSource: string;
  SettingsContent: string;
  ConfiguredServerUrl: string;
begin
  Result := '';
  ServerUrl := Trim(ExpandConstant('{param:SERVERURL|}'));
  ApiKey := Trim(ExpandConstant('{param:APIKEY|}'));
  SettingsSource := Trim(ExpandConstant('{param:AGENTSETTINGSFILE|}'));

  if (ServerUrl = '') and (ApiKey = '') and (SettingsSource = '') then
    Exit;

  if SettingsSource <> '' then
  begin
    SettingsSource := ExpandConstant(SettingsSource);
    if not FileExists(SettingsSource) then
    begin
      Result := 'Belirtilen ajan ayar dosyası bulunamadı:' + #13#10 + SettingsSource;
      Exit;
    end;

    if not ReadTextFile(SettingsSource, SettingsContent) then
    begin
      Result := 'Belirtilen ajan ayar dosyası okunamadı:' + #13#10 + SettingsSource;
      Exit;
    end;

    // Tam JSON ayrıştırması yapılmaz; ajanın raporlama için ihtiyaç duyduğu
    // alanların varlığı kontrol edilir. Eskiden dosya hiç denetlenmeden
    // kopyalanıyor, hatalı dosyada raporlama sessizce kapalı kalıyordu.
    if (Pos('{', SettingsContent) = 0) or
       (Pos('"serverurl"', Lowercase(SettingsContent)) = 0) or
       (Pos('"apikey"', Lowercase(SettingsContent)) = 0) then
    begin
      Result :=
        'Ajan ayar dosyası geçerli görünmüyor; "serverUrl" ve "apiKey" alanlarını içeren ' +
        'bir JSON nesnesi olmalıdır:' + #13#10 + SettingsSource;
      Exit;
    end;

    ConfiguredServerUrl := ExtractServerUrl(SettingsContent);
    if (ConfiguredServerUrl <> '') and IsInsecureLanUrl(ConfiguredServerUrl) then
    begin
      Result :=
        'Ajan ayar dosyası yerel ağa açık bir HTTP sunucu adresi içeriyor:' + #13#10 +
        ConfiguredServerUrl + #13#10 + #13#10 +
        'Güvenlik nedeniyle uzak sunucular için HTTPS zorunludur. ' +
        'Dosyadaki serverUrl değerini HTTPS olarak güncelleyin.';
    end;

    Exit;
  end;

  if (ServerUrl = '') or (ApiKey = '') then
  begin
    Result :=
      'Sunucu raporlaması için /SERVERURL ve /APIKEY parametreleri birlikte ' +
      'verilmelidir. Alternatif olarak /AGENTSETTINGSFILE kullanılabilir.';
    Exit;
  end;

  ServerUrl := TrimTrailingSlashes(ServerUrl);
  if (Lowercase(Copy(ServerUrl, 1, 7)) <> 'http://') and
     (Lowercase(Copy(ServerUrl, 1, 8)) <> 'https://') then
  begin
    Result := 'Sunucu adresi http:// veya https:// ile başlamalıdır:' + #13#10 + ServerUrl;
    Exit;
  end;

  if IsInsecureLanUrl(ServerUrl) then
  begin
    Result :=
      'Güvenlik nedeniyle yerel ağa açık bir HTTP sunucu adresi kullanılamaz: ' +
      ServerUrl + #13#10 + #13#10 +
      'Yerel olmayan sunucular için HTTPS adresi kullanın. ' +
      'Yalnızca bu makinede çalışan sunucu için http://127.0.0.1 veya ' +
      'http://localhost kullanılabilir.';
  end;
end;

procedure ConfigureAgentReporting();
var
  ServerUrl: string;
  ApiKey: string;
  SettingsSource: string;
  SettingsDirectory: string;
  SettingsPath: string;
  JsonLines: TArrayOfString;
begin
  ServerUrl := Trim(ExpandConstant('{param:SERVERURL|}'));
  ApiKey := Trim(ExpandConstant('{param:APIKEY|}'));
  SettingsSource := Trim(ExpandConstant('{param:AGENTSETTINGSFILE|}'));

  // Parametreler PrepareToInstall'da doğrulandı; buraya yalnızca geçerli
  // parametrelerle veya parametresiz gelinir.
  if (ServerUrl = '') and (ApiKey = '') and (SettingsSource = '') then
    Exit;

  SettingsDirectory := ExpandConstant('{commonappdata}\BerTool');
  SettingsPath := SettingsDirectory + '\agent-settings.json';
  ForceDirectories(SettingsDirectory);

  if SettingsSource <> '' then
  begin
    SettingsSource := ExpandFileName(ExpandConstant(SettingsSource));
    if CompareText(SettingsSource, SettingsPath) = 0 then
      Exit;

    // Dosya üzerine yazmak yerine yeniden oluşturulur; eski sahip, özel izin
    // veya bağlantı yeni ayara taşınmaz.
    DeleteFile(SettingsPath);
    if not CopyFile(SettingsSource, SettingsPath, False) then
    begin
      ReportError('Ajan ayar dosyası kopyalanamadı:' + #13#10 + SettingsSource);
      Exit;
    end;

    HardenAgentSettingsFile(SettingsPath);
    Exit;
  end;

  ServerUrl := TrimTrailingSlashes(ServerUrl);
  DeleteFile(SettingsPath);

  SetArrayLength(JsonLines, 6);
  JsonLines[0] := '{';
  JsonLines[1] := '  "enabled": true,';
  JsonLines[2] := '  "serverUrl": "' + JsonEscape(ServerUrl) + '",';
  JsonLines[3] := '  "apiKey": "' + JsonEscape(ApiKey) + '",';
  JsonLines[4] := '  "reportIntervalSeconds": 300';
  JsonLines[5] := '}';

  if not SaveStringsToUTF8File(SettingsPath, JsonLines, False) then
  begin
    ReportError('Ajan ayar dosyası yazılamadı:' + #13#10 + SettingsPath);
    Exit;
  end;

  HardenAgentSettingsFile(SettingsPath);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  // [Run] bölümü (BitLocker cache, görev kaydı ve ajanın başlatılması)
  // ssPostInstall'dan ÖNCE çalışır. Ayarlar eskiden ssPostInstall'da
  // yazıldığından temiz kurulumda ajan /SERVERURL ve /APIKEY ayarı henüz
  // yokken başlıyor, ayarları yalnızca açılışta okuduğu için bir sonraki
  // oturuma kadar raporlama yapmıyordu. Bu adımlar uygulama dosyalarına
  // bağlı olmadığından dosyalar kopyalanmadan önce yapılır; parametreler
  // PrepareToInstall'da doğrulanmıştır.
  if CurStep = ssInstall then
  begin
    HardenAgentDataDirectory();
    RestoreAgentData();
    ConfigureAgentReporting();
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    // Ayar ve önbellek dosyaları kopyalanmadan önce ajanı durdur.
    StopAgentProcess();
    BackupAgentData();
  end;
end;

