#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
QP11 微信群车架号机器人服务（Hook 版）

链路：
    微信 PC 4.1.10.27（mengyunqwq/wechat-hook）
       ↓ 回调 POST 127.0.0.1:18998/recv（文本/图片/语音）
    本服务
       ├─ 识别 @机器人 的文本 → 提取 17 位 VIN
       ├─ 调 QP11 /api/vin/decode 获取车型
       └─ 通过 wx_backend.hook_backend 发送（文本带 atlist 真 @）

Hook 项目：
    https://github.com/mengyunqwq/wechat-hook

用法：
    python wechat_vin_bot.py                 # 正式运行
    python wechat_vin_bot.py --selftest      # 离线自检（不连微信）
    python wechat_vin_bot.py --probe         # 列出会话（只读缓存，机器人运行中也可用）
    python wechat_vin_bot.py --probe --chat "群名"   # 读一次指定会话消息（需连微信）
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
    BackendUnavailableError,
    create_backend,
)
from wx_backend.models import MessageType  # noqa: E402
from vision_vin import image_to_png_b64, recognize_vin  # noqa: E402

# ---------------------------------------------------------------- 常量

# VIN 合法字符：排除 I / O / Q
VIN_CHARS = "A-HJ-NPR-Z0-9"
VIN_RE = re.compile(rf"(?<![A-Z0-9])[{VIN_CHARS}]{{17}}(?![A-Z0-9])")

