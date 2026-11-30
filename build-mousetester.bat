@echo off
cd /d "%~dp0"
echo Compilando o MouseTester... a saida completa vai para build-mousetester.log
echo.
dotnet build MouseTester\_build\MouseTester.csproj -c Release -o OUT\MouseTester > build-mousetester.log 2>&1
set ERR=%errorlevel%
findstr /i /c:" error " /c:"Build succeeded" /c:"FAILED" build-mousetester.log
echo.
if not "%ERR%"=="0" (
  echo ===== BUILD FALHOU - o log ficou em build-mousetester.log, avise o Claude =====
  pause
  exit /b 1
)
echo ===== BUILD OK - abrindo OUT\MouseTester\MouseTester.exe =====
start "" "OUT\MouseTester\MouseTester.exe"
pause
