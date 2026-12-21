@echo off
setlocal
rem ============================================================================
rem  AeroScenery NG Mobile - Release build
rem
rem  IMPORTANT: always clean bin/ and obj/ before a Release build.
rem
rem  Known issue: an *incremental* Release build can reuse a stale
rem  libxamarin-app.so (the JNI typemap). The stale copy is ~966 KB and comes
rem  from a Fast-Deployment style build; it does not contain the
rem  "Java_crc*_MainActivity_n_1onCreate" symbol, so the app dies on launch with:
rem
rem      java.lang.UnsatisfiedLinkError:
rem      No implementation found for void ...MainActivity.n_onCreate
rem
rem  A clean build produces a ~1.27 MB libxamarin-app.so and works.
rem  See ANDROID.md ("构建注意事项").
rem ============================================================================

cd /d "%~dp0.."

if "%JAVA_HOME%"=="" set JAVA_HOME=%LOCALAPPDATA%\Android\jdk17\jdk

echo Cleaning bin\ and obj\ ...
if exist "AeroSceneryMobile\bin" rmdir /s /q "AeroSceneryMobile\bin"
if exist "AeroSceneryMobile\obj" rmdir /s /q "AeroSceneryMobile\obj"

echo Building Release ...
dotnet build AeroSceneryMobile\AeroSceneryMobile.csproj -c Release -p:JavaSdkDirectory="%JAVA_HOME%"
if errorlevel 1 exit /b 1

set APK=AeroSceneryMobile\bin\Release\net10.0-android\com.aeroscenery.mobile-Signed.apk
if not exist "%APK%" (
  echo Build finished but APK not found: %APK%
  exit /b 1
)
echo.
echo Built: %APK%
endlocal
