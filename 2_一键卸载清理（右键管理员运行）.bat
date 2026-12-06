@echo off
chcp 65001 >nul
title Google G9N9N 遥控器 一键卸载清理

net session >nul 2>&1
if %errorlevel% neq 0 (
    echo [提示] 请右键点击本文件，选择「以管理员身份运行」！
    pause
    exit /b 1
)

echo [1/2] 正在停止后台进程 G9N9NKeyBridge.exe...
taskkill /F /IM G9N9NKeyBridge.exe >nul 2>&1

echo [2/2] 正在删除开机自启计划任务...
schtasks /Delete /TN "G9N9NKeyBridge_AutoStart" /F >nul 2>&1

echo.
echo 已完成后台与自启清理！现在您可以直接删除本文件夹。
pause
