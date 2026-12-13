@echo off
setlocal EnableExtensions DisableDelayedExpansion
pushd "%~dp0" || exit /b 2
if not exist DesktopPreviewSmoke.exe goto :missing
if not exist revision.txt goto :missing
set "SKYBRIDGE_PREVIEW_AUDIO=playback"
if "%~1"=="--no-output" set "SKYBRIDGE_PREVIEW_AUDIO=no-output"
if not "%~1"=="" if not "%~1"=="--no-output" goto :usage
set "SKYBRIDGE_PREVIEW_RESULTS=%CD%\preview-%SKYBRIDGE_PREVIEW_AUDIO%-%RANDOM%-%RANDOM%.log"
if exist "%SKYBRIDGE_PREVIEW_RESULTS%" goto :missing
echo Testing local WinUI media previews with silent fixtures.
type revision.txt
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "$ErrorActionPreference = 'Stop'; $p = Start-Process -FilePath (Join-Path $PWD 'DesktopPreviewSmoke.exe') -WorkingDirectory $PWD -PassThru; try { if (-not $p.WaitForExit(180000)) { $p.Kill(); throw 'Preview timed out.' }; exit $p.ExitCode } finally { $p.Dispose() }"
set "result=%ERRORLEVEL%"
if not exist "%SKYBRIDGE_PREVIEW_RESULTS%" goto :missing
type "%SKYBRIDGE_PREVIEW_RESULTS%"
echo Report: "%SKYBRIDGE_PREVIEW_RESULTS%"
popd
exit /b %result%
:usage
echo Run CheckPlayback.cmd for playback or CheckPlayback.cmd --no-output for the disconnected case.
popd
exit /b 2
:missing
echo Use a new, writable directory and extract the entire preview test bundle before running.
popd
exit /b 2
