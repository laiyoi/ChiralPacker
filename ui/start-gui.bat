@echo off
setlocal
cd /d "%~dp0.."
if exist "src\ChiralPacker.Cli\bin\Release\net10.0\chiralpacker.exe" (
    "src\ChiralPacker.Cli\bin\Release\net10.0\chiralpacker.exe" ui %*
) else (
    dotnet run --project src\ChiralPacker.Cli\ChiralPacker.Cli.csproj -c Release -- ui %*
)
