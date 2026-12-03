# 微信车架号机器人集成设计文档

> 版本：v0.4（草案）
> 日期：2026-11-27
> 状态：待评审

---

## 1. 背景与目标

### 1.1 背景

QP11 汽配管理系统已具备成熟的 VIN 解码能力（[CompositeVinQueryService](../../src/QP11.Services/CompositeVinQueryService.cs) 编排 318car 与品秀双数据源），但目前该能力仅存在于 WPF 桌面端，且只支持**文本 VIN**，未对接微信。

### 1.2 目标

1. 对接**个人微信**，在**私聊和群聊**中：客户发送车架号（17 位 VIN）文本或车架号图片，机器人自动解析车型信息并回复（群聊中 **@ 发消息的客户**）。
2. **桌面端提供完整配置页面**，图片 LLM、接口密钥、回复模板等直接在界面设置。

### 1.3 非目标（本期不做）

- 拟人化闲聊、长期记忆、表情包/语音气泡（参考项目已具备，非本需求）
- 报价/发货/成交关键词触发（后续阶段可选）

---

## 2. 需求与交互形态

| 项 | 说明 |
|---|---|
| 微信 | **个人微信**（非企业微信） |
| 形态 | **私聊 + 群聊** 均支持 |
| 触发 | 客户发 17 位车架号文本，或车架号图片 |
| 响应 | 解析车型信息；群聊中 **@ 发送者** 回复 |
| 车型信息 | 品牌、系列、车型、排量、发动机（复用 QP11 解码结果） |
| 配置管理 | 桌面端「系统设置 → 微信机器人」页设置图片 LLM、密钥、模板等 |

---

## 3. 技术选型调研结论

对 GitHub 近三个月仍在更新的微信机器人项目进行了调研（截止 2026-11-27）：

| 项目 | Star | 更新 | 结论 |
|---|---|---|---|
| Devo919/Gewechat（iPad 协议） | 3507 | 已停维护 | ❌ README 明确「已停止维护」，因微信官方打击违规获取用户数据而停 |
| wechaty/puppet-neo（Rust 协议） | 2 | 2026-11 | ❌ 太早期，仅私聊文本，群聊未明确支持 |
| wechaty（主框架） | 23622 | 活跃 | ⚠️ 个人微信 puppet 多付费（PadLocal），免费方案不成熟 |
| **aixed/WeChat-Hook（PC 微信 Hook）** | 2245 | **今日更新** | ✅ 采用：免费开源、锁微信 4.1.10.27、支持私聊+群聊+图片收发 |
| **mengyunqwq/wechat-bot（大肥鱼）** | 52 | 活跃 | ✅ 参考：基于 aixed Hook 的完整群聊机器人（含识图、真@、Web 面板） |

