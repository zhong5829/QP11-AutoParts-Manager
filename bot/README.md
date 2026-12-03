# 微信群车架号机器人服务（Hook 版）

客户在群里 @机器人 发送 17 位车架号，机器人自动解析车型并回复。唯一通道为
[mengyunqwq/wechat-hook](https://github.com/mengyunqwq/wechat-hook)（微信 PC 4.1.10.27）。

> 许可提示：该项目衍生自 aixed/WeChat-Hook（上游无 LICENSE），作者声明“不授予再分发许可，仅供学习研究”。
> 随安装包分发 `version.dll` 存在授权风险，请自行评估；建议仅在自有/授权环境内部使用。

```
微信 4.1.10.27（客户端目录放入 version.dll）
   ├─ 回调 POST 127.0.0.1:18998/recv  → 本服务收消息
   └─ HTTP 127.0.0.1:30001 或 hook-queue/ 文件队列 ← 发消息 / 查库 / 解码图
                     ↓
bot/wechat_vin_bot.py
                     ↓
QP11 WebApi（VIN 解码 / 配置下发）
```

## 1. 前置条件

| 项 | 要求 |
|---|---|
| 系统 | Windows 10+，微信 **PC 4.1.10.27**（版本锁死，升级即失效） |
| Hook 客户端 | 客户端目录放入 `version.dll`，带 `StartPort=30001 RecvType=1 CallBackURL=http://127.0.0.1:18998/recv` 启动 |
| 内置 DLL | 安装包已随 `bot\version.dll` 分发（mengyunqwq/wechat-hook 4.1.10.27，SHA256 `9D3C2FBB...58F9F948`），桌面端「一键注入」会自动使用 |
| Hook 目录 | `config.hook.client_dir` 指向该客户端目录（默认 `D:\weixin`） |
| Python | 3.10+，`pip install -r requirements.txt`（仅 httpx + pillow） |
| QP11 | WebApi 已启动；桌面端【系统设置 → 微信机器人】已生成密钥 |
| 账号 | 必须用专用小号；Hook 属非官方注入，存在封号风险 |

## 2. 配置

```powershell
cd F:\qp11\bot
copy config.example.json config.json   # 首次
pip install -r requirements.txt
```

编辑 `config.json`：

| 配置项 | 说明 |
|---|---|
| `backend.watch_groups` | 要监听的**群名**（Hook 下也可填 `xxx@chatroom` id） |
| `backend.watch_private` | 要监听的私聊联系人（可选） |
| `backend.bot_name` | 机器人在群里的微信昵称，用于 @ 判定兜底 |
| `backend.require_at_in_group` | 群聊是否必须 @ 才响应（默认 true） |
| `backend.mention_reply` | 回复时是否真 @ 发送者（默认 true） |
| `hook.client_dir` | 放 `version.dll` 的客户端目录（`hook-queue/` 所在处） |
| `hook.callback_port` | 回调端口，默认 `18998`（须与启动参数 `CallBackURL` 一致） |
| `hook.transport` | `auto` / `queue` / `http`；该构建 HTTP 端口常不可用，默认自动选文件队列 |
| `hook.self_wxid` / `hook.self_name` | 机器人自己的 wxid/昵称（**建议填**，避免把自己的消息当用户消息） |
| `hook.hires_dir` | 可选：高清图提供者输出目录（未加密 JPEG） |
| `hook.image_root` | 可选：微信数据根（含 `msg/attach`），用于本地 `.dat` 解密 |
| `hook.room_map` / `contact_map` | 可选：`{"roomid": "群名"}` 手工映射，名称读不到时用 |
| `qp11.base_url` / `bot_api_key` | QP11 地址与桌面端生成的密钥 |
| `fallback_reply_template` | 兜底模板（正常以桌面端配置为准） |

## 3. 使用

### 3.1 桌面端一键管理（推荐）

QP11 桌面端 →【系统设置 → 微信机器人 → 运行控制】：

0. 在「微信客户端（Hook 注入）」填 `Weixin.exe` 完整路径，点「一键注入 version.dll」
   （会复制 DLL 到客户端目录并备份旧文件；注入前请先完全退出微信）；
1. 确认「机器人目录」（默认 `F:\qp11\bot`）与 Python 路径；
2. 点「刷新群列表」从 Hook 读取会话；
3. 勾选要监听的群（**未勾选不监听**），点「保存」；
4. 点「启动机器人」；它会自动带 `StartPort/RecvType/CallBackURL` 参数启动微信，
   再启动机器人服务。

### 3.2 命令行

```powershell
# 1) 先确认微信已按 Hook 参数启动
# 2) 探测会话列表
python wechat_vin_bot.py --probe

# 3) 读一次指定会话消息（联调）
python wechat_vin_bot.py --probe --chat "某某配件群"

# 4) 离线自检 / QP11 连通性
python wechat_vin_bot.py --selftest
python wechat_vin_bot.py --check-qp11

# 5) 正式运行（或 --dry-run 只打印不发送）
python wechat_vin_bot.py
```

一键启动：`.\start_all.ps1 -StartWeChat`（带 Hook 参数拉起微信后再启动机器人）；
只探测：`.\start_all.ps1 -Probe`。Hook 通道可最小化运行，不占用前台窗口。

## 4. 管理员指令

1. **私聊机器人**发送 `绑定管理员` → 把当前私聊联系人绑定为管理员（首个绑定生效，写入 `config.json` 的 `admin.names`）。
2. **管理员在群里**发送以下指令（无需 @）：

| 指令 | 作用 |
|---|---|
| `开启监听` | 把当前群加入监听（同步写入 QP11 `WatchGroups`） |
| `关闭监听` | 把当前群移出监听 |
| `监听状态` | 回复本群是否在监听 |

3. 私聊 `解绑管理员` 可解除自身绑定。
4. 非管理员在群里发指令会被忽略（只记日志）。
5. Hook 会推送所有会话的消息；未在监听列表里的私聊/管理员指令也会被处理。

> 身份依据：Hook 回调的发送者 wxid/昵称；改名后若昵称变化，可重新绑定。

## 5. 行为说明

- 群聊默认只有 @机器人 的消息才会处理（依据回调 `at_self`，兜底匹配 `@bot_name`）；私聊默认全部处理。
- **真 @**：群聊回复带 `atlist`（发送者 wxid），客户端出现蓝色 @ 提醒。
- **图片车架号**：Hook 按 hires 目录 → CDN → 本地 `.dat` 内存密钥解密（支持 WXGF/HEVC），交给多模态大模型识别 VIN；
  需在桌面端【系统设置 → 微信机器人 → 图片识别 LLM】配置模型。
- **图片保底提示**：图片取不到、识别无结果或未识别到有效 VIN 时，自动回复
  “图片未能识别，请重新发送清晰车架号图片或直接发文字 VIN”。
- **语音**：Hook 已接收语音消息并记录日志；ASR 未接入，不参与 VIN 回复。
- 首轮读取只登记历史消息、不回复（`skip_history_on_start`）。
- VIN 中的 `I/O/Q` 归一为 `1/0` 后按 17 位校验；识别不可靠时不会回复。

## 6. 已知限制

1. **版本锁定**：仅适配微信 4.1.10.27，客户端升级即失效；需禁用自动更新。
2. **数据库接口可能不可用**：该构建 `/QueryDB/*` 可能失效，群名会先显示 `xxx@chatroom`；用 `hook.room_map` 手工映射。
3. **图片清晰度**：CDN 有时只回缩略图；识别不清时配置 `hook.hires_dir` 或 `hook.image_root`。
4. **崩溃风险**：发语音/图片后短时间内可能触发客户端崩溃（上游已记录），请控制频率。
5. **封号风险**：Hook 为 DLL 注入，务必用专用小号、控制消息频率。

## 7. 排障

| 现象 | 处理 |
|---|---|
| Hook 后端不可用 | 确认微信带 `RecvType=1 CallBackURL=...` 启动；核对 `hook.client_dir` |
| 回调端口占用 | 关闭占用 18998 的进程，或改 `hook.callback_port` 并同步改启动参数 |
| 群名显示成 `xxx@chatroom` | `contact_fts.db` 不可读；在 `hook.room_map` 配置 id→群名 |
| 图片识别没反应 | 看日志「未能取得图片」；现在会自动回保底提示。检查 `hook.hires_dir`、本地 `.dat` 是否完整 |
| 群里 @ 了不回 | 核对 `backend.bot_name` 与微信昵称；确认 `hook.self_name/self_wxid` |
| 不回复 | `--check-qp11` 是否正常；VIN 数据源是否登录；看 `bot/logs/vinbot.log` |
