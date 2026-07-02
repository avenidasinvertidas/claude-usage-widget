@echo off
rem Compila o widget com o compilador C# embutido no Windows (.NET Framework 4.8).
rem Nao precisa de nenhum SDK instalado.
setlocal
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
cd /d "%~dp0"
"%CSC%" /nologo /target:winexe /out:ClaudeUsage.exe /win32manifest:app.manifest /win32icon:app.ico ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll ^
  Program.cs
if errorlevel 1 (
  echo.
  echo *** Erro de compilacao ***
  exit /b 1
)
echo OK: ClaudeUsage.exe criado.
endlocal
