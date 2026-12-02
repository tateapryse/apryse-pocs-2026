@echo off
setlocal
set "HERE=%~dp0"

rem Find the newest results folder that has a search index (folders are named yyyyMMdd-HHmmss).
set "LATEST="
for /f "delims=" %%d in ('dir /b /ad /o-n "%HERE%reports" 2^>nul') do (
  if not defined LATEST if exist "%HERE%reports\%%d\index.idx" set "LATEST=%HERE%reports\%%d"
)
if not defined LATEST (
  echo.
  echo  No search index yet. Double-click Run-Evaluation.bat first, then run this again.
  echo.
  pause
  exit /b 1
)

echo.
echo  ===============================================================
echo   LIVE SEARCH DEMO
echo   Documents: indexed in %LATEST%
echo.
echo   Type a search and press Enter. Examples:
echo       invoice            one word
echo       invoice total      both words on the same page
echo       "john smith"       exact phrase (keep the quotes)
echo       pay*               words starting with "pay"
echo.
echo   Highlighted copies of matching PDFs are saved in:
echo       %LATEST%\live-highlights
echo   Press Enter on an empty line to finish.
echo  ===============================================================
echo.
"%HERE%ApryseSearchEval.exe" repl --index "%LATEST%\index.idx" --top 10 --locate --annotate "%LATEST%\live-highlights"
echo.
pause