**结论**：采用 **PC 微信 Hook 方案**，底层用 [aixed/WeChat-Hook](https://github.com/aixed/WeChat-Hook)（`version.dll` 代理加载，微信 4.1.10.27，提供本地 HTTP 接口收发消息/解码图片），业务逻辑参考 [mengyunqwq/wechat-bot](https://github.com/mengyunqwq/wechat-bot) 的接入层实现。

> 说明：个人微信无官方群聊机器人接口，任何可进私聊+群聊的方案均为非官方 Hook/协议，存在封号风险，须用专用微信小号。

---

## 4. 整体架构

```
┌───────────────────── 桌面端（QP11.Wpf） ─────────────────────┐
│  系统设置 → 「微信机器人」配置页（新增 Tab）                   │
│    图片 LLM · 接口密钥 · 回复模板 · 启用开关                  │
└──────────────────────────┬───────────────────────────────────┘
                           │ 保存配置
                           ▼
              QP11 配置存储（appsettings.json · WechatBot 节）
                           │
                           ▼
┌───────────────────── QP11 WebApi（C#） ──────────────────────┐
│  GET  /api/wechat-bot/config   （配置下发，供机器人服务拉取）  │
│  POST /api/vin/decode          （VIN 解码，复用品秀/318car）   │
└──────────────────────────┬───────────────────────────────────┘
                           │ HTTP（X-Bot-Key 鉴权）
                           ▼
┌────────────── 微信机器人服务（Python，独立进程，Windows）─────┐
│  文本 VIN 提取 · 组装回复 · 拉取 QP11 配置                    │
│  文件：bot/wechat_vin_bot.py                                  │
└──────────┬───────────────────────────────┬───────────────────┘
           │ 接收消息回调 POST /recv        │ /SendTextMsg 回复
           ▼                               ▼
┌────────────────── PC 微信 4.1.10.27 + version.dll hook ──────┐
│  aixed/WeChat-Hook：本地 HTTP 127.0.0.1:30001                 │
│  消息回调 → 127.0.0.1:18998/recv（JSON：msgid/type/roomid/     │
│  sender/content），发消息 /SendTextMsg、自身资料 /GetSelfProfile│
└──────────────────────────┬───────────────────────────────────┘
                           │
                           ▼
              个人微信（私聊好友 / 群聊 chatroom）
```

> 不需要额外的消息桥：hook 的 Release 版本自带消息回调（已实测 JSON 字段完整）。
> 早期方案中的 wx-bridge 已移除（其自编译 hook 与当前客户端构建不兼容、会崩溃）。

### 4.1 配置流

1. 用户在桌面端「微信机器人」页设置图片 LLM、内部密钥、回复模板，保存到 QP11 配置。
2. 机器人服务启动时及每 5 分钟通过 `GET /api/wechat-bot/config` 拉取配置。

### 4.2 消息流

1. 客户在私聊或群聊发消息（文本或车架号图片）。
2. hook 向 `http://127.0.0.1:18998/recv` POST 消息 JSON：
   `event_type=1001, msgid, type(1=文本/3=图片), roomid(群，私聊为空), sender(wxid), content`。
3. 机器人服务过滤系统消息/自身消息 → 去重 → 群聊按自身昵称匹配是否 @机器人。
4. 文本提取 17 位 VIN；图片消息在阶段 2 接入多模态识别。
5. 调 `POST /api/vin/decode` 获取车型，按模板渲染后用 `/SendTextMsg` 回复。
   > 回调不含发送者昵称，群聊回复为纯文本（不带真 @），模板中 `@{nick} ` 自动去掉。

---

## 5. 模块设计

### 5.1 桌面端配置页面（新增）

在 [SettingsWindow.xaml](../../src/QP11.Wpf/Views/SettingsWindow.xaml) 的 `TabControl` 新增 TabItem「微信机器人」：

| 分组 | 字段 | 说明 |
|---|---|---|
| 启用 | Enabled | 是否启用机器人（开关） |
| 图片识别 LLM | Provider | 提供商（通义千问/豆包/OpenAI/自定义） |
| | ApiKey | LLM API Key |
| | BaseUrl | LLM 接口地址 |
| | Model | 模型名（如 qwen-vl-max / gpt-4o） |
| 接口鉴权 | BotApiKey | 机器人服务调用 QP11 接口的内部密钥（可自动生成） |
| 回复设置 | ReplyTemplate | 回复模板（含 @昵称 与车型字段占位符） |

#### 配置存储（appsettings.json 新增 WechatBot 节）

```json
"WechatBot": {
  "Enabled": false,
  "Llm": {
    "Provider": "qwen",
    "ApiKey": "",
    "BaseUrl": "",
    "Model": "qwen-vl-max"
  },
  "BotApiKey": "",
  "ReplyTemplate": "@{nick} 车架号 {vin} 解析结果：\n品牌：{brand}\n系列：{series}\n车型：{models}\n排量：{displacement}\n发动机：{engine}"
}
```

### 5.2 QP11 WebApi（C#）

- 注册 VIN 服务（`HttpClient`、品秀/318car、`CompositeVinQueryService`）。
- 新增 `VinController`：`POST /api/vin/decode`（解码）、`GET /api/wechat-bot/config`（配置下发）。
- 鉴权：`/api/vin/*`、`/api/wechat-bot/*` 用独立 `X-Bot-Key` 校验，与用户 Token 隔离。
- 数据源登录态：品秀/318car Token 由 WPF 维护，WebApi 与 WPF 同目录运行共享 `Data/vin_token_pinxiu.json`；数据源每次访问时检测 Token 文件写入时间并热加载，WPF 登录/续期/退出后 WebApi 即时生效，无需重启。

### 5.3 微信机器人服务（Python，独立进程，Windows）

实际实现为单文件 `bot/wechat_vin_bot.py`（避免过度拆分）：

| 组成 | 职责 |
|---|---|
| 配置与日志 | 读取 `bot/config.json`（容忍 UTF-8 BOM）；按大小滚动写 `bot/logs/` |
| `HookClient` | `/GetSelfProfile`（取自身 wxid/昵称）、`/SendTextMsg`（回复） |
| `Qp11Client` | 拉取 `/api/wechat-bot/config`、调用 `/api/vin/decode`，统一携带 `X-Bot-Key` |
| `CallbackServer` | 线程化 HTTP 服务，接收 hook 回调并入队（默认 `127.0.0.1:18998/recv`） |
| `extract_vin` / `render_reply` | 17 位 VIN 提取（排除 I/O/Q）、模板渲染；均为纯函数，可离线自检 |
| `VinBot` | 消息过滤（系统/自身/去重）→ 群聊 @ 判定 → VIN 提取 → 解码 → 回复 |

#### 5.3.1 私聊 vs 群聊

- 私聊：直接响应（`respond_in_private`），回复自动去掉 `@{nick}` 前缀。
- 群聊：默认必须 @机器人（`group_require_at`，按自身昵称匹配正文开头）。
  回调不含发送者昵称，群聊回复为**纯文本**，模板中 `@{nick} ` 自动去掉，避免 @ 错人。

#### 5.3.2 图片 VIN（阶段 2）

- 图片消息当前仅记录日志；阶段 2 通过 hook 取图/解密并交多模态 LLM 识别 17 位 VIN。

---

## 6. 接口设计

### 6.1 VIN 解码

```http
POST /api/vin/decode
Content-Type: application/json
X-Bot-Key: <BotApiKey>

{ "vin": "LFV2A21K8J4XXXXXX" }
```

响应：

```json
{
  "success": true,
  "vin": "LFV2A21K8J4XXXXXX",
  "brand": "大众",
  "series": "速腾",
  "models": "1.4T",
  "displacement": "1.4T",
  "engine": "EA211"
}
```

### 6.2 配置下发

```http
GET /api/wechat-bot/config
X-Bot-Key: <BotApiKey>
```

响应：

```json
{
  "enabled": true,
  "llm": { "provider": "qwen", "apiKey": "***", "baseUrl": "...", "model": "qwen-vl-max" },
  "replyTemplate": "@{nick} ..."
}
```

---

## 7. 部署方案

采用**双机分离部署（方案 B）**：微信侧独立一台 Windows 常驻，QP11 主业务照旧在现有电脑。

### 7.1 拓扑

```
┌──────────────── 机器一：微信机器人专用机（Windows，7×24 常驻）──────┐
│  PC 微信 4.1.10.27（专用小号） + version.dll hook                  │
│        ↕ 本机 HTTP 127.0.0.1:30001（发消息）                       │
│        ↕ 回调 127.0.0.1:18998/recv（收消息）                       │
│  微信机器人服务（Python）                                          │
└───────────────────────────┬────────────────────────────────────────┘
                            │ 局域网内网 IP（无需公网）
                            ▼
┌──────────────── 机器二：现有 QP11 电脑（不变）────────────────────┐
│  QP11 桌面端（配置页）+ 内置 WebApi                                │
│        ↕ 局域网                                                  │
│  SQL Server（现有 192.168.2.85，不动）                             │
└──────────────────────────────────────────────────────────────────┘
```

### 7.2 组件分布

| 组件 | 部署位置 | 说明 |
|---|---|---|
| PC 微信 4.1.10.27 + version.dll hook | 机器一（微信专用机） | 专用微信小号登录，锁微信版本，本地 HTTP 30001 |
| 微信机器人服务（Python） | 机器一 | `bot/wechat_vin_bot.py`，接收 hook 回调（18998）并回复；无需公网 |
| QP11 桌面端（配置页） | 机器二（现有电脑） | 填写图片 LLM、密钥、回复模板 |
| QP11 WebApi | 机器二 | 提供 VIN 解码 + 配置下发，局域网 IP 访问 |
| SQL Server | 现有 192.168.2.85 | 完全不动，机器人服务不直连数据库 |

### 7.3 网络要求

- 全程**无需公网 IP**：机器一内部全部走 `127.0.0.1`；机器一 → 机器二走**局域网内网 IP**。
- 唯一跨机通信：机器人服务 → QP11 WebApi（`POST /api/vin/decode`、`GET /api/wechat-bot/config`）。
- 若两台机器不在同一网络（如异地），才需 FRP 内网穿透（QP11 已有 FRP 经验）。

### 7.4 说明

- 微信客户端版本必须锁定 4.1.10.27（hook 依赖）；微信自动升级会失效，需禁用自动更新并跟随 hook 更新。
- 机器一建议用虚拟机或独立小主机，便于快照回滚（hook 崩溃/封号时可快速恢复）。

---

## 8. 分阶段实施计划

| 阶段 | 内容 | 交付物 |
|---|---|---|
| **1（MVP）** | ① QP11 VIN 端点+鉴权 ② 桌面端配置页 ③ 配置下发接口 ④ 机器人服务（文本 VIN）+ wx-bridge 接入 + 私聊/群聊 @回复 | 私聊/群聊发文本车架号可回复 |
| **2** | 图片 VIN 多模态识别（/Decode_Pic + LLM） | 私聊/群聊发车架号图片可回复 |
| **3（可选）** | 关键词触发、询价记录、Web 面板 | 增强能力 |

---

## 9. 风险与注意事项

1. **封号风险**：个人微信 Hook 属非官方协议，必须用专用小号，控制消息频率，接受潜在封号可能。
2. **微信版本锁定**：hook 依赖微信 4.1.10.27，微信升级即失效，需禁用自动更新并跟随 hook 项目更新。
3. **数据源登录态**：品秀/318car Token 进程间共享需按 5.2 落实。
4. **图片识别成本**：多模态 LLM 按次计费，需配置 key 与额度。
5. **鉴权安全**：配置下发接口返回敏感字段，须 `X-Bot-Key` 鉴权。
6. **上游依赖风险**：aixed/WeChat-Hook 为社区项目，可能因微信官方打击而停更（参考 geWechat 先例），需关注维护状态并锁定可用版本。
7. **风控实测信号**：联调抓包中曾出现 `rpa_strike_for_pc` 系统消息（账号被标记为自动化操作、24 小时），
   说明该小号已被腾讯风控识别，建议暂停该账号或更换新号并降低使用频率。
8. **@ 能力限制**：hook 回调不含发送者昵称，`/SendTextMsg` 也不支持 `atlist`，群聊回复为纯文本、无真 @（蓝色提醒）；
   如需真 @，需换用支持 `atlist`/群成员的 hook 实现（如 wxhelper），或补充昵称映射方案。

---

## 10. 前置条件与待办

- [ ] 准备专用微信小号，锁定微信 PC 4.1.10.27 并禁用自动更新
- [ ] 部署 aixed/WeChat-Hook（version.dll 放入微信目录，验证 HTTP 接口可用）
- [ ] 确定图片识别多模态 LLM（豆包/通义/GPT-4V）及 API key
- [x] 确认部署拓扑：双机分离（方案 B），微信专用机 + 现有 QP11 电脑，局域网互通，无公网 IP

---

## 11. 当前状态（已暂停）与恢复步骤

> 2026-12-01 联调结论：客户端能检测到 hook 注入并**静默退出**（无崩溃转储），
> 期间还收到腾讯风控系统消息 `rpa_strike_for_pc`。为避免封号，已暂停微信侧接入。

### 11.1 已交付（保留，可复用）

| 模块 | 状态 |
|---|---|
| QP11 `POST /api/vin/decode`、`GET /api/wechat-bot/config`、`X-Bot-Key` 鉴权 | 已完成并实测 |
| VIN 数据源 Token 热加载（WPF 与 WebApi 进程间同步） | 已完成并实测 |
| 桌面端「系统设置 → 微信机器人」配置页 | 已完成 |
| 机器人服务 `bot/wechat_vin_bot.py`（hook 回调直连） | 已完成，离线自检/联调通过 |
| 设计文档、README、启动脚本 | 已更新 |

### 11.2 微信侧现状

- 版本：**4.1.10.27**（已从自动更新降级回来）
- 自动更新：已禁用（`4.1.10.27\WeixinUpdate.exe.disabled`）
- hook：已停用（`D:\weixin\version.dll.disabled`），微信可正常使用

### 11.3 恢复接入（换新小号/新环境后再做）

1. 完全退出微信（含托盘）
2. 把 `D:\weixin\version.dll.disabled` 改回 `version.dll`
3. 运行 `F:\qp11\bot\start_all.ps1 -StartWeChat`
4. 登录后点一次「通讯录」停留 3 秒
5. QP11 桌面端启动后，机器人即可回调接收消息

> 注意：同一客户端/账号已被风控标记，建议更换新小号并降低消息频率。

### 11.4 遗留目录（可清理）

- `D:\wxbridge`：大肥鱼消息桥（已弃用，可删除）
- `D:\wxinstall`：微信安装包与 hook 构建产物（可保留用于回滚）

---

## 附：参考项目（近三个月活跃）

- aixed/WeChat-Hook（⭐2245，PC 微信 Hook 底层库）：https://github.com/aixed/WeChat-Hook
- mengyunqwq/wechat-bot（⭐52，大肥鱼群聊机器人，含识图/真@）：https://github.com/mengyunqwq/wechat-bot
- wechaty/wechaty（⭐23622，主框架，个人微信 puppet 多付费）：https://github.com/wechaty/wechaty
