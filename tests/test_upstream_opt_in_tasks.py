"""Offline invariants for opt-in guild exchange and Dark Realm tasks."""
from datetime import datetime, timezone
import importlib.util
import json
from pathlib import Path
import re
import sys
from tempfile import TemporaryDirectory
from types import ModuleType, SimpleNamespace
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]


def document(relative):
    return json.loads((ROOT / relative).read_text(encoding="utf-8-sig"))


def fake_maa_module():
    agent = ModuleType("maa.agent.agent_server")
    agent.AgentServer = SimpleNamespace(custom_action=lambda name: lambda cls: cls)
    action = ModuleType("maa.custom_action")
    action.CustomAction = object
    with patch.dict(sys.modules, {agent.__name__: agent, action.__name__: action}):
        spec = importlib.util.spec_from_file_location("anyu_weekly_test", ROOT / "agent/anyu_weekly.py")
        mod = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(mod)
    return mod


ANYU = fake_maa_module()


class UpstreamOptInTasksTest(unittest.TestCase):
    def test_weekly_reward_matches_in_game_card_not_task_name(self):
        d = document("resource/base/pipeline/破碎防线周奖励.json")
        for name in ("破碎周奖_破碎防线入口", "破碎周奖_破碎防线入口_重试"):
            expected = d[name]["recognition"]["param"]["expected"]
            self.assertIn("破碎防线", expected)
            self.assertIn("破碎防線", expected)
            self.assertNotIn("破碎防线周奖励", expected)

    def test_regulation_no_supplies_does_not_press_acceleration(self):
        d = document("resource/base/pipeline/监管物资收取.json")
        self.assertEqual(["监管收菜执行", "监管收菜无物资"], d["监管收菜入口"]["next"])
        skip = d["监管收菜无物资"]
        self.assertEqual("^加速生产$", skip["recognition"]["param"]["expected"])
        self.assertEqual("DoNothing", skip["action"]["type"])
        self.assertEqual(["监管收菜返回主页"], skip["next"])

    def test_tasks_are_official_and_opt_in(self):
        i = document("interface.json")
        tasks = {x["entry"]: x for x in i["task"]}
        self.assertEqual("启动", i["task"][0]["entry"])
        for entry in ("密盟兑换", "暗域自动重开", "破碎防线周奖励"):
            self.assertEqual(["官服"], tasks[entry]["resource"])
            self.assertFalse(tasks[entry]["default_check"])

    def test_default_exchange_cannot_purchase_even_after_selecting_goods(self):
        settings = document("interface.json")["option"]
        mode = settings["秘盟兑换运行方式"]
        self.assertEqual("试走，不兑换", mode["default_case"])
        self.assertEqual([], settings["兑换物资"]["default_case"])
        nodes = document("resource/base/pipeline/密盟兑换.json")
        cap = nodes["密盟兑换_数量拉满"]
        purchase = "密盟兑换_购买"
        self.assertFalse(cap["enabled"])
        self.assertEqual("DoNothing", cap["action"])
        self.assertEqual([], cap["next"])
        self.assertFalse(nodes[purchase]["enabled"])
        for node in nodes.values():
            self.assertNotIn(purchase, node.get("next", []))
            self.assertNotIn(purchase, node.get("on_error", []))
        opt_in = mode["cases"][1]["pipeline_override"]
        self.assertTrue(opt_in[purchase]["enabled"])
        self.assertTrue(opt_in["密盟兑换_数量拉满"]["enabled"])
        self.assertEqual([purchase], opt_in["密盟兑换_数量拉满"]["next"])

    def test_exchange_preview_never_returns_to_loop_after_opening_details(self):
        nodes = document("resource/base/pipeline/密盟兑换.json")
        mode = document("interface.json")["option"]["秘盟兑换运行方式"]
        self.assertEqual({}, mode["cases"][0]["pipeline_override"])
        preview = nodes["密盟兑换_兑换循环"]["next"]
        purchase = mode["cases"][1]["pipeline_override"]["密盟兑换_兑换循环"]["next"]
        items = [n for n in preview if n.startswith("密盟兑换_物资_")]
        self.assertEqual(9, len(items))
        self.assertEqual(["[JumpBack]" + n if n in items else n for n in preview], purchase)
        confirm = "密盟兑换_试走确认详情"
        missed = "密盟兑换_试走未确认详情"
        close = "密盟兑换_关闭详情弹窗"
        cap = "密盟兑换_数量拉满"
        opt_in = mode["cases"][1]["pipeline_override"]
        for n in items:
            item = nodes[n]
            self.assertEqual([confirm, cap], item["next"])
            self.assertEqual([close, missed], item["on_error"])
            self.assertIn("打开物资详情", item["focus"]["Node.Action.Succeeded"])
        for node in (confirm, missed):
            self.assertEqual("DoNothing", nodes[node]["action"])
            self.assertEqual([], nodes[node]["next"])
            self.assertFalse(opt_in[node]["enabled"])
            self.assertIn("没有兑换", nodes[node]["focus"]["Node.Action.Succeeded"])
        self.assertEqual("OCR", nodes[confirm]["recognition"]["type"])
        self.assertFalse(nodes[close]["enabled"])
        self.assertTrue(opt_in[close]["enabled"])
        self.assertEqual([], nodes[cap]["next"])

    def test_custom_actions_templates_and_fixed_targets(self):
        all_nodes = {key for file in (ROOT / "resource/base/pipeline").glob("*.json")
                     for key in document(file.relative_to(ROOT))}
        seen = set()
        for name in ("密盟兑换", "暗域自动重开", "破碎防线周奖励"):
            nodes = document(f"resource/base/pipeline/{name}.json")
            for node in nodes.values():
                for link in node.get("next", []) + node.get("on_error", []):
                    self.assertIn(re.sub(r"^(?:\[[^\]]+\])+", "", link), all_nodes)
                rec = node.get("recognition", {})
                if isinstance(rec, dict):
                    template = rec.get("param", {}).get("template", [])
                    for x in [template] if isinstance(template, str) else template:
                        self.assertTrue((ROOT / "resource/base/image" / x).is_file(), x)
                act = node.get("action", {})
                if isinstance(act, dict) and act.get("type") == "Custom":
                    seen.add(act["param"]["custom_action"])
        self.assertEqual({"AnyuMondayGate", "AnyuWeeklyGate", "AnyuMarkRun",
                          "BrokenRewardWeeklyGate", "BrokenRewardMarkRun"}, seen)

    def test_monday_boundary_is_beijing_and_state_isolates_instances(self):
        sunday = datetime(2026, 12, 6, 15, 59, tzinfo=timezone.utc)
        monday = datetime(2026, 12, 6, 16, 0, tzinfo=timezone.utc)
        self.assertNotEqual(ANYU.week_key(sunday), ANYU.week_key(monday))
        a = SimpleNamespace(custom_action_param="{}")
        with TemporaryDirectory() as d, patch.dict("os.environ", {"MBCC_DATA_DIR": d, "MFA_INSTANCE_ID": "test-a"}):
            with patch.object(ANYU, "_now", return_value=monday.astimezone(ANYU.SERVER_ZONE)):
                self.assertTrue(ANYU.MondayGate().run(None, a))
                self.assertTrue(ANYU.WeeklyGate().run(None, a))
                ANYU.write_week(ANYU.state_path(), monday)
                self.assertFalse(ANYU.WeeklyGate().run(None, a))
                self.assertTrue(ANYU.WeeklyGate().run(None, SimpleNamespace(custom_action_param='{"force":true}')))
                with patch.dict("os.environ", {"MFA_INSTANCE_ID": "test-b"}):
                    self.assertTrue(ANYU.WeeklyGate().run(None, a))
            with patch.object(ANYU, "_now", return_value=sunday.astimezone(ANYU.SERVER_ZONE)):
                self.assertFalse(ANYU.MondayGate().run(None, a))

    def test_dark_realm_uses_distinct_confirmed_entries_and_bounded_retries(self):
        nodes = document("resource/base/pipeline/暗域自动重开.json")
        for number, prefix in enumerate(ANYU.PREFIXES, 1):
            for round_no in range(1, 5):
                suffix = "" if round_no == 1 else f"_{round_no}"
                start, confirm, battle = [prefix + step + suffix for step in
                                          ("作战开始", "开战确认", "战斗内")]
                self.assertEqual([battle, confirm, start], nodes[start]["next"])
                self.assertEqual(3, nodes[start]["max_hit"])
                self.assertEqual("OCR", nodes[battle]["recognition"]["type"])
                menu = prefix + ("菜单重开" + suffix if round_no < 4 else "菜单放弃")
                self.assertEqual([menu, battle], nodes[battle]["next"])
                self.assertNotIn("on_error", nodes[battle])
                self.assertEqual(1, nodes[menu]["max_hit"])
                next_stage = (prefix + f"作战开始_{round_no + 1}" if round_no < 4
                              else prefix + "确认放弃")
                self.assertEqual([next_stage], nodes[menu]["next"])
            self.assertEqual([prefix + "已返回主界面"], nodes[prefix + "返回主界面"]["next"])
            next_card = f"暗域_情报{number + 1}_点卡片" if number < 3 else "暗域_收工"
            self.assertEqual([next_card], nodes[prefix + "已返回主界面"]["next"])
        self.assertEqual(["暗域_每周门闩"], nodes["暗域_主界面"]["next"])
        mode = document("interface.json")["option"]["运行门闩"]
        self.assertEqual("仅周一，每周一次", mode["default_case"])
        force = next(x["pipeline_override"] for x in mode["cases"] if x["name"].startswith("强制重跑"))
        self.assertEqual("DoNothing", force["暗域_周一门闩"]["action"]["type"])
        for name in ("暗域_入口门闩", "暗域_每周门闩"):
            self.assertIs(force[name]["action"]["param"]["custom_action_param"]["force"], True)

    def test_partial_runs_never_consume_weekly_slot(self):
        actions = [prefix + step for prefix in ANYU.PREFIXES for step in
                   ("菜单重开", "菜单重开_2", "菜单重开_3", "确认放弃", "已回详情", "已返回主界面")]
        nodes = [SimpleNamespace(name=name, node_id=i, completed=True, action=SimpleNamespace(success=True))
                 for i, name in enumerate(actions)]
        with TemporaryDirectory() as d, patch.dict("os.environ", {"MBCC_DATA_DIR": d, "MFA_INSTANCE_ID": "test"}):
            target = ANYU.state_path()
            self.assertFalse(ANYU.MarkRun().run(None, SimpleNamespace(task_detail=SimpleNamespace(nodes=nodes[:-1]))))
            self.assertFalse(target.exists())
            self.assertFalse(ANYU.confirmed_full_run(nodes[:1] * 3 + nodes[3:]))
            self.assertFalse(ANYU.confirmed_full_run(nodes[1:2] + nodes[:1] + nodes[2:]))
            self.assertTrue(ANYU.MarkRun().run(None, SimpleNamespace(task_detail=SimpleNamespace(nodes=nodes))))
            self.assertEqual(ANYU.week_key(ANYU._now()), ANYU.read_week(target))
            target.write_text("{broken", encoding="utf-8")
            self.assertFalse(ANYU.WeeklyGate().run(None, SimpleNamespace(custom_action_param="{}")))


    def test_broken_reward_preview_reaches_no_claim_and_no_combat(self):
        nodes = document("resource/base/pipeline/破碎防线周奖励.json")
        i = document("interface.json")["option"]["破碎防线周奖励模式"]
        self.assertEqual(["破碎周奖_每周检查"], nodes["破碎防线周奖励"]["next"])
        self.assertEqual(["破碎周奖_不需要检查"], nodes["破碎周奖_每周检查"]["on_error"])
        for key, fields in next(c["pipeline_override"] for c in i["cases"] if c["name"] == "试走，不领奖").items():
            nodes[key].update(fields)
        queue = ["破碎防线周奖励"]
        visited = set()
        while queue:
            key = queue.pop()
            if key in visited or key not in nodes:
                continue
            visited.add(key)
            n = nodes[key]
            queue.extend(re.sub(r"^(?:\[[^\]]+\])+", "", x)
                         for x in n.get("next", []) + n.get("on_error", []))
        self.assertIn("破碎周奖_破碎防线_奖励预览已打开", visited)
        self.assertFalse(any("一键领取" in name or "战斗" in name or "核对领奖结果" in name for name in visited))

    def test_force_claim_bypasses_both_gates_and_keeps_claim_nodes(self):
        mode = document("interface.json")["option"]["破碎防线周奖励模式"]
        cases = {c["name"]: c["pipeline_override"] for c in mode["cases"]}
        self.assertEqual("每周领奖", mode["default_case"])
        self.assertEqual({}, cases["每周领奖"])
        force = cases["强制重跑（实际领奖）"]
        self.assertEqual({"type": "DoNothing"}, force["破碎周奖_每周检查"]["action"])
        self.assertEqual(["破碎周奖_点击暗域左下角奖励"], force["破碎周奖_暗域主界面已就绪"]["next"])
        self.assertNotIn("破碎周奖_破碎防线_奖励预览已打开", force)

    def test_exchange_navigation_scrolls_in_sidebar_and_checks_target_first(self):
        d = document("resource/base/pipeline/密盟兑换.json")
        self.assertEqual("密盟兑换_确认页面", d["密盟兑换"]["next"][0])
        for k, target_first in (("玩法", "秘盟兑换入口"), ("秘盟", "秘盟兑换入口")):
            for direction, limit in (("向下", 3), ("向上", 5)):
                node = d[f"密盟兑换_查找{k}_{direction}"]
                self.assertEqual(limit, node["max_hit"])
                self.assertEqual("密盟兑换_" + target_first, node["next"][0])
                param = node["action"]["param"]
                self.assertEqual(134, param["begin"][0])
                self.assertEqual(134, param["end"][0][0])
                self.assertEqual(direction == "向下", param["begin"][1] > param["end"][0][1])

    def test_broken_reward_skip_precedes_navigation_and_never_marks_partial(self):
        missed_monday = datetime(2026, 12, 8, 0, 1, tzinfo=ANYU.SERVER_ZONE)
        sunday = datetime(2026, 12, 13, 23, 59, tzinfo=ANYU.SERVER_ZONE)
        next_week = datetime(2026, 12, 14, 0, 0, tzinfo=ANYU.SERVER_ZONE)
        pipeline = document("resource/base/pipeline/破碎防线周奖励.json")
        self.assertEqual(["破碎周奖_点击暗域左下角奖励"],
                         pipeline["破碎周奖_暗域主界面已就绪"]["next"])
        nodes = [SimpleNamespace(name=x, action=SimpleNamespace(success=True))
                 for x in sorted(ANYU.BROKEN_REWARD_TABS | ANYU.BROKEN_REWARD_CONFIRMATIONS)]
        with TemporaryDirectory() as folder, patch.dict("os.environ", {"MBCC_DATA_DIR": folder}):
            with patch.object(ANYU, "_now", return_value=missed_monday):
                self.assertTrue(ANYU.BrokenRewardWeeklyGate().run(None, None))
                no_tabs = [n for n in nodes if n.name not in ANYU.BROKEN_REWARD_TABS]
                args = SimpleNamespace(task_detail=SimpleNamespace(nodes=no_tabs))
                ANYU.BrokenRewardMarkRun().run(None, args)
                self.assertTrue(ANYU.BrokenRewardWeeklyGate().run(None, None))
                args.task_detail.nodes = nodes
                ANYU.BrokenRewardMarkRun().run(None, args)
                self.assertFalse(ANYU.BrokenRewardWeeklyGate().run(None, None))
                self.assertIsNone(ANYU.read_week(ANYU.state_path("anyu")))
            with patch.object(ANYU, "_now", return_value=sunday):
                self.assertFalse(ANYU.BrokenRewardWeeklyGate().run(None, None))
            with patch.object(ANYU, "_now", return_value=next_week):
                self.assertTrue(ANYU.BrokenRewardWeeklyGate().run(None, None))


if __name__ == "__main__":
    unittest.main()
