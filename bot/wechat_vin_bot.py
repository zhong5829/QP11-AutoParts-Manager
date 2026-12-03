#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
QP11 微信群车架号机器人服务（视觉版）

链路（不注入、不读数据库）：
    微信 PC 4.x 窗口
       ↓ PrintWindow 截图 + 本地 RapidOCR（wx_backend 视觉后端）
    本服务
       ├─ 识别 @机器人 的文本 → 提取 17 位 VIN
       ├─ 调 QP11 /api/vin/decode 获取车型
       └─ 通过 wx_backend 的 send_text（点击输入框 + 粘贴 + 回车）回复

wx_backend 源码来自 MIT 项目：
    https://github.com/wens6515/weixin-wechat-wxauto-ocr-xiaoli
    见 bot/wx_backend/LICENSE

用法：
    python wechat_vin_bot.py                 # 正式运行
    python wechat_vin_bot.py --selftest      # 离线自检（不连微信）
    python wechat_vin_bot.py --probe         # 连接微信并列出会话（联调）
    python wechat_vin_bot.py --probe --chat "群名"   # 读一次指定会话消息
    python wechat_vin_bot.py --check-qp11    # 检查 QP11 配置接口
    python wechat_vin_bot.py --dry-run       # 只打印不发送
"""
from __future__ import annotations

import argparse
import asyncio
import hashlib
import hmac
import json
import logging
import logging.handlers
import os
import re
import signal
import sys
import time
from collections import Counter
from dataclasses import replace
from pathlib import Path
from typing import Any
from urllib.parse import quote, urlsplit, urlunsplit

import httpx

BASE_DIR = Path(__file__).resolve().parent
LOG_DIR = BASE_DIR / "logs"
PID_FILE = BASE_DIR / "run.pid"
STOP_FILE = BASE_DIR / "STOP"
_MUTEX = None

# 中文 Windows 下子进程 stdout 默认是 GBK：强制 UTF-8，避免输出中文会话名时
# UnicodeEncodeError（桌面端按 UTF-8 读取）
for _stream in (sys.stdout, sys.stderr):
    try:
        _stream.reconfigure(encoding="utf-8", errors="replace")  # type: ignore[attr-defined]
    except Exception:  # noqa: BLE001
        pass

# 允许从脚本目录导入随源码引入的 wx_backend
if str(BASE_DIR) not in sys.path:
    sys.path.insert(0, str(BASE_DIR))

from wx_backend import (  # noqa: E402
    BackendConfigError,
    BackendUnavailableError,
    create_backend,
)
from wx_backend.models import MessageType  # noqa: E402
from wx_backend.visual_regions import parse_title  # noqa: E402
from vision_vin import capture_image, image_to_png_b64, recognize_vin  # noqa: E402

# ---------------------------------------------------------------- 常量

# VIN 合法字符：排除 I / O / Q
VIN_CHARS = "A-HJ-NPR-Z0-9"
VIN_RE = re.compile(rf"(?<![A-Z0-9])[{VIN_CHARS}]{{17}}(?![A-Z0-9])")

# OCR 常见混淆字符 → 合法字符（I/O/Q 在 VIN 中不合法，可安全归一）
OCR_CONFUSION = str.maketrans({"O": "0", "I": "1", "Q": "0", "|": "1", "￥": "Y"})

TEMPLATE_FIELDS = (
    "nick", "sender", "vin", "brand", "series", "models",
    "displacement", "engine", "yearRange", "driveMode", "gearboxType",
)

DEFAULT_TEMPLATE = (
    "车架号: {vin}\n"
    "{brand} {series}\n"
    "车型: {models}\n"
    "年款: {yearRange}\n"
    "发动机: {engine}\n"
    "排量: {displacement}\n"
    "驱动: {driveMode}\n"
    "变速箱: {gearboxType}\n"
    "请核实车架号与实车是否一致，适配数据仅供参考，如有差异请及时反馈"
)

DEFAULT_CONFIG: dict[str, Any] = {
    "backend": {
        "poll_seconds": 3,
        "watch_groups": [],
        "watch_private": [],
        "bot_name": "",
        "require_at_in_group": True,
        "mention_reply": True,
        "skip_history_on_start": True,
        "scan_unread_for_commands": True,
    },
    "ocr": {
        "enhance_small_text": True,
    },
    "image_vision": {
        "enabled": True,
        "x_ratio": 0.55,
        "y_offset": 30,
        "wait_seconds": 1.0,
        "timeout_seconds": 60,
    },
    "qp11": {
        "base_url": "http://127.0.0.1:5000",
        "bot_api_key": "",
        "timeout_seconds": 30,
        "config_refresh_seconds": 300,
    },
    "fitment": {
        "enabled": False,
        "linkBaseUrl": "",
        "linkSecret": "",
        "linkHours": 168,
    },
    "behavior": {
        "dedupe_seconds": 600,
    },
    "admin": {
        "names": [],
        "bind_keywords": ["绑定管理员"],
        "unbind_keywords": ["解绑管理员"],
        "enable_keywords": ["开启监听"],
        "disable_keywords": ["关闭监听"],
        "status_keywords": ["监听状态"],
    },
    "fallback_reply_template": DEFAULT_TEMPLATE,
    "log_level": "INFO",
}


# ---------------------------------------------------------------- 日志

def setup_logging(level: str = "INFO") -> None:
    LOG_DIR.mkdir(parents=True, exist_ok=True)
    logger = logging.getLogger("vinbot")
    logger.setLevel(getattr(logging, level.upper(), logging.INFO))
    logger.handlers.clear()

    fmt = logging.Formatter("%(asctime)s [%(levelname)s] %(message)s")

    console = logging.StreamHandler(sys.stdout)
    console.setFormatter(fmt)
    logger.addHandler(console)

    fh = logging.handlers.RotatingFileHandler(
        LOG_DIR / "vinbot.log", maxBytes=5 * 1024 * 1024, backupCount=5, encoding="utf-8"
    )
    fh.setFormatter(fmt)
    logger.addHandler(fh)


log = logging.getLogger("vinbot")


# ---------------------------------------------------------------- 配置

def _deep_merge(base: dict, override: dict) -> dict:
    result = dict(base)
    for key, value in (override or {}).items():
        if isinstance(value, dict) and isinstance(result.get(key), dict):
            result[key] = _deep_merge(result[key], value)
        else:
            result[key] = value
    return result


def load_config(path: Path) -> dict[str, Any]:
    if not path.exists():
        raise FileNotFoundError(
            f"找不到配置文件 {path}\n请复制 config.example.json 为 config.json 后填写。"
        )
    with open(path, "r", encoding="utf-8-sig") as f:
        return _deep_merge(DEFAULT_CONFIG, json.load(f))


# ---------------------------------------------------------------- 纯函数（可自检）

def normalize_ocr(text: str | None) -> str:
    """OCR 文本归一：大小写统一，替换 VIN 中不可能出现的混淆字符。"""
    return (text or "").upper().translate(OCR_CONFUSION)


def extract_vin(text: str | None) -> str | None:
    """从（OCR）文本中提取第一个合法 17 位 VIN。"""
    if not text:
        return None
    m = VIN_RE.search(normalize_ocr(text))
    return m.group(0) if m else None


def strip_mention(text: str) -> str:
    """去掉开头的 @昵称 片段（微信 4.x 群聊 @ 会在正文前拼 @昵称）。"""
    return re.sub(r"^\s*@[^\s\u2005]+[\s\u2005]*", "", text or "")


def clean_chat_name(name: str | None) -> str:
    """规范化会话名：去控制字符、去成员数后缀与 OCR 噪声（Q / =）。"""
    s = re.sub(r"[\x00-\x1f]", "", (name or "")).strip()
    s = re.sub(r"[（(]\d{1,4}[)）]$", "", s).strip()  # 群名后的 (215)
    if len(s) > 3 and s.endswith("Q"):
        s = s[:-1].strip()
    if s.endswith("="):
        s = s[:-1].strip()
    return s


def normalize_base_url(url: str) -> str:
    """规范化详情页地址：补 http:// 与默认端口 5000（B 点 QP11 的端口）。

    用户常直接填 192.168.110.180，若不补协议/端口，微信里的链接不可点，
    浏览器也会去 80 端口导致打不开。
    """
    url = (url or "").strip().rstrip("/")
    if not url:
        return ""
    if not re.match(r"^https?://", url, re.IGNORECASE):
        url = "http://" + url
    parts = urlsplit(url)
    netloc = parts.netloc
    if netloc and ":" not in netloc:
        netloc += ":5000"
    return urlunsplit((parts.scheme, netloc, parts.path.rstrip("/"), "", ""))


# 公众号/服务号等系统会话：不要点击、不要识别（点开会打开文章，且没有输入框）
SYSTEM_CHAT_MARKS = ("公众号", "服务号", "订阅号")


def is_system_chat(name: str | None) -> bool:
    s = (name or "").strip()
    return bool(s) and any(mark in s for mark in SYSTEM_CHAT_MARKS)


GROUP_SUFFIX_RE = re.compile(r"[（(]\s*\d{1,5}\s*[)）]\s*$")


def title_is_group(raw: str | None) -> bool:
    """标题是否群聊：微信群标题带人数后缀（OCR 可能输出全角括号）。"""
    if not raw:
        return False
    if GROUP_SUFFIX_RE.search(raw.strip()):
        return True
    return parse_title(raw)[1]


def valid_chat_name(name: str | None) -> bool:
    """过滤会话列表里的「最后一条消息预览」等非会话名行。"""
    s = (name or "").strip()
    if not s or len(s) > 24:
        return False
    if extract_vin(s):              # 预览是车架号
        return False
    if ":" in s or "/" in s:        # 时间/日期
        return False
    if re.fullmatch(r"\d{8,}", s):  # 长数字（时间戳等）
        return False
    if s.startswith("[") or s.startswith("【"):  # [图片]/[文件]
        return False
    return True


def render_reply(template: str, values: dict[str, str]) -> str:
    text = template or DEFAULT_TEMPLATE
    for field in TEMPLATE_FIELDS:
        text = text.replace("{" + field + "}", values.get(field, "") or "")
    # 去掉空行与“年款:”这类值为空的整行，避免回复里出现空字段
    lines = []
    for line in text.splitlines():
        s = line.strip()
        if not s or s.endswith(":") or s.endswith("："):
            continue
        lines.append(line.rstrip())
    return "\n".join(lines).strip()


def build_reply(template: str, values: dict[str, str], is_group: bool,
                mention: bool, sender: str) -> str:
    body = render_reply(template, values)
    # 模板里自带 @（如旧配置的 "@{nick} ..."）时不再重复追加，避免出现两个 @
    if is_group and mention and sender and not body.startswith("@"):
        # @用户名 后换行，解析结果另起一段（@ 后的空格用于微信识别提及）
        return f"@{sender} \n{body}"
    return body


# ---------------------------------------------------------------- QP11

class Qp11Client:
    def __init__(self, cfg: dict[str, Any]):
        qp = cfg["qp11"]
        self.base_url = str(qp["base_url"]).rstrip("/")
        self.bot_api_key = str(qp["bot_api_key"] or "")
        self.timeout = float(qp.get("timeout_seconds", 30))
        self._client = httpx.AsyncClient(timeout=self.timeout)

    @property
    def _headers(self) -> dict[str, str]:
        return {"X-Bot-Key": self.bot_api_key}

    async def fetch_runtime_config(self) -> dict[str, Any] | None:
        try:
            r = await self._client.get(f"{self.base_url}/api/wechat-bot/config", headers=self._headers)
            return r.json() if r.status_code == 200 else None
        except Exception as ex:  # noqa: BLE001
            log.warning("拉取 QP11 配置异常: %s", ex)
            return None

    async def decode_vin(self, vin: str) -> dict[str, Any] | None:
        try:
            r = await self._client.post(
                f"{self.base_url}/api/vin/decode", headers=self._headers, json={"vin": vin}
            )
            if r.status_code != 200:
                log.warning("VIN 解码 HTTP %s: %s", r.status_code, r.text[:200])
                return None
            data = r.json()
            if not data.get("success"):
                log.info("VIN %s 解码失败: %s", vin, data.get("error"))
                return None
            return data
        except Exception as ex:  # noqa: BLE001
            log.error("调用 VIN 解码异常: %s", ex)
            return None

    async def fetch_fitment(self, vin: str, keyword: str = "") -> dict[str, Any] | None:
        """配件适配摘要（QP11 本地接口，返回车型 + 配件列表，不含价格）。"""
        try:
            r = await self._client.post(
                f"{self.base_url}/api/vin/fitment",
                headers=self._headers,
                json={"vin": vin, "keyword": keyword},
            )
            if r.status_code != 200:
                log.warning("查询配件适配 HTTP %s: %s", r.status_code, r.text[:200])
                return None
            data = r.json()
            return data if data.get("success") else None
        except Exception as ex:  # noqa: BLE001
            log.warning("查询配件适配异常: %s", ex)
            return None

    async def update_watch_groups(self, action: str, group: str) -> bool:
        """管理员指令：增删监听群（QP11 写回 appsettings，桌面端下次打开可见）。"""
        try:
            r = await self._client.post(
                f"{self.base_url}/api/wechat-bot/watch-groups",
                headers=self._headers,
                json={"action": action, "group": group},
            )
            if r.status_code != 200:
                log.warning("更新监听群 HTTP %s: %s", r.status_code, r.text[:200])
                return False
            return True
        except Exception as ex:  # noqa: BLE001
            log.warning("更新监听群异常: %s", ex)
            return False

    async def close(self) -> None:
        await self._client.aclose()


# ---------------------------------------------------------------- 机器人

class VinBot:
    def __init__(self, cfg: dict[str, Any], dry_run: bool = False,
                 backend: Any | None = None):
        self.cfg = cfg
        self.dry_run = dry_run
        self.backend = backend
        self.qp11 = Qp11Client(cfg)

        b = cfg["backend"]
        self.poll_seconds = float(b.get("poll_seconds", 3))
        self.groups = [s for s in b.get("watch_groups", []) if s]
        self.privates = [s for s in b.get("watch_private", []) if s]
        self.bot_name = str(b.get("bot_name") or "")
        self.require_at = bool(b.get("require_at_in_group", True))
        self.mention_reply = bool(b.get("mention_reply", True))
        self.skip_history = bool(b.get("skip_history_on_start", True))
        self.scan_unread = bool(b.get("scan_unread_for_commands", True))

        self._seen: dict[str, tuple[float, int | None]] = {}
        self._scan_at: dict[str, float] = {}
        self._did_action = False  # 本轮是否真的回复/执行了指令（决定离开前是否补读）
        self._primed: set[str] = set()
        self._dedupe_seconds = int(cfg["behavior"].get("dedupe_seconds", 600))
        self._runtime: dict[str, Any] = {}
        self._runtime_at = 0.0
        self._cfg_path = str(cfg.get("_config_path") or (BASE_DIR / "config.json"))

        admin = cfg.get("admin") or {}
        self.admins = [str(n).strip() for n in admin.get("names", []) if str(n).strip()]
        self._admin_keywords = admin

    def _reload_api_key(self) -> None:
        """桌面端保存设置时会改写 config.json 的接口密钥，这里定时热加载。"""
        try:
            with open(self._cfg_path, "r", encoding="utf-8-sig") as f:
                data = json.load(f)
            key = str(((data.get("qp11") or {}).get("bot_api_key")) or "").strip()
            if key and key != self.qp11.bot_api_key:
                self.qp11.bot_api_key = key
                log.info("已从 config.json 重新加载机器人接口密钥")
        except Exception:  # noqa: BLE001
            pass

    # ------------------------------ 运行期配置（桌面端可改）
    async def refresh_runtime_config(self, force: bool = False) -> None:
        interval = float(self.cfg["qp11"].get("config_refresh_seconds", 300))
        if not force and time.time() - self._runtime_at < interval:
            return
        # 无论成功与否都记录尝试时间，避免 QP11 未启动时每 3 秒重试刷屏
        self._runtime_at = time.time()
        self._reload_api_key()
        data = await self.qp11.fetch_runtime_config()
        if data is not None:
            self._runtime = data
            self._apply_ocr_config()
            log.info("已同步 QP11 配置: enabled=%s watchGroups=%s",
                     data.get("enabled"), data.get("watchGroups"))

    def _apply_ocr_config(self) -> None:
        """应用 QP11 下发的小字增强开关（未下发时用本地 config.json）。"""
        if self.backend is None or not hasattr(self.backend, "_enhance_small_text"):
            return
        runtime_ocr = (self._runtime.get("ocr") or {}) if self._runtime else {}
        local_ocr = self.cfg.get("ocr") or {}
        value = runtime_ocr.get("enhanceSmallText", local_ocr.get("enhance_small_text", True))
        new_value = bool(value)
        if new_value != bool(getattr(self.backend, "_enhance_small_text", True)):
            self.backend._enhance_small_text = new_value
            log.info("小字增强识别：%s", "开启" if new_value else "关闭")

    @property
    def enabled(self) -> bool:
        return bool(self._runtime.get("enabled", True))

    @property
    def template(self) -> str:
        return (self._runtime.get("replyTemplate")
                or self.cfg.get("fallback_reply_template") or DEFAULT_TEMPLATE)

    # ------------------------------ 管理员指令
    def _norm(self, s: str) -> str:
        return re.sub(r"[\s\u2005\u200b]", "", (s or "")).casefold()

    def _is_admin(self, sender: str) -> bool:
        n = self._norm(sender)
        return any(self._norm(a) == n for a in self.admins)

    def _match_cmd(self, text: str) -> str | None:
        t = self._norm(text)
        mapping = (
            ("bind_keywords", "bind"), ("unbind_keywords", "unbind"),
            ("enable_keywords", "enable"), ("disable_keywords", "disable"),
            ("status_keywords", "status"),
        )
        for key, cmd in mapping:
            for kw in self._admin_keywords.get(key, []) or []:
                if kw and self._norm(str(kw)) == t:
                    return cmd
        return None

    def _effective_groups(self) -> list[str]:
        if self._runtime:
            return [g for g in (self._runtime.get("watchGroups") or []) if g]
        return list(self.groups)

    def _apply_groups(self, groups: list[str]) -> None:
        self.groups = list(groups)
        if self._runtime:
            self._runtime["watchGroups"] = list(groups)

    def _save_admins(self) -> None:
        try:
            p = Path(self._cfg_path)
            data = json.loads(p.read_text(encoding="utf-8-sig")) if p.exists() else {}
            data.setdefault("admin", {})["names"] = self.admins
            p.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
        except Exception as ex:  # noqa: BLE001
            log.warning("保存管理员失败: %s", ex)

    def _send_current(self, text: str) -> bool:
        """向当前已打开的会话发送（不按名字切换，规避 OCR 名称不准）。"""
        try:
            import pyautogui
            import pyperclip

            rect = self.backend._input_box_rect()  # type: ignore[attr-defined]
            if not rect:
                log.warning("无法定位输入框")
                return False
            cx = rect[0] + rect[2] // 2
            cy = rect[1] + rect[3] // 2
            self.backend._foreground()  # type: ignore[attr-defined]
            pyautogui.click(cx, cy)
            time.sleep(0.3)
            pyperclip.copy(text)
            time.sleep(0.1)
            pyautogui.hotkey("ctrl", "v")
            time.sleep(0.2)
            pyautogui.press("enter")
            return True
        except Exception as ex:  # noqa: BLE001
            log.warning("当前会话发送失败: %s", ex)
            return False

    async def _send(self, chat: str, text: str) -> None:
        # 已请求停止：不再操作微信界面（避免停止后仍点击/粘贴）
        if stop_requested():
            log.info("[%s] 已请求停止，取消本次回复", chat)
            return
        if self.dry_run:
            log.info("[dry-run] 回复 [%s]: %s", chat, text)
            return
        ok = False
        try:
            ok = bool(self.backend.send_text(chat, text))
        except Exception as ex:  # noqa: BLE001
            log.warning("[%s] 按名称发送异常: %s", chat, ex)
        if not ok:
            # 名字来自 OCR 可能不准：退化为直接发到当前打开的会话
            ok = self._send_current(text)
            if ok:
                log.info("[%s] 已改为发送到当前会话", chat)
        if not ok:
            log.warning("[%s] 回复发送失败", chat)

    async def _handle_admin_command(self, chat: str, sender: str, cmd: str | None,
                                    is_group: bool) -> bool:
        if cmd is None:
            return False
        self._did_action = True

        # 绑定/解绑只在私聊
        if cmd in ("bind", "unbind"):
            if is_group:
                return True
            name = (sender or "").strip()
            if cmd == "bind":
                # 名称来源可能是消息正文（OCR 误判），拒绝把指令本身当昵称
                if self._match_cmd(name) or extract_vin(name):
                    await self._send(chat, "未识别到你的昵称，请稍后重发「绑定管理员」")
                    return True
                if self._is_admin(name):
                    await self._send(chat, f"你已经是管理员：{name}")
                elif self.admins:
                    await self._send(chat, f"已存在管理员：{self.admins[0]}，请先由该管理员私聊发送「解绑管理员」")
                else:
                    self.admins.append(name)
                    self._save_admins()
                    log.info("已绑定管理员：%s", name)
                    await self._send(chat, f"已绑定管理员：{name}")
            else:
                if self._is_admin(name):
                    self.admins = [a for a in self.admins if self._norm(a) != self._norm(name)]
                    self._save_admins()
                    await self._send(chat, "已解绑管理员")
                else:
                    await self._send(chat, "你不是管理员")
            return True

        # 群/私聊判定在部分微信版本上不可靠（标题无括号人数），
        # 因此「开启/关闭监听」不强制要求是群：对当前会话生效即可。
        if not self._is_admin(sender):
            log.info("[%s] 非管理员指令已忽略：%s", chat, sender)
            return True

        groups = self._effective_groups()
        if cmd == "enable":
            ok = await self.qp11.update_watch_groups("add", chat)
            if ok and chat not in groups:
                groups.append(chat)
                self._apply_groups(groups)
            await self._send(chat, f"已开启监听：{chat}" if ok else "开启监听失败：QP11 接口不可用")
        elif cmd == "disable":
            ok = await self.qp11.update_watch_groups("remove", chat)
            if ok:
                groups = [g for g in groups if g != chat]
                self._apply_groups(groups)
            await self._send(chat, f"已关闭监听：{chat}" if ok else "关闭监听失败：QP11 接口不可用")
        else:
            await self._send(chat, f"本群{'监听中' if chat in groups else '未监听'}")
        return True

    # ------------------------------ 去重
    @staticmethod
    def _msg_key(chat: str, msg: Any) -> str:
        """去重键。

        注意：视觉后端的 msg.id 是「当前画面序号」(visual_1/2…)，每轮都会重复，
        不能用作去重依据。文本用 内容+发送者；图片额外带纵坐标。
        文本是否重复由 `_is_dup` 结合纵坐标变化方向判断。
        """
        y = getattr(msg, "y", None)
        if getattr(msg, "type", None) == MessageType.IMAGE:
            return f"{chat}|img|{msg.sender}|{y or 0}"
        return f"{chat}|{msg.type.value}|{msg.sender}|{msg.content}"

    def _is_dup(self, key: str, y: int | None = None) -> bool:
        """内容相同时，用“位置是否下移”区分新消息与重复读取。

        - 回复后微信整体上移，重读到的是同一条 → y 不变或变小 → 判重
        - 用户又发了一条相同内容 → 新消息在更下方 → y 明显变大 → 放行
        """
        now = time.time()
        for k in [k for k, (ts, _y) in self._seen.items()
                  if now - ts > self._dedupe_seconds]:
            self._seen.pop(k, None)
        if key in self._seen:
            _ts, last_y = self._seen[key]
            if "|img|" in key or y is None or last_y is None:
                return True
            if int(y) <= int(last_y) + 30:
                return True
            self._seen[key] = (now, y)
            return False
        self._seen[key] = (now, y)
        return False

    # ------------------------------ 处理一条消息
    async def handle(self, chat: str, msg: Any, is_group: bool,
                     is_watched: bool = True, allow_image: bool = True) -> None:
        if not getattr(msg, "sender", "") or msg.sender == "self":
            return

        key = self._msg_key(chat, msg)
        if self._is_dup(key, getattr(msg, "y", None)):
            return

        if stop_requested():
            return

        await self.refresh_runtime_config()
        if not self.enabled:
            return

        # ---- 图片消息：捕获原图 → 多模态模型识别 VIN ----
        if msg.type == MessageType.IMAGE:
            if allow_image:
                await self._handle_image(chat, msg, is_group)
            return
        if msg.type != MessageType.TEXT:
            return

        content = str(msg.content or "")

        # 管理员指令优先（群指令不要求 @）
        text = strip_mention(content).strip()
        cmd = self._match_cmd(text)
        if cmd and await self._handle_admin_command(chat, msg.sender, cmd, is_group):
            return

        if is_group and self.require_at and self.bot_name and f"@{self.bot_name}" not in content:
            return

        vin = extract_vin(content)
        if vin and is_watched:
            await self._reply_vin(chat, msg.sender, vin, is_group,
                                  self._extract_keyword(content, vin))

    async def _handle_image(self, chat: str, msg: Any, is_group: bool) -> None:
        if stop_requested():
            return
        iv = self.cfg.get("image_vision") or {}
        if not iv.get("enabled"):
            log.info("[%s] 图片识别未启用，跳过", chat)
            return
        y = getattr(msg, "y", None)
        if y is None:
            log.warning("[%s] 图片消息缺少坐标，无法捕获", chat)
            return

        self._did_action = True
        log.info("[%s] 捕获图片（y=%s）...", chat, y)
        img = capture_image(
            self.backend, int(y),
            float(iv.get("x_ratio", 0.55)),
            int(iv.get("y_offset", 30)),
            float(iv.get("wait_seconds", 1.0)),
        )
        if img is None:
            return

        llm = (self._runtime.get("llm") or {})
        reply_text = await recognize_vin(
            llm, image_to_png_b64(img), float(iv.get("timeout_seconds", 60))
        )
        if not reply_text:
            log.info("[%s] 图片识别无结果", chat)
            return
        log.info("[%s] 图片识别返回: %s", chat, reply_text[:80])

        vin = extract_vin(reply_text)
        if not vin:
            log.info("[%s] 图片中未识别到有效车架号", chat)
            return
        await self._reply_vin(chat, msg.sender, vin, is_group)

    @staticmethod
    def _extract_keyword(text: str, vin: str) -> str:
        """从“VIN+文字”里取品类筛选词：去掉 VIN 与 @ 提及，保留其余文字。"""
        s = re.sub(re.escape(vin), " ", text or "", flags=re.IGNORECASE)
        s = re.sub(r"@\S+", " ", s)
        return re.sub(r"\s+", " ", s).strip()

    async def _reply_vin(self, chat: str, sender: str, vin: str, is_group: bool,
                         keyword: str = "") -> None:
        started = time.time()
        log.info("[%s] 命中 VIN=%s 发送者=%s", chat, vin, sender)
        t_decode = time.time()
        data = await self.qp11.decode_vin(vin)
        decode_cost = time.time() - t_decode
        if not data:
            log.info("[%s] 解码失败，耗时 %.2fs", chat, decode_cost)
            return

        values = {
            "nick": sender,
            "sender": sender,
            "vin": data.get("vin") or vin,
            "brand": data.get("brand") or "",
            "series": data.get("series") or "",
            "models": data.get("models") or "",
            "displacement": data.get("displacement") or "",
            "engine": data.get("engine") or "",
            "yearRange": data.get("yearRange") or "",
            "driveMode": data.get("driveMode") or "",
            "gearboxType": data.get("gearboxType") or "",
        }
        # 发送者名可能取不到（图片消息 OCR 漏读时会退回会话名）：此时不要 @ 群名
        same_as_chat = not sender or clean_chat_name(sender) == clean_chat_name(chat)
        mention = self.mention_reply and not (is_group and same_as_chat)
        reply = build_reply(self.template, values, is_group, mention, sender)
        if not reply:
            return

        if self.dry_run:
            log.info("[dry-run] 拟回复到 [%s]:\n%s", chat, reply)
            return
        if stop_requested():
            log.info("[%s] 已请求停止，取消本次回复", chat)
            return

        sent = False
        try:
            sent = bool(self.backend.send_text(chat, reply))
        except Exception as ex:  # noqa: BLE001
            log.warning("[%s] 回复发送异常: %s", chat, ex)
        if sent:
            self._did_action = True
            log.info("[%s] 已回复（VIN=%s）总耗时 %.2fs（解码 %.2fs）",
                     chat, vin, time.time() - started, decode_cost)
            await self._send_fitment(chat, vin, keyword)
        else:
            log.warning("[%s] 回复发送失败", chat)

    # ------------------------------ 配件卡片
    def _fitment_cfg(self) -> dict[str, Any]:
        """运行时配置（QP11 下发）优先，本地 config.json 兜底。"""
        merged = dict(self.cfg.get("fitment") or {})
        if self._runtime:
            for k, v in (self._runtime.get("fitment") or {}).items():
                if v not in (None, ""):
                    merged[k] = v
        return merged

    @staticmethod
    def _sign_link(secret: str, vin: str, exp: int, keyword: str = "") -> str:
        return hmac.new(secret.encode("utf-8"), f"{vin}|{exp}|{keyword}".encode("utf-8"),
                        hashlib.sha256).hexdigest()

    async def _send_fitment(self, chat: str, vin: str, keyword: str = "") -> None:
        """解析结果之后：发完整适配清单链接（B 点 QP11 托管）。"""
        started = time.time()
        if stop_requested():
            return
        cfg = self._fitment_cfg()
        if not cfg.get("enabled"):
            return
        base = normalize_base_url(str(cfg.get("linkBaseUrl") or ""))
        secret = str(cfg.get("linkSecret") or "").strip()
        if not base or not secret:
            log.info("[%s] 未配置配件详情页地址/密钥，跳过完整清单链接", chat)
            return

        hours = int(cfg.get("linkHours") or 168)

        info = await self.qp11.fetch_fitment(vin, keyword)
        items = list((info or {}).get("items") or [])
        total = int((info or {}).get("total") or len(items))
        # 文字上展示识别出的词族（前减 · 下摆臂 · 拉杆），而不是整句原文
        terms = list((info or {}).get("filterTerms") or [])
        display_kw = " · ".join(terms)

        if stop_requested():
            return

        # 详情链接（B 点内网直接打开，关键词参与签名）
        exp = int(time.time()) + max(hours, 1) * 3600
        sig = self._sign_link(secret, vin, exp, keyword)
        url = f"{base}/vinfit?vin={vin}&exp={exp}&sig={sig}"
        if keyword:
            url += "&kw=" + quote(keyword, safe="")
        if info is not None:
            suffix = f"（筛选：{display_kw}）" if display_kw else ""
            text = f"适配配件 {total} 项{suffix}，完整清单：{url}"
        else:
            text = f"完整适配清单：{url}"
        await self._send(chat, text)
        log.info("[%s] 完整清单已发送，耗时 %.2fs", chat, time.time() - started)

    # ------------------------------ 轮询
    def _current_targets(self) -> list[tuple[str, bool]]:
        """监听目标：优先用桌面端下发的 watchGroups（勾选项），否则用本地配置。"""
        if self._runtime:
            groups = list(self._runtime.get("watchGroups") or [])
        else:
            groups = list(self.groups)
        # 过滤配置模板里的占位名称与公众号/服务号
        groups = [g for g in groups
                  if g and not g.startswith("请填写") and not is_system_chat(g)]
        targets = [(g, True) for g in groups]
        targets += [(p, False) for p in self.privates if not is_system_chat(p)]
        return targets

    @staticmethod
    def _title_key(title: str) -> str:
        """标题一致性比较用的归一化键（忽略空白/控制字符差异）。"""
        return re.sub(r"[\s\x00-\x1f]+", "", title or "")

    def _read_title_with_retry(self, attempts: int = 4, consistent: bool = True) -> str:
        """读标题；consistent=True 时要求连续两帧一致（更准但更慢）。

        未读批量扫描用 consistent=False（单次读到即用），当前会话兜底用 True。
        """
        try:
            self.backend._foreground()  # type: ignore[attr-defined]
        except Exception:  # noqa: BLE001
            pass
        reads: list[str] = []
        for i in range(attempts):
            try:
                t = str(self.backend.read_title() or "")
            except Exception:  # noqa: BLE001
                t = ""
            t = re.sub(r"[\x00-\x1f]", "", t).strip()
            if t:
                reads.append(t)
                if not consistent:
                    return t
                if len(reads) >= 2 and self._title_key(reads[-1]) == self._title_key(reads[-2]):
                    return reads[-1]
            if i < attempts - 1:
                time.sleep(0.5)
        if not reads:
            return ""
        # 没有“连续一致”：取出现次数最多的结果（至少两次才可信），否则取最后一次
        counts = Counter(self._title_key(x) for x in reads)
        best_key, cnt = counts.most_common(1)[0]
        if cnt >= 2:
            for x in reversed(reads):
                if self._title_key(x) == best_key:
                    return x
        return reads[-1]

    async def _process_scan_chat(self, title: str, watched: set[str],
                                 force: bool = False) -> None:
        if stop_requested():
            return
        # 群聊判定必须在 clean_chat_name 之前：清洗会去掉标题里的“(215)”人数后缀
        raw_title = title
        title = clean_chat_name(title)
        if not title:
            return
        if is_system_chat(title):
            log.debug("[%s] 公众号/服务号会话，跳过", title)
            return
        # 同一会话短时间只处理一次，避免反复读取；但由未读角标触发的会话
        # 已经被点开（微信会把新消息自动标为已读），此时必须处理，不能跳过。
        now = time.time()
        if not force and now - self._scan_at.get(title, 0.0) < 5.0:
            return
        self._scan_at[title] = now
        try:
            msgs = self.backend.get_messages(title, assume_switched=True, include_media=False)
        except Exception as ex:  # noqa: BLE001
            log.warning("[%s] 读取未读会话失败: %s", title, ex)
            return
        groups_clean = {clean_chat_name(g) for g in self._effective_groups()}
        is_group = title_is_group(raw_title) or title in groups_clean or title.endswith("群")
        is_watched = title in {clean_chat_name(x) for x in watched}
        # 后端读消息时会用标题区 OCR 刷新群聊标记（含人数括号），比本函数更权威
        if getattr(self.backend, "_current_is_group", False):
            is_group = True
        # 文本车架号：私聊默认回复；群聊必须勾选监听才回复（防止向未勾选群乱发）
        # 图片仍只对勾选群识别
        allow_vin = is_watched or not is_group
        allow_image = title in groups_clean
        if is_group and msgs:
            # 群聊发送者名 OCR 漏读时多读一帧补全（影响 @ 谁）
            msgs = self._refine_senders(title, msgs, True)

        async def _handle_batch(batch) -> None:
            for m in batch:
                if stop_requested():
                    return
                log.info("[未读]   %s %s: %s", m.type.value, m.sender, m.content[:40])
                try:
                    await self.handle(title, m, is_group, is_watched=allow_vin,
                                      allow_image=allow_image)
                except Exception as ex:  # noqa: BLE001
                    log.error("[%s] 处理消息异常（已跳过）: %s", title, ex)

        if msgs:
            log.info("[未读] %s（群=%s 监听=%s 图片识别=%s）消息 %d 条",
                     title, is_group, is_watched, allow_image, len(msgs))
        self._did_action = False
        await _handle_batch(msgs)
        # 处理期间会话一直开着（切换/HTTP 解码/发送消息耗时数秒），这段时间
        # 新到的消息会被微信当成"已读"清掉红点；离开前补读一次再切走，避免
        # 「切换会话瞬间上个会话的新消息被丢弃」。重复消息由 handle 内部去重。
        # 本轮没有真正回复/执行指令时不补读，避免纯聊天群白多一次 OCR。
        if msgs and self._did_action and not stop_requested():
            try:
                late = self.backend.get_messages(title, assume_switched=True, include_media=False)
            except Exception as ex:  # noqa: BLE001
                late = []
                log.warning("[%s] 离开前补读失败: %s", title, ex)
            if late:
                log.info("[未读] %s 离开前补读 %d 条（重复消息自动去重）", title, len(late))
                await _handle_batch(late)
        # 被动读取后主动清未读，避免红点残留导致每轮重复切换
        try:
            self.backend.mark_session_read()
        except Exception:  # noqa: BLE001
            pass

    def _refine_senders(self, chat: str, msgs: list[Any], is_group: bool) -> list[Any]:
        """群聊发送者名缺失或等于群名时，再读一帧匹配同一条消息，补出真实昵称。"""
        if not is_group or not msgs:
            return msgs

        def bad_sender(m: Any) -> bool:
            s = str(getattr(m, "sender", "") or "").strip()
            return not s or clean_chat_name(s) == clean_chat_name(chat)

        if not any(bad_sender(m) for m in msgs):
            return msgs
        try:
            time.sleep(0.35)
            again = self.backend.get_messages(chat, assume_switched=True, include_media=True)
        except Exception:  # noqa: BLE001
            return msgs
        if not again:
            return msgs

        fixed: list[Any] = []
        for m in msgs:
            if not bad_sender(m):
                fixed.append(m)
                continue
            matched = ""
            for n in again:
                if getattr(n, "type", None) != getattr(m, "type", None):
                    continue
                if (getattr(n, "content", "") or "") != (getattr(m, "content", "") or ""):
                    continue
                if abs((getattr(n, "y", 0) or 0) - (getattr(m, "y", 0) or 0)) > 12:
                    continue
                ns = str(getattr(n, "sender", "") or "")
                if ns and clean_chat_name(ns) != clean_chat_name(chat):
                    matched = ns
                    break
            fixed.append(replace(m, sender=matched) if matched else m)

        if any(str(getattr(a, "sender", "")) != str(getattr(b, "sender", ""))
               for a, b in zip(msgs, fixed)):
            log.info("[%s] 发送者名补读: %s", chat,
                     ", ".join(str(getattr(b, "sender", "")) for b in fixed))
        return fixed

    @staticmethod
    def _valid_chat_name(name: str) -> bool:
        return valid_chat_name(clean_chat_name(name))

    def _resolve_selected_chat(self) -> str:
        """当前会话名：优先读顶部标题，失败再用列表选中行。"""
        title = self._read_title_with_retry()
        if title:
            return title
        try:
            shot = self.backend._refresh(force=True, foreground=False)  # type: ignore[attr-defined]
            mapping = self.backend._extract_session_names(shot) if shot else {}  # type: ignore[attr-defined]
            for name, (_x, y) in mapping.items():
                if not self._valid_chat_name(str(name)):
                    continue
                try:
                    if self.backend._is_row_selected(y):  # type: ignore[attr-defined]
                        return str(name)
                except Exception:  # noqa: BLE001
                    continue
        except Exception as ex:  # noqa: BLE001
            log.debug("定位选中会话失败: %s", ex)
        return ""

    async def _scan_unread_commands(self) -> None:
        """扫描未读会话 + 当前会话：让「不在监听列表」的群/私聊也能收到管理员指令。"""
        if not hasattr(self.backend, "iter_unread_sessions"):
            return
        watched = {clean_chat_name(x) for x in (set(self._effective_groups()) | set(self.privates))}
        # 必须逐条惰性消费：iter_unread_sessions() 每产出一个角标就会点击该会话。
        # 若先 list() 把所有会话点一遍再处理，前面被点开的会话会被微信自动标记
        # 已读、红点消失，消息就再也读不到了。
        unread = self.backend.iter_unread_sessions()
        scanned = 0
        while scanned < 5:
            if stop_requested():
                return
            try:
                badge = next(unread)
            except StopIteration:
                break
            except Exception as ex:  # noqa: BLE001
                log.warning("未读会话扫描失败: %s", ex)
                break
            scanned += 1
            # 优先读顶部标题（4.1.10.27 实测最准），失败再用列表/红圈锚定
            # 批量扫描用单次读取，避免每个未读会话都多读一帧拖慢整体
            title = self._read_title_with_retry(consistent=False)
            if not title:
                try:
                    shot = self.backend._refresh(force=True, foreground=False)  # type: ignore[attr-defined]
                    mapping = self.backend._extract_session_names(shot) if shot else {}  # type: ignore[attr-defined]
                    if mapping:
                        bx, by = badge
                        candidates = [(n, xy) for n, xy in mapping.items()
                                      if self._valid_chat_name(str(n))]
                        if candidates:
                            best_name, best_xy = min(candidates, key=lambda kv: abs(kv[1][1] - by))
                            if abs(best_xy[1] - by) < 40:
                                title = str(best_name)
                except Exception as ex:  # noqa: BLE001
                    log.warning("按会话列表定位名称失败: %s", ex)
            if not title and hasattr(self.backend, "_anchor_badge"):
                try:
                    title = str(self.backend._anchor_badge(*badge) or "").strip()
                except Exception:  # noqa: BLE001
                    title = ""
            if not title:
                log.warning("未读会话读取后拿不到标题，跳过")
                continue
            if is_system_chat(clean_chat_name(title)):
                log.debug("[%s] 公众号/服务号会话，跳过", title)
                continue
            await self._process_scan_chat(title, watched, force=True)

        # 兜底：当前打开的会话（未读点击后通常停留在此）
        current = self._resolve_selected_chat()
        if current:
            await self._process_scan_chat(current, watched)

    async def run(self) -> None:
        await self.refresh_runtime_config(force=True)
        if not self.qp11.bot_api_key:
            log.warning("未配置 qp11.bot_api_key，QP11 接口将返回 401")

        if not self._current_targets():
            log.warning("当前没有勾选监听群（桌面端 系统设置 → 微信机器人），将等待配置更新")

        if not self.bot_name and self.require_at:
            log.warning("未配置 backend.bot_name，群聊 @ 判定将跳过")

        while True:
            if stop_requested():
                log.info("收到停止标记，机器人退出")
                return
            await self.refresh_runtime_config()  # 定时同步桌面端的勾选

            # 先轮询明确监听的群/私聊（业务主路径，延迟最低）
            targets = self._current_targets()
            for chat, is_group in targets:
                if stop_requested():
                    return
                try:
                    msgs = self.backend.get_messages(chat, include_media=True)
                    if is_group and msgs:
                        msgs = self._refine_senders(chat, msgs, True)
                except Exception as ex:  # noqa: BLE001
                    log.warning("[%s] 读取消息失败: %s", chat, ex)
                    continue

                if chat not in self._primed:
                    # 首次读取：只登记，不回复历史消息
                    self._primed.add(chat)
                    if self.skip_history:
                        for m in msgs:
                            self._seen[self._msg_key(chat, m)] = (
                                time.time(), getattr(m, "y", None))
                        log.info("[%s] 首次读取 %s 条，已跳过历史消息", chat, len(msgs))
                        continue

                for m in msgs:
                    if stop_requested():
                        return
                    try:
                        await self.handle(chat, m, is_group)
                    except Exception as ex:  # noqa: BLE001
                        log.error("[%s] 处理消息异常（已跳过）: %s", chat, ex)

            # 未读扫描：管理员指令 + 不在监听列表里的私聊 VIN（放在监听目标之后）
            if self.scan_unread:
                await self._scan_unread_commands()

            await asyncio.sleep(max(self.poll_seconds, 5) if not targets
                                else self.poll_seconds)

    async def close(self) -> None:
        await self.qp11.close()


# ---------------------------------------------------------------- 自检 / 联调

def acquire_single_instance() -> bool:
    """Windows 命名互斥：防止同一台机器启动多个机器人实例（都会操作微信界面）。"""
    global _MUTEX
    try:
        import ctypes

        _MUTEX = ctypes.windll.kernel32.CreateMutexW(None, False, "Global\\QP11VinBotMutex")
        return ctypes.windll.kernel32.GetLastError() != 183  # ERROR_ALREADY_EXISTS
    except Exception:  # noqa: BLE001
        return True


def stop_requested() -> bool:
    return STOP_FILE.exists()


def request_stop() -> None:
    try:
        STOP_FILE.write_text("1", encoding="ascii")
    except Exception:  # noqa: BLE001
        pass


def clear_stop() -> None:
    try:
        STOP_FILE.unlink()
    except Exception:  # noqa: BLE001
        pass


def selftest() -> int:
    failures = 0

    def check(name: str, actual: Any, expected: Any) -> None:
        nonlocal failures
        ok = actual == expected
        print(f"[{'OK' if ok else 'FAIL'}] {name}: {actual!r}")
        if not ok:
            failures += 1
            print(f"       期望: {expected!r}")

    check("纯 VIN", extract_vin("LFV2A21K8J4123456"), "LFV2A21K8J4123456")
    check("小写", extract_vin("lfv2a21k8j4123456"), "LFV2A21K8J4123456")
    check("OCR 混淆 O/I 纠正", extract_vin("LFV2A21K8J4I23456"), "LFV2A21K8J4123456")
    check("句中", extract_vin("@车架号助手 LFV2A21K8J4123456 谢谢"), "LFV2A21K8J4123456")
    check("位数不足", extract_vin("LFV2A21K8J412345"), None)
    check("无 VIN", extract_vin("你好在吗"), None)

    values = {"sender": "张三", "nick": "张三", "vin": "LFV2A21K8J4123456",
              "brand": "大众", "series": "速腾", "models": "1.4T",
              "displacement": "1.4T", "engine": "EA211"}
    group = build_reply(DEFAULT_TEMPLATE, values, True, True, "张三")
    check("群聊 @发送者后换行", group.startswith("@张三 \n车架号"), True)
    legacy = build_reply("@{nick} 车架号 {vin} 解析结果", values, True, True, "张三")
    check("模板自带@不重复", legacy, "@张三 车架号 LFV2A21K8J4123456 解析结果")
    private = build_reply(DEFAULT_TEMPLATE, values, False, True, "张三")
    check("私聊不带@", private.startswith("车架号"), True)
    check("解析结果带核实提示",
          private.endswith("请核实车架号与实车是否一致，适配数据仅供参考，如有差异请及时反馈"), True)

    check("公众号会话", is_system_chat("公众号"), True)
    check("服务号会话", is_system_chat("服务号"), True)
    check("普通群不是系统会话", is_system_chat("长远bug反馈群"), False)
    check("标题一致性键", VinBot._title_key("长远 bug\n反馈群"), "长远bug反馈群")
    check("群标题(215)", title_is_group("长远bug反馈群(215)"), True)
    check("群标题全角括号", title_is_group("长远bug反馈群（215）"), True)
    check("私聊标题", title_is_group("0000"), False)

    # 同一条消息被重复读到要能去重，用户连发两条一模一样的车架号要分别处理
    from types import SimpleNamespace

    def _fake(y: int | None) -> Any:
        return SimpleNamespace(type=MessageType.TEXT, sender="0000",
                               content="LSGZK83L4MA076833", y=y)

    k1 = VinBot._msg_key("0000", _fake(100))
    check("同内容键一致", VinBot._msg_key("0000", _fake(180)), k1)
    _bot = VinBot(dict(DEFAULT_CONFIG))
    check("首次处理放行", _bot._is_dup(k1, 100), False)
    check("同条重读（位置上移）判重", _bot._is_dup(k1, 80), True)
    check("新发一条（位置下移）放行", _bot._is_dup(k1, 200), False)

    print(f"\n自检完成：{'全部通过' if failures == 0 else f'{failures} 项失败'}")
    return 0 if failures == 0 else 1


def probe(cfg: dict[str, Any], chat: str | None, json_out: bool = False) -> int:
    try:
        backend = create_backend("visual")
        backend._enhance_small_text = bool((cfg.get("ocr") or {}).get("enhance_small_text", True))
    except BackendConfigError as ex:
        print(f"环境配置不满足: {ex}", file=sys.stderr)
        return 1
    except BackendUnavailableError as ex:
        print(f"微信后端不可用: {ex}", file=sys.stderr)
        return 1
    try:
        sessions = list(backend.iter_sessions())
        if json_out:
            # 清洗 OCR 噪声：去掉预览/时间行，去重保序
            names: list[str] = []
            seen: set[str] = set()
            for s in sessions:
                clean = clean_chat_name(s)
                if not valid_chat_name(clean) or clean in seen:
                    continue
                seen.add(clean)
                names.append(clean)
            print("SESSIONS_JSON:" + json.dumps(names, ensure_ascii=False), flush=True)
            return 0
        print("后端已连接。当前会话列表：")
        for s in sessions[:50]:
            print("  -", s)
        if chat:
            msgs = backend.get_messages(chat)
            print(f"\n[{chat}] 本轮消息 {len(msgs)} 条：")
            for m in msgs:
                print(f"  {m.type.value:6} {m.sender:12} {m.content[:60]}")
        return 0
    finally:
        try:
            backend.close()
        except Exception:  # noqa: BLE001
            pass


async def check_qp11(cfg: dict[str, Any]) -> int:
    client = Qp11Client(cfg)
    try:
        print(f"检查 QP11: {client.base_url}")
        data = await client.fetch_runtime_config()
        if data is None:
            print("失败：无法获取配置（检查 base_url / bot_api_key / Web 服务是否启动）")
            return 1
        print(json.dumps(data, ensure_ascii=False, indent=2))
        return 0
    finally:
        await client.close()


# ---------------------------------------------------------------- 入口

async def _amain(args: argparse.Namespace) -> int:
    cfg = load_config(Path(args.config))
    cfg["_config_path"] = str(Path(args.config).resolve())
    setup_logging(str(cfg.get("log_level") or "INFO"))

    if args.check_qp11:
        return await check_qp11(cfg)

    if args.probe:
        return probe(cfg, args.chat, json_out=args.json)

    backend = None
    try:
        # 微信窗口可能暂时隐藏/未登录：不退出进程，定时重试
        while backend is None:
            try:
                backend = create_backend("visual")
            except BackendConfigError as ex:
                log.error("微信视觉后端环境不满足: %s", ex)
                return 1
            except BackendUnavailableError as ex:
                log.warning("微信后端不可用：%s", ex)
                log.warning("请确认：微信 4.x 已登录、窗口未最小化、未被完全遮挡；15 秒后重试...")
                await asyncio.sleep(15)

        backend._enhance_small_text = bool((cfg.get("ocr") or {}).get("enhance_small_text", True))
        bot = VinBot(cfg, dry_run=args.dry_run, backend=backend)
        stop = asyncio.Event()

        def _stop(*_a: Any) -> None:
            log.info("收到退出信号...")
            stop.set()

        loop = asyncio.get_running_loop()
        for sig in (signal.SIGINT, signal.SIGTERM):
            try:
                loop.add_signal_handler(sig, _stop)
            except (NotImplementedError, AttributeError):
                pass

        run_task = asyncio.create_task(bot.run())
        stop_task = asyncio.create_task(stop.wait())
        try:
            await asyncio.wait({run_task, stop_task}, return_when=asyncio.FIRST_COMPLETED)
        finally:
            run_task.cancel()
            stop_task.cancel()
            await bot.close()
        return 0
    finally:
        try:
            if PID_FILE.exists() and PID_FILE.read_text(encoding="ascii").strip() == str(os.getpid()):
                PID_FILE.unlink()
        except Exception:  # noqa: BLE001
            pass
        if backend is not None:
            try:
                backend.close()
            except Exception:  # noqa: BLE001
                pass


def main() -> int:
    p = argparse.ArgumentParser(description="QP11 微信群车架号机器人（视觉版）")
    p.add_argument("--config", default=str(BASE_DIR / "config.json"))
    p.add_argument("--selftest", action="store_true")
    p.add_argument("--probe", action="store_true")
    p.add_argument("--chat", default=None, help="配合 --probe：读取指定会话一次")
    p.add_argument("--json", action="store_true", help="配合 --probe：仅输出 SESSIONS_JSON 单行")
    p.add_argument("--check-qp11", action="store_true")
    p.add_argument("--dry-run", action="store_true")
    args = p.parse_args()

    if args.selftest:
        return selftest()

    if not acquire_single_instance():
        log.warning("已有一个机器人实例在运行，本次启动退出")
        return 0

    clear_stop()  # 清理上次残留的停止标记
    # 先写 pid：桌面端点“启动”后立即显示运行中，不必等 OCR/后端初始化
    try:
        PID_FILE.parent.mkdir(parents=True, exist_ok=True)
        PID_FILE.write_text(str(os.getpid()), encoding="ascii")
    except Exception:  # noqa: BLE001
        pass

    try:
        return asyncio.run(_amain(args))
    except FileNotFoundError as ex:
        print(ex)
        return 2
    except KeyboardInterrupt:
        return 0
    except Exception:
        # 后台运行时没有控制台，必须把致命异常写进日志
        log.exception("机器人异常退出")
        return 1
    finally:
        clear_stop()
        try:
            if PID_FILE.exists() and PID_FILE.read_text(encoding="ascii").strip() == str(os.getpid()):
                PID_FILE.unlink()
        except Exception:  # noqa: BLE001
            pass


if __name__ == "__main__":
    sys.exit(main())
