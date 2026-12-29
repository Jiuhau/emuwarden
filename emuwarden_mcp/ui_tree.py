"""Bounded accessibility snapshots in original display coordinates."""
import json
import re
import xml.etree.ElementTree as ET
from uuid import uuid4

if __package__:
    from .managed_shell import Error, shell
else:
    from managed_shell import Error, shell


def parse(xml, query=None, crop=None):
    if not xml.strip() or "<!DOCTYPE" in xml:
        raise Error("dump_failed", "没有可用的界面 XML")
    try:
        root = ET.fromstring(xml)
    except ET.ParseError as exc:
        raise Error("dump_failed", f"界面 XML 不完整：{exc}") from exc
    nodes = []
    remaining = 24000
    truncated = False
    for element in root.iter("node"):
        a = element.attrib
        match = re.fullmatch(r"\[(\d{1,6}),(\d{1,6})\]\[(\d{1,6}),(\d{1,6})\]", a.get("bounds", ""))
        if not match:
            continue
        left, top, right, bottom = map(int, match.groups())
        if left >= right or top >= bottom:
            continue
        cx, cy = (left + right) // 2, (top + bottom) // 2
        if crop:
            x, y, w, h = crop
            if not (x <= cx < x + w and y <= cy < y + h):
                continue
        fields = {k.replace("-", "_"): a.get(k, "").strip()
                  for k in ("text", "content-desc", "resource-id", "class")}
        if a.get("password") == "true":
            fields["text"] = fields["content_desc"] = ""
        flags = {k: a.get(k) == "true" for k in ("clickable", "enabled", "checked", "scrollable")}
        if (fields["class"].endswith(("SurfaceView", "TextureView", "GLSurfaceView"))
                and not fields["text"] and not fields["content_desc"]):
            continue
        if not (fields["text"] or fields["content_desc"] or flags["clickable"] or flags["checked"]
                or flags["scrollable"] or fields["resource_id"] not in ("", "android:id/content")):
            continue
        if query and not any(query.casefold() in v.casefold() for v in fields.values()):
            continue
        node = {k: v[:160] for k, v in fields.items()}
        truncated |= node != fields
        node.update(flags, bounds=[left, top, right, bottom], cx=cx, cy=cy)
        remaining -= len(json.dumps(node, ensure_ascii=False).encode()) + 2
        if remaining < 0 or len(nodes) >= 80:
            truncated = True
            break
        nodes.append(node)
    if not nodes:
        raise Error("ui_tree_empty", "没有匹配的控件" if crop or query else "画面没有可用的无障碍控件")
    return {"source": "ui_tree", "nodes": nodes, "truncated": truncated}


def snapshot(device, query, crop, timeout):
    # Unique per request. Some images crash after writing a valid dump.
    path = f"/data/local/tmp/emuwarden-{uuid4().hex}.xml"
    command = f"uiautomator dump {path} >/dev/null 2>&1; cat {path}; rm -f {path}"
    return parse(shell(device, command, timeout=timeout), query, crop)
