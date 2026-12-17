"""MBCCtools AgentServer —— 方案二的自定义识别/动作实现入口。

由 MFAAvalonia / MaaPiCli 按 interface.json 的 "agent" 段作为子进程拉起，
最后一个命令行参数是 AgentClient 下发的连接标识符（socket id），需原样传给
AgentServer.start_up()。

自定义识别名与 pipeline 里的 custom_recognition 字段一一对应（大小写敏感）。
"""

import datetime
import json
import pathlib
import os
import numpy as np
import functools
import re
import sys
import time
import uuid
import tempfile

try:
    import cv2
except ImportError:  # Android 无 OpenCV Python 包时用 numpy 放大
    cv2 = None

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition
from maa.pipeline import JOCR, JRecognitionType, JTemplateMatch


try:
    from gacha_common import KNOWN_SINNERS, OCR_NAME_ALIASES, _normalize_name, archive_lock, canonical_gacha_key
    from gacha_reconcile import Reconcile, TIERS, display_name, second
except ModuleNotFoundError as error:
    if error.name != "gacha_common":
        raise
    from agent.gacha_common import KNOWN_SINNERS, OCR_NAME_ALIASES, _normalize_name, archive_lock, canonical_gacha_key
    from agent.gacha_reconcile import Reconcile, TIERS, display_name, second


def _log(msg):
    # AgentServer 由 UI 以子进程方式拉起，stderr 会进 UI 日志
    print(f"[MBCCtools-agent] {msg}", file=sys.stderr, flush=True)


def _gacha_debug(session, event, **fields):
    if os.environ.get("MBCC_GACHA_DEBUG") != "1":
        return
    counts = " ".join(f"{key}={value}" for key, value in fields.items())
    _log(f"[gacha-debug] run={session.collection_id[:8]} {event} {counts}")


def _parse_param(argv):
    """custom_*_param 在协议里是任意 JSON，框架整包透传，绑定层给的是字符串。
    识别器与动作节点的字段名不同，这里一并取。"""
    raw = getattr(argv, "custom_recognition_param", None)
    if raw is None:
        raw = getattr(argv, "custom_action_param", None)
    if isinstance(raw, str):
        try:
            return json.loads(raw) if raw.strip() else {}
        except json.JSONDecodeError as e:
            _log(f"custom_*_param 不是合法 JSON: {e} / {raw!r}")
            return {}
    return raw or {}


def _as_rect(value, default):
    if value is None:
        return default
    if isinstance(value, (list, tuple)) and len(value) == 4:
        return [int(v) for v in value]
    return default


def _as_x_range(value):
    """badge_x 是 [x0, x1] 两个数，不是四元 rect，别复用 _as_rect"""
    if isinstance(value, (list, tuple)) and len(value) == 2:
        return [int(value[0]), int(value[1])]
    return None


def _as_point(value, default):
    """点位参数 [x, y]。形状与 _as_x_range 一样，但含义是坐标不是区间，别混用"""
    if isinstance(value, (list, tuple)) and len(value) == 2:
        return [int(value[0]), int(value[1])]
    return default


# 禁闭者静态稀有度映射字典（涵盖狂/危/普已知角色，用于混合校验与加速）
# 纯净字典，只收录标准规范角色全名


# 常见 OCR 错别字/漏字别名纠错字典
def _normalize_pool(pool):
    """规范化卡池名称中的已知分隔符（.、•、· 统一为 ·）、首尾及内部多余空白与全角/半角差异。"""
    if not pool:
        return ""
    text = str(pool).strip()
    text = re.sub(r"[\s\.\•\u2022\u25cf\u00b7]+", "·", text)
    return text.strip("· \t\r\n")


def _levenshtein(s1, s2):
    """计算两个字符串的 Levenshtein 编辑距离。"""
    if s1 == s2:
        return 0
    if len(s1) < len(s2):
        s1, s2 = s2, s1
    if not s2:
        return len(s1)
    prev = list(range(len(s2) + 1))
    for c1 in s1:
        curr = [prev[0] + 1]
        for j, c2 in enumerate(s2):
            cost = 0 if c1 == c2 else 1
            curr.append(min(curr[-1] + 1, prev[j + 1] + 1, prev[j] + cost))
        prev = curr
    return prev[-1]


def _match_fuzzy_candidate(incoming_name, incoming_rarity, cand_name, cand_rarity):
    """角色名三级模糊规则（仅限同时间戳 + 已匹配卡池范围内）：
    1 字角色：仅精确匹配 + 已验证极小别名表，严禁模糊合并（防止 澈 ↔ 琼 误并）；
    2 字角色：编辑距离 <= 1 时，必须强制视觉稀有度一致（防止 海拉[普] ↔ 海莉[危] 误并）；
    3 字及以上角色：同秒同池条件下允许编辑距离 <= 1（覆盖 卡茲安 → 卡兹安 等场景）。
    """
    n1 = _normalize_name(incoming_name)
    n2 = _normalize_name(cand_name)
    if n1 == n2:
        return True
    dist = _levenshtein(n1, n2)
    if len(n1) == 1 or len(n2) == 1:
        return False
    if len(n1) == 2 and len(n2) == 2:
        if dist <= 1:
            r1 = incoming_rarity or KNOWN_SINNERS.get(n1)
            r2 = cand_rarity or KNOWN_SINNERS.get(n2)
            if r1 and r2 and r1 == r2:
                return True
        return False
    return dist <= 1


def _log_pending_review(session, raw_cells, reason, candidates=None):
    """待复核文件隔离：多候选冲突或无法归并的异常行写入 pending_review.log，
    按原始签名去重，禁止以 .jsonl 结尾存放在归档目录内，避免被 glob('*.jsonl') 误读。"""
    try:
        log_file = session.path / "pending_review.log"
        ts = datetime.datetime.now().strftime("%Y-%m-%d %H:%M:%S")
        sig = re.sub(r"\s+", "", "".join(str(c) for c in raw_cells))
        cand_str = f" | 候选: {candidates}" if candidates else ""
        entry = f"[{ts}] [{reason}] cells={list(raw_cells)} | sig={sig}{cand_str}\n"
        # 简单防重复记录
        if log_file.exists():
            existing = log_file.read_text(encoding="utf-8")
            if sig in existing:
                return
        with open(log_file, "a", encoding="utf-8") as f:
            f.write(entry)
    except Exception as e:
        _log(f"写入待复核日志失败: {e}")


def _split_merged_names(text):
    """若 OCR 将垂直相邻的两行角色名粘连为单个文本框（例如 '琳琼'、'昙琼'、'澈县'、'澈澈'），
    尝试将其拆分为两个标准角色名并返回 (name1, name2)，否则返回 None。"""
    text = (text or "").strip()
    if not text or len(text) < 2:
        return None
    norm = _normalize_name(text)
    if norm in KNOWN_SINNERS:
        return None
    for i in range(1, len(text)):
        p1 = _normalize_name(text[:i])
        p2 = _normalize_name(text[i:])
        if p1 in KNOWN_SINNERS and p2 in KNOWN_SINNERS:
            return p1, p2
    return None


def _rect_of(value):
    """识别结果里的 box 在不同绑定版本可能是 Rect 对象或 [x,y,w,h] 列表，统一成列表"""
    if value is None:
        return None
    if isinstance(value, (list, tuple)) and len(value) == 4:
        return [int(v) for v in value]
    if all(hasattr(value, a) for a in ("x", "y", "w", "h")):
        return [int(value.x), int(value.y), int(value.w), int(value.h)]
    return None


# 累计记录：按追踪类型分文件存放在该目录下（<类型>.jsonl，如 活动.jsonl；
# 类型没识别出来的落 未判.jsonl）。出新卡池后跑一次就把没见过的追加进去
DEFAULT_ARCHIVE = "record/抽卡记录"
# focus 只能引用固定路径（占位符替换不了动态值），所以摘要也覆盖同一个文件
DEFAULT_REPORT = "record/抽卡记录.md"


class _RecordSession:
    """一次采集会话。path 是分类型档案目录，写入时按当前追踪类型落 <类型>.jsonl。

    store_counts 是开跑前从目录下所有档案读到的"每条记录出现过几次"，run_counts 是本次
    已经看到的次数；本次第 n 次看到某条记录时，只有 n > store_counts 才算新记录 ——
    这样十连里同秒重复的同名条目（实测存在）不会被误判成已采过。
    """

    def __init__(self, path, ts, store_counts, by_timestamp=None, last_index=0):
        self.path = path
        self.ts = ts
        self.store_counts = store_counts
        self.by_timestamp = by_timestamp or {}
        self.last_index = last_index
        self.collection_id = uuid.uuid4().hex
        self.run_counts = {}
        self.last_page = None
        self.last_keys = None
        self.back_keys = None
        self.stall_retries = 0
        self.attempts = 0
        self.new_count = 0
        self.v1_enabled = False
        self.new_gold = 0
        self.review_count = 0
        self.reconcile = None
        self.reconcile_stamp = None
        self.extra_ocr_budget = 2
        self.gold_name_retry_budget = 12
        self.cross_page_buffer = []
        # 页头追踪类型，由 GachaRecordPoolType 在采集前写入；没识别出来保持 None
        self.pool_type = None
        self.confirmed_pool_heading = None
        self.consumed_hist = {}
        self.last_corrupted_count = 0
        self.status = "running"
        self.finish_reason = ""
        self.pages = 0
        self.known_count = 0
        self.started = time.time()

    def mark_partial(self, reason):
        self.status = "partial"
        if reason and not self.finish_reason:
            self.finish_reason = reason
        elif reason and reason not in self.finish_reason:
            self.finish_reason = f"{self.finish_reason}；{reason}"

    def mark_completed(self, reason):
        if self.status != "partial":
            self.status = "completed"
            self.finish_reason = reason

    def file_for(self, pool_type):
        """当前类型对应的累计档案；类型没识别出来时落 未判.jsonl"""
        return self.path / f"{_canonical_tracking_type(pool_type) or '未判'}.jsonl"


_sessions = {}


def _write_progress(session, state, page=None):
    """给 PC / 手机界面看的实时进度：<档案目录的上一级>/.progress.json，原子替换。
    state: running / finishing / done。写失败不影响采集。"""
    try:
        target = session.path.parent / ".progress.json"
        target.parent.mkdir(parents=True, exist_ok=True)
        data = {
            "category": session.path.name,
            "state": state,
            "page": page if page is not None else session.last_page,
            "pages": session.pages,
            "new": session.new_count,
            "known": session.known_count,
            "pool_type": session.pool_type,
            "status": session.status,
            "reason": session.finish_reason,
            "elapsed": round(time.time() - session.started, 1),
            "updated": time.time(),
        }
        if session.v1_enabled:
            data.update(new_gold=session.new_gold, review=session.review_count)
        temp = target.with_suffix(".tmp")
        temp.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
        os.replace(temp, target)
    except Exception:
        pass


def _clear_progress(archive):
    """开跑前清理上一轮遗留的 .progress.json，避免快速重跑+秒停时 UI 读到旧结果。"""
    try:
        target = (_data_root() / str(archive)).parent / ".progress.json"
        if target.exists():
            target.unlink()
    except Exception:
        pass


def _project_root():
    # interface.json 与 agent/ 同级；不依赖 CWD，手动跑脚本时路径也一致
    return pathlib.Path(__file__).resolve().parent.parent


def _data_root():
    return pathlib.Path(os.environ.get("MBCC_DATA_DIR", str(_project_root() / "data")))


def _archive_lock():
    return archive_lock(_data_root())


def _locked(method):
    @functools.wraps(method)
    def call(*args, **kwargs):
        with _archive_lock():
            return method(*args, **kwargs)
    return call


def _iter_archive_rows(path):
    """Read JSONL without hiding malformed rows from the collector."""
    with path.open(encoding="utf-8-sig") as stream:
        for line_index, line in enumerate(stream):
            if not line.strip():
                continue
            try:
                record = json.loads(line)
                if not isinstance(record, dict):
                    raise ValueError("记录不是对象")
                cells = record.get("cells")
                if (not isinstance(cells, list) or len(cells) < 3
                        or not all(isinstance(cell, str) for cell in cells)
                        or not cells[0].strip() or not cells[1].strip()):
                    raise ValueError("记录明细无效")
                if any(record.get(field) is not None and not isinstance(record[field], str)
                       for field in ("type", "rarity", "raw_ocr_text", "visual_rarity")):
                    raise ValueError("记录字段无效")
                if record.get("index") is not None and type(record["index"]) is not int:
                    raise ValueError("记录序号无效")
            except ValueError as error:
                raise ValueError(f"{path.name} 第 {line_index + 1} 行：{error}") from error
            record.setdefault("rarity", None)
            yield line_index, record


