"""Optional official-server Dark Realm schedule; only verified runs consume the weekly slot.

The three action names are compatible with the nodes ported from quietlysnow/MBCCtools
at 05aad8a (MIT). No game input is performed by this module.
"""
from datetime import datetime, timedelta, timezone
import hashlib
import json
import os
from pathlib import Path
import tempfile

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction

SERVER_ZONE = timezone(timedelta(hours=8))
ROOT = Path(__file__).resolve().parent.parent
PREFIXES = tuple(f"暗域_情报{index}_" for index in range(1, 4))


def _now():
    return datetime.now(SERVER_ZONE)


def week_key(when):
    week = when.astimezone(SERVER_ZONE).isocalendar()
    return f"{week.year}-W{week.week:02}"


def state_path(namespace="anyu"):
    root = Path(os.environ.get("MBCC_DATA_DIR") or (ROOT / "data"))
    # The desktop supplies an instance ID. Android has one project data root per installation.
    identity = os.environ.get("MFA_INSTANCE_ID") or "default"
    key = hashlib.sha256(identity.encode("utf-8")).hexdigest()[:24]
    return root / namespace / f"{key}.json"


def read_week(path):
    try:
        state = json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        return None
    if not isinstance(state, dict) or not isinstance(state.get("week"), str):
        raise ValueError("无效的暗域周记录")
    return state["week"]


def write_week(path, now):
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, temp = tempfile.mkstemp(prefix=".anyu-", suffix=".tmp", dir=path.parent)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as item:
            json.dump({"week": week_key(now), "completed_at": now.isoformat()}, item)
            item.flush()
        os.replace(temp, path)
    finally:
        Path(temp).unlink(missing_ok=True)


def confirmed_full_run(nodes):
    expected = [prefix + step for prefix in PREFIXES for step in (
        "菜单重开", "菜单重开_2", "菜单重开_3", "确认放弃", "已回详情", "已返回主界面"
    )]
    required = set(expected)
    observed = []
    seen = set()
    for node in nodes:
        nid = getattr(node, "node_id", None)
        action = getattr(node, "action", None)
        name = getattr(node, "name", "")
        if (nid is None or nid in seen or not getattr(node, "completed", False)
                or not getattr(action, "success", False) or name not in required):
            continue
        seen.add(nid)
        observed.append(name)
    return observed == expected


def log(message):
    print(f"[暗域] {message}", flush=True)


@AgentServer.custom_action("AnyuMondayGate")
class MondayGate(CustomAction):
    def run(self, context, argv):
        if _now().weekday() == 0:
            return True
        log("今天不是北京时间周一，默认模式跳过")
        return False


@AgentServer.custom_action("AnyuWeeklyGate")
class WeeklyGate(CustomAction):
    def run(self, context, argv):
        try:
            raw = argv.custom_action_param
            params = json.loads(raw) if isinstance(raw, str) and raw else raw
            if isinstance(params, dict) and params.get("force") is True:
                return True
            week = week_key(_now())
            if read_week(state_path()) == week:
                log(f"{week} 已跑过完整流程，跳过")
                return False
            return True
        except (OSError, ValueError, TypeError) as exc:
            log(f"无法确认周记录，停止本次：{exc}")
            return False


@AgentServer.custom_action("AnyuMarkRun")
class MarkRun(CustomAction):
    def run(self, context, argv):
        # The upstream finish node can also be reached after some recognition failures.
        # Do not mark a partial/aborted run completed just because it returned to the main screen.
        try:
            if not confirmed_full_run(argv.task_detail.nodes):
                log("未确认三张情报完整结束；未写周记录")
                return False
            write_week(state_path(), _now())
            log("已记录本周完整重开")
        except (OSError, ValueError, RuntimeError, AttributeError, TypeError) as exc:
            log(f"未写周记录：{exc}")
        return True

BROKEN_REWARD_TABS = {
    "破碎周奖_点击暗域本期奖励",
    "破碎周奖_点击第一个关卡奖励",
    "破碎周奖_点击第二个关卡奖励",
    "破碎周奖_点击第三个关卡奖励",
}
BROKEN_REWARD_CONFIRMATIONS = {f"破碎周奖_破碎防线_关闭获得物资{i}" for i in range(1, 5)}


def confirmed_broken_rewards(nodes):
    successes = {getattr(node, "name", "") for node in nodes
                 if getattr(getattr(node, "action", None), "success", False)}
    return BROKEN_REWARD_TABS <= successes and bool(BROKEN_REWARD_CONFIRMATIONS & successes)


@AgentServer.custom_action("BrokenRewardWeeklyGate")
class BrokenRewardWeeklyGate(CustomAction):
    def run(self, context, argv):
        now = _now()
        try:
            if read_week(state_path("broken_reward")) == week_key(now):
                print("[破碎防线] 本周已确认领奖，直接跳过", flush=True)
                return False
            return True
        except (OSError, ValueError, TypeError) as exc:
            print(f"[破碎防线] 无法确认周记录，跳过本次：{exc}", flush=True)
            return False


@AgentServer.custom_action("BrokenRewardMarkRun")
class BrokenRewardMarkRun(CustomAction):
    def run(self, context, argv):
        try:
            if confirmed_broken_rewards(argv.task_detail.nodes):
                write_week(state_path("broken_reward"), _now())
                print("[破碎防线] 已确认领奖并检查全部分页，记为本周已领", flush=True)
            else:
                print("[破碎防线] 未确认完整领奖，不写本周记录", flush=True)
        except (OSError, ValueError, RuntimeError, AttributeError, TypeError) as exc:
            print(f"[破碎防线] 未写周记录：{exc}", flush=True)
        return True
