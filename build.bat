@echo off
rem Local test build (releases are built automatically by GitHub Actions).
cd /d "%~dp0"
"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /main:DeckHost /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.Xml.dll /r:System.Core.dll /out:"plugin\com.adam.halight.sdPlugin\AdamDeck.exe" src\*.cs
if errorlevel 1 (echo BUILD FAILED) else (echo Built plugin\com.adam.halight.sdPlugin\AdamDeck.exe)
pause
