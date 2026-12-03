# -*- coding: utf-8 -*-
"""微信后端抽象层：协议、注册表与后端选择。

把"微信层"（连接/收/发）从业务逻辑中解耦：业务只面向 WeChatBackend
协议与 WeChatMessage 模型编程；当前唯一实现为 mengyunqwq/wechat-hook
（微信 PC 4.1.10.27），通过注册表由 create_backend 创建。

用法::

    from wx_backend import create_backend

    backend = create_backend("hook", hook_config=cfg["hook"])
"""
from __future__ import annotations

from typing import Any, Iterator, Protocol, runtime_checkable

from .models import MessageType, WeChatMessage

__all__ = [
    "BackendError",
    "BackendUnavailableError",
    "MessageType",
    "WeChatBackend",
    "WeChatMessage",
    "available_backends",
    "create_backend",
    "register_backend",
    "unregister_backend",
]


class BackendError(RuntimeError):
    """后端层错误基类。"""


class BackendUnavailableError(BackendError):
    """后端不可用（Hook 未启动/连接失败）。"""


@runtime_checkable
class WeChatBackend(Protocol):
    """微信后端协议。所有实现必须满足该接口（可经 isinstance 结构检查）。

    name —— 后端标识（当前为 "hook"）
    """

    name: str

    def connect(self) -> bool:
        """建立与微信的连接。成功返回 True。

        环境不支持或连接失败应抛 BackendUnavailableError（携带可读原因）；
        幂等——已连接时再次调用应直接返回 True。"""
        ...

    def iter_sessions(self) -> Iterator[str]:
        """迭代当前会话名（群名或联系人名，与 WeChatMessage.chat 一致）。"""
        ...

    def get_messages(
        self, chat: str, limit: int | None = None, include_media: bool = False,
    ) -> list[WeChatMessage]:
        """返回会话 chat 的消息列表，全部转换为统一 WeChatMessage。

        limit 限制条数（None=全部）；include_media=True 时包含图片/语音等。
        返回顺序由实现定义并在实现 docstring 中说明。
        """
        ...

    def send_text(self, chat: str, text: str,
                  at_wxids: list[str] | None = None) -> bool:
        """向会话 chat 发送文本；at_wxids 非空时产生真正的 @ 提醒。"""
        ...

    def send_file(self, chat: str, file_path: str) -> bool:
        """向会话 chat 发送文件（本地绝对路径）。成功返回 True。"""
        ...

    def close(self) -> None:
        """释放后端资源（回调服务/连接）。可重复调用。"""
        ...


# 注册表：name -> (priority, order, cls)。order 为注册序号，保证同优先级按注册先后。
_REGISTRY: dict[str, tuple[int, int, type[WeChatBackend]]] = {}
_ORDER = 0


def _sorted_entries() -> list[tuple[str, tuple[int, int, type[WeChatBackend]]]]:
    """按 auto 选择优先级排序：priority 升序，同优先级按注册先后。"""
    return sorted(_REGISTRY.items(), key=lambda kv: (kv[1][0], kv[1][1]))


def register_backend(
    name: str, cls: type[WeChatBackend], priority: int = 100
) -> None:
    """注册后端实现。priority 越小 auto 选择时越优先（同优先级按注册先后）。

    重复注册同名后端抛 ValueError。"""
    global _ORDER
    if not isinstance(name, str) or not name:
        raise ValueError("后端名必须为非空字符串")
    if name in _REGISTRY:
        raise ValueError(f"后端已注册: {name!r}")
    _REGISTRY[name] = (priority, _ORDER, cls)
    _ORDER += 1


def unregister_backend(name: str) -> type[WeChatBackend] | None:
    """注销后端（测试清理用）。未注册时返回 None。"""
    entry = _REGISTRY.pop(name, None)
    return entry[2] if entry else None


def available_backends() -> list[str]:
    """按 auto 选择优先级返回后端名列表。"""
    return [name for name, *_ in _sorted_entries()]


def _require_connected(inst: WeChatBackend, name: str) -> None:
    """校验 connect 结果；返回非 True 视为不可用（可降级）。"""
    ok = inst.connect()
    if ok is not True:
        raise BackendUnavailableError(f"{name}: connect() 返回 {ok!r}")


def _register_default_backends() -> None:
    """注册内置后端（幂等）。

    当前唯一内置后端：hook（mengyunqwq/wechat-hook，微信 4.1.10.27）。
    """
    from . import hook_backend
    if "hook" not in _REGISTRY:
        hook_backend.register()


# 模块导入即注册默认后端——create_backend() 开箱即用。
_register_default_backends()


def create_backend(backend: str = "auto", **kwargs: Any) -> WeChatBackend:
    """创建并连接微信后端。

    backend == "auto"（默认）：按注册优先级尝试，第一个 connect 成功的胜出；
    全部失败抛 BackendUnavailableError。
    显式名称（如 "hook"）：只尝试该后端，失败即抛。
    kwargs 透传给后端构造器。"""
    if backend != "auto":
        entry = _REGISTRY.get(backend)
        if entry is None:
            names = ", ".join(available_backends()) or "（无）"
            raise BackendUnavailableError(
                f"未注册的后端: {backend!r}，可用: {names}")
        inst = entry[2](**kwargs)
        _require_connected(inst, backend)
        return inst

    if not _REGISTRY:
        raise BackendUnavailableError(
            "没有注册任何后端，无法选择（请先 register_backend）")
    failures: list[str] = []
    for name, (_, _, cls) in _sorted_entries():
        try:
            inst = cls(**kwargs)
            _require_connected(inst, name)
            return inst
        except BackendUnavailableError as e:
            failures.append(f"{name}: {e}")
    raise BackendUnavailableError(
        "所有后端均不可用: " + " | ".join(failures))
