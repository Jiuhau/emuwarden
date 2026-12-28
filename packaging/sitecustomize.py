"""随包的 Python 启动时自动运行：只用自己带的依赖。

电脑上另装的同版本 Python 会把包装进用户目录，那里排在自带的前面，它一升级，这里就跟着换。
登记给各家 AI 的启动命令不带 -s，所以在这里关。用户自己用 PYTHONPATH 指定的照旧。
放在 Lib 里而不是 site-packages：用户目录要是也有同名文件，得先轮到这一份。
"""
import os
import site
import sys


def ours(path):
    path = os.path.normcase(os.path.abspath(path))
    return path == root or path.startswith(root + os.sep) or path in given


root = os.path.normcase(os.path.abspath(sys.prefix))
given = {os.path.normcase(os.path.abspath(p)) for p in os.environ.get("PYTHONPATH", "").split(os.pathsep) if p}
sys.path[:] = [p for p in sys.path if ours(p)]
site.ENABLE_USER_SITE = False
