"""公开前扫一遍仓库里会提交的文件有没有个人内容。

    python scripts/scan_public.py [--words 个人词表.txt] [--export 空目录]

通用规则（邮箱、用户目录、盘符路径、内网地址、密钥）写在这里；你自己的账号名、项目名之类写进
仓库外的词表，一行一个词，# 开头是注释。词表按这个顺序找：--words → 环境变量 EMUWARDEN_SCAN_WORDS
→ 仓库旁边的 <仓库目录名>-local/scan-words.txt。
确认可以公开的写进 scripts/scan-allow.txt：文件通配 | 正则 | 理由。
退出码：0 都扫过、没有命中；1 有命中；2 没有命中，但没带个人词表，个人词没扫。只看文件，不看 git 历史——历史里有作者邮箱，公开请用不带历史的新仓库。
"""
import argparse
from fnmatch import fnmatch
import os
from pathlib import Path
import re
import subprocess
import sys

REPO = Path(__file__).resolve().parents[1]
RULES = {
    "邮箱": r"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}",
    "用户目录": r"(?i)(?:[A-Z]:|/[a-z])[\\/]+Users[\\/]+[^\\/\s\"'<>|%$*]+",
    "盘符路径": r"(?<![A-Za-z])[D-Z]:(?:\\+|/)[^\s\"'`<>|，。；、）)]+",
    "内网地址": r"\b(?:10(?:\.\d{1,3}){3}|192\.168(?:\.\d{1,3}){2}|172\.(?:1[6-9]|2\d|3[01])(?:\.\d{1,3}){2}"
              r"|100\.(?:6[4-9]|[7-9]\d|1[01]\d|12[0-7])(?:\.\d{1,3}){2})\b",
    "密钥": r"-----BEGIN [A-Z ]*PRIVATE KEY-----|\b(?:sk-[A-Za-z0-9_-]{20,}|gh[pousr]_[A-Za-z0-9]{30,}|AKIA[0-9A-Z]{16}"
          r"|eyJ[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]+)"
          r"|(?i:\b(?:password|passwd|secret|api[_-]?key|token)\s*[:=]\s*[\"'][A-Za-z0-9+/=_-]{16,}[\"'])",
}


def git(*args):
    return subprocess.run(["git", "-C", str(REPO), *args], capture_output=True, check=True).stdout.decode("utf-8")


def words_file(given):
    if given or os.environ.get("EMUWARDEN_SCAN_WORDS"):
        file = Path(given or os.environ["EMUWARDEN_SCAN_WORDS"])
        if not file.is_file():
            raise SystemExit(f"词表不存在：{file}")
        return file
    # 工作树里跑也要找到主仓库旁边那一份
    main = Path(git("rev-parse", "--path-format=absolute", "--git-common-dir").strip()).parent
    file = main.with_name(main.name + "-local") / "scan-words.txt"
    return file if file.is_file() else None


def lines(file):
    return [line.strip() for line in file.read_text(encoding="utf-8-sig").splitlines()
            if line.strip() and not line.lstrip().startswith("#")]


def committed_files():
    """只取 HEAD 的普通文件，扫描和导出共用同一份字节。"""
    excluded = lines(REPO / "scripts/public-exclude.txt")
    for entry in git("ls-tree", "-rz", "HEAD").split("\0"):
        if not entry:
            continue
        metadata, name = entry.split("\t", 1)
        if any(name.startswith(item) if item.endswith("/") else name == item for item in excluded):
            continue
        mode, kind, oid = metadata.split()
        if kind != "blob" or mode not in ("100644", "100755") or ".git" in name.lower().split("/"):
            raise SystemExit(f"无法安全导出：{name}")
        if Path(name).anchor or ".." in Path(name).parts:
            raise SystemExit(f"非法导出路径：{name}")
        data = subprocess.run(["git", "-C", str(REPO), "cat-file", "blob", oid],
                              capture_output=True, check=True).stdout
        yield name, data


def working_files():
    names = git("ls-files", "-z", "--cached", "--others", "--exclude-standard").split("\0")
    for name in sorted(set(names)):
        path = REPO / name
        if name and path.is_file():
            yield name, path.read_bytes()


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description="公开前扫个人内容")
    parser.add_argument("--words", help="个人词表，一行一个词")
    parser.add_argument("--export", type=Path, help="扫描通过后把 HEAD 的公开文件导出到空目录")
    options = parser.parse_args()

    rules = {name: re.compile(pattern) for name, pattern in RULES.items()}
    source = words_file(options.words)
    words = lines(source) if source else []
    if words:
        rules["个人词表"] = re.compile("|".join(map(re.escape, words)), re.I)

    allow = []
    for row in lines(REPO / "scripts/scan-allow.txt"):
        glob, rest = row.split(" | ", 1)
        pattern, _ = rest.rsplit(" | ", 1)
        allow.append((glob, re.compile(pattern)))

    hits, allowed, files = [], 0, 0
    snapshot = dict(committed_files()) if options.export else None
    for name, data in (snapshot.items() if snapshot is not None else working_files()):
        files += 1
        text = data.decode("utf-8", "ignore")
        # 图标之类的二进制里随机字节会撞上邮箱和盘符的样子，只查个人词表
        wanted = {k: v for k, v in rules.items() if k == "个人词表"} if b"\0" in data else rules
        for number, line in enumerate([name, *text.splitlines()]):
            for rule, pattern in wanted.items():
                for match in pattern.finditer(line):
                    found = match.group()
                    if any(fnmatch(name, glob) and ok.search(found) for glob, ok in allow):
                        allowed += 1
                    else:
                        hits.append(f"{name}:{number or '文件名'}  [{rule}] {found[:80]}")

    for hit in hits:
        print(hit)
    if words:
        print(f"扫了 {files} 个文件，命中 {len(hits)}，白名单放行 {allowed}。个人词表 {len(words)} 个词（{source}）。")
    else:
        print(f"没扫个人词：没有个人词表。只用通用规则扫了 {files} 个文件，通用规则命中 {len(hits)}，白名单放行 {allowed}。")
    if hits or not words:
        return 1 if hits else 2
    if options.export:
        target = options.export.resolve()
        if ".git" in (part.lower() for part in target.parts):
            raise SystemExit("不能导出到 Git 元数据目录")
        target.mkdir(parents=True, exist_ok=True)
        if any(target.iterdir()):
            raise SystemExit("导出目录必须为空")
        for name, data in snapshot.items():
            path = target / name
            path.parent.mkdir(parents=True, exist_ok=True)
            with path.open("xb") as output:
                output.write(data)
        print(f"已导出 {files} 个文件到 {target}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
