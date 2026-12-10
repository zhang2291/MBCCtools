"""Custom action for clicking dynamic row action buttons in Nightingale Assistant."""
import json

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction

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
