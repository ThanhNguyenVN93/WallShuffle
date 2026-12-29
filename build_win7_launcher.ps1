$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$exePath = Join-Path $root "src\WallShuffleWin7\bin\Release\net472\WallShuffle.exe"
if (-not (Test-Path $exePath)) { throw "Not found: $exePath. Build Release first." }

$distDir = Join-Path $root "publish"
New-Item -ItemType Directory -Path $distDir -Force | Out-Null
$outBat = Join-Path $distDir "WallShuffle-Win7-Setup.bat"

$bytes = [IO.File]::ReadAllBytes($exePath)
$b64 = [Convert]::ToBase64String($bytes, [Base64FormattingOptions]::InsertLineBreaks)

$header = @'
@echo off
setlocal EnableExtensions
title WallShuffle Win7 SP1 Setup & Launcher

set "APP_DIR=%LOCALAPPDATA%\WallShuffle"
set "APP_EXE=%APP_DIR%\WallShuffle.exe"
set "NEED_ADMIN=0"

:: 1. Kiem tra .NET Framework 4.8 (Release >= 528040)
set "NET_REL=0"
for /f "tokens=3" %%A in ('reg query "HKLM\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" /v Release 2^>nul ^| findstr /i "Release"') do set "NET_REL=%%A"
set /a NET_NUM=%NET_REL% 2>nul
if %NET_NUM% LSS 528040 set "NEED_ADMIN=1"

:: 2. Kiem tra TLS 1.2 (SchUseStrongCrypto & SCHANNEL Client)
reg query "HKLM\SOFTWARE\Microsoft\.NETFramework\v4.0.30319" /v SchUseStrongCrypto 2>nul | findstr /i "0x1" >nul || set "NEED_ADMIN=1"
reg query "HKLM\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\Client" /v Enabled 2>nul | findstr /i "0x1" >nul || set "NEED_ADMIN=1"

if "%NEED_ADMIN%"=="0" goto :RUN_APP

:: Xin quyen UAC Admin neu chua du dieu kien
net session >nul 2>&1
if %errorlevel% NEQ 0 (
    echo [*] Can quyen Administrator de bat TLS 1.2 va cai .NET Framework 4.8...
    set "WS_SELF=%~f0"
    powershell -NoProfile -Command "Start-Process -FilePath $env:WS_SELF -Verb RunAs" >nul 2>&1
    if %errorlevel% NEQ 0 (
        echo [!] Khong xin duoc quyen Administrator (UAC bi tu choi).
        pause
        exit /b 1
    )
    exit /b 0
)

echo [*] Dang bat TLS 1.2 cho Windows 7 SP1...
reg add "HKLM\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\Client" /v Enabled /t REG_DWORD /d 1 /f >nul
reg add "HKLM\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\Client" /v DisabledByDefault /t REG_DWORD /d 0 /f >nul
reg add "HKLM\SOFTWARE\Microsoft\.NETFramework\v4.0.30319" /v SchUseStrongCrypto /t REG_DWORD /d 1 /f >nul
reg add "HKLM\SOFTWARE\Microsoft\.NETFramework\v4.0.30319" /v SystemDefaultTlsVersions /t REG_DWORD /d 1 /f >nul
reg add "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings\WinHttp" /v DefaultSecureProtocols /t REG_DWORD /d 2048 /f >nul
if exist "%SystemRoot%\SysWOW64" (
    reg add "HKLM\SOFTWARE\Wow6432Node\Microsoft\.NETFramework\v4.0.30319" /v SchUseStrongCrypto /t REG_DWORD /d 1 /f >nul
    reg add "HKLM\SOFTWARE\Wow6432Node\Microsoft\.NETFramework\v4.0.30319" /v SystemDefaultTlsVersions /t REG_DWORD /d 1 /f >nul
    reg add "HKLM\SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Internet Settings\WinHttp" /v DefaultSecureProtocols /t REG_DWORD /d 2048 /f >nul
)

:: Re-check .NET 4.8
set "NET_REL=0"
for /f "tokens=3" %%A in ('reg query "HKLM\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" /v Release 2^>nul ^| findstr /i "Release"') do set "NET_REL=%%A"
set /a NET_NUM=%NET_REL% 2>nul
if %NET_NUM% GEQ 528040 goto :RUN_APP

echo [*] Chua co .NET Framework 4.8. Dang chuan bi cai dat...
set "CACHE_DIR=%LOCALAPPDATA%\WallShuffle\.setup"
if not exist "%CACHE_DIR%" mkdir "%CACHE_DIR%"
attrib +h "%CACHE_DIR%" >nul 2>&1
set "INST=%CACHE_DIR%\NDP48-Setup.exe"

