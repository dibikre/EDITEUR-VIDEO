@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"

echo [1/3] Mise a jour Git (git pull)...
git pull
if errorlevel 1 (
    echo.
    echo Echec de "git pull". Arret du script.
    pause
    exit /b 1
)

echo.
echo [2/3] Compilation du projet C#...
dotnet build "src\VideoSplitter\VideoSplitter.csproj"
if errorlevel 1 (
    echo.
    echo Echec de la compilation C#. Arret du script.
    pause
    exit /b 1
)

echo.
echo [3/3] Lancement de VideoSplitter...
dotnet run --project "src\VideoSplitter\VideoSplitter.csproj" --no-build
if errorlevel 1 (
    echo.
    echo VideoSplitter s'est termine avec une erreur.
    pause
    exit /b 1
)

endlocal
