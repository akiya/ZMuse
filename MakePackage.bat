@echo off
chcp 65001 >nul
setlocal enabledelayedexpansion
rem スクリプト配置ディレクトリをカレントディレクトリに設定
cd /d "%~dp0"

rem 出力先・対象名・ビルド出力ディレクトリの設定
set RELEASEDIR=Release
set TARGET=ZMuse
set DESTDIR=%RELEASEDIR%\%TARGET%
set BUILD_OUT=src\ZMuse.App\bin\Release\net10.0-windows

rem 既存の zip ファイルがある場合は上書きせず中断する
if exist "%RELEASEDIR%\%TARGET%.zip" (
    echo %TARGET%.zip already exists. Please remove it first.
    pause
    exit /b 1
)

rem Release 構成のクリーンを実行
echo [1/4] クリーンを実行しています...
dotnet clean ZMuse.sln --configuration Release
if errorlevel 1 (
    echo クリーンに失敗しました
    pause
    exit /b 1
)

rem Release 構成のフルビルド（インクリメンタルなし）を実行
echo [2/4] Release ビルドを実行しています...
dotnet build ZMuse.sln --configuration Release --no-incremental
if errorlevel 1 (
    echo ビルドに失敗しました
    pause
    exit /b 1
)

rem 配布用ディレクトリを作成し、デバッグシンボル (*.pdb) を除いてミラーコピー
echo [3/4] 必要なファイルを %DESTDIR% にコピーしています...
if not exist "%DESTDIR%" mkdir "%DESTDIR%"
robocopy "%BUILD_OUT%" "%DESTDIR%" /MIR /XF *.pdb
rem robocopy は終了コード 0〜7 が正常、8 以上がエラー
if errorlevel 8 (
    echo ファイルのコピーに失敗しました
    pause
    exit /b 1
)

rem README.md を配布用ディレクトリにコピー
copy /Y "README.md" "%DESTDIR%\" >nul
if errorlevel 1 (
    echo README.md のコピーに失敗しました
    pause
    exit /b 1
)

rem Licence ディレクトリを配布用ディレクトリにミラーコピー
robocopy "Licence" "%DESTDIR%\Licence" /MIR
rem robocopy は終了コード 0〜7 が正常、8 以上がエラー
if errorlevel 8 (
    echo Licence ディレクトリのコピーに失敗しました
    pause
    exit /b 1
)

rem Release\ZMuse ディレクトリを zip アーカイブに圧縮
echo [4/4] %RELEASEDIR%\%TARGET%.zip を作成しています...
pushd "%RELEASEDIR%"
tar -acf "%TARGET%.zip" "%TARGET%"
if errorlevel 1 (
    popd
    echo zip の作成に失敗しました
    pause
    exit /b 1
)
popd

echo パッケージの作成が完了しました: %RELEASEDIR%\%TARGET%.zip
pause
