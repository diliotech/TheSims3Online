@echo off
setlocal
call "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvarsall.bat" x86 >nul
if errorlevel 1 exit /b 1
cl /nologo /utf-8 /W4 /EHsc /LD /MT native\ring_bridge.cpp /Foartifacts\native\ring_bridge.obj /Fe:artifacts\native\TS3RingBridge.asi /link ws2_32.lib shell32.lib /INCREMENTAL:NO
if errorlevel 1 exit /b 1
if /I not "%~1"=="test" exit /b 0
cl /nologo /utf-8 /W4 /EHsc /MT native\test_ring_bridge.cpp /Foartifacts\native\test_ring_bridge.obj /Fe:artifacts\native\test_ring_bridge.exe /link ws2_32.lib shell32.lib /INCREMENTAL:NO
if errorlevel 1 exit /b 1
artifacts\native\test_ring_bridge.exe
exit /b %errorlevel%
