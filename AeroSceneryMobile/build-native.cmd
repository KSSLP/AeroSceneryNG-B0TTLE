@echo off
setlocal
rem Build libetcpak.so for Android. Adjust NDK if your version differs.
if "%ANDROID_NDK%"=="" set ANDROID_NDK=%LOCALAPPDATA%\Android\Sdk\ndk\27.2.12479018
if not exist "%ANDROID_NDK%" (
  echo Android NDK not found: %ANDROID_NDK%
  echo Set ANDROID_NDK to your NDK folder and retry.
  exit /b 1
)

set CLANG=%ANDROID_NDK%\toolchains\llvm\prebuilt\windows-x86_64\bin
set SRC=native\asng_etcpak.cpp etcpak-src\etcpak-master\ProcessRGB.cpp etcpak-src\etcpak-master\Tables.cpp
set FLAGS=-O3 -fPIC -shared -DNDEBUG -Ietcpak-src\etcpak-master -static-libstdc++ -Wl,-z,max-page-size=16384

if not exist lib\arm64-v8a mkdir lib\arm64-v8a
if not exist lib\x86_64 mkdir lib\x86_64

"%CLANG%\aarch64-linux-android24-clang++.cmd" %FLAGS% %SRC% -o lib\arm64-v8a\libetcpak.so
if errorlevel 1 exit /b 1

"%CLANG%\x86_64-linux-android24-clang++.cmd" %FLAGS% %SRC% -o lib\x86_64\libetcpak.so
if errorlevel 1 exit /b 1

echo Built lib\arm64-v8a\libetcpak.so and lib\x86_64\libetcpak.so
endlocal
