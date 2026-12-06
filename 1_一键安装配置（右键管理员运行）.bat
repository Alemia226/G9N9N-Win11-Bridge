@echo off
chcp 65001 >nul
title Google G9N9N 遥控器 Win11 一键安装配置

:: 检查管理员权限
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo [提示] 请右键点击本文件，选择「以管理员身份运行」！
    pause
    exit /b 1
)

set "APP_DIR=%~dp0"
if "%APP_DIR:~-1%"=="\" set "APP_DIR=%APP_DIR:~0,-1%"
set "EXE_PATH=%APP_DIR%\G9N9NKeyBridge.exe"

if not exist "%EXE_PATH%" (
    echo [错误] 未在当前目录找到 G9N9NKeyBridge.exe！
    echo 请先将压缩包完整解压到固定文件夹后再运行本脚本。
    pause
    exit /b 1
)

echo ==================================================
echo   Google G9N9N 遥控器 Windows 11 一键配置程序
echo ==================================================
echo [目录] %APP_DIR%
echo.

echo [1/3] 正在写入 BthPort ETW 蓝牙按键监听参数...
reg add "HKLM\SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters" /v EtwLogSensitiveData /t REG_DWORD /d 1 /f >nul
reg add "HKLM\SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters" /v MaxEtwBytes /t REG_DWORD /d 1024 /f >nul
reg add "HKLM\SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters" /v EtwDropLargeEvents /t REG_DWORD /d 0 /f >nul

echo [2/3] 正在注册交互式最高权限开机自启任务...
taskkill /F /IM G9N9NKeyBridge.exe >nul 2>&1
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$exe = '%EXE_PATH%'; $wd = '%APP_DIR%';" ^
  "$act = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $wd;" ^
  "$trg = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME;" ^
  "$pri = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest;" ^
  "$set = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Seconds 0);" ^
  "Register-ScheduledTask -TaskName 'G9N9NKeyBridge_AutoStart' -Action $act -Trigger $trg -Principal $pri -Settings $set -Force | Out-Null;" ^
  "Start-ScheduledTask -TaskName 'G9N9NKeyBridge_AutoStart'"

echo [3/3] 配置完成！
echo.
echo --------------------------------------------------
echo [重要提醒]
echo 1. 若这是您【首次】运行本脚本，请【重启一次电脑】让蓝牙注册表生效！
echo 2. 以后如需修改快捷键，直接用记事本编辑 keys.ini 后再运行一次本脚本即可。
echo 3. 如需使用黑色语音键打字，请按说明书配置 VB-CABLE + 微信输入法。
echo --------------------------------------------------
pause
