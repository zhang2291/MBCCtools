"""Identity and archive locking shared by the collector and archive CLI."""
from contextlib import contextmanager
import errno
import os
from pathlib import Path
import re
import threading
import time


OCR_NAME_ALIASES = {
    # 简繁及形近字纠错
    "卡茲安": "卡兹安",
    "县": "昙",
    "克斯蒂娜": "克里斯蒂娜",
    "雷比妮斯": "雷比尼斯",
    "诺克断": "诺克斯",
    "諾克斯": "诺克斯",
    "澈澈": "澈",
    "澈县": "澈",
    # 常见 OCR 繁体或异体字规范
    "溫蒂": "温蒂",
    "蘭利": "兰利",
    "切爾西伯爵": "切尔西伯爵",
    "福克斯先生": "福克斯先生",
    "露薇婭·蕾": "露薇娅·蕾",
    "愛緹": "爱缇",
    "觀星者": "观星者",
    "麥昆": "麦昆",
    "萊塔": "莱塔",
    "狼獾": "狼獾",
    "瑪奇朵": "玛奇朵",
}


def _normalize_name(name):
    if not name:
        return ""
    stripped = name.strip()
    stripped = re.sub(r"^[·\s\-_]+|[·\s\-_]+$", "", stripped)
    return OCR_NAME_ALIASES.get(stripped, stripped)


def canonical_gacha_key(cells):
    """一条记录的身份键：统一去除空白与时间分隔符，且规范化卡池与角色名。
    保证跨设备、跨运行、不管 OCR 空格、点号还是错字变体，Key 恒定一致。"""
    if len(cells) >= 3:
        ts_digits = re.findall(r"\d+", str(cells[0]))
        if len(ts_digits) >= 6:
            ts = "".join(ts_digits[:6])
        else:
            ts = re.sub(r"[\s\.\_T\-:]+", "", str(cells[0]))
        pool = re.sub(r"[\s\·\.\•\u2022\u25cf\u00b7]+", "", str(cells[1]))
        name = _normalize_name(str(cells[-1]).strip())
        return f"{ts}{pool}{name}"


_PROCESS_LOCK = threading.RLock()
_HELD_ROOTS = threading.local()


@contextmanager
def archive_lock(root):
    root = Path(root).resolve()
    root.mkdir(parents=True, exist_ok=True)
    if not hasattr(_HELD_ROOTS, "paths"):
        _HELD_ROOTS.paths = set()
    if root in _HELD_ROOTS.paths:
        yield
        return

    with _PROCESS_LOCK, (root / ".gacha.lock").open("a+b") as lock:
        if os.name == "nt":
            import msvcrt

            def acquire():
                lock.seek(0)
                msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl

            def acquire():
                # Android's FileChannel uses POSIX record locks as well.
                fcntl.lockf(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)

        deadline = time.monotonic() + .8
        while True:
            try:
                acquire()
                break
            except OSError as error:
                if error.errno not in (errno.EACCES, errno.EAGAIN, errno.EDEADLK):
                    raise OSError(f"无法获取抽卡档案锁：{root}") from error
                if time.monotonic() >= deadline:
                    raise TimeoutError(f"抽卡档案正在被使用，请稍后重试：{root}") from error
                time.sleep(.02)
        _HELD_ROOTS.paths.add(root)
        try:
            yield
        finally:
            _HELD_ROOTS.paths.discard(root)
            # Closing the only descriptor for this lock releases the OS lock.
