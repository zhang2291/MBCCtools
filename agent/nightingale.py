"""Custom action for clicking dynamic row action buttons in Nightingale Assistant."""
import json

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition

DEFAULT_TARGET_X = 1196
DEFAULT_MIN_Y = 240
DEFAULT_MAX_Y = 535

# Calibrated from 1280x720 Nightingale Assistant layout:
# Row 1 text center y=267.0 -> arrow center y=257.5
# Row 4 text center y=502.5 -> arrow center y=512.5
_REF_TEXT_Y1 = 267.0
_REF_BTN_Y1 = 257.5
_REF_TEXT_Y4 = 502.5
_REF_BTN_Y4 = 512.5


def extract_box(box):
    """Extract (x, y, w, h) integers from a MaaFramework Rect or 4-item sequence."""
    if box is None:
        raise ValueError("Recognition box is None")
    if hasattr(box, "x") and hasattr(box, "y") and hasattr(box, "w") and hasattr(box, "h"):
        return int(box.x), int(box.y), int(box.w), int(box.h)
    if isinstance(box, (tuple, list)) and len(box) == 4:
        return int(box[0]), int(box[1]), int(box[2]), int(box[3])
    raise TypeError(f"Unsupported box type: {type(box)!r}")


def compute_row_button_point(
    box,
    target_x=DEFAULT_TARGET_X,
    min_y=DEFAULT_MIN_Y,
    max_y=DEFAULT_MAX_Y,
):
    """Compute the right-hand button click point corresponding to a recognized row box."""
    _, y, _, h = extract_box(box)
    text_cy = y + h / 2.0
    slope = (_REF_BTN_Y4 - _REF_BTN_Y1) / (_REF_TEXT_Y4 - _REF_TEXT_Y1)
    mapped_y = _REF_BTN_Y1 + (text_cy - _REF_TEXT_Y1) * slope
    click_y = int(round(mapped_y))
    click_y = max(int(min_y), min(int(max_y), click_y))
    return int(target_x), click_y


def _parse_param(raw):
    if not raw:
        return {}
    if isinstance(raw, dict):
        return raw
    try:
        parsed = json.loads(raw)
        return parsed if isinstance(parsed, dict) else {}
    except Exception:
        return {}


@AgentServer.custom_action("NightingaleClickRow")
class NightingaleClickRow(CustomAction):
    """Click the right-side action button aligned with the recognized Nightingale task row."""

    def run(self, context, argv):
        param = _parse_param(getattr(argv, "custom_action_param", None))
        target_x = int(param.get("target_x", DEFAULT_TARGET_X))
        min_y = int(param.get("min_y", DEFAULT_MIN_Y))
        max_y = int(param.get("max_y", DEFAULT_MAX_Y))
        click_x, click_y = compute_row_button_point(
            argv.box,
            target_x=target_x,
            min_y=min_y,
            max_y=max_y,
        )
        ctrl = context.tasker.controller
        ctrl.post_click(click_x, click_y).wait()
        return True


ROW_ATTEMPT_LIMIT = 3
CHILD_ENTRY = "夜莺助手_子任务入口"
RECOVER_HOME = "夜莺助手_恢复首页"
FULL_INVENTORY = "夜莺助手_烙印背包满"


def _task_succeeded(result):
    return result is not None and bool(getattr(result.status, "succeeded", False))


def _completed_node(result, name):
    if result is None:
        return False
    try:
        return any(node.name == name and node.completed for node in result.nodes)
    except (AttributeError, RuntimeError, ValueError):
        return False


def _child_override(entry):
    override = {CHILD_ENTRY: {"next": [entry]}}
    if entry == "记忆风暴优先选择":
        # A full imprint backpack cannot be fixed by another sweep click.
        override["记忆风暴扫荡"] = {
            "next": [FULL_INVENTORY, "扫荡完成", "扫荡失败",
                     "[JumpBack]连续扫荡", "[JumpBack]扫荡最大次数"]
        }
        override["连续扫荡"] = {"max_hit": ROW_ATTEMPT_LIMIT}
    return override


@AgentServer.custom_action("NightingaleRunRow")
class NightingaleRunRow(CustomAction):
    """Run one row's flow separately so a failed child cannot abort the whole assistant."""

    def run(self, context, argv):
        param = _parse_param(getattr(argv, "custom_action_param", None))
        row, entry = param.get("row"), param.get("entry")
        if not isinstance(row, str) or not isinstance(entry, str) or not row or not entry:
            return False
        tasker = context.tasker
        if tasker.stopping:
            return False
        attempt = max(1, context.get_hit_count(row))
        try:
            # Child task has its own status and cannot propagate a recognition timeout
            # directly into the outer JumpBack scanner.
            result = context.clone().run_task(CHILD_ENTRY, _child_override(entry))
        except Exception as exc:
            print(f"[夜莺] {row} 第{attempt}次子任务异常: {exc}", flush=True)
            result = None

        if tasker.stopping:
            return False

        full = entry == "记忆风暴优先选择" and _completed_node(result, FULL_INVENTORY)
        # Only return to the outer scanner after a positive home-screen recognition.
        # Recovery uses the recognized menu, back and reward-close controls, not blind taps.
        try:
            recovered = context.clone().run_task(RECOVER_HOME)
        except Exception as exc:
            print(f"[夜莺] {row} 返回首页异常: {exc}", flush=True)
            recovered = None
        if tasker.stopping or not _task_succeeded(recovered):
            print(f"[夜莺] {row} 无法安全确认首页，停止助手，避免误操作", flush=True)
            return False

        if full:
            # Scope the disable to the current pipeline context. If override is
            # unavailable, the outer max_hit still caps attempts at three.
            if context.override_pipeline({row: {"enabled": False}}):
                print(f"[夜莺] {row} 烙印背包已满，本轮跳过", flush=True)
            else:
                print(f"[夜莺] {row} 烙印背包已满，本轮最多尝试三次", flush=True)
        elif not _task_succeeded(result):
            if attempt >= ROW_ATTEMPT_LIMIT:
                print(f"[夜莺] {row} 连续失败三次，本轮跳过", flush=True)
            else:
                print(f"[夜莺] {row} 第{attempt}次未完成，返回助手重试", flush=True)
        # Returning true here denotes successful recovery, not completion
        # of the underlying row. Outer max_hit and OCR choose the next row.
        return True


@AgentServer.custom_recognition("NightingaleClosedPanel")
class NightingaleClosedPanel(CustomRecognition):
    """Open the assistant only when its panel is not already visible."""

    def analyze(self, context, argv):
        if context.tasker.stopping:
            return None
        try:
            panel = context.run_recognition("夜莺助手_面板打开", argv.image)
            if panel is not None and panel.hit:
                return None
            button = context.run_recognition("夜莺助手_入口按钮", argv.image)
            return button.box if button is not None and button.hit else None
        except Exception as exc:
            print(f"[夜莺] 无法确认助手面板状态: {exc}", flush=True)
            return None