# VIN 常见混淆字符 → 合法字符（I/O/Q 在 VIN 中不合法，可安全归一）
VIN_CONFUSION = str.maketrans({"O": "0", "I": "1", "Q": "0", "|": "1", "￥": "Y"})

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
    },
    "hook": {
        "base_url": "http://127.0.0.1:30001",
        "callback_port": 18998,
        "client_dir": "",
        "transport": "auto",
        "timeout_seconds": 10,
        "poll_seconds": 2,
        "self_wxid": "",
        "self_name": "",
        "hires_dir": "",
        "image_root": "",
        "room_map": {},
        "contact_map": {},
        "name_refresh_seconds": 300,
    },
    "image_vision": {
        "enabled": True,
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

    # Hook 后端日志（wx_backend.hook_backend）也写入同一份日志，便于排查收消息/轮询
    wb = logging.getLogger("wx_backend")
    wb.setLevel(getattr(logging, level.upper(), logging.INFO))
    wb.handlers.clear()
    wb.addHandler(console)
    wb.addHandler(fh)
    wb.propagate = False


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


def create_wechat_backend(cfg: dict[str, Any], bind_callback: bool = True) -> Any:
    """创建 Hook 后端（唯一通道：mengyunqwq/wechat-hook 4.1.10.27）。

    bind_callback=False 用于 --probe：不监听回调端口、不连微信库，
    只读本地会话缓存，机器人运行中也能刷新群列表。
    """
    return create_backend("hook", hook_config=cfg.get("hook") or {},
                          bind_callback=bind_callback)


# ---------------------------------------------------------------- 纯函数（可自检）

def normalize_vin_text(text: str | None) -> str:
    """VIN 文本归一：大小写统一，替换 VIN 中不可能出现的混淆字符。"""
    return (text or "").upper().translate(VIN_CONFUSION)


def extract_vin(text: str | None) -> str | None:
    """从文本中提取第一个合法 17 位 VIN。"""
    if not text:
        return None
    m = VIN_RE.search(normalize_vin_text(text))
    return m.group(0) if m else None


def strip_mention(text: str) -> str:
    """去掉开头的 @昵称 片段（微信 4.x 群聊 @ 会在正文前拼 @昵称）。"""
    return re.sub(r"^\s*@[^\s\u2005]+[\s\u2005]*", "", text or "")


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

    async def create_short_link(self, vin: str, keyword: str = "",
                                hours: int = 168) -> str | None:
        """换取配件详情页短链（B 点服务端签名 + 存短码）；失败返回 None 走长链接兜底。"""
        try:
            r = await self._client.post(
                f"{self.base_url}/api/wechat-bot/short-link",
                headers=self._headers,
                json={"vin": vin, "keyword": keyword, "hours": hours},
            )
            if r.status_code != 200:
                log.warning("获取短链 HTTP %s: %s", r.status_code, r.text[:200])
                return None
            data = r.json()
            url = str(data.get("url") or "").strip()
            return url or None
        except Exception as ex:  # noqa: BLE001
            log.warning("获取短链异常: %s", ex)
            return None

    async def close(self) -> None:
        await self._client.aclose()


# ---------------------------------------------------------------- 机器人

class VinBot:
    _WORKER_IDLE_SECONDS = 600  # 会话 worker 空闲 10 分钟自动退出

    def __init__(self, cfg: dict[str, Any], dry_run: bool = False,
                 backend: Any | None = None):
        self.cfg = cfg
        self.dry_run = dry_run
        self.backend = backend
        self.qp11 = Qp11Client(cfg)

        b = cfg["backend"]
        self.poll_seconds = float((cfg.get("hook") or {}).get("poll_seconds", 2))
        # 全局并发上限：不同会话并行处理，但同时处理的任务数受限，
        # 避免高频请求微信接口/大模型触发腾讯风控
        self.max_concurrent = max(1, int(
            (cfg.get("hook") or {}).get("max_concurrent_handlers", 3)))
        self._handle_sem = asyncio.Semaphore(self.max_concurrent)
        # Hook 发送是同步 HTTP，且并发写微信可能互相干扰：全局串行发送
        self._send_lock = asyncio.Lock()
        # 运行期配置刷新锁：并行 worker 同时触发时只发一次请求
        self._cfg_lock = asyncio.Lock()
        # 按会话分队列：每个会话一个 worker，会话内保序、会话间并行
        self._queues: dict[str, asyncio.Queue] = {}
        self._workers: dict[str, asyncio.Task] = {}
        self.groups = [s for s in b.get("watch_groups", []) if s]
        self.privates = [s for s in b.get("watch_private", []) if s]
        self.bot_name = str(b.get("bot_name") or "")
        self.require_at = bool(b.get("require_at_in_group", True))
        self.mention_reply = bool(b.get("mention_reply", True))
        self.skip_history = bool(b.get("skip_history_on_start", True))

        self._seen: dict[str, tuple[float, int | None]] = {}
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
        # 并行 worker 可能同时触发刷新：加锁 + 复查，保证一轮只发一次请求
        async with self._cfg_lock:
            if not force and time.time() - self._runtime_at < interval:
                return
            # 无论成功与否都记录尝试时间，避免 QP11 未启动时每 3 秒重试刷屏
            self._runtime_at = time.time()
            self._reload_api_key()
            data = await self.qp11.fetch_runtime_config()
            if data is not None:
                raw = [str(g) for g in (data.get("watchGroups") or []) if g]
                normalized = [self._chat_id(g) for g in raw]
                if normalized != raw:
                    # 存量是群名：自动换成 roomid 并写回 QP11，群改名后不再失效
                    log.info("监听列表转换为会话 id: %s -> %s", raw, normalized)
                    await self._persist_watch_groups(raw, normalized)
                data["watchGroups"] = normalized
                self._runtime = data
                log.info("已同步 QP11 配置: enabled=%s watchGroups=%s",
                         data.get("enabled"), data.get("watchGroups"))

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

    def _chat_id(self, chat: str) -> str:
        """会话名 → 会话 id；后端不支持时原样返回。"""
        fn = getattr(self.backend, "chat_id_of", None)
        return fn(chat) if callable(fn) else chat

    def _chat_display(self, chat: str) -> str:
        """会话 id → 当前显示名（群改名后是新名字）。"""
        fn = getattr(self.backend, "display_name", None)
        return fn(chat) if callable(fn) else chat

    async def _persist_watch_groups(self, old: list[str], new: list[str]) -> None:
        """把监听列表里的群名写回成会话 id（QP11 只提供逐条增删）。"""
        try:
            for g in new:
                if g not in old:
                    await self.qp11.update_watch_groups("add", g)
            for g in old:
                if g not in new:
                    await self.qp11.update_watch_groups("remove", g)
        except Exception as ex:  # noqa: BLE001
            log.warning("写回监听列表失败: %s", ex)

    def _save_admins(self) -> None:
        try:
            p = Path(self._cfg_path)
            data = json.loads(p.read_text(encoding="utf-8-sig")) if p.exists() else {}
            data.setdefault("admin", {})["names"] = self.admins
            p.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
        except Exception as ex:  # noqa: BLE001
            log.warning("保存管理员失败: %s", ex)

    async def _send_text(self, chat: str, text: str,
                         at_wxids: list[str] | None = None) -> bool:
        """发送文本。Hook 的 send_text 是同步 HTTP（最长 10s 超时），
        放线程池执行避免阻塞事件循环；全局加锁串行发送，避免并发写微信。"""
        async with self._send_lock:
            try:
                if at_wxids and getattr(self.backend, "supports_at", False):
                    return bool(await asyncio.to_thread(
                        self.backend.send_text, chat, text, at_wxids=at_wxids))
                return bool(await asyncio.to_thread(
                    self.backend.send_text, chat, text))
            except Exception as ex:  # noqa: BLE001
                log.warning("[%s] 发送异常: %s", chat, ex)
                return False

    async def _get_messages(self, chat: str) -> list[Any]:
        """读取会话消息。Hook 的 get_messages 内部可能做 DB/HTTP 操作，
        放线程池执行避免阻塞事件循环。"""
        return await asyncio.to_thread(
            self.backend.get_messages, chat, include_media=True)

    async def _send(self, chat: str, text: str,
                    at_wxids: list[str] | None = None) -> None:
        # 已请求停止：不再发送
        if stop_requested():
            log.info("[%s] 已请求停止，取消本次回复", chat)
            return
        if self.dry_run:
            log.info("[dry-run] 回复 [%s]: %s", chat, text)
            return
        ok = await self._send_text(chat, text, at_wxids)
        if not ok:
            log.warning("[%s] 回复发送失败", chat)

    async def _handle_admin_command(self, chat: str, sender: str, cmd: str | None,
                                    is_group: bool) -> bool:
        if cmd is None:
            return False

        # 绑定/解绑只在私聊
        if cmd in ("bind", "unbind"):
            if is_group:
                return True
            name = (sender or "").strip()
            if cmd == "bind":
                # 名称来源可能是消息正文，拒绝把指令本身当昵称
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
        # 监听列表统一存会话 id（roomid）：群改名后 id 不变，不会失效
        target = self._chat_id(chat)
        label = self._chat_display(chat)
        if cmd == "enable":
            ok = await self.qp11.update_watch_groups("add", target)
            if ok and target not in groups:
                groups.append(target)
                self._apply_groups(groups)
            await self._send(chat, f"已开启监听：{label}" if ok else "开启监听失败：QP11 接口不可用")
        elif cmd == "disable":
            ok = await self.qp11.update_watch_groups("remove", target)
            if ok:
                groups = [g for g in groups if g != target]
                self._apply_groups(groups)
            await self._send(chat, f"已关闭监听：{label}" if ok else "关闭监听失败：QP11 接口不可用")
        else:
            await self._send(chat, f"本群{'监听中' if chat in groups else '未监听'}")
        return True

    # ------------------------------ 去重
    @staticmethod
    def _msg_key(chat: str, msg: Any) -> str:
        """去重键：Hook 的 msgid 稳定唯一，直接按 msgid 去重。"""
        if getattr(msg, "id", ""):
            return f"{getattr(msg, 'chat_id', '') or chat}|id|{msg.id}"
        return f"{chat}|{msg.type.value}|{getattr(msg, 'sender_id', '') or msg.sender}|{msg.content}"

    def _is_dup(self, key: str) -> bool:
        """同一 msgid 重复回调判重；超过 dedupe_seconds 的记录自动清理。"""
        now = time.time()
        for k in [k for k, (ts, _y) in self._seen.items()
                  if now - ts > self._dedupe_seconds]:
            self._seen.pop(k, None)
        if key in self._seen:
            return True
        self._seen[key] = (now, None)
        return False

    # ------------------------------ 处理一条消息
    async def handle(self, chat: str, msg: Any, is_group: bool,
                     is_watched: bool = True, allow_image: bool = True) -> None:
        if not getattr(msg, "sender", "") or msg.sender == "self":
            return

        key = self._msg_key(chat, msg)
        if self._is_dup(key):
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
        if msg.type == MessageType.VOICE:
            log.info("[%s] 收到语音消息（后端已接收；ASR 未接入，跳过）", chat)
            return
        if msg.type != MessageType.TEXT:
            return

        content = str(msg.content or "")

        # 管理员指令优先（群指令不要求 @）
        text = strip_mention(content).strip()
        cmd = self._match_cmd(text)
        if cmd and await self._handle_admin_command(chat, msg.sender, cmd, is_group):
            return

        # 群聊 @ 判定：Hook 用回调的 at_self（准确），兜底匹配正文 @昵称
        if is_group and self.require_at and not getattr(msg, "at_self", False):
            if self.bot_name and f"@{self.bot_name}" not in content:
                return

        vin = extract_vin(content)
        if vin and is_watched:
            await self._reply_vin(chat, msg.sender, vin, is_group,
                                  self._extract_keyword(content, vin),
                                  sender_wxid=getattr(msg, "sender_id", ""))

    async def _handle_image(self, chat: str, msg: Any, is_group: bool) -> None:
        if stop_requested():
            return
        iv = self.cfg.get("image_vision") or {}
        if not iv.get("enabled"):
            log.info("[%s] 图片识别未启用，跳过", chat)
            return

        img = None
        # Hook 后端取图（CDN / hires / Decode_Pic），不依赖前台窗口与坐标
        fetcher = getattr(self.backend, "fetch_image", None)
        if callable(fetcher):
            try:
                # 取图可能涉及本地 .dat 解密（子进程扫内存），放到线程避免阻塞事件循环
                path = await asyncio.to_thread(fetcher, msg)
            except Exception as ex:  # noqa: BLE001
                log.warning("[%s] Hook 取图异常: %s", chat, ex)
                path = None
            if path:
                try:
                    from PIL import Image

                    # PIL 打开/解码大图可能耗时几十毫秒，放线程避免阻塞事件循环
                    img = await asyncio.to_thread(
                        lambda: Image.open(path).convert("RGB"))
                except Exception as ex:  # noqa: BLE001
                    log.warning("[%s] 打开图片失败 %s: %s", chat, path, ex)
        if img is None:
            log.warning("[%s] 未能取得图片，回复保底提示", chat)
            await self._image_fallback(chat, msg.sender, is_group,
                                       getattr(msg, "sender_id", ""))
            return

        llm = (self._runtime.get("llm") or {})
        # PNG 编码同样是 CPU 密集操作（大图），放线程避免阻塞事件循环
        png_b64 = await asyncio.to_thread(image_to_png_b64, img)
        reply_text = await recognize_vin(
            llm, png_b64, float(iv.get("timeout_seconds", 60))
        )
        if not reply_text:
            log.info("[%s] 图片识别无结果，回复保底提示", chat)
            await self._image_fallback(chat, msg.sender, is_group,
                                       getattr(msg, "sender_id", ""))
            return
        log.info("[%s] 图片识别返回: %s", chat, reply_text[:80])

        vin = extract_vin(reply_text)
        if not vin:
            log.info("[%s] 图片中未识别到有效车架号，回复保底提示", chat)
            await self._image_fallback(chat, msg.sender, is_group,
                                       getattr(msg, "sender_id", ""))
            return
        await self._reply_vin(chat, msg.sender, vin, is_group,
                              sender_wxid=getattr(msg, "sender_id", ""))

    async def _image_fallback(self, chat: str, sender: str, is_group: bool,
                              sender_wxid: str = "") -> None:
        """图片取不到或识别失败时的保底提示。"""
        await self._fallback(chat, sender, is_group, sender_wxid,
                             "图片未能识别，请重新发送清晰车架号图片或直接发文字 VIN")

    async def _fallback(self, chat: str, sender: str, is_group: bool,
                        sender_wxid: str, text: str) -> None:
        """保底提示：群聊场景 @ 消息发送者（蓝色提醒）。"""
        at_ids = None
        if is_group and self.mention_reply:
            if sender and sender != "self":
                text = f"@{sender} \n{text}"
            if sender_wxid and getattr(self.backend, "supports_at", False):
                at_ids = [sender_wxid]
        await self._send(chat, text, at_ids)

    @staticmethod
    def _extract_keyword(text: str, vin: str) -> str:
        """从“VIN+文字”里取品类筛选词：去掉 VIN 与 @ 提及，保留其余文字。"""
        s = re.sub(re.escape(vin), " ", text or "", flags=re.IGNORECASE)
        s = re.sub(r"@\S+", " ", s)
        return re.sub(r"\s+", " ", s).strip()

    async def _reply_vin(self, chat: str, sender: str, vin: str, is_group: bool,
                         keyword: str = "", sender_wxid: str = "") -> None:
        started = time.time()
        log.info("[%s] 命中 VIN=%s 发送者=%s", chat, vin, sender)
        t_decode = time.time()
        data = await self.qp11.decode_vin(vin)
        decode_cost = time.time() - t_decode
        if not data:
            log.info("[%s] 解码失败，耗时 %.2fs，回复保底提示", chat, decode_cost)
            await self._fallback(chat, sender, is_group, sender_wxid,
                                 "车架号解析失败，请核实车架号是否正确或稍后重试")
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
        # 发送者名可能取不到时退回会话名：此时不要 @ 群名
        same_as_chat = not sender or sender.strip() == (chat or "").strip()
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
        # Hook 支持 atlist：群聊回复带发送者 wxid，产生真正的 @ 提醒
        at_ids = None
        if is_group and mention and sender_wxid and getattr(self.backend, "supports_at", False):
            at_ids = [sender_wxid]
        # 解码成功即开始并行预取适配摘要与短链，与解析结果的发送同时进行，
        # 省去"发完解析结果再等 B 点查询 1~1.5s"的串行耗时
        prep_task = asyncio.create_task(self._prepare_fitment(vin, keyword))
        sent = await self._send_text(chat, reply, at_ids)
        if sent:
            log.info("[%s] 已回复（VIN=%s）总耗时 %.2fs（解码 %.2fs）",
                     chat, vin, time.time() - started, decode_cost)
            await self._send_fitment(chat, vin, keyword, prep=await prep_task)
        else:
            log.warning("[%s] 回复发送失败", chat)
            prep_task.cancel()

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

    async def _prepare_fitment(self, vin: str, keyword: str) -> dict[str, Any] | None:
        """预取适配摘要与详情页链接；未启用/未配置时返回 None。

        与解析结果的发送并行调用，把 B 点查询（1~1.5s）从串行链路里挪出去。"""
        cfg = self._fitment_cfg()
        if not cfg.get("enabled"):
            return None
        base = normalize_base_url(str(cfg.get("linkBaseUrl") or ""))
        secret = str(cfg.get("linkSecret") or "").strip()
        if not base or not secret:
            log.info("未配置配件详情页地址/密钥，跳过完整清单链接")
            return None
        hours = int(cfg.get("linkHours") or 168)
        # 适配摘要与短链并行请求（B 点 fitment 接口内部自会解码 VIN）
        info, url = await asyncio.gather(
            self.qp11.fetch_fitment(vin, keyword),
            self.qp11.create_short_link(vin, keyword, max(hours, 1)),
        )
        if not url:
            # 短链接口不可用：回退本地签名长链接（旧版 QP11 兼容）
            exp = int(time.time()) + max(hours, 1) * 3600
            sig = self._sign_link(secret, vin, exp, keyword)
            url = f"{base}/vinfit?vin={vin}&exp={exp}&sig={sig}"
            if keyword:
                url += "&kw=" + quote(keyword, safe="")
        return {"info": info, "url": url}

    async def _send_fitment(self, chat: str, vin: str, keyword: str = "",
                            prep: dict[str, Any] | None = None) -> None:
        """解析结果之后：发完整适配清单链接（B 点 QP11 托管）。"""
        started = time.time()
        if stop_requested():
            return
        if prep is None:
            prep = await self._prepare_fitment(vin, keyword)
            if prep is None:
                return
        info = prep["info"]
        url = prep["url"]
        items = list((info or {}).get("items") or [])
        total = int((info or {}).get("total") or len(items))
        # 文字上展示识别出的词族（前减 · 下摆臂 · 拉杆），而不是整句原文
        terms = list((info or {}).get("filterTerms") or [])
        display_kw = " · ".join(terms)

        if stop_requested():
            return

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

    # ------------------------------ 按会话并行处理

    def _enqueue(self, chat: str, msg: Any, is_group: bool,
                 is_watched: bool = True, allow_image: bool = True) -> None:
        """把消息投递到所属会话的队列。

        每个会话一个 worker：同一会话内串行保序（同人连发 VIN+关键词不乱序），
        不同会话之间并行；worker 首次投递时惰性创建。"""
        q = self._queues.get(chat)
        worker = self._workers.get(chat)
        if q is None or worker is None or worker.done():
            q = asyncio.Queue()
            self._queues[chat] = q
            self._workers[chat] = asyncio.create_task(self._chat_worker(chat, q))
        q.put_nowait((msg, is_group, is_watched, allow_image))

    async def _chat_worker(self, chat: str, q: asyncio.Queue) -> None:
        """单会话 worker：串行消费本会话消息，全局信号量限制同时处理的任务数。

        空闲 10 分钟自动退出释放资源。退出流程「摘除注册表 → 最后取件 → 重新登记」
        全程无 await（同步块对事件循环原子），与 _enqueue 之间不存在丢消息竞态：
        - _enqueue 若在摘除前执行：消息入旧队列，最后取件取到后重新登记继续消费（保序）
        - _enqueue 若在摘除后执行：必然新建 worker，消息不会投进将死的队列"""
        task = asyncio.current_task()
        try:
            while True:
                try:
                    item = await asyncio.wait_for(
                        q.get(), timeout=self._WORKER_IDLE_SECONDS)
                except asyncio.TimeoutError:
                    if self._queues.get(chat) is q:
                        del self._queues[chat]
                    if task is not None and self._workers.get(chat) is task:
                        del self._workers[chat]
                    try:
                        item = q.get_nowait()
                    except asyncio.QueueEmpty:
                        return
                    # 恰好有新消息进来：重新登记自己，继续消费
                    self._queues[chat] = q
                    self._workers[chat] = task
                if item is None:  # 停止哨兵
                    return
                msg, is_group, is_watched, allow_image = item
                try:
                    async with self._handle_sem:
                        await self.handle(chat, msg, is_group,
                                          is_watched=is_watched,
                                          allow_image=allow_image)
                except asyncio.CancelledError:
                    raise
                except Exception as ex:  # noqa: BLE001
                    log.error("[%s] 处理消息异常（已跳过）: %s", chat, ex)
                if stop_requested():
                    return
        except asyncio.CancelledError:
            raise
        finally:
            self._queues.pop(chat, None)
            self._workers.pop(chat, None)

    async def _shutdown_workers(self) -> None:
        """停止所有会话 worker：先发哨兵优雅排空，超时后强制取消。"""
        for q in list(self._queues.values()):
            q.put_nowait(None)
        workers = [t for t in self._workers.values() if not t.done()]
        if workers:
            _, busy = await asyncio.wait(workers, timeout=5)
            for t in busy:
                t.cancel()
            if busy:
                await asyncio.gather(*busy, return_exceptions=True)
        self._queues.clear()
        self._workers.clear()

    async def run(self) -> None:
        await self.refresh_runtime_config(force=True)
        if not self.qp11.bot_api_key:
            log.warning("未配置 qp11.bot_api_key，QP11 接口将返回 401")

        if not self._current_targets():
            log.warning("当前没有勾选监听群（桌面端 系统设置 → 微信机器人），将等待配置更新")

        if not self.bot_name and self.require_at:
            log.warning("未配置 backend.bot_name，群聊 @ 判定将跳过")

        try:
            while True:
                if stop_requested():
                    log.info("收到停止标记，机器人退出")
                    return
                # 单轮整体兜底：Hook/网络/解码随时可能抛异常，任何一处漏网都会让
                # run() 协程静默死亡（进程退出）
                try:
                    await self.refresh_runtime_config()  # 定时同步桌面端的勾选

                    # 先轮询明确监听的群/私聊（业务主路径，延迟最低）
                    targets = self._current_targets()
                    for chat, is_group in targets:
                        if stop_requested():
                            return
                        try:
                            msgs = await self._get_messages(chat)
                        except Exception as ex:  # noqa: BLE001
                            log.warning("[%s] 读取消息失败: %s", chat, ex)
                            continue

                        if chat not in self._primed:
                            # 首次读取：只登记，不回复历史消息
                            self._primed.add(chat)
                            if self.skip_history:
                                for m in msgs:
                                    self._seen[self._msg_key(chat, m)] = (time.time(), None)
                                log.info("[%s] 首次读取 %s 条，已跳过历史消息", chat, len(msgs))
                                continue

                        for m in msgs:
                            if stop_requested():
                                return
                            # 投递到会话队列，由 worker 并行处理，不阻塞轮询
                            self._enqueue(chat, m, is_group)

                    # Hook：回调会推送所有会话，处理未在监听列表里的私聊/管理员指令
                    pending = getattr(self.backend, "pending_chats", None)
                    if callable(pending):
                        for _cid, name, is_group in list(pending()):
                            # 必须用 _cid（会话唯一 id）取消息：显示名可能重名或为脏数据
                            # （如 "0000"），反查不回 id 会导致私聊消息永远取不出来
                            try:
                                extra = await self._get_messages(_cid)
                            except Exception as ex:  # noqa: BLE001
                                log.warning("[%s] 读取待处理会话失败: %s", name, ex)
                                continue
                            # 回复目标同样用 _cid，确保消息能真正发回该会话
                            target = _cid or name
                            for m in extra:
                                if stop_requested():
                                    return
                                self._enqueue(target, m, is_group,
                                              is_watched=not is_group,
                                              allow_image=not is_group)
                except Exception:  # noqa: BLE001
                    log.exception("主循环单轮处理异常（已跳过本轮，循环继续）")

                await asyncio.sleep(self.poll_seconds)
        finally:
            # 无论正常退出还是被取消，都停掉全部 worker，避免孤儿任务继续发消息
            await self._shutdown_workers()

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
    check("混淆 O/I 纠正", extract_vin("LFV2A21K8J4I23456"), "LFV2A21K8J4123456")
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

    # 同一条消息被重复回调要能去重；不同 msgid 必须分别处理
    from types import SimpleNamespace

    def _fake(mid: str) -> Any:
        return SimpleNamespace(type=MessageType.TEXT, sender="0000", sender_id="wxid_u1",
                               chat_id="room1@chatroom", content="LSGZK83L4MA076833", id=mid)

    k1 = VinBot._msg_key("群", _fake("m1"))
    _bot = VinBot(dict(DEFAULT_CONFIG))
    check("首次处理放行", _bot._is_dup(k1), False)
    check("同 msgid 重读判重", _bot._is_dup(k1), True)
    check("新 msgid 放行", _bot._is_dup(VinBot._msg_key("群", _fake("m2"))), False)

    print(f"\n自检完成：{'全部通过' if failures == 0 else f'{failures} 项失败'}")
    return 0 if failures == 0 else 1


def probe(cfg: dict[str, Any], chat: str | None, json_out: bool = False) -> int:
    try:
        # 列出会话时走只读缓存：不绑回调端口、不连微信库，机器人运行中也能刷新群列表；
        # 需要读指定会话消息（--chat）时才真正连接微信（可能占用回调端口）
        backend = create_wechat_backend(cfg, bind_callback=bool(chat))
    except BackendUnavailableError as ex:
        print(f"微信后端不可用: {ex}", file=sys.stderr)
        return 1
    try:
        sessions = list(backend.iter_sessions())
        if json_out:
            names: list[dict[str, str]] = []
            seen: set[str] = set()
            pairs = getattr(backend, "iter_session_items", None)
            items = pairs() if callable(pairs) else [(s, s) for s in sessions]
            for cid, name in items:
                if not cid or cid in seen:
                    continue
                seen.add(cid)
                names.append({"id": cid, "name": name or cid})
            print("SESSIONS_JSON:" + json.dumps(names, ensure_ascii=False), flush=True)
            return 0
        print("后端已连接。当前会话列表：")
        for s in sessions[:50]:
            print("  -", s)
        if chat:
            msgs = backend.get_messages(chat, include_media=True)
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
        # Hook 未启动时不定时退出，15 秒后重试
        while backend is None:
            try:
                backend = create_wechat_backend(cfg)
            except BackendUnavailableError as ex:
                log.warning("微信 Hook 后端不可用：%s", ex)
                log.warning("请确认：微信已带 RecvType=1 CallBackURL=... 启动，"
                            "且 client_dir 配置正确；15 秒后重试...")
                await asyncio.sleep(15)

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

        # 监管循环：run() 协程异常退出时记录 traceback 并自动重启，
        # 避免进程静默退出（此前表现为：日志戛然而止、微信窗口停在最后会话）
        run_task: asyncio.Task | None = None
        stop_task: asyncio.Task | None = None
        try:
            while not stop.is_set():
                run_task = asyncio.create_task(bot.run())
                stop_task = asyncio.create_task(stop.wait())
                done, _ = await asyncio.wait(
                    {run_task, stop_task}, return_when=asyncio.FIRST_COMPLETED)
                if stop_task in done:
                    run_task.cancel()
                    break
                exc = run_task.exception()
                if exc is None:
                    break  # run() 正常返回（理论不会发生，run 是无限循环）
                log.error("机器人主循环异常退出，5 秒后自动重启：%s", exc, exc_info=exc)
                run_task = None
                await asyncio.sleep(5)
        finally:
            if run_task is not None and not run_task.done():
                run_task.cancel()
                try:
                    await run_task
                except asyncio.CancelledError:
                    pass
                except Exception:  # noqa: BLE001
                    log.exception("机器人主循环清理时异常")
            if stop_task is not None:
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
    p = argparse.ArgumentParser(description="QP11 微信群车架号机器人（Hook 版）")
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

    # 只读探针（列会话/读消息）不写 pid、不操作微信，无需抢单实例锁，
    # 否则机器人运行中时桌面端“刷新群列表”会被误判为重复实例而失败
    read_only_probe = args.probe and not args.chat

    if not read_only_probe and not acquire_single_instance():
        log.warning("已有一个机器人实例在运行，本次启动退出")
        return 0

    if read_only_probe:
        return probe(load_config(Path(args.config)), args.chat, args.json)

    clear_stop()  # 清理上次残留的停止标记
    # 先写 pid：桌面端点“启动”后立即显示运行中，不必等后端初始化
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
