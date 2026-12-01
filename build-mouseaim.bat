@echo off
setlocal
cd /d "%~dp0"

set "BUILD_DIR=OUT\ds4-noodle"
set "DIST_ROOT=OUT\dist"
set "DIST_DIR=%DIST_ROOT%\DS4Noodle"

echo Feche o DS4 Noodle antes (a pasta %BUILD_DIR% fica travada se ele estiver aberto).
echo Compilando... a saida completa vai para build-mouseaim.log
echo.
dotnet publish DS4Windows\DS4WinWPF.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained false -o %BUILD_DIR% > build-mouseaim.log 2>&1
set ERR=%errorlevel%
findstr /i /c:" error " /c:"Build succeeded" /c:"FAILED" build-mouseaim.log
echo.
if not "%ERR%"=="0" (
  echo ===== BUILD FALHOU - o log ficou em build-mouseaim.log, avise o Claude =====
  pause
  exit /b 1
)

rem ---- Pacote de distribuicao: copia limpa, sem perfis/logs/configs gerados ao usar o app ----
for /f "usebackq delims=" %%V in (`powershell -NoProfile -Command "([xml](Get-Content 'DS4Windows\DS4WinWPF.csproj')).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1"`) do set "VERSION=%%V"
if "%VERSION%"=="" set "VERSION=dev"
set "ZIP=%DIST_ROOT%\DS4Noodle_%VERSION%_x64.zip"

echo Montando pacote de distribuicao em %DIST_DIR% ...
if exist "%DIST_ROOT%" rmdir /s /q "%DIST_ROOT%"
robocopy "%BUILD_DIR%" "%DIST_DIR%" /E /NFL /NDL /NJH /NJS /NP ^
  /XD Logs Profiles ^
  /XF "Profiles.xml" "Auto Profiles.xml" "Actions.xml" "ControllerConfigs.xml" "OutputSlots.xml" "custom_exe_name.txt" "mouseaim_debug*.txt" "*.log" "*.pdb" >nul
if errorlevel 8 (
  echo ===== FALHA ao copiar arquivos para %DIST_DIR% =====
  pause
  exit /b 1
)
copy /y README.md "%DIST_DIR%\" >nul
copy /y LICENSE.txt "%DIST_DIR%\" >nul

rem ---- Configuracao padrao que vai junto: seu perfil Default e suas Special Actions ----
rem Profiles.xml + "Auto Profiles.xml" fazem o app abrir direto em modo portatil (sem o
rem assistente de primeira execucao, que recriaria o Default.xml por cima do seu).
if not exist "%DIST_DIR%\Profiles" mkdir "%DIST_DIR%\Profiles"
for %%F in ("Profiles\Default.xml" "Actions.xml" "Profiles.xml" "Auto Profiles.xml") do (
  if exist "%BUILD_DIR%\%%~F" (
    copy /y "%BUILD_DIR%\%%~F" "%DIST_DIR%\%%~F" >nul
  ) else (
    echo AVISO: %BUILD_DIR%\%%~F nao existe - o pacote vai sem ele.
  )
)

powershell -NoProfile -Command "Compress-Archive -Path '%DIST_DIR%' -DestinationPath '%ZIP%' -Force"
if errorlevel 1 (
  echo ===== FALHA ao gerar %ZIP% =====
  pause
  exit /b 1
)

echo.
echo ===== BUILD OK =====
echo  Uso local ........: %BUILD_DIR%\DS4Noodle.exe  (seus perfis ficam aqui)
echo  Pasta limpa ......: %DIST_DIR%
echo  Zip p/ distribuir : %ZIP%
echo  Requisitos no PC de quem receber: .NET 8 Desktop Runtime x64 e ViGEmBus.
pause
