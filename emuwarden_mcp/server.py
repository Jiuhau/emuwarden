"""EmuWarden v2 stdio MCP (6 core tools). Daily ADB commands go directly through the 5037 gateway."""
import asyncio
from base64 import b64decode
import json
from typing import Annotated, Literal

from mcp.server.fastmcp import FastMCP
from mcp.types import ImageContent, TextContent
from pydantic import Field

import app_tools
import devices
from control import Control, split_lease
from emuwarden_paths import current as paths, require_isolated
from lease_pipe import call, PipeError
import witness

mcp = FastMCP("emuwarden", log_level="WARNING", instructions=(
    "EmuWarden v2 托管本机 5037 ADB 网关与模拟器生命周期。"
    "日常点屏、推拉文件、读内存、装包、查日志直接用原生 adb（自动过网关：只读并行、写入空闲无感占位）。"
    "开关机/重启必须用 power；需要独占长任务或高优游戏更新插队用 acquire(priority='update')；用完调用 release；"
    "应用管理与剪贴板用 app，低 token 控件树/OCR/截图用 read。"
))
control = Control(call, devices)
DeviceId = Annotated[str, Field(pattern=r"^(?:ld|mumu):(?:0|[1-9]\d{0,3})$")]
RequestId = Annotated[str, Field(pattern=r"^[a-zA-Z0-9][a-zA-Z0-9_.:-]{0,95}$")]
Lease = Annotated[str, Field(max_length=300)]

_beats = {}
_PING_INTERVAL = 10


async def _renew(session, lease):
    device, token = split_lease(lease)
    packet = {"op": "heartbeat", "device": device, "lease": token}
    while True:
        await asyncio.sleep(_PING_INTERVAL)
        try:
            await asyncio.wait_for(session.send_ping(), timeout=4)
            result = await asyncio.to_thread(call, packet, timeout=4)
            if result.get("state") in ("invalid_lease", "released"):
                return
        except (TimeoutError, PipeError, OSError):
            continue
        except Exception:
            return


def _watch(session, lease):
    if lease in _beats:
        return
    task = asyncio.create_task(_renew(session, lease))
    _beats[lease] = task
    task.add_done_callback(lambda done: _beats.pop(lease, None) if _beats.get(lease) is done else None)


@mcp.tool()
async def status(device: DeviceId | None = None) -> dict:
    """查看本机雷电、MuMu 实例、运行状态、ADB 地址、当前占用者与后台只读数。"""
    return await asyncio.to_thread(control.status, device)


@mcp.tool()
async def power(device: DeviceId, action: Literal["start", "stop", "restart"], force: bool = False) -> dict:
    """统一控制模拟器开机、安全关机或重启（会核验无人占用及已退出）。

    force=true 会越过别的操作者的占用和后台只读任务，打断对方，并记下是谁做的，先确认对方可以停再用。
    用户本人在用时（开着持续接管，或刚在画面里操作过）force 也关不了，等用户还回来。
    """
    return await asyncio.to_thread(control.power, device, action, force)


@mcp.tool()
async def acquire(
    device: DeviceId,
    task: Annotated[str, Field(min_length=1, max_length=120)],
    priority: Literal["normal", "update"] = "normal",
    start_if_off: bool = True,
    wait_seconds: Annotated[int, Field(ge=0, le=90)] = 0,
    request_id: RequestId | None = None,
) -> dict:
    """显式领用并按需开机。priority='update' 为最高优游戏更新（温和通知让行，30 秒后强抢）。"""
    loop = asyncio.get_running_loop()
    session = mcp.get_context().session
    result = await asyncio.to_thread(
        control.acquire, device, task, priority, start_if_off, wait_seconds, request_id
    )
    if result.get("ok") and result.get("lease"):
        loop.call_soon_threadsafe(_watch, session, result["lease"])
    return result


@mcp.tool()
async def release(device: DeviceId | None = None, lease: Lease | None = None, close: bool = False) -> dict:
    """释放本窗口持有的前台占用（不传参数则释放本窗口全部持有设备）；close=true 时安全关机。"""
    result = await asyncio.to_thread(control.release, device, lease, close)
    if result.get("ok") and lease and lease in _beats:
        _beats.pop(lease).cancel()
    return result


@mcp.tool()
async def app(
    device: DeviceId,
    action: Literal["foreground", "list", "launch", "force_stop", "clear", "install", "uninstall",
                    "clipboard_get", "clipboard_set"],
    package: Annotated[str, Field(max_length=255)] | None = None,
    apk: str | None = None,
    text: Annotated[str, Field(max_length=4096)] | None = None,
) -> dict:
    """查前台、列第三方包或管理应用。启动、强停、清数据和卸载用 package，安装用 apk 绝对路径。
    剪贴板依赖系统 cmd clipboard，写入用 text。写操作受网关独占锁保护，清数据和卸载会丢数据。
    """
    return await asyncio.to_thread(app_tools.run, device, action, package, apk, text)


@mcp.tool(structured_output=False)
async def read(
    device: DeviceId,
    mode: Literal["text", "image", "both", "ui_tree"] = "text",
    filter: Annotated[str, Field(max_length=200)] | None = None,
    crop: list[int] | None = None,
    wait_for: Annotated[str, Field(max_length=200)] | None = None,
    timeout: Annotated[int, Field(ge=1, le=60)] = 10,
    fallback: Literal["none", "ocr"] = "none",
):
    """并行只读截屏/OCR（不占前台、不开机）。ui_tree 返回原屏坐标控件，filter 匹配文字、描述、ID 或类，crop 按中心筛选，fallback=ocr 失败时识字。支持 mode='both' 图文同返、crop=[x,y,w,h] 原分辨率裁剪、wait_for 等文字出现。"""
    row = await asyncio.to_thread(control.read, device, mode, filter, crop, wait_for, timeout, fallback)
    image_data = row.get("result", {}).pop("image_base64", None)
    mime = row.get("result", {}).get("mime_type", "image/jpeg")
    content = [TextContent(type="text", text=json.dumps(row, ensure_ascii=False))]
    if image_data:
        if len(image_data) > 12_000_000:
            raise ValueError("截图尺寸超出传输范围")
        b64decode(image_data, validate=True)
        content.append(ImageContent(type="image", data=image_data, mimeType=mime))
    return content


if __name__ == "__main__":
    require_isolated(paths())
    witness.start()
    mcp.run(transport="stdio")
