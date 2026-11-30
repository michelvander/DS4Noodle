@echo off
cd /d "%~dp0"
echo Feche o DS4Windows antes (a pasta OUT\win-x64 fica travada se ele estiver aberto).
echo Compilando... a saida completa vai para build-mouseaim.log
echo.
dotnet publish DS4Windows\DS4WinWPF.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained false -o OUT\win-x64 > build-mouseaim.log 2>&1
set ERR=%errorlevel%
findstr /i /c:" error " /c:"Build succeeded" /c:"FAILED" build-mouseaim.log
echo.
if not "%ERR%"=="0" (
  echo ===== BUILD FALHOU - o log ficou em build-mouseaim.log, avise o Claude =====
  pause
  exit /b 1
)
echo ===== BUILD OK - abra OUT\win-x64-test\DS4Windows.exe =====
pause
