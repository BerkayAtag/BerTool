# BerTool kurulum duman testi. Temiz ve yönetici yetkili bir Windows'ta
# (GitHub Actions windows-latest) iki setup dosyasını sessiz kurar, Programlar ve
# Özellikler kaydını (yayıncı, sürüm, simge), çalışan sunucuyu, ajan raporunu ve
# kaldırmayı doğrular. Sonuç dist\<sürüm>\installation-verification.json dosyasına yazılır.
#
# -Phase Install   : yalnızca kurar ve doğrular (sunucu ve tray ajanı çalışır kalır;
#                    ardından tests/e2e/scenarios.py gerçek ajanla çalıştırılabilir)
# -Phase Uninstall : kaldırır ve temizliği doğrular
# -Phase All       : ikisi birden (varsayılan)
param(
    [string]$Version = '1.7.0',
    [string]$ExpectedPublisher = "Berkay Ata$([char]0x011F)",
    [ValidateSet('All', 'Install', 'Uninstall')]
    [string]$Phase = 'All'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root "dist\$Version"
$serverSetup = Join-Path $dist "BerTool.Server.Setup-$Version.exe"
$clientSetup = Join-Path $dist "BerTool.Client.Setup-$Version.exe"
$results = New-Object System.Collections.Generic.List[object]

function Write-Diagnostics {
    # Hata ayıklama için kurulum ve sunucu günlüklerini CI çıktısına yaz.
    $logs = @(
        "$env:TEMP\bertool-server-setup.log",
        "$env:TEMP\bertool-client-setup.log",
        "$env:TEMP\bertool-client-planted.log",
        "$env:LOCALAPPDATA\BerToolServer\logs\server.out.log",
        "$env:LOCALAPPDATA\BerToolServer\logs\server.err.log",
        "$env:LOCALAPPDATA\BerTool\Logs\tray-agent.log"
    )
    foreach ($log in $logs) {
        if (Test-Path -LiteralPath $log) {
            Write-Host "----- $log -----"
            Get-Content -LiteralPath $log -Tail 40 | Write-Host
        }
    }
}

function Assert($condition, [string]$message) {
    if (-not $condition) { Write-Diagnostics; throw "DOĞRULAMA BAŞARISIZ: $message" }
    Write-Host "OK  $message"
}

function Get-UninstallEntry([string]$hive, [string]$displayName) {
    Get-ChildItem "${hive}:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall" -ErrorAction SilentlyContinue |
        Get-ItemProperty | Where-Object { $_.DisplayName -eq $displayName } | Select-Object -First 1
}

function Wait-Until([scriptblock]$condition, [int]$seconds, [string]$what) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if (& $condition) { return $true }
        Start-Sleep -Milliseconds 500
    }
    Write-Diagnostics
    throw "Zaman aşımı: $what"
}

function Invoke-Setup([string]$path, [string[]]$arguments) {
    # Start-Process -Wait sunucu gibi kalıcı alt süreçleri de bekler; yalnızca
    # kurulum sürecinin kendisi beklenir.
    $process = Start-Process -FilePath $path -ArgumentList $arguments -PassThru
    $process.WaitForExit()
    return $process.ExitCode
}

function Test-Entry($entry, [string]$component) {
    Assert ($null -ne $entry) "$component Programlar ve Özellikler kaydı var"
    Assert ($entry.Publisher -eq $ExpectedPublisher) "$component yayıncı '$($entry.Publisher)'"
    Assert ($entry.DisplayVersion -eq $Version) "$component sürüm $($entry.DisplayVersion)"
    Assert ($entry.DisplayIcon -like '*BerTool.ico') "$component simgesi BerTool.ico"
    Assert (Test-Path -LiteralPath $entry.DisplayIcon) "$component simge dosyası mevcut"
    $results.Add([pscustomobject]@{
        Component = $component
        DisplayName = $entry.DisplayName
        Publisher = $entry.Publisher
        Version = $entry.DisplayVersion
        DisplayIcon = $entry.DisplayIcon
    })
}

