"""Identity and archive locking shared by the collector and archive CLI."""
from contextlib import contextmanager
import errno
import os
from pathlib import Path
import re
import threading
import time


KNOWN_SINNERS = {
    # 狂级 (SSR)
    "诺克斯": "狂", "哈梅尔": "狂", "卓娅": "狂", "白逸": "狂", "兰利": "狂", "迪蒙": "狂",
    "伊琳娜": "狂", "夏音": "狂", "观星者": "狂", "娜恰": "狂", "恩菲尔": "狂", "黛伦": "狂",
    "嗷呜": "狂", "爱缇": "狂", "渡鸦": "狂", "卡门奈特": "狂", "罗睺": "狂", "可可莉克": "狂",
    "瑟琳": "狂", "曼缇斯": "狂", "雷温": "狂", "珀尔夫人": "狂", "曜": "狂", "杜若": "狂",
    "毕安卡": "狂", "000": "狂", "席宁": "狂", "克莱门汀": "狂", "赛托": "狂", "蜜莉": "狂",
    "承霄": "狂", "荒噬·伊琳娜": "狂", "达芙蒂尔": "狂", "法露儿": "狂", "凯因": "狂", "莎缇拉": "狂",
    "L.L.": "狂", "叶文洁": "狂", "星渊·夏音": "狂", "幽冕·海拉": "狂",
    # 历史固定 UP 池已核对的狂级禁闭者
    "丽奎安": "狂", "伊帕希娅": "狂", "伊芙": "狂", "伊蕾娅": "狂", "唐": "狂",
    "啸风": "狂", "墨菲": "狂", "奥古斯特": "狂", "安吉尔": "狂", "希露妲": "狂",
    "德雷雅": "狂", "摩尔": "狂", "来生泪": "狂", "来生瞳": "狂", "柯琳": "狂",
    "格芮芙": "狂", "橡木匣": "狂", "派尔琪雅": "狂", "源津": "狂", "玉骨": "狂",
    "玛格丽塔": "狂", "瓦尼菈": "狂", "离尘": "狂", "科希": "狂", "空条徐伦": "狂",
    "空条承太郎": "狂", "艾瑟默尔": "狂", "芭·菲": "狂", "茉莉": "狂", "萦萦": "狂",
    "蓝鹫": "狂", "西涅克斯": "狂", "赫斯提亚": "狂", "阿黛拉": "狂", "霁川": "狂",
    "阿兰恰": "狂", "锈": "狂", "耶莱娜": "狂",
    # 危级 (SR)
    "麦昆": "危", "堇": "危", "温蒂": "危", "卡瓦卡瓦": "危", "李维": "危", "辰砂": "危",
    "卡斯洛": "危", "奥利弗": "危", "赫罗": "危", "琳": "危", "九十九": "危", "莱塔": "危",
    "切尔西伯爵": "危", "莓丝": "危", "优利卡": "危", "狼獾": "危", "拉弥亚": "危", "维多利亚": "危",
    "诺玛": "危", "雅可": "危", "蓟": "危", "多芙": "危", "伊格尼": "危", "简": "危",
    "妮诺": "危", "瑞思": "危", "希格林德": "危", "安": "危", "露薇娅·蕾": "危", "艾可": "危",
    "泽斐尔": "危", "阿依果": "危", "黎莎洛": "危", "多莉": "危", "福克斯先生": "危", "克里斯蒂娜": "危",
    "派因": "危", "烟烟": "危", "艾瑞尔": "危", "戈蓝": "危", "卡米利安": "危", "艾恩": "危",
    "米拉": "危", "泰特拉": "危", "卡西娅": "危", "梅露辛": "危", "舒鲁玛": "危",
    "啵啡": "危", "无患子": "危", "萨妮": "危", "嘟嘟": "危", "依唯": "危", "海莉": "危",
    "尤尼": "危", "肖恩": "危", "卡兹安": "危", "帕加茜": "危", "卢米尼塔": "危", "玛蒂尔达": "危",
    "露莉艾卡": "危", "普希拉": "危",
    "皮克赛尔": "危", "福伦辛卡": "危", "来生爱": "危", "荷尔加": "危", "露米娜": "危",
    "塔利娅": "危", "安那苏": "危", "艾梅斯": "危", "F.F.": "危", "天气预报": "危",
    "加洛法诺": "危", "赫卡蒂": "危",
    # 普级 (R)
    "琼": "普", "蔻蔻": "普", "德莫莉": "普", "芙洛拉": "普", "玛奇朵": "普", "澈": "普",
    "昙": "普", "艾米潘": "普", "丽莎": "普", "开尔文": "普", "胡椒": "普",
    "海拉": "普", "佩姬": "普", "雷比尼斯": "普",
}


OCR_NAME_ALIASES = {
    # 简繁及形近字纠错
    "曼提斯": "曼缇斯",  # 兼容旧记录中的错字
    "卡茲安": "卡兹安",
    "县": "昙",
    "克斯蒂娜": "克里斯蒂娜",
    "雷比妮斯": "雷比尼斯",
    "诺克断": "诺克斯",
    "諾克斯": "诺克斯",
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


_NAME_SEPARATORS = re.compile(r"[\s·・‧.．•●]+")


def _name_lookup_key(name):
    return _NAME_SEPARATORS.sub("", name).casefold()


def _build_name_index(names):
    """Map complete names without separators; collisions can only match exactly."""
    index = {}
    for name in names:
        key = _name_lookup_key(name)
        if key:
            index[key] = name if key not in index else None
    return index


_NAME_INDEX = _build_name_index(KNOWN_SINNERS)


def _normalize_name(name):
    if not name:
        return ""
    stripped = re.sub(r"^[·\s\-_]+|[·\s\-_]+$", "", name.strip())
    if stripped in KNOWN_SINNERS:
        return stripped
    aliased = OCR_NAME_ALIASES.get(stripped, stripped)
    return _NAME_INDEX.get(_name_lookup_key(aliased)) or aliased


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
def archive_lock(root, *, timeout=5.0):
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

        deadline = time.monotonic() + timeout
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