def _load_store(archive_dir):
    """读取历史记录，返回去重计数、总条数、时间戳索引和已使用的最大序号。

    身份键含时间+卡池+名称，跨类型不可能撞，全局一份去重计数即可。
    特别注意：历史记录文件中可能存在旧版点号时间戳或未归一化错字，统一用 _row_sig 重新推导标准 Key，
    保证无论历史档案何时生成，去重计数键恒定一致。
    同时构建 by_timestamp[ts_norm] -> list[dict(pool, name, rarity, key)] 供受约束内存模糊去重。"""
    counts = {}
    by_timestamp = {}
    total = 0
    last_index = 0
    with _archive_lock():
        for fp in sorted(archive_dir.glob("*.jsonl")):
            for line_idx, record in _iter_archive_rows(fp):
                index = record.get("index")
                if type(index) is int:
                    last_index = max(last_index, index)
                cells = record.get("cells", [])
                key = _row_sig(cells) if cells else record.get("key")
                if key:
                    counts[key] = counts.get(key, 0) + 1
                if isinstance(cells, list) and len(cells) >= 3:
                    ts_digits = "".join(re.findall(r"\d+", str(cells[0]))[:6])
                    if ts_digits:
                        pool_norm = _normalize_pool(cells[1])
                        name_norm = _normalize_name(cells[-1])
                        rarity = record.get("rarity")
                        if ts_digits not in by_timestamp:
                            by_timestamp[ts_digits] = []
                        by_timestamp[ts_digits].append({
                            "pool": pool_norm,
                            "name": name_norm,
                            "rarity": rarity,
                            "key": key,
                            "file": fp,
                            "line_no": line_idx,
                        })
                total += 1
    return counts, total, by_timestamp, max(total, last_index)


def _get_session(archive):
    archive = str(archive)
    session = _sessions.get(archive)
    if session is not None:
        return session
    ts = datetime.datetime.now().strftime("%Y%m%d_%H%M%S")
    root = _data_root() / archive
    root.mkdir(parents=True, exist_ok=True)
    load_started = time.perf_counter()
    try:
        store_counts, total, by_timestamp, last_index = _load_store(root)
    except (OSError, ValueError) as error:
        # Initialization may precede page recognition. Never use this empty
        # provisional index for writing; the legacy scan validates again.
        _log(f"初始化档案时发现异常：{error}")
        store_counts, total, by_timestamp, last_index = {}, 0, {}, 0
    load_seconds = time.perf_counter() - load_started
    session = _RecordSession(root, ts, store_counts, by_timestamp, last_index)
    _sessions[archive] = session
    _log(f"抽卡记录会话开始 -> {root}（已有 {total} 条，加载历史档案耗时 {load_seconds:.3f}s）")
    return session


def _read_page_number(context, image, page_roi, min_score):
    """读底栏 ◀ 页码 ▶ 中间的数字，返回 int；读不到返回 None。

    页码渲染偏小（实测最小 8x12 像素，原尺寸直接 OCR 会把 '2' 读成 'C' 0.41），
    所以把该区域裁出来放大 4 倍再识别（实测放大后 0.96~1.0）。
    None 意味着这一眼读不出页码：不在记录页、或页面切换的中间帧。
    注：实测末页是"页码停住不再前进"（走 no_advance 那条），不是显示成 "-"——
    2026-10-10 常驻池末页与活动池第 50 页都是如此。"""
    x, y, w, h = page_roi
    crop = image[y:y + h, x:x + w]
    if not crop.size:
        return None
    try:
        if cv2 is not None:
            crop = cv2.resize(crop, (w * 4, h * 4), interpolation=cv2.INTER_CUBIC)
        else:
            from PIL import Image as _PILImage
            pil_im = _PILImage.fromarray(crop[:, :, ::-1] if crop.ndim == 3 and crop.shape[2] == 3 else crop)
            enlarged = pil_im.resize((w * 4, h * 4), _PILImage.BICUBIC)
            crop = np.array(enlarged)[:, :, ::-1] if crop.ndim == 3 and crop.shape[2] == 3 else np.array(enlarged)
    except Exception:
        crop = np.repeat(np.repeat(crop, 4, axis=0), 4, axis=1)
    detail = context.run_recognition_direct(
        JRecognitionType.OCR,
        JOCR(roi=[0, 0, crop.shape[1], crop.shape[0]]),
        crop,
    )
    results = getattr(detail, "all_results", None) or getattr(detail, "filtered_results", None) or []
    best = None
    for result in results:
        text = (getattr(result, "text", "") or "").strip()
        score = float(getattr(result, "score", 0.0))
        # 兼容 PaddleOCR 偶发将单独数字 '1' 误识别为 'I', 'l', '|'
        text_norm = re.sub(r"[Il|]", "1", text)
        digits = re.findall(r"\d+", text_norm)
        if not digits or score < min_score:
            continue
        val = int(digits[0])
        if best is None or score > best[0]:
            best = (score, val)
    return best[1] if best else None


def _probe_back(context, page_roi, min_score, back_point, page_no):
    """判停前的对照点击：点一次 ◀ 再看页码，区分"真到底"和"输入失灵"。

    末页没有任何可辨识的图像特征——2026-10-10 逐像素实测：末页的 ▶ 与可用页完全一致
    （最大像素差 0），游戏既不隐藏也不置灰，点它只是不动。但同一次实验里 ◀ / ▶ 在非末页
    都有响应，所以"点 ◀ 后页码变了"能反证输入通道是通的，剩下的可能就是列表到头。

    返回 (结论, 点击后的页码)：
        ok      通道正常（页码变了）→ 判定到达末页
        stall   点了没反应（页码没变）→ 疑似输入失灵
        unknown 点后读不到页码（离开记录页 / 中间帧）→ 状态不明
    注意本函数会真的翻回上一页；调用方都在收尾路径上，翻不翻回去无所谓。
    调用方在第 1 页会跳过本函数：那一页的 ◀ 本来就不可用，点了没反应说明不了任何事。
    """
    ctrl = context.tasker.controller
    ctrl.post_click(back_point[0], back_point[1]).wait()
    time.sleep(0.8)
    ctrl.post_screencap().wait()
    after = _read_page_number(context, ctrl.cached_image, page_roi, min_score)
    if after is None:
        return "unknown", after
    return ("ok" if after != page_no else "stall"), after


def _rarity_by_row(context, image, row_boxes, rarity_dir, tiers, floor, cell_names=None, badge_roi=None, min_margin=0):
    """优先根据角色名查静态稀有度表确定（0ms 开销），仅未命中行使用 JTemplateMatch 识别。
    如果整页角色全部命中静态字典，直接跳过 JTemplateMatch，实现单页 0ms 稀有度匹配。"""
    n_rows = len(row_boxes)
    rarities = [None] * n_rows
    unresolved_rows = []

    # 第一阶段：优先查静态字典（含常见 OCR 别名纠错）
    if cell_names:
        for idx in range(min(n_rows, len(cell_names))):
            norm_name = _normalize_name(cell_names[idx])
            if norm_name in KNOWN_SINNERS:
                rarities[idx] = KNOWN_SINNERS[norm_name]
            else:
                unresolved_rows.append(idx)
        if len(cell_names) < n_rows:
            unresolved_rows.extend(range(len(cell_names), n_rows))
    else:
        unresolved_rows = list(range(n_rows))

    # 如果整页所有行均已通过静态表命中稀有度，或者没有提供 tiers，直接 0ms 返回！
    if not unresolved_rows or not tiers:
        return rarities

    # 第二阶段：仅对未命中角色（新角色或 OCR 错字）执行 TemplateMatch
    if badge_roi:
        effective_roi = badge_roi
    else:
        unresolved_y = [row_boxes[i][1] for i in unresolved_rows]
        unresolved_h = [row_boxes[i][3] for i in unresolved_rows]
        min_y = max(0, min(unresolved_y) - 6)
        max_y = max(unresolved_y[i] + unresolved_h[i] for i in range(len(unresolved_rows))) + 6
        effective_roi = [850, min_y, 65, max(1, max_y - min_y)]

    best = {row: {} for row in unresolved_rows}
    for tier in tiers:
        match_param = JTemplateMatch(template=[f"{rarity_dir}/{tier}"], roi=effective_roi, threshold=[0.3])
        detail = context.run_recognition_direct(
            JRecognitionType.TemplateMatch,
            match_param,
            image,
        )
        for result in (getattr(detail, "all_results", None) or []):
            box = _rect_of(getattr(result, "box", None))
            if box is None:
                continue
            cy = box[1] + box[3] / 2.0
            score = float(getattr(result, "score", 0.0))
            for row in unresolved_rows:
                rx, ry, rw, rh = row_boxes[row]
                if ry - 4 <= cy <= ry + rh + 4:
                    if score > best[row].get(tier, 0.0):
                        best[row][tier] = score
                    break

    for row in unresolved_rows:
        scores = best[row]
        if not scores:
            rarities[row] = None
            continue
        tier = max(scores, key=scores.get)
        top = scores[tier]
        runner_up = max((v for k, v in scores.items() if k != tier), default=0)
        image_tier = tier if top >= floor and top - runner_up >= min_margin else f"未知:{tier}:{top:.2f}"
        rarities[row] = image_tier
        name_str = cell_names[row] if cell_names and row < len(cell_names) else f"第{row+1}行"
        _log(f"GachaRecordPage 模板匹配兜底：角色「{name_str}」识别为【{image_tier}】(分值={top:.2f})")

    return rarities


