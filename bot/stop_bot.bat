@echo off
chcp 65001 >nul
cd /d "%~dp0"
title 停止微信车架号机器人

rem 结束高权限进程需要管理员；不是管理员就自提权
net session >nul 2>&1
if errorlevel 1 (
    echo 正在申请管理员权限...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

echo 机器人目录：%~dp0
echo 正在停止微信车架号机器人...
rem 1) 先写 STOP 标记，让机器人主循环优雅退出
echo 1> "%~dp0STOP"
timeout /t 8 /nobreak >nul

echo.
echo 当前匹配到的进程：
powershell -NoProfile -ExecutionPolicy Bypass -Command "Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like '*wechat_vin_bot*' } | Select-Object ProcessId,Name,CommandLine | Format-Table -AutoSize"

rem 2) 兜底：按命令行结束，不限定进程名（python.exe / pythonw.exe / py.exe 都能覆盖）
powershell -NoProfile -ExecutionPolicy Bypass -Command "Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like '*wechat_vin_bot*' } | ForEach-Object { try { Stop-Process -Id $_.ProcessId -Force -ErrorAction Stop; Write-Host ('已结束 PID ' + $_.ProcessId) } catch { Write-Host ('结束失败 PID ' + $_.ProcessId + '：' + $_.Exception.Message) } }"

rem 3) 清理标记与 pid 文件
del "%~dp0STOP" >nul 2>&1
del "%~dp0run.pid" >nul 2>&1

echo.
powershell -NoProfile -ExecutionPolicy Bypass -Command "$p = @(Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like '*wechat_vin_bot*' }); if ($p.Count -gt 0) { Write-Host ('仍有 ' + $p.Count + ' 个进程未停止，可能需要关闭计划任务/服务或重启电脑') } else { Write-Host '机器人已停止' }"
pause
