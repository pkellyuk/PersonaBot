@echo off
rem ===========================================================================
rem  Starts whisper-server for Automaton's voice input.
rem
rem  Automaton posts captured audio to http://localhost:8081/inference by
rem  default (Settings -> Voice Recognition -> Server URL to change it).
rem
rem  Set WHISPER_ROOT if your whisper.cpp checkout is in a different folder.
rem ===========================================================================

title Whisper Server

if not defined WHISPER_ROOT set "WHISPER_ROOT=%USERPROFILE%\dev\whisper.cpp"
set PORT=8081
set GPU_DEVICE=0
set THREADS=8

set BIN=%WHISPER_ROOT%\build\bin\Release\whisper-server.exe
set MODEL=%WHISPER_ROOT%\models\ggml-large-v3-turbo.bin
set VADMODEL=%WHISPER_ROOT%\models\ggml-silero-v5.1.2.bin

rem Domain vocabulary primed into the decoder. Most useful for proper nouns and
rem jargon the model otherwise mangles. Settings has a per-user equivalent.
set PROMPT=Automaton, Avalonia, MCP, whisper.cpp, Claude, ViewModel, async, await, repo, commit, branch, merge, refactor, nullable, endpoint.

if not exist "%BIN%" (
  echo ERROR: whisper-server.exe not found at:
  echo   %BIN%
  echo Build whisper.cpp first, or correct WHISPER_ROOT at the top of this file.
  pause
  exit /b 1
)

if not exist "%MODEL%" (
  echo ERROR: model not found at:
  echo   %MODEL%
  echo Download it with:
  echo   cd /d %WHISPER_ROOT%\models ^&^& .\download-ggml-model.cmd large-v3-turbo
  pause
  exit /b 1
)

if not exist "%VADMODEL%" (
  echo ERROR: VAD model not found at:
  echo   %VADMODEL%
  echo Download it with:
  echo   cd /d %WHISPER_ROOT%\models ^&^& .\download-vad-model.cmd silero-v5.1.2
  pause
  exit /b 1
)

echo Starting Whisper Server...
echo ================================================
echo.
echo Server URL: http://localhost:%PORT%
echo Model:      ggml-large-v3-turbo.bin  (GPU device %GPU_DEVICE%)
echo VAD:        Silero v5.1.2
echo Decoding:   beam search (size 5), non-speech tokens suppressed
echo.
echo Press Ctrl+C to stop
echo ================================================
echo.

rem  --port      llama-server commonly holds 8080. On Windows both processes CAN
rem              bind 8080 at once (0.0.0.0 vs 127.0.0.1) and whichever serves a
rem              given request is a race - audio then silently POSTs to the LLM
rem              and comes back 401. Keep whisper on its own port.
rem  -l en       lock language; stops misdetection on short clips
rem  -bs 5       beam search. The default (-1) is greedy and noticeably worse
rem  -bo 5       candidates retained per beam step
rem  -sns        suppress non-speech tokens ([BLANK_AUDIO], (wind blowing), ...)
rem  -nth 0.7    raise no-speech threshold to cut hallucination on near-silence
rem  -dev N      GPU device id
rem  --vad       Silero VAD segments audio properly instead of naive splitting
rem  -vp 100     pad VAD segments by 100ms so word edges are not clipped

"%BIN%" ^
  --port %PORT% ^
  -m "%MODEL%" ^
  -l en ^
  -bs 5 ^
  -bo 5 ^
  -sns ^
  -nth 0.7 ^
  -dev %GPU_DEVICE% ^
  -t %THREADS% ^
  --vad ^
  -vm "%VADMODEL%" ^
  -vt 0.5 ^
  -vsd 200 ^
  -vp 100 ^
  --prompt "%PROMPT%"

pause
