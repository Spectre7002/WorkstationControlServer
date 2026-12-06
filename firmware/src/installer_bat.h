#pragma once

// Автоматически синхронизировано с scripts/Download_WorkstationControlServer.bat
static const char INSTALLER_BAT_CONTENT[] = R"BAT(@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
title WorkstationControlServer — Загрузка последнего релиза

echo === WorkstationControlServer — Установщик последнего релиза ===
echo.

set "TMP_DIR=%TEMP%\wcs_dl_%RANDOM%"
mkdir "%TMP_DIR%" >nul 2>&1
set "WCS_DIR_F=%TMP_DIR%\dir.txt"
set "WCS_HTML_F=%TMP_DIR%\assets.html"
set "WCS_URL_F=%TMP_DIR%\asset.txt"

echo [1/4] Выбор папки для установки...
powershell.exe -NoProfile -STA -Command ^
    "Add-Type -AssemblyName System.Windows.Forms,System.Drawing; " ^
    "$o=New-Object System.Windows.Forms.Form -Property @{TopMost=$true;StartPosition='Manual';Size='1,1';Location='-32000,-32000'}; " ^
    "$o.Show();$o.Activate(); " ^
    "$d=New-Object System.Windows.Forms.OpenFileDialog -Property @{Title='Выберите папку установки';ValidateNames=$false;CheckFileExists=$false;CheckPathExists=$true;FileName='Выбрать эту папку';Filter='Папки|*.wcs'}; " ^
    "if($d.ShowDialog($o)-eq'OK'){$p=[IO.Path]::GetDirectoryName($d.FileName);if($p.Length -gt 3){$p=$p.TrimEnd('\')};[IO.File]::WriteAllText($env:WCS_DIR_F,$p,[Text.UTF8Encoding]::new($false))}; " ^
    "$o.Dispose()"

if not exist "%WCS_DIR_F%" (
    echo [ОТМЕНА] Выбор папки отменён.
    rd /s /q "%TMP_DIR%" >nul 2>&1
    exit /b 0
)
set /p INSTALL_DIR=<"%WCS_DIR_F%"
if not defined INSTALL_DIR (
    rd /s /q "%TMP_DIR%" >nul 2>&1
    exit /b 0
)
if not exist "%INSTALL_DIR%" mkdir "%INSTALL_DIR%" >nul 2>&1

echo [2/4] Проверка последнего релиза на GitHub...
for /f "tokens=1,2" %%A in ('curl.exe -sIL -o nul -w "%%{http_code} %%{url_effective}" "https://github.com/Spectre7002/WorkstationControlServer/releases/latest"') do (
    set "HTTP_CODE=%%A"
    set "EFF_URL=%%B"
)
if not defined HTTP_CODE (
    echo [ОШИБКА] Нет подключения к интернету или сбой DNS.
    goto :fail
)
if not "%HTTP_CODE%"=="200" (
    if "%HTTP_CODE%"=="404" (
        echo [ОШИБКА] HTTP 404 — репозиторий приватный или в нём ещё нет опубликованных релизов.
    ) else (
        echo [ОШИБКА] HTTP %HTTP_CODE% — не удалось получить страницу последнего релиза.
    )
    goto :fail
)
if "%EFF_URL:/releases/tag/=%"=="%EFF_URL%" (
    echo [ОШИБКА] HTTP %HTTP_CODE% — в репозитории отсутствуют опубликованные релизы ^(%EFF_URL%^).
    goto :fail
)
for %%T in ("%EFF_URL:/=" "%") do set "TAG=%%~T"

echo [3/4] Поиск файла релиза %TAG%...
curl.exe -fsSL "https://github.com/Spectre7002/WorkstationControlServer/releases/expanded_assets/%TAG%" -o "%WCS_HTML_F%"
if errorlevel 1 (
    echo [ОШИБКА] Не удалось загрузить список файлов релиза %TAG%.
    goto :fail
)
powershell.exe -NoProfile -Command ^
    "$h=[IO.File]::ReadAllText($env:WCS_HTML_F); " ^
    "$ms=[regex]::Matches($h,'/Spectre7002/WorkstationControlServer/releases/download/[^\x22\x27\s<>]+')|ForEach-Object{$_.Value}; " ^
    "$p=($ms|Where-Object{$_ -match '\.(zip|exe)$'}|Select-Object -First 1); " ^
    "if(-not $p){$p=$ms|Select-Object -First 1}; " ^
    "if($p){[IO.File]::WriteAllText($env:WCS_URL_F,$p,[Text.UTF8Encoding]::new($false))}"

if not exist "%WCS_URL_F%" (
    echo [ОШИБКА] В релизе %TAG% не найдены файлы для скачивания в /releases/download/.
    goto :fail
)
set /p ASSET_REL=<"%WCS_URL_F%"
for %%F in ("%ASSET_REL:/=" "%") do set "ASSET_NAME=%%~F"
set "TARGET=%INSTALL_DIR%\%ASSET_NAME%"
if "%INSTALL_DIR:~-1%"=="\" set "TARGET=%INSTALL_DIR%%ASSET_NAME%"

echo   Версия : %TAG%
echo   Файл   : %ASSET_NAME%
echo   Папка  : %INSTALL_DIR%
echo.
echo [4/4] Скачивание...
curl.exe -L --fail -o "%TARGET%" "https://github.com%ASSET_REL%"
if errorlevel 1 (
    echo [ОШИБКА] Сбой при скачивании файла.
    del /f /q "%TARGET%" >nul 2>&1
    goto :fail
)

if /i "%ASSET_NAME:~-4%"==".zip" (
    echo Распаковка архива...
    set "WCS_ZIP_F=%TARGET%" & set "WCS_DST_F=%INSTALL_DIR%"
    pushd "%INSTALL_DIR%" && (tar.exe -xf "%TARGET%" 2>nul || powershell.exe -NoProfile -Command "Expand-Archive -LiteralPath $env:WCS_ZIP_F -DestinationPath $env:WCS_DST_F -Force") & popd
    if errorlevel 1 (
        echo [ОШИБКА] Не удалось распаковать архив.
        goto :fail
    )
    del /f /q "%TARGET%" >nul 2>&1
)
rd /s /q "%TMP_DIR%" >nul 2>&1

set "EXE_PATH="
for /r "%INSTALL_DIR%" %%E in (WorkstationControlServer.exe) do if not defined EXE_PATH if exist "%%E" set "EXE_PATH=%%E"
if not defined EXE_PATH if /i "%ASSET_NAME:~-4%"==".exe" if exist "%TARGET%" set "EXE_PATH=%TARGET%"

echo.
echo Установка завершена: %INSTALL_DIR%
echo [1] Запустить WorkstationControlServer.exe  [2] Открыть папку  [3] Выход
choice /c 123 /n /m "Выбор (1-3): "
if errorlevel 3 exit /b 0
if errorlevel 2 (start "" explorer.exe "%INSTALL_DIR%" & exit /b 0)
if defined EXE_PATH (for %%D in ("%EXE_PATH%") do start "" /D "%%~dpD" "%EXE_PATH%") else (start "" explorer.exe "%INSTALL_DIR%")
exit /b 0

:fail
rd /s /q "%TMP_DIR%" >nul 2>&1
pause
exit /b 1
)BAT";