# Klasör veya dosya yalnızca SYSTEM/Administrators tarafından değiştirilebilmeli.
function Test-AdminOnlyWrite([string]$path) {
    $acl = Get-Acl -LiteralPath $path
    $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    if (@('S-1-5-18', 'S-1-5-32-544') -notcontains $owner) {
        Write-Host "    sahip: $owner ($path)"
        return $false
    }

    $write = [Security.AccessControl.FileSystemRights]'WriteData, AppendData, Delete, DeleteSubdirectoriesAndFiles, ChangePermissions, TakeOwnership'
    foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and
            @('S-1-5-18', 'S-1-5-32-544') -notcontains $rule.IdentityReference.Value -and
            ($rule.FileSystemRights -band $write)) {
            Write-Host "    yazma izni: $($rule.IdentityReference.Value) $($rule.FileSystemRights) ($path)"
            return $false
        }
    }
    return $true
}

# Kurulumdan önce standart bir kullanıcının bıraktığı klasör ve dosyayı taklit eder.
function New-PlantedFile([string]$directory, [string]$fileName) {
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    $file = Join-Path $directory $fileName
    Set-Content -LiteralPath $file -Value '{ "planted": true }' -Encoding UTF8
    foreach ($path in @($file, $directory)) {
        & icacls.exe $path /grant '*S-1-5-32-545:F' /Q | Out-Null
        & icacls.exe $path /setowner $env:USERNAME /Q | Out-Null
    }
}

