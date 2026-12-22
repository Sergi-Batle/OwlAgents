@echo off
rem Shim del CLI owlagents: resuelve la release publicada por scripts\Publish-OwlAgentsMcp.ps1. Anadir esta
rem carpeta al PATH deja disponible "owlagents ticket list" desde cualquier sitio.
setlocal
set "OWLAGENTS_POINTER=%~dp0artifacts\current-cli.txt"
if not exist "%OWLAGENTS_POINTER%" (
    echo owlagents CLI no publicado. Ejecuta scripts\Publish-OwlAgentsMcp.ps1 primero.>&2
    exit /b 1
)
set /p OWLAGENTS_EXE=<"%OWLAGENTS_POINTER%"
if not exist "%OWLAGENTS_EXE%" (
    echo owlagents CLI no encontrado en "%OWLAGENTS_EXE%". Vuelve a publicar con scripts\Publish-OwlAgentsMcp.ps1.>&2
    exit /b 1
)
"%OWLAGENTS_EXE%" %*
