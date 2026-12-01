@echo off
setlocal
for %%D in ("%~dp0." "%~dp0artifacts\app" "%~dp0Backup.App\bin\Release\net10.0-windows") do (
    if exist "%%~D\ReallyGoodRobocopy.exe" (
        start "" "%%~D\ReallyGoodRobocopy.exe"
        exit /b 0
    )
)
echo Build or publish ReallyGoodRobocopy.exe first. See README.md.
exit /b 1