if exist "%~dp0ndp48-x86-x64-allos-enu.exe" (
    copy /y "%~dp0ndp48-x86-x64-allos-enu.exe" "%INST%" >nul
) else if exist "%~dp0NDP48-Web.exe" (
    copy /y "%~dp0NDP48-Web.exe" "%INST%" >nul
) else (
    echo [*] Dang tai .NET Framework 4.8 Web Installer vao thu muc an AppData...
    bitsadmin /transfer "DotNet48" /download /priority high "https://go.microsoft.com/fwlink/?LinkId=2088631" "%INST%" >nul 2>&1
    if not exist "%INST%" (
        powershell -NoProfile -Command "try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]3072 } catch {}; (New-Object Net.WebClient).DownloadFile('https://go.microsoft.com/fwlink/?LinkId=2088631', $env:INST)"
    )
)

if not exist "%INST%" (
    echo [!] Khong tim thay hoac khong tai duoc bo cai .NET 4.8.
    echo     Hay chep file ndp48-x86-x64-allos-enu.exe vao cung thu muc voi file .bat nay.
    pause
    exit /b 1
)

echo [*] Dang kiem tra chu ky so Microsoft cua bo cai .NET 4.8...
powershell -NoProfile -Command "$ErrorActionPreference = 'Stop'; $s = Get-AuthenticodeSignature -LiteralPath $env:INST; if ($s.Status -ne 'Valid' -or $s.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') { exit 1 }" >nul 2>&1
if %errorlevel% NEQ 0 (
    echo [!] Bo cai .NET 4.8 khong hop le hoac khong co chu ky so Microsoft! Huy cai dat.
    del /q "%INST%" >nul 2>&1
    pause
    exit /b 1
)

echo [*] Dang cai .NET Framework 4.8 (vui long cho)...
"%INST%" /passive /norestart
set "RC=%errorlevel%"
if "%RC%"=="3010" (
    rmdir /s /q "%CACHE_DIR%" >nul 2>&1
    echo.
    echo [!] Da cai xong .NET 4.8 nhung Windows yeu cau KHOI DONG LAI MAY (3010).
    echo     Hay khoi dong lai VMware roi chay lai file nay.
    pause
    exit /b 3010
)
if "%RC%" NEQ "0" (
    echo [!] Cai dat .NET 4.8 that bai (Ma loi: %RC%).
    pause
    exit /b %RC%
)
rmdir /s /q "%CACHE_DIR%" >nul 2>&1

:: Kiem tra lai lan cuoi truoc khi giai nen va chay exe
set "NET_REL=0"
for /f "tokens=3" %%A in ('reg query "HKLM\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" /v Release 2^>nul ^| findstr /i "Release"') do set "NET_REL=%%A"
set /a NET_NUM=%NET_REL% 2>nul
if %NET_NUM% LSS 528040 (
    echo [!] .NET 4.8 chua san sang. Hay khoi dong lai may roi thu lai.
    pause
    exit /b 1
)

:RUN_APP
if not exist "%APP_DIR%" mkdir "%APP_DIR%"
if exist "%APP_EXE%" goto :LAUNCH_APP

echo [*] Dang giai nen WallShuffle...
set "WS_SELF=%~f0"
set "B64_TMP=%APP_DIR%\ws_b64_%RANDOM%.tmp"
powershell -NoProfile -Command "$lines = Get-Content -LiteralPath $env:WS_SELF; $i = [Array]::IndexOf($lines, '-----BEGIN CERTIFICATE-----'); $j = [Array]::IndexOf($lines, '-----END CERTIFICATE-----'); if ($i -ge 0 -and $j -gt $i) { Set-Content -LiteralPath $env:B64_TMP -Value $lines[$i..$j] -Encoding Ascii }"
certutil -f -decode "%B64_TMP%" "%APP_EXE%" >nul 2>&1
del /q "%B64_TMP%" >nul 2>&1

:LAUNCH_APP
if not exist "%APP_EXE%" (
    echo [!] Loi giai nen WallShuffle.exe.
    pause
    exit /b 1
)

start "" "%APP_EXE%"
exit /b 0

-----BEGIN CERTIFICATE-----
'@

$footer = "`r`n-----END CERTIFICATE-----`r`n"
$content = $header + "`r`n" + $b64 + $footer
[IO.File]::WriteAllText($outBat, $content, [Text.Encoding]::ASCII)
Write-Output "Generated: $outBat ($(([IO.FileInfo]$outBat).Length) bytes)"
