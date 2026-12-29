"""Nightingale row failure handling, with no device access."""
import json
from pathlib import Path
import sys
import unittest
from types import SimpleNamespace
from unittest.mock import MagicMock

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "agent"))
import nightingale as ng


def detail(success, nodes=()):
    return SimpleNamespace(status=SimpleNamespace(succeeded=success), nodes=nodes)


class NightingaleRetryTest(unittest.TestCase):
    def ctx(self, child, recovery, attempt=1, stopped=False):
        context = MagicMock()
        context.tasker.stopping = stopped
        context.get_hit_count.return_value = attempt
        context.clone.side_effect = [
            SimpleNamespace(run_task=MagicMock(return_value=child)),
            SimpleNamespace(run_task=MagicMock(return_value=recovery)),
        ]
        return context

    def argv(self, row="识别监管事件", entry="开始按钮"):
        return SimpleNamespace(custom_action_param=json.dumps({"row":row,"entry":entry}))

    def test_failed_attempt_returns_to_outer_scanner(self):
        for attempt in (1,2,3):
            with self.subTest(attempt=attempt):
                context=self.ctx(detail(False),detail(True),attempt)
                self.assertTrue(ng.NightingaleRunRow().run(context,self.argv()))
                self.assertEqual(context.clone.call_count,2)

    def test_unknown_page_or_cancellation_stops_safely(self):
        context=self.ctx(detail(False),None)
        self.assertFalse(ng.NightingaleRunRow().run(context,self.argv()))
        context=self.ctx(detail(False),detail(True),stopped=True)
        self.assertFalse(ng.NightingaleRunRow().run(context,self.argv()))
        context.clone.assert_not_called()

    def test_full_backpack_is_skipped_for_current_context(self):
        marker=SimpleNamespace(name=ng.FULL_INVENTORY,completed=True)
        context=self.ctx(detail(True,[marker]),detail(True))
        self.assertTrue(ng.NightingaleRunRow().run(
            context,self.argv("识别记忆风暴","记忆风暴优先选择")))
        context.override_pipeline.assert_called_once_with({"识别记忆风暴":{"enabled":False}})
        override=ng._child_override("记忆风暴优先选择")
        self.assertEqual(override["记忆风暴扫荡"]["next"][0],ng.FULL_INVENTORY)
        self.assertEqual(override["连续扫荡"]["max_hit"],3)
        self.assertNotIn("连续扫荡",ng._child_override("开始按钮"))

    def test_open_panel_does_not_click_when_already_visible(self):
        ctx=MagicMock()
        ctx.tasker.stopping=False
        analyzer=ng.NightingaleClosedPanel()
        argv=SimpleNamespace(image=object())
        ctx.run_recognition.return_value=SimpleNamespace(hit=True,box=(1,2,3,4))
        self.assertIsNone(analyzer.analyze(ctx,argv))
        ctx.run_recognition.assert_called_once_with("夜莺助手_面板打开",argv.image)
        ctx.run_recognition.reset_mock()
        expected=(10,20,30,40)
        ctx.run_recognition.side_effect=[SimpleNamespace(hit=False),SimpleNamespace(hit=True,box=expected)]
        self.assertEqual(analyzer.analyze(ctx,argv),expected)

    def test_every_recognized_row_has_three_attempts_and_isolated_child(self):
        data=json.loads((ROOT/"resource/base/pipeline/夜莺助手快捷任务跳转.json").read_text(encoding="utf-8"))
        rows={name:node for name,node in data.items() if name.startswith("识别")}
        self.assertGreaterEqual(len(rows),11)
        for name,node in rows.items():
            with self.subTest(name=name):
                self.assertEqual(node["max_hit"],3)
                self.assertEqual(len(node["next"]),1)
                wrapper=data[node["next"][0]]
                self.assertEqual(wrapper["action"]["param"]["custom_action"],"NightingaleRunRow")
                self.assertEqual(wrapper["action"]["param"]["custom_action_param"]["row"],name)
        # Recovery can only finish on recognized home, not a generic successful click.
        self.assertEqual(data[ng.RECOVER_HOME]["next"][0],"夜莺助手_首页已确认")
        self.assertEqual(data["夜莺助手_首页已确认"]["recognition"]["param"]["expected"],["公告"])


if __name__=="__main__":
    unittest.main()