def _ocr_rows(context, image, roi, min_score, line_tol, badge_x=None, preserve_raw=False, name_boxes=None):
    """整页 OCR 后按 y 聚成行，返回 (行文本, 行外接框) 两组等长列表。

    行内按 x 排序，所以一行的 cells 就是"时间 / 卡池 / 角色名"这类列的原始顺序，
    不做语义解析。给了 badge_x（徽章列的横范围）就在 OCR 前对副本填充纯色背景，
    消除纯 CPU 推理时的无效检测框开销，并剔除残余碎片。
    """
    ocr_image = image
    if badge_x and image is not None:
        try:
            ocr_image = image.copy()
            bx0 = max(0, badge_x[0] - 2)
            bx1 = min(image.shape[1], badge_x[1] + 2)
            by0 = max(0, roi[1])
            by1 = min(image.shape[0], roi[1] + roi[3])
            fill_color = (25, 25, 25) if image.ndim == 3 else 25
            ocr_image[by0:by1, bx0:bx1] = fill_color
        except Exception:
            ocr_image = image

    detail = context.run_recognition_direct(
        JRecognitionType.OCR,
        JOCR(roi=roi),
        ocr_image,
    )
    results = getattr(detail, "all_results", None) or getattr(detail, "filtered_results", None) or []

    items = []
    role_x = badge_x[1] if badge_x else 908
    slot_height = roi[3] / 10
    for result in results:
        text = (getattr(result, "text", "") or "").strip()
        box = _rect_of(getattr(result, "box", None))
        if not text or box is None:
            continue
        score = float(getattr(result, "score", 0.0))
        is_char_col = box[0] + box[2] / 2 >= role_x
        # Lower threshold applies to the configured role column, not the badge.
        if score < min_score:
            norm_text = _normalize_name(text)
            is_known = norm_text in KNOWN_SINNERS or norm_text in OCR_NAME_ALIASES
            if not (score >= 0.35 and (is_char_col or is_known)):
                continue
        if badge_x and badge_x[0] <= box[0] + box[2] / 2.0 <= badge_x[1]:
            continue

        split_pair = None
        # 仅对位于角色名列且高度满足两行特征（box[3] >= 28）的候选尝试拆分
        if is_char_col and box[3] >= 28:
            split_pair = _split_merged_names(text)
            spans_rows = box[3] >= 1.15 * slot_height
            if preserve_raw and (split_pair or spans_rows):
                # Even a short final page must not turn two unread rows into
                # one draw. Keep this occupied slot, but force a re-read.
                return [("", "", text)], [box]
        if split_pair:
            name1, name2 = split_pair
            h = box[3]
            half_h = max(1, h // 2)
            box1 = [box[0], box[1], box[2], half_h]
            box2 = [box[0], box[1] + half_h, box[2], h - half_h]
            cy1 = box[1] + h * 0.25
            cy2 = box[1] + h * 0.75
            items.append((cy1, box[0], box1, name1))
            items.append((cy2, box[0], box2, name2))
        else:
            items.append((box[1] + box[3] / 2.0, box[0], box, text))
    items.sort()

    # 结合固定表格行区域与网格槽位划分，彻底避免两行合并或拆分成多行
    rx, ry, rw, rh = roi
    if 250 <= rh <= 450 and rw >= 500:
        slot_h = rh / 10.0
        slots = [[] for _ in range(10)]
        for cy, cx, box, text in items:
            k = int((cy - ry) / slot_h)
            k = max(0, min(9, k))
            slots[k].append((cx, text, box))

        # 检查边界溢出：如果 slot k 包含 2 个角色名（x > 850 区域）而 slot k+1 没有，向下转移
        for k in range(9) if not preserve_raw else ():
            names_k = [c for c in slots[k] if c[0] > 850]
            if len(names_k) >= 2 and not any(c[0] > 850 for c in slots[k + 1]):
                lower = max(names_k, key=lambda c: c[2][1])
                slots[k].remove(lower)
                slots[k + 1].append(lower)

        repaired_rows = []
        for k in range(10):
            if slots[k]:
                slots[k].sort(key=lambda c: c[0])
                repaired_rows.append((ry + (k + 0.5) * slot_h, slots[k]))
    else:
        # 回退模式（用于非标准测试桩）
        rows = []
        for cy, cx, box, text in items:
            if rows and abs(cy - rows[-1][0]) <= line_tol:
                rows[-1][1].append((cx, text, box))
            else:
                rows.append([cy, [(cx, text, box)]])
        repaired_rows = []
        i = 0
        while i < len(rows):
            cy, cells = rows[i]
            cells.sort(key=lambda c: c[0])
            if len(cells) == 2 and i + 1 < len(rows):
                next_cy, next_cells = rows[i + 1]
                if len(next_cells) == 1 and abs(next_cy - cy) <= line_tol * 2.0 and next_cells[0][0] > cells[1][0]:
                    repaired_rows.append([cy, cells + next_cells])
                    i += 2
                    continue
            if len(cells) == 1 and repaired_rows and len(repaired_rows[-1][1]) == 2:
                prev_cy, prev_cells = repaired_rows[-1]
                if abs(cy - prev_cy) <= line_tol * 2.0 and cells[0][0] > prev_cells[1][0]:
                    repaired_rows[-1][1] = prev_cells + cells
                    i += 1
                    continue
            repaired_rows.append([cy, cells])
            i += 1

    cells_list = []
    box_list = []
    for _, cells in repaired_rows:
        cells.sort(key=lambda c: c[0])
        row_texts = [c[1] for c in cells]
        if preserve_raw:
            # Preserve the complete observation; the badge separates the role
            # column from timestamp/pool on the supported 1280x720 layout.
            left, right = [], []
            for x, text, box in cells:
                (right if x + box[2] / 2 >= role_x else left).append(text)
            prefix = " ".join(left)
            m = re.fullmatch(
                r"(\d{4}-\d{2}-\d{2})[.\s_T]*(\d{2}:\d{2}:\d{2})\s*(.+)",
                prefix,
            )
            if m:
                name = " ".join(right)
                # Multiple independently valid names are not a single role.
                if sum(_normalize_name(t) in KNOWN_SINNERS for t in right) > 1:
                    name = " / ".join(right)
                row_texts = [f"{m[1]} {m[2]}", _normalize_pool(m[3]), name]
            else:
                # Keep the occupied slot visible but fail timestamp validation.
                row_texts = [prefix, "", " ".join(right)]
        elif row_texts:
            # 处理 OCR 偶发将时间戳与卡池名粘连在同一个文本框的情况（如 2024-02-08 22:19:29光影留痕）
            m = re.match(r"^(\d{4}-\d{2}-\d{2}[.\s_T]*\d{2}:\d{2}:\d{2})\s*(.+)$", row_texts[0])
            if m:
                ts = re.sub(r"^(\d{4}-\d{2}-\d{2})[.\s_T]*(\d{2}:\d{2}:\d{2})$", r"\1 \2", m.group(1))
                remainder = m.group(2).strip()
                row_texts = [ts, remainder] + row_texts[1:]
            elif re.match(r"^\d{4}-\d{2}-\d{2}[.\s_T]*\d{2}:\d{2}:\d{2}$", row_texts[0]):
                row_texts[0] = re.sub(r"^(\d{4}-\d{2}-\d{2})[.\s_T]*(\d{2}:\d{2}:\d{2})$", r"\1 \2", row_texts[0])
            # 规范化卡池名与角色名写回记录本体
            if len(row_texts) >= 3:
                row_texts[1] = _normalize_pool(row_texts[1])
                if not preserve_raw:
                    row_texts[-1] = _normalize_name(row_texts[-1])
        cells_list.append(tuple(row_texts))
        if name_boxes is not None:
            role_boxes = [b for x, _, b in cells if x + b[2] / 2 >= role_x]
            if role_boxes:
                left = min(b[0] for b in role_boxes)
                right = max(b[0] + b[2] for b in role_boxes)
                name_boxes.append((left, right))
            else:
                name_boxes.append(None)
        boxes = [c[2] for c in cells]
        x0 = min(b[0] for b in boxes)
        y0 = min(b[1] for b in boxes)
        x1 = max(b[0] + b[2] for b in boxes)
        y1 = max(b[1] + b[3] for b in boxes)
        box_list.append([x0, y0, x1 - x0, y1 - y0])
    return cells_list, box_list


_VALID_TS_RE = re.compile(r"^\d{4}-\d{2}-\d{2}[.\s_T]?\d{2}:\d{2}:\d{2}$")


def _needs_rarity_repair(rarity):
    return not rarity or str(rarity).startswith("未知")


def _badge_roi(image, roi, badge_x):
    if not badge_x or image is None:
        return None
    img_h, img_w = image.shape[:2]
    bx0 = max(0, badge_x[0] - 8)
    bx1 = min(img_w, badge_x[1] + 8)
    by0 = max(0, roi[1] - 4)
    by1 = min(img_h, roi[1] + roi[3] + 4)
    return [bx0, by0, bx1 - bx0, by1 - by0]


def _patch_jsonl_rarities(updates_by_file):
    """原子回写完整补录中新识别出的稀有度，仅修改经 key 核对的命中行。"""
    repaired = 0
    with _archive_lock():
        for fp, line_updates in updates_by_file.items():
            fp = pathlib.Path(fp)
            if not fp.is_file() or not line_updates:
                continue
            raw_lines = fp.read_text(encoding="utf-8").splitlines(keepends=True)
            changed = False
            for line_no, (expected_key, new_rarity) in line_updates.items():
                if not (0 <= line_no < len(raw_lines)):
                    continue
                line = raw_lines[line_no].rstrip("\r\n")
                if not line.strip():
                    continue
                try:
                    rec = json.loads(line)
                except (json.JSONDecodeError, TypeError):
                    continue
                actual_key = rec.get("key") or _row_sig(rec.get("cells", []))
                if expected_key and actual_key != expected_key and _row_sig(rec.get("cells", [])) != expected_key:
                    continue
                if rec.get("rarity") != new_rarity:
                    rec["rarity"] = new_rarity
                    raw_lines[line_no] = json.dumps(rec, ensure_ascii=False) + "\n"
                    changed = True
                    repaired += 1
            if changed:
                temp = fp.with_suffix(".jsonl.tmp")
                temp.write_text("".join(raw_lines), encoding="utf-8")
                os.replace(temp, fp)
    return repaired


def _row_sig(cells):
    if len(cells) >= 3:
        return canonical_gacha_key(cells)
    return re.sub(r"[\s\·\.\••●·]+", "", "".join(str(c) for c in cells))


# 实测与官方卡池类型：活动/常规/限定/返场限定/定向/综合/统合/常驻/特选/新手 等
# 记录页页头对应「{类型}追踪 · 近期抽卡记录(UTC+8)」。
DEFAULT_POOL_TYPES = [
    "活动",
    "常规",
    "限定",
    "返场限定",
    "定向",
    "统合",
    "常驻",
    "特选",
    "新手",
]
_ARCHIVE_POOL_NAMES = {
    "新角色": "活动", "活动": "活动",
    "限定": "限定", "联动": "联动", "常驻": "常驻", "定向": "定向",
    # 「复刻」是已有档案分组：常规 UP 复刻与返场限定都归此，不包括常驻。
    "常规": "复刻", "复刻": "复刻", "返场": "复刻", "返场限定": "复刻",
    "限定复刻": "复刻", "复刻限定": "复刻", "限定返场": "复刻",
    "综合": "统合", "统合": "统合", "特选": "特选", "新手": "新手", "萌新": "新手",
}


def _tracking_label(label):
    return re.sub(r"[\s·・‧.．•●_-]+", "", label or "")


def _canonical_tracking_type(label):
    # File/row identity shares only genuine synonyms, never the broader
    # archive guard families (for example 常规 and 返场限定 remain distinct).
    return "统合" if label == "综合" else label


def _archive_pool_family(label):
    label = _tracking_label(label)
    return _ARCHIVE_POOL_NAMES.get(label.removesuffix("追踪"))


_PRESET_ARCHIVE_NAMES = {
    "default-0": "新角色", "default-1": "限定", "default-2": "联动",
    "default-3": "常驻", "default-4": "复刻",
}


def _named_archive(archive):
    parts = pathlib.PurePosixPath(str(archive)).parts
    if len(parts) != 3 or parts[:2] != ("record", "gacha"):
        return None
    category_id = parts[2]
    try:
        catalog = json.loads((_data_root() / "gacha-categories.json").read_text(encoding="utf-8"))
        if isinstance(catalog, list):
            for category in catalog:
                if isinstance(category, dict) and category.get("id") == category_id:
                    name = category.get("name")
                    if isinstance(name, str):
                        return name.strip()
    except (OSError, ValueError):
        pass
    return _PRESET_ARCHIVE_NAMES.get(category_id)


_TRACKING_HEADING = re.compile(
    r"^(?P<label>[\u4e00-\u9fffA-Za-z0-9·・‧.．•●_-]{2,12})追踪"
    r"(?:[·・‧.．•●:：|_-]*(?:近期)?抽卡记录(?:[（(]UTC[+＋]8[）)])?)?$",
    re.IGNORECASE,
)


def _match_type(text, types):
    """Match a complete tracking heading (or its line when OCR splits the header)."""
    heading = _TRACKING_HEADING.fullmatch(re.sub(r"\s+", "", text))
    if not heading:
        return None
    label = _tracking_label(heading.group("label"))
    if "追踪" in label:
        return None
    # A complete but new heading is kept for the archive guard to adjudicate.
    # Canonicalize here as well as file selection, before confidence comparisons.
    return _canonical_tracking_type(label) or None


@AgentServer.custom_recognition("GachaRecordPoolType")
class GachaRecordPoolType(CustomRecognition):
    """识别记录页页头的追踪类型，写进会话，随每条记录存档、导出时作「类型」列。

    页头为「{类型}追踪 · 近期抽卡记录(UTC+8)」或 OCR 拆出的单独追踪标题。
    不以其他文字包含某个类型词作为证据。
    开跑时跑一次：翻页不换池，类型整轮不变，本次采到的记录都归这个类型。
    未命中返回 None（不在记录页 / 文案变了）。此时也要把会话里的旧类型清掉，
    否则同一进程内第二次跑会把上一次的类型错挂到这次的记录上。
    类型识别不出来时交给档案检查；自由命名和旧档案可继续，已知类型档案不猜。
    """

    def analyze(self, context, argv):
        param = _parse_param(argv)
        archive = param.get("archive") or DEFAULT_ARCHIVE
        session = _get_session(archive)
        session.confirmed_pool_heading = None

        roi = [argv.roi.x, argv.roi.y, argv.roi.w, argv.roi.h]
        if tuple(roi) == (0, 0, 0, 0):
            roi = _as_rect(param.get("roi"), roi)

        detail = context.run_recognition_direct(
            JRecognitionType.OCR,
            JOCR(roi=roi),
            argv.image,
        )
        results = getattr(detail, "all_results", None) or getattr(detail, "filtered_results", None) or []
        min_score = float(param.get("min_score", 0.5))
        types = param.get("types") or DEFAULT_POOL_TYPES

        best = None
        confirmed_headings = set()
        for result in results:
            text = (getattr(result, "text", "") or "").strip()
            box = _rect_of(getattr(result, "box", None))
            score = float(getattr(result, "score", 0.0))
            if not text or box is None or score < min_score:
                continue
            matched = _match_type(text, types)
            if matched and score >= max(min_score, 0.6):
                confirmed_headings.add(_canonical_tracking_type(matched))
            if matched and (best is None or score > best[0]):
                best = (score, matched, text, box)

        if best is None:
            # 门卫检查：是否处于抽卡记录页面（含有「近期抽卡记录」、「抽卡记录」或「追踪」）
            gate_found = any(
                "近期抽卡记录" in (getattr(r, "text", "") or "")
                or "抽卡记录" in (getattr(r, "text", "") or "")
                or "追踪" in (getattr(r, "text", "") or "")
                for r in results
            )
            # Known destinations must reach the guard before any summary/export,
            # including when the OCR did not even see a record-page heading.
            if gate_found or _archive_pool_family(_named_archive(archive)):
                session.pool_type = None
                _log(f"GachaRecordPoolType 在 roi={roi} 未精确匹配追踪类型，交给档案检查")
                box = [roi[0], roi[1], roi[2], roi[3]]
                for r in results:
                    b = _rect_of(getattr(r, "box", None))
                    if b:
                        box = b
                        break
                return self.AnalyzeResult(
                    box=box,
                    detail={"type": None, "text": "未判", "score": 0.5},
                )

            session.pool_type = None
            _log(f"GachaRecordPoolType 在 roi={roi} 没认出追踪类型（{types}），且未见记录页门卫")
            return None

        # 同一页若读到不止一个完整标题，不能用较高分那条覆盖其他证据。
        if len(confirmed_headings) == 1:
            session.confirmed_pool_heading = next(iter(confirmed_headings))
        session.pool_type = session.confirmed_pool_heading
        _log(f"GachaRecordPoolType 追踪类型={session.pool_type or '未判'}（原文「{best[2]}」，置信度 {best[0]:.2f}）")
        return self.AnalyzeResult(
            box=best[3],
            detail={"type": session.pool_type, "text": best[2], "score": best[0]},
        )


@AgentServer.custom_action("GachaRecordVerifyArchive")
class GachaRecordVerifyArchive(CustomAction):
    def run(self, context, argv):
        archive = _parse_param(argv).get("archive") or DEFAULT_ARCHIVE
        if archive == DEFAULT_ARCHIVE:
            return True  # The shared legacy archive can contain several tracking types.
        session = _sessions.get(archive)
        if session is None:
            return False
        name = _named_archive(archive)
        actual = session.confirmed_pool_heading
        expected_family = _archive_pool_family(name)
        actual_family = _archive_pool_family(actual)
        if not expected_family or expected_family == actual_family:
            return True
        if actual_family:
            reason = f"选择了「{name}」档案，游戏当前是「{actual}」追踪，本次未写入记录"
        else:
            reason = f"无法确认当前追踪类型与「{name}」档案一致，本次未写入记录；请打开对应追踪的记录页再试"
        session.mark_partial(reason)
        _write_progress(session, "done")
        _log(reason)
        _sessions.pop(archive, None)
        return False


@AgentServer.custom_recognition("GachaRecordFirstPage")
class GachaRecordFirstPage(CustomRecognition):
    """判断记录列表是否已回到第 1 页：点一次 ◀ 后行内容不再变化 = 已在第 1 页（◀ 已禁用）。

    水位线按"记录内容已存在"停，前提是从第 1 页往下扫；开跑停在中间页时第一屏全是旧记录，
    会被当成到底、一条新的都采不到还不报错，所以先把列表翻回顶部。
    早期实现读底栏页码，实测页码渲染大小不一（'2' 有时只有 8x12 像素）、OCR 读成 'C' 0.41，
    靠不住；改用行内容比对，行签名与上一眼相同就未命中放行，交给采集节点。
    本节点动作是点 ◀，坐标在抽卡页上紧挨「追踪一次」按钮，所以先过记录页门卫
    （页头「近期抽卡记录」），不在记录页绝不命中、绝不点击。
    参数与 GachaRecordPage 相同（roi 取列表区域），上一眼的行签名存会话的 back_keys。
    """

    def analyze(self, context, argv):
        param = _parse_param(argv)
        archive = param.get("archive") or DEFAULT_ARCHIVE
        session = _get_session(archive)

        roi = _rect_of(argv.roi) or [0, 0, argv.image.shape[1], argv.image.shape[0]]
        if tuple(roi) == (0, 0, 0, 0):
            h, w = argv.image.shape[0], argv.image.shape[1]
            roi = _as_rect(param.get("roi"), [0, 0, w, h])

        min_score = float(param.get("min_score", 0.5))
        line_tol = int(param.get("line_tol", 14))
        badge_x = _as_x_range(param.get("badge_x"))
        gate_roi = _as_rect(param.get("gate_roi"), [411, 210, 420, 55])
        gate_text = param.get("gate_text") or "近期抽卡记录"
        page_roi = _as_rect(param.get("page_roi"), [735, 625, 65, 36])

        # 门卫：不在记录页（页头没有「近期抽卡记录」）绝不命中。本节点的动作是点 ◀，
        # 坐标在抽卡页上紧挨「追踪一次」按钮，一旦在错误页面点击可能误触抽卡。
        if not _ocr_find(context, argv.image, gate_roi, [gate_text], min_score):
            return None

        # 优先前置检查页码：若已是第 1 页，0 点击、0 等待直接放行！
        page_no = _read_page_number(context, argv.image, page_roi, min_score)
        if page_no == 1:
            session.back_keys = None
            _log("GachaRecordFirstPage 当前底栏已是第 1 页，直接跳过回首页")
            return None
        if page_no is not None and page_no > 1:
            _log(f"GachaRecordFirstPage 当前在第 {page_no} 页，点击 ◀ 翻回上一页")
            return self.AnalyzeResult(box=roi, detail={"page": page_no})

        rows, _ = _ocr_rows(context, argv.image, roi, min_score, line_tol, badge_x)
        keys = [_row_sig(cells) for cells in rows]
        if not keys:
            # 读不到行（空池）：不点 ◀，交给采集节点的门卫与路由
            return None

        if keys == session.back_keys:
            # ◀ 点击可能延迟生效，首帧往往还是旧页：重截一帧确认，变了就继续翻
            time.sleep(0.6)
            ctrl = context.tasker.controller
            ctrl.post_screencap().wait()
            rows2, _ = _ocr_rows(context, ctrl.cached_image, roi, min_score, line_tol, badge_x)
            keys2 = [_row_sig(cells) for cells in rows2]
            if not keys2 or keys2 == keys:
                session.back_keys = None
                return None  # 内容稳定 = 已在第 1 页
            keys = keys2

        session.back_keys = keys
        return self.AnalyzeResult(box=roi, detail={"rows": len(rows)})


def _log_corrupted_row(session, cells, key):
    try:
        log_file = session.path / "异常行.log"
        ts = datetime.datetime.now().strftime("%Y-%m-%d %H:%M:%S")
        with open(log_file, "a", encoding="utf-8") as f:
            f.write(f"[{ts}] 页码尝试: {session.attempts} | 键: {key} | 列数: {len(cells)} | 原文: {list(cells)}\n")
    except Exception as e:
        _log(f"写入异常行日志失败: {e}")


def _verified_name(raw, tier):
    name = _normalize_name(raw)
    return name if tier in TIERS and KNOWN_SINNERS.get(name) == tier else None


def _valid_row_fields(cells):
    return len(cells) >= 2 and bool(str(cells[1]).strip()) and second(cells) is not None


def _slot_evidence(rows, boxes, roi):
    """Snapshot identity by slot, normalized second and pool; never by name."""
    if len(rows) != len(boxes):
        return None
    evidence = {}
    row_height = roi[3] / 10
    if row_height <= 0:
        return None
    for cells, box in zip(rows, boxes):
        if not _valid_row_fields(cells):
            return None
        cy = box[1] + box[3] / 2
        slot = int((cy - roi[1]) // row_height)
        if not 0 <= slot < 10 or slot in evidence:
            return None
        evidence[slot] = (second(cells), _normalize_pool(cells[1]), cy)
    return evidence


def _merged_row_placeholder(rows, boxes):
    # This exact shape is emitted by _ocr_rows for a merged name box only.
    return len(rows) == len(boxes) == 1 and rows[0][:2] == ("", "")


def _clears_merged_box(retry_rows, retry_boxes, roi, merged_box):
    slots = _slot_evidence(retry_rows, retry_boxes, roi)
    if not slots or len(slots) < 2 or set(slots) != set(range(len(slots))):
        return False
    # Don't replace a last-page merge with a short read that simply omits
    # the affected lines. Allow small variation in OCR box geometry.
    _, y, _, height = merged_box
    tolerance = roi[3] * .025
    return sum(y - tolerance <= cy <= y + height + tolerance
               for _, _, cy in slots.values()) >= 2


def _same_slots(rows, boxes, retry_rows, retry_boxes, roi, *, allow_more=False):
    old = _slot_evidence(rows, boxes, roi)
    new = _slot_evidence(retry_rows, retry_boxes, roi)
    if old is None or new is None or (not allow_more and old.keys() != new.keys()):
        return False
    return all(slot in new and value[:2] == new[slot][:2]
               and abs(value[2] - new[slot][2]) <= roi[3] * .025
               for slot, value in old.items())


def _repairs_incomplete_rows(rows, boxes, retry_rows, retry_boxes, roi):
    if len(rows) != len(boxes):
        return False
    new = _slot_evidence(retry_rows, retry_boxes, roi)
    if not new or set(new) != set(range(len(new))):
        return False
    # Preserve every valid observation; only malformed fragments can disappear.
    # A timestamp alone is still evidence of an occupied slot.
    anchors, anchor_boxes = [], []
    for cells, box in zip(rows, boxes):
        if _valid_row_fields(cells):
            anchors.append(cells)
            anchor_boxes.append(box)
        elif second(cells) is not None:
            center = box[1] + box[3] / 2
            slot = int((center - roi[1]) // (roi[3] / 10))
            if slot not in new or new[slot][0] != second(cells):
                return False
    return bool(anchors) and _same_slots(anchors, anchor_boxes, retry_rows, retry_boxes, roi, allow_more=True)


def _gold_crop_result(candidates, expected):
    fragments = []
    weak = 0
    for candidate in candidates:
        text = (getattr(candidate, "text", "") or "").strip()
        if not text:
            continue
        if float(getattr(candidate, "score", 0)) < .6:
            weak += 1
        else:
            fragments.append((text, _rect_of(getattr(candidate, "box", None))))
    if weak:
        # A weak fragment accompanying a strong one could be a form prefix.
        return "conflict" if fragments else "unread"
    if not fragments:
        return "unread"
    if len(fragments) > 1:
        if any(bounds is None for _, bounds in fragments):
            return "conflict"
        fragments.sort(key=lambda item: item[1][0])
        bounds = [b for _, b in fragments]
        if (max(b[1] for b in bounds) >= min(b[1] + b[3] for b in bounds)
                or any(b[0] + b[2] > c[0] + 2 for b, c in zip(bounds, bounds[1:]))
                or sum(_normalize_name(t) in KNOWN_SINNERS for t, _ in fragments) > 1):
            return "conflict"
    observed = _normalize_name(" ".join(t for t, _ in fragments))
    if observed == expected and KNOWN_SINNERS.get(observed) == "狂":
        return "match"
    return "conflict" if observed in KNOWN_SINNERS else "unread"


def _gold_name_on_crop(context, image, roi, box, badge_x, expected, *, name_box=None, retry=None):
    """Recheck gold names; try one tighter crop only when the first is unread."""
    bx = badge_x[1] if badge_x else 908
    _, y, _, h = box
    right = min(image.shape[1], roi[0] + roi[2])
    crop = image[max(0, y - 3):y + h + 3, bx:right]
    if not crop.size or not hasattr(context, "run_recognition_direct"):
        return None

    def read(frame, only_rec=False):
        result = context.run_recognition_direct(
            JRecognitionType.OCR, JOCR(roi=[0, 0, frame.shape[1], frame.shape[0]], only_rec=only_rec), frame)
        return _gold_crop_result(getattr(result, "all_results", None) or [], expected)

    first = read(np.repeat(np.repeat(crop, 2, axis=0), 2, axis=1))
    if first == "match":
        return expected
    if first != "unread" or name_box is None or retry is None:
        return None
    left = max(bx, name_box[0] - 6)
    end = min(right, name_box[1] + 6)
    if end <= left or not retry():
        return None
    # Keep the same row, but use the text bounds from the whole-page detector.
    # The short line is already located, so skip text detection on this pass.
    tight = crop[:, left - bx:end - bx]
    height, width = tight.shape[:2]
    try:
        if cv2 is not None:
            enlarged = cv2.resize(tight, (width * 3, height * 3), interpolation=cv2.INTER_CUBIC)
        else:
            from PIL import Image
            enlarged = np.array(Image.fromarray(tight).resize((width * 3, height * 3), Image.BICUBIC))
    except (ImportError, ValueError, TypeError):
        enlarged = np.repeat(np.repeat(tight, 3, axis=0), 3, axis=1)
    return expected if read(enlarged, only_rec=True) == "match" else None


def _file_stamp(path):
    if not path.exists():
        return None
    info = path.stat()
    return (info.st_size, info.st_mtime_ns)


def _reconcile_paths(target):
    paths = [target, target.with_name("导入.jsonl"), target.with_name("未判.jsonl")]
    if target.name == "统合.jsonl":
        # Read pre-canonical alias as a foreign, immutable archive.
        paths.append(target.with_name("综合.jsonl"))
    return tuple(dict.fromkeys(paths))


def _reconcile_sources(session, target):
    primary, foreign, uncertain_foreign, original_rows = [], [], [], []
    stamps = {}
    active_type = _canonical_tracking_type(session.pool_type)
    for source in _reconcile_paths(target):
        stamps[source] = _file_stamp(source)
        if stamps[source] is None:
            continue
        for line in source.read_text(encoding="utf-8-sig").splitlines():
            if not line.strip():
                continue
            row = json.loads(line)
            if (not isinstance(row, dict) or not isinstance(row.get("cells"), list)
                    or len(row["cells"]) < 3 or not all(isinstance(x, str) for x in row["cells"])
                    or not second(row["cells"]) or not row["cells"][1]
                    or not isinstance(row.get("raw_ocr_text", ""), (str, type(None)))
                    or not isinstance(row.get("rarity"), (str, type(None)))):
                raise ValueError("历史档案包含无效记录")
            kind = row.get("type")
            if not isinstance(kind, (str, type(None))):
                raise ValueError("历史档案追踪类型无效")
            kind = _canonical_tracking_type(kind)
            known_type = kind not in (None, "", "未判", "未识别", "未分类", "抽卡记录", "Sheet", "Sheet1")
            if source == target:
                original_rows.append(row)
                if known_type and active_type and kind != active_type:
                    raise ValueError("档案文件与记录追踪类型不一致")
                if known_type and not active_type:
                    uncertain_foreign.append(row)
                else:
                    primary.append(row)
            elif not known_type or kind == active_type:
                foreign.append(row)
            elif not active_type:
                uncertain_foreign.append(row)
    return Reconcile(primary, foreign, uncertain_foreign, original_rows=original_rows,
                     active_type=active_type, normalize_type=_canonical_tracking_type), stamps


def _commit_verified(session):
    scan = session.reconcile
    target = session.file_for(session.pool_type)
    pending = {"seconds": sorted(scan.ambiguous)}
    session.review_count = len(scan.ambiguous)
    with _archive_lock():
        if session.status != "completed" or scan.invalid:
            return
        if any(_file_stamp(path) != stamp for path, stamp in session.reconcile_stamp.items()):
            session.mark_partial("采集期间档案有变更，本轮未写入，请完整补录")
            session.review_count += 1
            return
        # Keep a per-file marker for intervals crossing rows that could not
        # be reconciled. An incremental run cannot clear older uncertainties.
        marker = target.with_suffix(".review.json")
        old_pending = set()
        if marker.exists():
            try:
                previous = json.loads(marker.read_text(encoding="utf-8"))
                seconds = previous["seconds"]
                if not isinstance(seconds, list) or not all(isinstance(ts, str) for ts in seconds):
                    raise ValueError("待重扫标记格式无效")
                old_pending = set(seconds)
                pending["seconds"] = sorted(set(pending["seconds"]) | (
                    old_pending - scan.resolved_seconds
                ))
            except (OSError, ValueError, TypeError, KeyError):
                session.mark_partial("待重扫记录无法读取，本轮未写入")
                session.review_count += 1
                return
        # Publish newly discovered holes before writing records, but do not
        # remove any old warning until archive writes succeed.
        conservative_pending = sorted(old_pending | set(pending["seconds"]))
        if conservative_pending != sorted(old_pending):
            _atomic_gacha_text(marker, json.dumps({"seconds": conservative_pending}, ensure_ascii=False))
        if scan.staged or scan.repairs:
            if scan.repairs:
                previous_rows = []
                for row in scan.original_rows:
                    repair = scan.repairs.get(id(row))
                    if repair is not None:
                        verified_name_change = id(row) in scan.verified_name_repairs
                        row = dict(row, rarity=repair["rarity"], visual_rarity=repair["visual_rarity"])
                        if row.get("name_unresolved") and not repair.get("name_unresolved"):
                            row["cells"] = [*row["cells"][:-1], repair["cells"][-1]]
                            row["key"] = _row_sig(row["cells"])
                            row["name_unresolved"] = False
                            row["name_needs_rescan"] = False
                            if verified_name_change:
                                row["verified_repair_name"] = repair["cells"][-1]
                    previous_rows.append(json.dumps(row, ensure_ascii=False))
                original = "\n".join(previous_rows) + "\n"
            else:
                original = target.read_text(encoding="utf-8-sig") if target.exists() else ""
            lines = []
            for row in scan.staged:
                session.last_index += 1
                lines.append(json.dumps(dict(row, index=session.last_index, key=_row_sig(row["cells"]),
                                             collection_id=session.collection_id,
                                             collection_started_at_ms=int(session.started * 1000)),
                                        ensure_ascii=False))
            _atomic_gacha_text(target, original + ("\n" if original and not original.endswith("\n") else "") +
                               ("\n".join(lines) + "\n" if lines else ""))
        if pending["seconds"] != conservative_pending:
            if pending["seconds"]:
                _atomic_gacha_text(marker, json.dumps(pending, ensure_ascii=False))
            elif marker.exists():
                marker.unlink()
        session.new_count = len(scan.staged)
        session.new_gold = sum(row["rarity"] == "狂" for row in scan.staged)
        session.review_count = len(pending["seconds"]) + sum(
            row["rarity"] not in TIERS or bool(row.get("name_needs_rescan"))
            or (row["rarity"] == "狂" and display_name(row, _normalize_name) == "名称待识别")
            for row in scan.staged
        )
        if session.review_count:
            session.mark_partial("存在需重扫的记录")
        _gacha_debug(session, "commit", status=session.status, added=session.new_count,
                     repaired=len(scan.repairs), review=session.review_count)


def _atomic_gacha_text(path, contents):
    with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", newline="\n",
                                     prefix=".gacha-", dir=path.parent, delete=False) as temp:
        temporary = pathlib.Path(temp.name)
        temp.write(contents)
        temp.flush()
        os.fsync(temp.fileno())
    try:
        os.replace(temporary, path)
    finally:
        temporary.unlink(missing_ok=True)


@AgentServer.custom_recognition("GachaRecordPage")
class GachaRecordPage(CustomRecognition):
    """读抽卡记录列表页当前可见的记录，追加进累计档案。

    两种采集方式由 stop_on_known 切换：
      完整识别（默认）：从第 1 页完整翻到最后一页，每页逐行与档案去重比对，只追加
                        没见过的记录。不会漏页，列表长时较慢。
      识别到已知停止：  从第 1 页往下扫，撞见第一条档案里已有的记录就立即停止——
                        出新卡池后跑一次只补最上面的新页，快，但中断过的采集会漏页。
    "翻到最后一页"的判定靠页码：每页读完翻页，下一眼读页码——页码前进 = 翻页成功；
    页码不变 = 点击延迟/丢失，重试翻页（最多 3 次，每次都先重截确认）；页码消失
    （游戏在末页后再翻会显示"-"）= 列表到头。页码区域裁出后放大 4 倍再 OCR，
    实测小字号也能 0.96~1.0 可靠读出。

    pipeline 参数（写在 custom_recognition_param 里）:
        archive:        str    分类型档案目录，默认 record/抽卡记录；开跑前读目录下所有
                               <类型>.jsonl 统计已有记录（去重计数），写入时按当前追踪类型
                               落 <类型>.jsonl
        roi:            [x,y,w,h] 列表区域，不写就是全屏；节点自身的 roi 优先
        gate_roi:       [x,y,w,h] 页头识别区域，默认 [414,218,425,60]，覆盖「…近期抽卡记录(UTC+8)」
        gate_text:      str    门卫关键词，默认 近期抽卡记录（只有记录页的页头有这行字）
        page_roi:       [x,y,w,h] 底栏页码区域，默认 [735,625,65,36]
        min_score:      float  OCR 置信度下限，默认 0.5
        line_tol:       int    判定"同一行"的 y 中心容差像素，默认 14
        badge_x:        [x0,x1] 徽章列的横向范围，用来剔掉该列里偶尔被 OCR 读出来的碎片，不给就不剔
        rarity_dir:     str  徽章模板根目录，相对 image/，默认 "抽卡"
        rarity_tiers:   [str] 有哪几档，对应 rarity_dir 下的同名子目录（如 抽卡/狂/*.png）；不给就不判档
        rarity_floor:   float 最高分低于它就算未匹配，落成 "未知:档:分值" 提醒补图，默认 0.5
        max_pages:      int    单次运行最多识别次数（防失控的兜底），默认 100
        stop_on_known:  bool  true = 识别到已知停止；缺省 false = 完整识别
        next_fresh:     str  每页读完（无论有无新记录）都去的节点，默认 抽卡记录翻页
        next_done:      str  判停（页码消失/同页/空页/不在记录页）时去的节点，默认 抽卡记录汇总
        next_last:      str  确认到达末页（含单页列表）时去的节点，默认 抽卡记录末页
        next_overflow:  str  达到 max_pages 时去的节点，默认 抽卡记录汇总
        back_point:     [x,y] 底栏 ◀ 的坐标，默认 [711,645]；判停时点它反证输入通道
        max_stall_retries: int 页码不动时连续重试翻页的上限，默认 2
    每条记录附带 type 字段 = GachaRecordPoolType 在本轮采集前识别出的追踪类型（未识别为 null）。
    路由是本设计的核心：识别几乎总是命中，"接下来去哪"由 override_next 按结果动态改写——
    每页读完都走 next_fresh 翻页继续，判停（页码消失/同页/空页/不在记录页）走 next_done 汇总
    导出，识别次数用尽走 next_overflow。
    绝不靠"未命中 + 超时"推进流程：那会触发框架的 error handling loop 检测（实测直接终止任务），
    还要白等 timeout。所以「翻页」节点不做识别（DirectHit + 定点 roi，roi 即点击点），
    翻页有没有生效一律交回页码仲裁，只有页码确实不再前进才收尾；收尾前再点一次 ◀
    反证输入通道（实测末页的 ▶ 与可用态像素级一致，图像上看不出"到底"，只能这样反证）。
    """

    def _route(self, context, argv, next_node, box, detail):
        """把本节点的 next 改写成 next_node 并以命中收场。

        override_next 是任务级持久的，所以每条路径都显式设置一次，保证下一轮状态确定；
        万一改写失败（节点名对不上），节点自身的静态 next 仍然兜底，流程不会断。
        """
        if not context.override_next(argv.node_name, [next_node]):
            _log(f"GachaRecordPage override_next({next_node}) 失败，沿用节点静态 next")
        return self.AnalyzeResult(box=box, detail=detail)

    def _verified_page(self, context, argv, param, session, image, page, roi, badge_x,
                       line_tol, min_score, next_page, done):
        if session.reconcile is None:
            target = session.file_for(session.pool_type)
            with _archive_lock():
                try:
                    session.reconcile, session.reconcile_stamp = _reconcile_sources(session, target)
                except (OSError, ValueError, TypeError, KeyError):
                    session.mark_partial("旧档案有无法读取的记录，未写入")
                    session.review_count = 1
                    _write_progress(session, "finishing", page)
                    return self._route(context, argv, done, roi, {"reason": "archive_unreadable"})
        scan = session.reconcile
        if page == scan.page and page:
            return self._route(context, argv, next_page, roi, {"reason": "same_page"})
        if page != scan.page + 1:
            # A changed OCR row does not establish adjacency, nor does an
            # unchanged frame prove the end of a numbered list.
            session.review_count = max(1, session.review_count)
            session.mark_partial("页码无法确认，请完整补录；本轮未写入")
            _write_progress(session, "finishing", page)
            return self._route(context, argv, done, roi, {"reason": "unverified_page"})
        name_boxes = []
        rows, boxes = _ocr_rows(context, image, roi, min_score, line_tol, badge_x, preserve_raw=True,
                                name_boxes=name_boxes)
        # A short page is only safe if the next-page check proves it was last.
        if getattr(session, "short_page", False):
            session.mark_partial("上一页行数不足但仍能翻页，请完整补录；本轮未写入")
            session.review_count = 1
            _write_progress(session, "finishing", page)
            return self._route(context, argv, done, roi, {"reason": "missing_rows"})
        invalid_rows = sum(not _valid_row_fields(cells) for cells in rows)
        if (len(rows) < 10 or invalid_rows) and hasattr(context.tasker.controller, "post_screencap"):
            ctrl = context.tasker.controller
            time.sleep(.15)
            ctrl.post_screencap().wait()
            retry_image = ctrl.cached_image
            page_roi = _as_rect(param.get("page_roi"), [735, 625, 65, 36])
            retry_page = _read_page_number(context, retry_image, page_roi, min_score)
            merged = _merged_row_placeholder(rows, boxes)
            decision = "wrong_page"
            retry_count = 0
            gate_roi = _as_rect(param.get("gate_roi"), [411, 210, 420, 55])
            gate_text = param.get("gate_text") or "近期抽卡记录"
            if retry_page == page:
                if invalid_rows and not _ocr_find(context, retry_image, gate_roi, [gate_text], min_score):
                    decision = "header_missing"
                else:
                    retry_name_boxes = []
                    retry_rows, retry_boxes = _ocr_rows(context, retry_image, roi, min_score, line_tol,
                                                       badge_x, preserve_raw=True, name_boxes=retry_name_boxes)
                    retry_count = len(retry_rows)
                    decision = "insufficient_rows"
                    if merged and retry_count > len(rows):
                        decision = ("accepted" if _clears_merged_box(retry_rows, retry_boxes, roi, boxes[0])
                                    else "slot_mismatch")
                    elif invalid_rows and not merged:
                        if _repairs_incomplete_rows(rows, boxes, retry_rows, retry_boxes, roi):
                            decision = "accepted"
                            if retry_count < len(rows):
                                # Verify the shorter result twice; a momentary miss
                                # must not silently discard a real row on the tail.
                                decision = "shorter_unconfirmed"
                                time.sleep(.15)
                                ctrl.post_screencap().wait()
                                confirm = ctrl.cached_image
                                if (_read_page_number(context, confirm, page_roi, min_score) == page
                                        and _ocr_find(context, confirm, gate_roi, [gate_text], min_score)):
                                    confirmed_rows, confirmed_boxes = _ocr_rows(
                                        context, confirm, roi, min_score, line_tol, badge_x, preserve_raw=True)
                                    if _same_slots(retry_rows, retry_boxes, confirmed_rows, confirmed_boxes, roi):
                                        decision = "accepted"
                        else:
                            decision = "slot_mismatch"
                    elif retry_count > len(rows):
                        decision = ("accepted" if _same_slots(rows, boxes, retry_rows, retry_boxes, roi, allow_more=True)
                                    else "slot_mismatch")
            _gacha_debug(session, "row_retry", page=page, merged=int(merged), original=len(rows),
                         invalid_rows=invalid_rows, retry_page=retry_page, retry_rows=retry_count, decision=decision)
            if decision == "accepted":
                image, rows, boxes, name_boxes = retry_image, retry_rows, retry_boxes, retry_name_boxes
        if not rows and page == 1:
            session.mark_partial("未读到可核实的记录，请完整补录")
            session.review_count = 1
            _write_progress(session, "finishing", page)
            return self._route(context, argv, done, roi, {"reason": "no_rows"})
        visual = _rarity_by_row(context, image, boxes, param.get("rarity_dir", "抽卡"),
                                param.get("rarity_tiers", []), float(param.get("rarity_floor", .5)),
                                badge_roi=_badge_roi(image, roi, badge_x), min_margin=.05)
        if any(tier not in TIERS for tier in visual) and session.extra_ocr_budget > 0:
            ctrl = context.tasker.controller
            if hasattr(ctrl, "post_screencap"):
                session.extra_ocr_budget -= 1
                time.sleep(.15)
                ctrl.post_screencap().wait()
                retry_image = ctrl.cached_image
                page_roi = _as_rect(param.get("page_roi"), [735, 625, 65, 36])
                if _read_page_number(context, retry_image, page_roi, min_score) == page:
                    retry_rows, retry_boxes = _ocr_rows(context, retry_image, roi, min_score, line_tol,
                                                       badge_x, preserve_raw=True)
                    if _same_slots(rows, boxes, retry_rows, retry_boxes, roi):
                        retry_tiers = _rarity_by_row(
                            context, retry_image, retry_boxes, param.get("rarity_dir", "抽卡"),
                            param.get("rarity_tiers", []), float(param.get("rarity_floor", .5)),
                            badge_roi=_badge_roi(retry_image, roi, badge_x), min_margin=.05)
                        fixed = [old if old in TIERS else new for old, new in zip(visual, retry_tiers)]
                        _gacha_debug(session, "badge_retry", page=page,
                                     recovered=sum(t in TIERS for t in fixed) - sum(t in TIERS for t in visual))
                        visual = fixed
        def take_name_retry():
            if session.gold_name_retry_budget <= 0:
                return False
            session.gold_name_retry_budget -= 1
            return True

        observed = []
        for idx, (cells, tier, box) in enumerate(zip(rows, visual, boxes)):
            if not _valid_row_fields(cells):
                observed = []
                break
            raw = cells[-1] if len(cells) >= 3 else ""
            tier = tier if tier in TIERS else None
            name = _verified_name(raw, tier)
            if name and tier == "狂":
                budget = session.gold_name_retry_budget
                name = _gold_name_on_crop(context, image, roi, box, badge_x, name,
                                          name_box=name_boxes[idx] if idx < len(name_boxes) else None,
                                          retry=take_name_retry)
                if budget != session.gold_name_retry_budget:
                    _gacha_debug(session, "gold_name_retry", page=page, row=idx+1, confirmed=int(bool(name)))
            observed.append(dict(cells=[second(cells), _normalize_pool(cells[1]), name or raw],
                                 raw_ocr_text=raw, rarity=tier, visual_rarity=tier,
                                 name_unresolved=not bool(name),
                                 name_needs_rescan=(tier == "狂" and bool(_verified_name(raw, tier)) and not name),
                                 type=session.pool_type))
        accepted = scan.append(page, observed)
        _gacha_debug(session, "page", page=page, rows=len(rows), verified_rows=len(observed),
                     unknown_tier=sum(row["rarity"] is None for row in observed),
                     unresolved_gold=sum(row["rarity"] == "狂" and row["name_unresolved"] for row in observed),
                     pending_buckets=len(scan.ambiguous), accepted=int(accepted))
        if not accepted:
            session.mark_partial("记录行不完整或顺序异常，请完整补录；本轮未写入")
            session.review_count = max(1, session.review_count)
            _write_progress(session, "finishing", page)
            return self._route(context, argv, done, roi, {"reason": "unverified_rows"})
        session.short_page = len(rows) < 10
        session.last_page = page
        session.last_keys = [_row_sig(cells) for cells in rows]
        session.stall_retries = 0
        session.pages += 1
        session.known_count = scan.known
        session.review_count = len(scan.ambiguous)
        if param.get("stop_on_known") and scan.can_stop and not session.short_page:
            session.mark_completed("已确认两组独立历史记录")
            _commit_verified(session)
            next_page = done
        _write_progress(session, "finishing" if next_page == done else "running", page)
        return self._route(context, argv, next_page, boxes[-1], {"page": page, "status": session.status})

    def _fresh_row_indices(self, session, rows, keys, return_repair=False):
        """对整页行执行合法性校验、精确匹配与跨页受约束内存模糊去重。
        返回 (fresh_indices, hit_known_count) 或附加 (repair_targets)。"""
        valid_items = []
        corrupted_count = 0
        for index, (cells, key) in enumerate(zip(rows, keys)):
            if (
                len(cells) < 3
                or not _VALID_TS_RE.match(str(cells[0]).strip())
                or not str(cells[1]).strip()
                or not _normalize_name(cells[-1])
            ):
                _log(f"GachaRecordPage ⚠️ 警告：第 {session.attempts} 页第 {index + 1} 行格式残缺或时间戳非法 (原文: {cells})，记录至异常行日志并跳过")
                _log_corrupted_row(session, cells, key)
                corrupted_count += 1
                continue
            ts_digits = "".join(re.findall(r"\d+", str(cells[0]))[:6])
            valid_items.append({
                "index": index,
                "cells": list(cells),
                "key": key,
                "ts_norm": ts_digits,
                "pool_norm": _normalize_pool(cells[1]),
                "name_norm": _normalize_name(cells[-1]),
            })

        session.last_corrupted_count = corrupted_count
        if not valid_items:
            return ([], 0, []) if return_repair else ([], 0)

        # 按连续相同 ts_norm 分组
        groups = []
        curr_group = [valid_items[0]]
        for item in valid_items[1:]:
            if item["ts_norm"] == curr_group[0]["ts_norm"]:
                curr_group.append(item)
            else:
                groups.append(curr_group)
                curr_group = [item]
        groups.append(curr_group)

        fresh_indices = []
        hit_known_count = 0
        repair_targets = []

        for grp in groups:
            ts_norm = grp[0]["ts_norm"]
            hist_list = session.by_timestamp.get(ts_norm, [])
            consumed = session.consumed_hist.setdefault(ts_norm, set())

            # 1. 精确匹配优先扣减历史配额
            unmatched = []
            for item in grp:
                key = item["key"]
                if session.run_counts.get(key, 0) < session.store_counts.get(key, 0):
                    session.run_counts[key] = session.run_counts.get(key, 0) + 1
                    hit_known_count += 1
                    for c_idx, cand in enumerate(hist_list):
                        if c_idx not in consumed and cand["key"] == key:
                            consumed.add(c_idx)
                            if _needs_rarity_repair(cand.get("rarity")) and cand.get("file") is not None:
                                repair_targets.append((item["index"], cand))
                            break
                else:
                    unmatched.append(item)

            # 2. 受约束模糊匹配（共享跨页已消耗集合与历史剩余配额）
            for item in unmatched:
                name_norm = item["name_norm"]
                pool_norm = item["pool_norm"]
                matching_cands = []
                for c_idx, cand in enumerate(hist_list):
                    if c_idx in consumed:
                        continue
                    cand_key = cand["key"]
                    if session.run_counts.get(cand_key, 0) >= session.store_counts.get(cand_key, 0):
                        continue
                    pool_dist = _levenshtein(pool_norm, cand["pool"])
                    if pool_dist > 1 and pool_norm not in cand["pool"] and cand["pool"] not in pool_norm:
                        continue
                    if _match_fuzzy_candidate(name_norm, None, cand["name"], cand.get("rarity")):
                        matching_cands.append((c_idx, cand))

                if len(matching_cands) == 1:
                    c_idx, cand = matching_cands[0]
                    consumed.add(c_idx)
                    hit_known_count += 1
                    canon_key = cand["key"]
                    session.run_counts[canon_key] = session.run_counts.get(canon_key, 0) + 1
                    keys[item["index"]] = canon_key
                    _log(f"GachaRecordPage 内存模糊去重命中：[{name_norm}] 归并至历史记录 [{cand['name']}] (key={canon_key})")
                elif len(matching_cands) > 1:
                    _log_pending_review(session, item["cells"], "多候选冲突", [c[1]["name"] for c in matching_cands])
                    fresh_indices.append(item["index"])
                else:
                    fresh_indices.append(item["index"])

        if hit_known_count > 0 and not fresh_indices:
            _log(f"GachaRecordPage 第 {session.attempts} 页：全部 {hit_known_count} 行均已在库中（去重跳过）")
        elif hit_known_count > 0:
            _log(f"GachaRecordPage 第 {session.attempts} 页：{hit_known_count} 行已在库中，新增 {len(fresh_indices)} 行")

        if return_repair:
            return fresh_indices, hit_known_count, repair_targets
        return fresh_indices, hit_known_count

    def _scan_fresh(self, session, rows, keys, rarities):
        """整页逐行与档案去重比对：出现次数超过已存次数的才算新记录
        （十连里同秒重复的同名条目靠这个计数规则保留）。"""
        fresh_indices, _ = self._fresh_row_indices(session, rows, keys)
        return [(rows[index], keys[index], rarities[index]) for index in fresh_indices]

    def analyze(self, context, argv):
        t_page_start = time.perf_counter()
        t_page_no_cost = 0.0
        t_rows_cost = 0.0
        t_dedup_cost = 0.0
        t_rarity_cost = 0.0

        param = _parse_param(argv)
        archive = param.get("archive") or DEFAULT_ARCHIVE
        session = _get_session(archive)

        next_fresh = param.get("next_fresh") or "抽卡记录翻页"
        next_done = param.get("next_done") or "抽卡记录汇总"
        next_last = param.get("next_last") or "抽卡记录末页"
        next_overflow = param.get("next_overflow") or "抽卡记录汇总"
        gate_roi = _as_rect(param.get("gate_roi"), [411, 210, 420, 55])
        gate_text = param.get("gate_text") or "近期抽卡记录"
        page_roi = _as_rect(param.get("page_roi"), [735, 625, 65, 36])
        back_point = _as_point(param.get("back_point"), [711, 645])
        max_stall = int(param.get("max_stall_retries", 2))
        stop_on_known = bool(param.get("stop_on_known"))
        session.v1_enabled = bool(param.get("reconcile_v1"))
        min_score = float(param.get("min_score", 0.5))
        line_tol = int(param.get("line_tol", 14))
        badge_x = _as_x_range(param.get("badge_x"))

        roi = _rect_of(argv.roi) or [0, 0, argv.image.shape[1], argv.image.shape[0]]
        if tuple(roi) == (0, 0, 0, 0):
            h, w = argv.image.shape[0], argv.image.shape[1]
            roi = _as_rect(param.get("roi"), [0, 0, w, h])

        if session.attempts == 0:
            load_started = time.perf_counter()
            try:
                session.store_counts, total, session.by_timestamp, session.last_index = _load_store(session.path)
            except (OSError, ValueError) as error:
                session.mark_partial(f"档案无法完整读取，本轮未写入：{error}")
                session.review_count = max(1, session.review_count)
                _write_progress(session, "finishing", session.last_page)
                _log(session.finish_reason)
                return self._route(context, argv, next_done, roi, {"reason": "archive_unreadable"})
            session.consumed_hist = {}
            _log(f"抽卡记录首轮识别刷新历史档案：{total} 条，耗时 {time.perf_counter() - load_started:.3f}s")
        session.attempts += 1
        if session.attempts > int(param.get("max_pages", 100)):
            _log(f"GachaRecordPage 达到 max_pages，转汇总导出（本次已新增 {session.new_count} 条）")
            if session.v1_enabled:
                session.mark_partial("达到采集上限，未核对完整范围，本轮未写入")
                session.review_count = max(1, session.review_count)
            else:
                session.mark_partial("达到最大采集页数")
            _write_progress(session, "finishing", session.last_page)
            return self._route(context, argv, next_overflow, roi,
                               {"reason": "max_pages", "new": session.new_count})

        ctrl = context.tasker.controller
        image = argv.image
        outcome = None
        rows = boxes = keys = rarities = None
        fresh = []
        page_no = None
        hit_known_count = 0
        for attempt in range(2):
            attempt_image = image
            if not _ocr_find(context, attempt_image, gate_roi, [gate_text], min_score):
                outcome = ("off_page", {})
                rows = boxes = keys = rarities = None
                if attempt == 0 and hasattr(ctrl, "post_screencap"):
                    time.sleep(0.5)
                    ctrl.post_screencap().wait()
                    image = ctrl.cached_image
                    continue
                break

            t0 = time.perf_counter()
            page_no = _read_page_number(context, image, page_roi, min_score)
            t_page_no_cost += time.perf_counter() - t0

            # First verified page can briefly have no page number during transition.
            # Read once more without clicking: a changed body isn't proof of page 1.
            if (session.v1_enabled and session.last_page is None and page_no is None
                    and attempt == 0 and hasattr(ctrl, "post_screencap")):
                time.sleep(0.5)
                ctrl.post_screencap().wait()
                image = ctrl.cached_image
                continue

            # 翻页页码先验：若处于多页采集阶段
            if session.last_page is not None and session.attempts > 1:
                if attempt == 0 and page_no == session.last_page and hasattr(ctrl, "post_screencap"):
                    time.sleep(0.25)
                    ctrl.post_screencap().wait()
                    image = ctrl.cached_image
                    t0 = time.perf_counter()
                    page_no = _read_page_number(context, image, page_roi, min_score)
                    t_page_no_cost += time.perf_counter() - t0
                    if page_no == session.last_page:
                        # 仍未变，进入 attempt == 1 等待 0.5s，避免直接判定 no_advance
                        continue
                elif attempt == 1 and page_no == session.last_page and hasattr(ctrl, "post_screencap"):
                    time.sleep(0.5)
                    ctrl.post_screencap().wait()
                    image = ctrl.cached_image
                    if not _ocr_find(context, image, gate_roi, [gate_text], min_score):
                        outcome = ("off_page", {})
                        rows = boxes = keys = rarities = None
                        break
                    t0 = time.perf_counter()
                    page_no = _read_page_number(context, image, page_roi, min_score)
                    t_page_no_cost += time.perf_counter() - t0
                    if page_no == session.last_page:
                        outcome = ("no_advance", {"page": page_no})
                        break
                elif attempt == 0 and (page_no is None or page_no != session.last_page + 1) and hasattr(ctrl, "post_screencap"):
                    time.sleep(0.25)
                    ctrl.post_screencap().wait()
                    image = ctrl.cached_image
                    t0 = time.perf_counter()
                    retry_page = _read_page_number(context, image, page_roi, min_score)
                    t_page_no_cost += time.perf_counter() - t0
                    if retry_page is not None:
                        page_no = retry_page
                        if page_no == session.last_page:
                            continue

            if (
                attempt == 0
                and page_no is not None
                and session.last_page is not None
                and page_no == session.last_page + 2
                and hasattr(ctrl, "post_click")
                and hasattr(ctrl, "post_screencap")
            ):
                _log(f"GachaRecordPage 检测到疑似连翻跳页（{session.last_page} -> {page_no}），尝试回退一页拉齐")
                ctrl.post_click(back_point[0], back_point[1]).wait()
                time.sleep(0.6)
                ctrl.post_screencap().wait()
                back_img = ctrl.cached_image
                back_page = _read_page_number(context, back_img, page_roi, min_score)
                if back_page == session.last_page + 1:
                    image = back_img
                    page_no = back_page
                    _log(f"GachaRecordPage 已回退拉齐至第 {page_no} 页")

            if image is not attempt_image and not _ocr_find(context, image, gate_roi, [gate_text], min_score):
                outcome = ("off_page", {})
                rows = boxes = keys = rarities = None
                if attempt == 0 and hasattr(ctrl, "post_screencap"):
                    time.sleep(0.5)
                    ctrl.post_screencap().wait()
                    image = ctrl.cached_image
                    continue
                break

            if page_no is not None and session.last_page is not None:
                if page_no > session.last_page + 1:
                    _log(f"GachaRecordPage ⚠️ 警告：检测到页码非连续跳变（从第 {session.last_page} 页直接跳至第 {page_no} 页）")
                    session.mark_partial(f"检测到页码跳变（第 {session.last_page} 页 -> 第 {page_no} 页）")
                    if not param.get("reconcile_v1") and page_no > session.last_page + 5:
                        page_no = session.last_page + 1
                elif page_no < session.last_page:
                    _log(f"GachaRecordPage ⚠️ 警告：检测到页码异常回退（从第 {session.last_page} 页退至第 {page_no} 页），跳过写入并终止")
                    outcome = ("page_regress", {"page": page_no, "last_page": session.last_page})
                    rows = boxes = keys = rarities = None
                    if attempt == 0 and hasattr(ctrl, "post_screencap"):
                        time.sleep(0.5)
                        ctrl.post_screencap().wait()
                        image = ctrl.cached_image
                        continue
                    break

            t0 = time.perf_counter()
            if param.get("reconcile_v1"):
                if page_no is not None and page_no == session.last_page:
                    outcome = ("no_advance", {"page": page_no})
                    break
                return self._verified_page(context, argv, param, session, image, page_no, roi, badge_x,
                                           line_tol, min_score, next_fresh, next_done)
            rows, boxes = _ocr_rows(context, image, roi, min_score, line_tol, badge_x)
            t_rows_cost += time.perf_counter() - t0

            # 若非末页检测到结构缺失（仅解析出 8~9 行），消耗预算尝试重截重试 1 次
            if len(rows) in (8, 9) and session.extra_ocr_budget > 0 and attempt == 0 and hasattr(ctrl, "post_screencap"):
                session.extra_ocr_budget -= 1
                _log(f"GachaRecordPage 检测到表格疑似缺失行 (仅 {len(rows)} 行)，消耗重试预算 (剩余 {session.extra_ocr_budget} 次) 重截重试")
                time.sleep(0.3)
                ctrl.post_screencap().wait()
                retry_image = ctrl.cached_image
                if not _ocr_find(context, retry_image, gate_roi, [gate_text], min_score):
                    outcome = ("off_page", {})
                    rows = boxes = keys = rarities = None
                    break
                t0 = time.perf_counter()
                retry_rows, retry_boxes = _ocr_rows(context, retry_image, roi, min_score, line_tol, badge_x)
                t_rows_cost += time.perf_counter() - t0
                if len(retry_rows) > len(rows):
                    image = retry_image
                    rows, boxes = retry_rows, retry_boxes

            keys = [_row_sig(cells) for cells in rows]

            if not rows:
                outcome = ("empty", {})
            elif page_no is not None and page_no == session.last_page:
                outcome = ("no_advance", {"page": page_no})
            elif page_no is None and session.last_keys and keys == session.last_keys:
                outcome = ("no_advance", {"page": session.last_page})
            else:
                if page_no is None:
                    page_no = (session.last_page or 0) + 1
                    _log(f"GachaRecordPage 底栏页码读数为空，根据记录行内容变化推导为第 {page_no} 页")

                # 优先跑内存受约束模糊去重与精确匹配（< 1ms）
                t0 = time.perf_counter()
                fresh_indices, hit_known_count, repair_targets = self._fresh_row_indices(
                    session, rows, keys, return_repair=True
                )
                t_dedup_cost += time.perf_counter() - t0

                if not fresh_indices and hit_known_count == 0:
                    outcome = ("corrupted_page", {"page": page_no})
                    fresh = []
                else:
                    session.last_page = page_no
                    session.last_keys = keys
                    if session.last_corrupted_count > 0:
                        session.mark_partial(f"第 {page_no} 页有 {session.last_corrupted_count} 条残缺记录已跳过")

                    if not stop_on_known and repair_targets:
                        t0 = time.perf_counter()
                        repair_names = [rows[idx][-1] if len(rows[idx]) >= 3 else "" for idx, _ in repair_targets]
                        repaired_rarities = _rarity_by_row(
                            context, image, [boxes[idx] for idx, _ in repair_targets],
                            param.get("rarity_dir", "抽卡"),
                            param.get("rarity_tiers") or [],
                            float(param.get("rarity_floor", 0.5)),
                            cell_names=repair_names,
                            badge_roi=_badge_roi(image, roi, badge_x),
                        )
                        t_rarity_cost += time.perf_counter() - t0
                        updates_by_file = {}
                        for (_, cand), new_rarity in zip(repair_targets, repaired_rarities):
                            if not _needs_rarity_repair(new_rarity):
                                updates_by_file.setdefault(cand["file"], {})[cand["line_no"]] = (cand["key"], new_rarity)
                                cand["rarity"] = new_rarity
                        if updates_by_file:
                            repaired_count = _patch_jsonl_rarities(updates_by_file)
                            if repaired_count:
                                _log(f"GachaRecordPage 完整补录已修复 {repaired_count} 条历史未知稀有度记录")

                    if stop_on_known and not fresh_indices and hit_known_count > 0:
                        outcome = ("known_stop", {})
                        session.mark_completed("命中已知历史记录（增量采集完成）")
                        fresh = []
                        break

                    if fresh_indices:
                        t0 = time.perf_counter()
                        cell_names = [rows[index][-1] if len(rows[index]) >= 3 else "" for index in fresh_indices]
                        fresh_rarities = _rarity_by_row(
                            context, image, [boxes[index] for index in fresh_indices],
                            param.get("rarity_dir", "抽卡"),
                            param.get("rarity_tiers") or [],
                            float(param.get("rarity_floor", 0.5)),
                            cell_names=cell_names,
                            badge_roi=_badge_roi(image, roi, badge_x),
                        )
                        t_rarity_cost += time.perf_counter() - t0
                        unknown = [r for r in fresh_rarities if r and r.startswith("未知")]
                        if unknown:
                            _log(f"GachaRecordPage 有徽章没匹上任何档，需要往对应目录补图: {unknown}")
                        fresh = [(rows[index], keys[index], rarity)
                                 for index, rarity in zip(fresh_indices, fresh_rarities)]
                    else:
                        _log(f"GachaRecordPage 第 {page_no} 页均为已知记录，跳过稀有度识别")
                        fresh = []

                    outcome = None
            if outcome is None:
                break
            if attempt == 0 and hasattr(ctrl, "post_screencap"):
                time.sleep(0.5)
                ctrl.post_screencap().wait()
                image = ctrl.cached_image
            else:
                break

        t_page_total = time.perf_counter() - t_page_start
        if page_no is not None:
            _log(f"⏱️ GachaRecordPage 第 {page_no} 页耗时统计: 总计 {t_page_total:.2f}s "
                 f"(页码OCR: {t_page_no_cost:.2f}s | 表格OCR: {t_rows_cost:.2f}s | "
                 f"模糊去重: {t_dedup_cost * 1000:.1f}ms | 稀有度: {t_rarity_cost:.2f}s)")

        if outcome is not None:
            reason, detail = outcome
            if reason == "no_advance" and session.stall_retries < max_stall:
                session.stall_retries += 1
                _log(f"GachaRecordPage 页码停在第 {detail.get('page')} 页，"
                     f"重试翻页（第 {session.stall_retries}/{max_stall} 次）")
                return self._route(context, argv, next_fresh,
                                   boxes[0] if boxes else roi, {"reason": reason, **detail})
            session.stall_retries = 0

            done_target = next_done
            if reason == "empty":
                if session.pages == 0:
                    session.mark_completed("空记录页采集完成")
                else:
                    session.mark_partial("翻页后未识别到记录行（疑似 OCR 异常）")
            elif reason == "off_page":
                session.mark_partial("脱离抽卡记录页")
            elif reason == "corrupted_page":
                session.mark_partial("当前页记录识别不完整（OCR 异常）")
            elif reason == "page_regress":
                session.mark_partial(
                    f"检测到页码异常回退（第 {detail.get('last_page')} 页 -> 第 {detail.get('page')} 页）"
                )
            elif reason == "no_advance":
                page_now = detail.get("page")
                if page_now is not None and page_now <= 1:
                    detail["probe"] = "single_page"
                    done_target = next_last
                    session.mark_completed("单页列表采集完成")
                    _log("GachaRecordPage 判停：停在第 1 页，▶ 无响应即列表只有一页")
                else:
                    verdict, after = _probe_back(
                        context, page_roi, min_score, back_point, page_now)
                    detail["probe"] = verdict
                    detail["probe_page"] = after
                    if verdict == "ok" and (not param.get("reconcile_v1") or after == page_now - 1):
                        done_target = next_last
                        session.mark_completed("确认到达末页")
                        _log(f"GachaRecordPage 判停：点 ◀ 页码回到 {after}，输入通道正常，判定为最后一页")
                    elif verdict == "stall":
                        session.mark_partial("翻页无响应且反证失败（疑似输入失灵）")
                        _log(f"GachaRecordPage ⚠ 判停：点 ◀ 后页码仍是 {after}，疑似输入通道失灵")
                    else:
                        session.mark_partial("状态不明（脱离记录页）")
                        _log("GachaRecordPage ⚠ 判停：点 ◀ 后读不到页码，状态不明")
            if session.reconcile is not None:
                if done_target == next_last and session.status == "completed":
                    session.reconcile.finish()
                    _commit_verified(session)
                else:
                    session.review_count = max(1, session.review_count)
            if session.v1_enabled:
                _gacha_debug(session, "finish", page=detail.get("page"), reason=reason,
                             probe=detail.get("probe"), status=session.status, added=session.new_count)
            _write_progress(session, "finishing", detail.get("page"))
            _log(f"GachaRecordPage 判停（{reason}），转 {done_target} 导出")
            return self._route(context, argv, done_target,
                               boxes[0] if boxes else roi, {"reason": reason, **detail})

        # 本页正常读完
        session.stall_retries = 0
        total = sum(session.store_counts.values())
        if fresh:
            target = session.file_for(session.pool_type)
            with _archive_lock():
                with open(target, "a", encoding="utf-8") as f:
                    for cells, key, rarity in fresh:
                        session.new_count += 1
                        total += 1
                        session.last_index += 1
                        session.store_counts[key] = session.store_counts.get(key, 0) + 1
                        f.write(json.dumps(
                            {"index": session.last_index, "key": key, "rarity": rarity,
                             "type": session.pool_type, "cells": list(cells),
                             "collection_id": session.collection_id,
                             "collection_started_at_ms": int(session.started * 1000)},
                            ensure_ascii=False,
                        ) + "\n")
                        _log(f"GachaRecordPage 写入新增记录: {cells} (key={key}, rarity={rarity})")
            _log(f"GachaRecordPage 第 {page_no} 页：采到 {len(rows)} 行，新增 {len(fresh)} 条 -> {target.name}，累计 {total} 条")
        else:
            _log(f"GachaRecordPage 第 {page_no} 页：{len(rows)} 行均在库中（或已归并），无新增，继续翻页")

        session.pages += 1
        session.known_count += hit_known_count
        _write_progress(session, "running", page_no)

        if stop_on_known and (hit_known_count >= 2 or (len(fresh) == 0 and hit_known_count >= 1)):
            session.mark_completed("命中已知历史记录（增量采集完成）")
            _write_progress(session, "finishing", page_no)
            _log(f"GachaRecordPage 第 {page_no} 页在增量模式下命中已知历史记录 (已知 {hit_known_count} 条，新增 {len(fresh)} 条)，保存新增后收尾")
            return self._route(context, argv, next_done, boxes[-1],
                               {"page": page_no, "rows": len(rows), "new_rows": len(fresh),
                                "total": total, "archive": str(session.path), "status": session.status})

        return self._route(context, argv, next_fresh, boxes[-1],
                           {"page": page_no, "rows": len(rows), "new_rows": len(fresh),
                            "total": total, "archive": str(session.path)})


def _ocr_find(context, image, roi, targets, min_score, aliases=None):
    """在 roi 里找包含任一 target 的文字（去掉全部空白后按包含匹配，aliases 为每个
    target 的 OCR 误读别名），取置信度最高的一条。

    返回 (score, target, 原文, box)，找不到返回 None 并把 OCR 候选写进日志便于排查。"""
    aliases = aliases or {}
    detail = context.run_recognition_direct(JRecognitionType.OCR, JOCR(roi=roi), image)
    results = getattr(detail, "all_results", None) or getattr(detail, "filtered_results", None) or []
    best = None
    seen = []
    for result in results:
        text = re.sub(r"\s+", "", (getattr(result, "text", "") or ""))
        box = _rect_of(getattr(result, "box", None))
        score = float(getattr(result, "score", 0.0))
        if not text or box is None:
            continue
        seen.append((text, round(score, 2)))
        if score < min_score:
            continue
        for t in targets:
            names = [t] + list(aliases.get(t, []))
            if any(n in text for n in names) and (best is None or score > best[0]):
                best = (score, t, text, box)
                break
    if best is None and seen:
        _log(f"_ocr_find 在 roi={roi} 没匹配到 {targets}，OCR 候选: {seen}")
    return best


@AgentServer.custom_action("GachaRecordBeginRun")
class GachaRecordBeginRun(CustomAction):
    """一次任务运行的起点：丢弃同进程内可能残留的上一轮会话。

    AgentServer 进程常驻，上一轮若没走到汇总导出（用户手动停止、流程中断），
    _sessions 里会留下带旧去重计数 / 翻页状态的会话——下一轮判断会出错。
    入口节点先跑本动作，保证每轮都从全新会话开始（档案不动，
    去重计数由 _get_session 重新从档案统计）。
    """

    @_locked
    def run(self, context, argv):
        param = _parse_param(argv)
        archive = param.get("archive") or DEFAULT_ARCHIVE
        old = _sessions.pop(archive, None)
        _clear_progress(archive)
        if old is not None:
            _log(f"GachaRecordBeginRun 丢弃残留会话（上轮新增 {old.new_count} 条）")
        return True


_SHEET_BAD_CHARS = re.compile(r"[\\/*?:\[\]]")
# OCR 常把日期与时间之间那个空格吃掉（实测 10 行里 3 行），明细保留原样，导出层补回来
_TIME_FIX = re.compile(r"^(\d{4}-\d{2}-\d{2})[.\s_T]?(\d{2}:)")


def _record_time(rec):
    """导出层排序用；不补回那个空格，字符串排序就会把同一条记录排到错的位置"""
    cells = rec["cells"]
    return _TIME_FIX.sub(r"\1 \2", cells[0]) if len(cells) >= 3 else ""


def _sheet_name(pool, used):
    """Excel 工作表名不许带 \\ / * ? : [ ] 且最长 31 字符，卡池名要清洗并去重"""
    cleaned = _SHEET_BAD_CHARS.sub("_", pool)[:31] or "未命名"
    if cleaned in used:
        n = 2
        while f"{cleaned[:28]}_{n}" in used:
            n += 1
        cleaned = f"{cleaned[:28]}_{n}"
    used.add(cleaned)
    return cleaned


def _type_order(groups):
    """xlsx 分表与摘要分组的展示顺序：四个追踪类型按固定序，其余（含「未判」）排后面。"""
    return (
        [t for t in DEFAULT_POOL_TYPES if t in groups]
        + sorted(t for t in groups if t not in DEFAULT_POOL_TYPES and t != "未判")
        + (["未判"] if "未判" in groups else [])
    )


def _write_report(path, groups, session, total):
    """给 UI 弹窗看的 Markdown 摘要。只放分档计数和出货清单——几百行表格塞进弹窗没人看。"""
    counts = {}
    for recs in groups.values():
        for rec in recs:
            key = rec["rarity"] or "未判"
            counts[key] = counts.get(key, 0) + 1
    tiers = ("狂", "危", "普")
    order = [t for t in tiers if t in counts] + sorted(set(counts) - set(tiers))
    rare = [t for t in ("狂", "危") if t in counts]

    status_tag = ""
    if session.status != "completed":
        status_tag = f" ⚠️【采集状态：部分完成 ({session.finish_reason or '未确认到达末页'})】"

    lines = [
        f"# 抽卡记录{status_tag}",
        "",
        f"本次新增 {session.new_count} 条，累计 {total} 条 · 完整明细见 `{path.with_suffix('.xlsx').name}`",
        "",
        "## 各类型",
        "",
        "| 类型 | 抽数 | " + " | ".join(order) + " |",
        "| --- | --- | " + " | ".join(["---"] * len(order)) + " |",
    ]
    for type_name in _type_order(groups):
        recs = groups[type_name]
        row = [str(sum(1 for r in recs if (r["rarity"] or "未判") == t)) for t in order]
        lines.append(f"| {type_name} | {len(recs)} | " + " | ".join(row))

    hits = [(rec, type_name) for type_name, recs in groups.items() for rec in recs
            if (rec["rarity"] or "未判") in rare]
    hits.sort(key=lambda x: (_record_time(x[0]), -(x[0].get("index") or 0)), reverse=True)
    lines += ["", f"## 出货（{'、'.join(rare)}，最近 {min(len(hits), 60)} 条）", ""]
    if hits:
        lines += ["| 时间 | 类型 | 卡池 | 稀有度 | 名称 | 档案序号 |",
                  "| --- | --- | --- | --- | --- | --- |"]
        for rec, type_name in hits[:60]:
            cells = rec["cells"]
            name_ = display_name(rec, _normalize_name) if len(cells) >= 3 else " ".join(cells)
            pool_ = cells[1] if len(cells) >= 3 else ""
            lines.append(f"| {_record_time(rec)} | {type_name} | {pool_} "
                         f"| {rec['rarity']} | {name_} | {rec.get('index') or ''} |")
        if len(hits) > 60:
            lines.append(f"\n更早的 {len(hits) - 60} 条见 xlsx。")
    else:
        lines.append("没有出货。")

    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")


@AgentServer.custom_action("GachaRecordExport")
class GachaRecordExport(CustomAction):
    """收尾：把分类型档案目录转成 Excel（一个追踪类型一张表）+ Markdown 摘要，并结束会话。

    pipeline 参数（写在 custom_action_param 里）:
        archive:  str  与识别器同一个值，指向分类型档案目录（<类型>.jsonl 所在处）
        excel:    str  导出路径，默认 archive 加 .xlsx 后缀（固定名字，每次覆盖）
        report:   str  Markdown 摘要的固定路径，默认 record/抽卡记录.md；界面侧直接读这个文件，
                       不走 focus 弹窗（2026-10-10 起 pipeline 里不再有引用它的 focus）
    JSONL 是累计档案本体，Excel 与摘要都只是它的一个视图，随时可重建。
    """

    @_locked
    def run(self, context, argv):
        try:
            from openpyxl import Workbook
        except ImportError:
            # interface.json 的 child_exec 写的是裸 "python"，而 PATH 里还有第二个解释器
            # （F:\Python 装的是 MaaFw 5.10.4、没有 openpyxl）。解析到它时不能让节点抛异常
            # 打断流程，只跳过 xlsx，摘要与 JSONL 档案照常。
            Workbook = None
            _log(f"缺 openpyxl，跳过 xlsx。当前解释器 {sys.executable}；"
                 f"补依赖：\"{sys.executable}\" -m pip install openpyxl")

        param = _parse_param(argv)
        archive = param.get("archive") or DEFAULT_ARCHIVE
        session = _sessions.pop(archive, None)
        if session is None:
            _log("GachaRecordExport 没有进行中的会话（识别节点没跑过或已收尾）")
            return True
        if session.v1_enabled and session.status == "running":
            session.mark_partial("尚未确认记录范围，未写入，请完整补录")
            session.review_count = max(1, session.review_count)
        if not any(session.path.glob("*.jsonl")):
            _write_progress(session, "done")
            _log(f"GachaRecordExport 档案目录为空: {session.path}")
            return True

        staged = []
        try:
            groups = {}
            total = 0
            for fp in sorted(session.path.glob("*.jsonl")):
                for _, rec in _iter_archive_rows(fp):
                    total += 1
                    groups.setdefault(rec.get("type") or "未判", []).append(rec)

            pattern = param.get("excel") or f"{archive}.xlsx"
            out = _data_root() / pattern.format(ts=session.ts)
            report_path = _data_root() / (param.get("report") or DEFAULT_REPORT)

            def stage(path):
                path.parent.mkdir(parents=True, exist_ok=True)
                with tempfile.NamedTemporaryFile(prefix=".gacha-export-", dir=path.parent, delete=False) as f:
                    temporary = pathlib.Path(f.name)
                staged.append((temporary, path))
                return temporary

            if Workbook is not None and groups:
                wb = Workbook()
                try:
                    wb.remove(wb.active)
                    used = set()
                    for type_name in _type_order(groups):
                        ws = wb.create_sheet(_sheet_name(type_name, used))
                        ws.append(["时间", "卡池", "稀有度", "名称", "档案序号"])
                        for rec in sorted(groups[type_name],
                                          key=lambda r: (_record_time(r), -(r.get("index") or 0)), reverse=True):
                            ws.append([_record_time(rec), rec["cells"][1], rec["rarity"],
                                       display_name(rec, _normalize_name), rec.get("index")])
                            # OCR text is data, never an Excel formula.
                            for cell in ws[ws.max_row]:
                                if isinstance(cell.value, str):
                                    cell.data_type = "s"
                    wb.save(stage(out))
                finally:
                    wb.close()

            # The contents should reference the real Excel filename, not the
            # temporary report filename. Stage the report in a sibling folder
            # so its basename (including any customized name) stays intact.
            report_path.parent.mkdir(parents=True, exist_ok=True)
            with tempfile.TemporaryDirectory(prefix=".gacha-report-", dir=report_path.parent) as tmp:
                report_stage = pathlib.Path(tmp) / report_path.name
                _write_report(report_stage, groups, session, total)
                for temporary, destination in staged:
                    os.replace(temporary, destination)
                os.replace(report_stage, report_path)
        except (OSError, ValueError, TypeError, KeyError) as error:
            session.mark_partial(f"未能完整导出抽卡记录：{error}")
            session.review_count = max(1, session.review_count)
            _write_progress(session, "done")
            _log(session.finish_reason)
            return True
        finally:
            for temporary, _ in staged:
                try:
                    temporary.unlink(missing_ok=True)
                except OSError as error:
                    _log(f"无法清理导出临时文件：{error}")
        _write_progress(session, "done")
        _log(
            f"抽卡记录导出：本次新增 {session.new_count} 条 / 累计 {total} 条 / {len(groups)} 个追踪类型 "
            f"-> {out.name} + {report_path.name}"
        )
        return True
