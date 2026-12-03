# 一键启动车架号机器人（视觉版）
#
# 前置：
#   1) 微信 4.x 已登录，窗口不要最小化、不要被完全遮挡
#   2) QP11 桌面端已启动（Web 服务在 5000 端口）
#
# 用法：
#   .\start_all.ps1                # 启动机器人
#   .\start_all.ps1 -Probe         # 只探测：列出微信会话，确认群名是否匹配

param([switch]$Probe)

$ErrorActionPreference = 'Stop'
$code = @(Get-Process -Name Weixin -ErrorAction SilentlyContinue).Count
if ($code -eq 0) {
    Write-Host "[!] 微信未运行：请先登录微信 PC 4.x，并保持窗口可见（勿最小化）。" -ForegroundColor Red
    exit 1
}
Write-Host "[1/2] 微信进程正常（$code 个）" -ForegroundColor Green

Write-Host "[2/2] 检查 QP11 配置接口 ..." -ForegroundColor Cyan
python (Join-Path $PSScriptRoot 'wechat_vin_bot.py') --check-qp11
if ($LASTEXITCODE -ne 0) {
    Write-Host "      提示：QP11 未启动或密钥不一致时，机器人无法解析车架号。" -ForegroundColor Yellow
}

if ($Probe) {
    python (Join-Path $PSScriptRoot 'wechat_vin_bot.py') --probe
    exit $LASTEXITCODE
}

Write-Host "启动机器人，Ctrl+C 退出" -ForegroundColor Cyan
python (Join-Path $PSScriptRoot 'wechat_vin_bot.py')
