@echo off
chcp 65001 > nul
set "output=combined_code.txt"

if exist "%output%" del "%output%"

for /r %%f in (*.cs) do (
    echo ================================================== >> "%output%"
    echo FILE: %%~nxf >> "%output%"
    echo ================================================== >> "%output%"
    echo. >> "%output%"
    type "%%f" >> "%output%"
    echo. >> "%output%"
    echo. >> "%output%"
)

echo Готово! Усі .cs файли збережено у файл %output%
pause