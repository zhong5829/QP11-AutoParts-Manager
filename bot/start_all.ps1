# 一键启动车架号机器人（Hook 版）
#
# 前置：
#   1) 微信 4.1.10.27 已登录（Hook 方案需放入 version.dll 并带回调参数启动）
#   2) QP11 桌面端已启动（Web 服务在 5000 端口）
#
# 用法：
#   .\start_all.ps1                          # 启动机器人（按 config.backend.type）
#   .\start_all.ps1 -StartWeChat             # 先带 hook 参数启动微信，再启动机器人
#   .\start_all.ps1 -StartWeChat -WeChatExe 'D:\weixin\Weixin.exe'
#   .\start_all.ps1 -Probe                   # 只探测：列出会话，确认群名/id 是否匹配

param(
    [switch]$Probe,
    [switch]$StartWeChat,
    [string]$WeChatExe = 'D:\weixin\Weixin.exe',
    [int]$ApiPort = 30001,
    [int]$CallbackPort = 18998
)

$ErrorActionPreference = 'Stop'

if ($StartWeChat) {
    if (-not (Test-Path $WeChatExe)) {
        Write-Host "[!] 找不到微信客户端：$WeChatExe" -ForegroundColor Red
        Write-Host "    请用 -WeChatExe 指定带 version.dll 的微信副本路径。" -ForegroundColor Yellow
        exit 1
    }
    $args = @("StartPort=$ApiPort", "RecvType=1", "CallBackURL=http://127.0.0.1:$CallbackPort/recv")
    Write-Host "[1/3] 启动微信（hook 参数）：$WeChatExe" -ForegroundColor Cyan
    Start-Process -FilePath $WeChatExe -ArgumentList $args -WorkingDirectory (Split-Path $WeChatExe)
    Start-Sleep -Seconds 8
}

$code = @(Get-Process -Name Weixin -ErrorAction SilentlyContinue).Count
if ($code -eq 0) {
    Write-Host "[!] 微信未运行：请先登录微信 PC 4.1.10.27（Hook 需带 RecvType/CallBackURL 参数启动）。" -ForegroundColor Red
    exit 1
}
Write-Host "[2/3] 微信进程正常（$code 个）" -ForegroundColor Green

Write-Host "[3/3] 检查 QP11 配置接口 ..." -ForegroundColor Cyan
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