if ($Phase -ne 'Uninstall') {
Assert (Test-Path $serverSetup) "sunucu setup dosyası bulundu"
Assert (Test-Path $clientSetup) "istemci setup dosyası bulundu"

# CI'da kod imzalama sertifikası tanımlıysa imzalar geçerli ve zaman damgalı olmalı.
if ($env:BERTOOL_EXPECT_SIGNED -eq '1') {
    foreach ($setup in @($serverSetup, $clientSetup)) {
        $signature = Get-AuthenticodeSignature -FilePath $setup
        Assert ($signature.Status -eq 'Valid') "$(Split-Path $setup -Leaf) imzası geçerli ($($signature.SignerCertificate.Subject))"
        Assert ($null -ne $signature.TimeStamperCertificate) "$(Split-Path $setup -Leaf) zaman damgalı"
    }
}

# --- Sunucu ---
$exit = Invoke-Setup $serverSetup @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=$env:TEMP\bertool-server-setup.log")
Assert ($exit -eq 0) "sunucu kurulumu çıkış kodu 0"
Test-Entry (Get-UninstallEntry 'HKCU' 'BerTool Sunucu') 'Server'

Wait-Until { try { (Invoke-WebRequest 'http://127.0.0.1:5081/healthz' -UseBasicParsing).StatusCode -eq 200 } catch { $false } } 60 'sunucu /healthz' | Out-Null
Write-Host 'OK  sunucu http://127.0.0.1:5081 üzerinde çalışıyor'

$credentials = Join-Path $env:LOCALAPPDATA 'BerToolServer\data\bootstrap-credentials.txt'
Assert (Test-Path $credentials) "ilk giriş bilgileri dosyası oluştu"
$apiKeyLine = Get-Content -LiteralPath $credentials -Encoding UTF8 | Where-Object { $_ -match 'API anahtar' } | Select-Object -First 1
$apiKey = ($apiKeyLine -split ':\s*', 2)[1].Trim()
Assert ($apiKey.Length -ge 32) "ajan API anahtarı okundu"

# --- İstemci ---
# ProgramData altında standart kullanıcı da klasör açabilir; önceden bırakılmış
# içerik kullanılmamalı, klasörün sahipliği ve izinleri geri alınmalıdır.
$agentData = Join-Path $env:ProgramData 'BerTool'
$agentBackup = Join-Path $env:ProgramData 'BerToolUninstallBackup'
if (-not (Test-Path $agentData)) {
    New-PlantedFile $agentData 'agent-settings.json'
    New-PlantedFile $agentBackup 'agent-settings.json'
    $exit = Invoke-Setup $clientSetup @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=$env:TEMP\bertool-client-planted.log")
    Assert ($exit -eq 0) "önceden bırakılmış klasörle istemci kurulumu çıkış kodu 0"
    Assert (-not (Test-Path (Join-Path $agentData 'agent-settings.json'))) "yönetici dışında oluşturulmuş ajan ayarı ve yedeği kullanılmadı"
    Assert (Test-AdminOnlyWrite $agentData) "ajan veri klasörünü yalnızca yöneticiler değiştirebilir"
}

$exit = Invoke-Setup $clientSetup @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=$env:TEMP\bertool-client-setup.log", '/SERVERURL=http://127.0.0.1:5081', "/APIKEY=$apiKey")
Assert ($exit -eq 0) "istemci kurulumu çıkış kodu 0"
$clientEntry = Get-UninstallEntry 'HKLM' 'BerTool'
Test-Entry $clientEntry 'Client'

$agentExe = Join-Path $clientEntry.InstallLocation 'BerTool.TrayAgent.exe'
Assert (Test-Path $agentExe) "ajan Program Files altına kuruldu"
Assert ((Get-ItemProperty 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run').BerTool -like '*BerTool.TrayAgent.exe*') "Windows açılışında başlatma kaydı"
Assert ($null -ne (Get-ScheduledTask -TaskName 'BerTool BitLocker Cache' -ErrorAction SilentlyContinue)) "BitLocker cache görevi oluşturuldu"
Assert (Test-Path "$env:ProgramData\BerTool\agent-settings.json") "ajan sunucu ayarı yazıldı"
Assert (Test-AdminOnlyWrite $agentData) "güncelleme sonrası veri klasörünü yalnızca yöneticiler değiştirebilir"
Assert (Test-AdminOnlyWrite (Join-Path $agentData 'agent-settings.json')) "ajan ayarını yalnızca yöneticiler değiştirebilir"
Assert (Test-Path "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\BerTool.lnk") "Başlat menüsü kısayolu"

$report = Start-Process -FilePath $agentExe -ArgumentList '--report-once' -PassThru
$report.WaitForExit()
Assert ($report.ExitCode -eq 0) "ajan tek seferlik raporu sunucuya gönderdi"

$agentLog = Join-Path $env:LOCALAPPDATA 'BerTool\Logs\tray-agent.log'
if (Test-Path $agentLog) {
    $log = Get-Content -LiteralPath $agentLog -Raw -Encoding UTF8
    Assert (-not ($log -match 'GetEncryptionMethod')) "BitLocker WMI çağrısı hatasız"
}

# Sessiz kurulum ajanı tray kipinde başlatır; uçtan uca senaryolar bu süreci kullanır.
$trayStarted = $true
try {
    Wait-Until { $null -ne (Get-Process -Name 'BerTool.TrayAgent' -ErrorAction SilentlyContinue) } 30 'tray ajanı' | Out-Null
}
catch {
    $trayStarted = $false
}
Assert $trayStarted "kurulum tray ajanını başlattı"

$results | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dist 'installation-verification.json') -Encoding UTF8
Write-Host 'Kurulum doğrulamaları başarılı.'
}

if ($Phase -ne 'Install') {
# --- Kaldırma ---
$clientEntry = Get-UninstallEntry 'HKLM' 'BerTool'
Assert ($null -ne $clientEntry) "kaldırılacak istemci kaydı bulundu"
& (Join-Path $clientEntry.InstallLocation 'unins000.exe') /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
Wait-Until { $null -eq (Get-UninstallEntry 'HKLM' 'BerTool') } 120 'istemci kaldırma' | Out-Null
Assert ($null -eq (Get-ScheduledTask -TaskName 'BerTool BitLocker Cache' -ErrorAction SilentlyContinue)) "BitLocker görevi kaldırıldı"
Assert ($null -eq (Get-Process -Name 'BerTool.TrayAgent' -ErrorAction SilentlyContinue)) "tray ajanı kaldırmada durduruldu"
Assert (Test-Path "$env:ProgramData\BerTool\agent-settings.json") "ajan ayarı kaldırmada korundu"
Assert (Test-Path "$env:ProgramData\BerToolUninstallBackup\agent-settings.json") "ajan ayarı yedeklendi"
Assert (Test-AdminOnlyWrite "$env:ProgramData\BerToolUninstallBackup") "yedek klasörünü yalnızca yöneticiler değiştirebilir"
Assert (Test-AdminOnlyWrite "$env:ProgramData\BerToolUninstallBackup\agent-settings.json") "yedek ayarı yalnızca yöneticiler değiştirebilir"

$serverEntry = Get-UninstallEntry 'HKCU' 'BerTool Sunucu'
& (Join-Path $serverEntry.InstallLocation 'unins000.exe') /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
Wait-Until { $null -eq (Get-UninstallEntry 'HKCU' 'BerTool Sunucu') } 120 'sunucu kaldırma' | Out-Null
Assert ($null -eq (Get-Process -Name 'BerTool.Server' -ErrorAction SilentlyContinue)) "sunucu süreci durduruldu"
Assert (Test-Path (Join-Path $env:LOCALAPPDATA 'BerToolServer\data\server.json')) "sunucu verisi kaldırmada korundu"

Write-Host 'Kaldırma doğrulamaları başarılı.'
}
