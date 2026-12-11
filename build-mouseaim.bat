@echo off
setlocal
cd /d "%~dp0"
powershell.exe -NoProfile -File "%~dp0utils\Package-Noodle.ps1"
if errorlevel 1 (
  echo Falha ao gerar os pacotes. Seus perfis foram preservados.
  pause
  exit /b 1
)
echo Use o ZIP Atualizacao para manter os XMLs existentes.
pause
