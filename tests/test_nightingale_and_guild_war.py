"""Unit, schema, and native OCR tests for Nightingale multi-row scanning and Tide of Ashes."""
import json
import os
import pathlib
import subprocess
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock

ROOT = pathlib.Path(__file__).resolve().parents[1]
AGENT_DIR = ROOT / "agent"
SCRATCH_PHONE_DIR = (
    pathlib.Path(os.environ.get("USERPROFILE", ""))
    / ".gemini/antigravity/brain/52a9da4b-27e0-4c6d-9b69-993bf2637072/scratch/phone_logs"
)
UPLOADED_GUILD_WAR_IMG = (
    pathlib.Path(os.environ.get("USERPROFILE", ""))
    / ".gemini/antigravity/brain/52a9da4b-27e0-4c6d-9b69-993bf2637072/.user_uploaded/media_1796695636556_d51561dc.jpg"
)
VSCODE_MAA_VERSION = "5.13.0"
VSCODE_MAA_DIR = (
    pathlib.Path.home()
    / "AppData/Roaming/Code/User/globalStorage/nekosu.maa-support"
    / f"native/install/{VSCODE_MAA_VERSION}/node_modules/@maaxyz/maa-node-win32-x64"
)

if str(AGENT_DIR) not in sys.path:
    sys.path.insert(0, str(AGENT_DIR))


_NATIVE_CHILD_SCRIPT = r"""
import os
import pathlib
import subprocess
import sys
import tempfile
import numpy as np
from PIL import Image

root = pathlib.Path(sys.argv[1])
scratch = pathlib.Path(sys.argv[2])
uploaded_img = pathlib.Path(sys.argv[3])
vscode_ver = sys.argv[4]
vscode_dir = pathlib.Path(sys.argv[5])

if vscode_dir.exists():
    os.environ.setdefault("MAAFW_BINARY_PATH", str(vscode_dir))

from maa.agent_client import AgentClient
from maa.controller import CustomController
from maa.resource import Resource
from maa.tasker import Tasker
from maa.toolkit import Toolkit


def load_bgr_1280(path, crop_box=None):
    img = Image.open(path).convert("RGB")
    if crop_box is not None:
        img = img.crop(crop_box)
    if img.size != (1280, 720):
        img = img.resize((1280, 720))
    return np.array(img)[:, :, ::-1].copy()


with tempfile.TemporaryDirectory(prefix="mbcc-ng-native-", ignore_cleanup_errors=True) as tmp:
    Toolkit.init_option(tmp)
    res = Resource()
    assert res.post_bundle(str(root / "resource/base")).wait().succeeded

    state = {"frame": None, "clicks": [], "swipes": []}

    class OfflineCtrl(CustomController):
        def connect(self):
            return True

        def request_uuid(self):
            return "offline-ng-gw-test"

        def get_features(self):
            return 0

        def screencap(self):
            return state["frame"]

        def click(self, x, y):
            state["clicks"].append((x, y))
            return True

        def swipe(self, x1, y1, x2, y2, duration):
            state["swipes"].append((x1, y1, x2, y2, duration))
            return True

        def touch_down(self, *args):
            return False

        def touch_move(self, *args):
            return False

        def touch_up(self, *args):
            return False

        def click_key(self, *args):
            return False

        def input_text(self, *args):
            return False

        def key_down(self, *args):
            return False

        def key_up(self, *args):
            return False

        def start_app(self, *args):
            return False

        def stop_app(self, *args):
            return False

    ctrl = OfflineCtrl()
    assert ctrl.post_connection().wait().succeeded

    client = AgentClient.create_tcp(0)
    assert client.bind(res)
    env = dict(
        os.environ,
        MBCC_DATA_DIR=str(pathlib.Path(tmp) / "data"),
        PYTHONUTF8="1",
        PI_CLIENT_MAAFW_VERSION=vscode_ver,
    )
    log_path = pathlib.Path(tmp) / "agent.log"
    with open(log_path, "w+", encoding="utf-8") as log_file:
        proc = subprocess.Popen(
            [sys.executable, str(root / "agent/main.py"), client.identifier],
            cwd=tmp,
            env=env,
            stdout=log_file,
            stderr=log_file,
        )
        try:
            assert client.connect(), "AgentClient failed to connect to agent/main.py"
            tasker = Tasker()
            tasker.bind(res, ctrl)
            assert tasker.inited

            def run_node(node, frame, override=None):
                state["frame"] = frame
                state["clicks"].clear()
                state["swipes"].clear()
                job = tasker.post_task(node, override or {}).wait()
                return job.succeeded, list(state["clicks"]), list(state["swipes"])

            # 1. Nightingale Assistant rows 1-4 + scroll fallback
            f_ng = load_bgr_1280(scratch / "nightingale_20261206.png")
            for node, exp_y in [
                ("识别灰烬之潮", 258),
                ("识别浊暗之阱", 343),
                ("识别友情点", 428),
                ("识别免费礼包", 513),
            ]:
                ok, clicks, _ = run_node(node, f_ng, {node: {"next": []}})
                assert ok, f"{node} failed"
                assert clicks and clicks[0][0] == 1196 and abs(clicks[0][1] - exp_y) <= 3, (
                    f"{node} bad click: {clicks}, expected y~{exp_y}"
                )

            ok_sw, _, swipes = run_node(
                "夜莺助手向下翻页", f_ng, {"夜莺助手向下翻页": {"next": []}}
            )
            assert ok_sw and swipes, "夜莺助手向下翻页 failed to swipe on 助手模式(5)"

            # 2. Tide of Ashes '一键提交' on both 16:9 uploaded image and cropped ultrawide live_07
            for label, frame in [
                ("uploaded_16_9", load_bgr_1280(uploaded_img)),
                ("live_07_center", load_bgr_1280(scratch / "live_07.png", (304, 0, 2864, 1440))),
            ]:
                ok_gw, clicks_gw, _ = run_node(
                    "灰烬之潮一键提交", frame, {"灰烬之潮一键提交": {"next": []}}
                )
                assert ok_gw and clicks_gw, f"灰烬之潮一键提交 failed on {label}"
                assert 840 <= clicks_gw[0][0] <= 1080 and 455 <= clicks_gw[0][1] <= 550, (
                    f"灰烬之潮一键提交 clicked out of bounds on {label}: {clicks_gw}"
                )

            # 3. Tide of Ashes confirm dialog -> click '确定' (right side), never '取消'
            f_08 = load_bgr_1280(scratch / "live_08.png", (304, 0, 2864, 1440))
            ok_08, clicks_08, _ = run_node(
                "灰烬之潮确认提交", f_08, {"灰烬之潮确认提交": {"next": []}}
            )
            assert ok_08 and clicks_08 and clicks_08[0][0] > 650, (
                f"灰烬之潮确认提交 bad click: {clicks_08}"
            )

            # 4. Completed 0/3 screen -> matches 完成 and does NOT match 一键提交
            f_10_right = load_bgr_1280(scratch / "live_10.png", (608, 0, 3168, 1440))
            ok_done, _, _ = run_node(
                "灰烬之潮已提交完成", f_10_right, {"灰烬之潮已提交完成": {"next": []}}
            )
            assert ok_done, "灰烬之潮已提交完成 failed on 0/3 screenshot"

            f_10_center = load_bgr_1280(scratch / "live_10.png", (304, 0, 2864, 1440))
            ok_no_btn, clicks_no_btn, _ = run_node(
                "灰烬之潮一键提交",
                f_10_center,
                {"灰烬之潮一键提交": {"next": [], "timeout": 300}},
            )
            assert not ok_no_btn and not clicks_no_btn, (
                f"False positive 一键提交 on 0/3 screenshot: {clicks_no_btn}"
            )
        finally:
            try:
                client.disconnect()
            except Exception:
                pass
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except Exception:
                proc.kill()
print("NATIVE_OCR_E2E_OK")
"""


class NightingaleActionUnitTest(unittest.TestCase):
    def test_row_button_point_mapping_and_clamping(self):
        import nightingale

        samples = [
            ((965, 258, 170, 18), 258),
            ((965, 339, 175, 14), 343),
            ((965, 417, 150, 15), 428),
            ((965, 493, 150, 19), 513),
        ]
        for box, expected_y in samples:
            with self.subTest(expected_y=expected_y):
                x, y = nightingale.compute_row_button_point(box)
                self.assertEqual(x, nightingale.DEFAULT_TARGET_X)
                self.assertLessEqual(abs(y - expected_y), 2)

        _, mid_y = nightingale.compute_row_button_point((965, 378, 160, 16))
        self.assertTrue(375 <= mid_y <= 395)

        _, top_y = nightingale.compute_row_button_point((965, 120, 160, 16))
        _, bot_y = nightingale.compute_row_button_point((965, 680, 160, 16))
        self.assertEqual(top_y, nightingale.DEFAULT_MIN_Y)
        self.assertEqual(bot_y, nightingale.DEFAULT_MAX_Y)

    def test_custom_action_run_clicks_mapped_point_and_honors_params(self):
        import nightingale

        action = nightingale.NightingaleClickRow()
        ctrl = MagicMock()
        ctx = SimpleNamespace(tasker=SimpleNamespace(controller=ctrl))

        rect_box = SimpleNamespace(x=965, y=339, w=175, h=14)
        argv_rect = SimpleNamespace(box=rect_box, custom_action_param="{}")
        self.assertTrue(action.run(ctx, argv_rect))
        expected_pt = nightingale.compute_row_button_point(rect_box)
        ctrl.post_click.assert_called_with(*expected_pt)
        ctrl.post_click.return_value.wait.assert_called_once()

        ctrl.reset_mock()

        tuple_box = (965, 493, 150, 19)
        argv_tuple = SimpleNamespace(
            box=tuple_box,
            custom_action_param=json.dumps({"target_x": 1200, "max_y": 500}),
        )
        self.assertTrue(action.run(ctx, argv_tuple))
        ctrl.post_click.assert_called_with(1200, 500)


class NightingaleAndGuildWarSchemaTest(unittest.TestCase):
    def setUp(self):
        self.ng = json.loads(
            (ROOT / "resource/base/pipeline/夜莺助手快捷任务跳转.json").read_text(encoding="utf-8")
        )
        self.guild = json.loads(
            (ROOT / "resource/base/pipeline/密盟.json").read_text(encoding="utf-8")
        )

    def test_all_recognize_nodes_share_full_list_roi_and_dynamic_action(self):
        recognize_nodes = [name for name in self.ng if name.startswith("识别")]
        self.assertGreaterEqual(len(recognize_nodes), 11)
        for name in recognize_nodes:
            with self.subTest(node=name):
                node = self.ng[name]
                self.assertEqual(node["recognition"]["type"], "OCR")
                self.assertEqual(node["recognition"]["param"]["roi"], [950, 225, 290, 325])
                self.assertEqual(node["action"]["type"], "Custom")
                self.assertEqual(node["action"]["param"]["custom_action"], "NightingaleClickRow")

        next_list = self.ng["夜莺助手快捷任务跳转"]["next"]
        self.assertIn("[JumpBack]识别秘盟捐赠", next_list)
        self.assertIn("[JumpBack]识别灰烬之潮", next_list)
        self.assertLess(
            next_list.index("[JumpBack]识别秘盟捐赠"),
            next_list.index("[JumpBack]识别灰烬之潮"),
        )
        self.assertEqual(next_list[-1], "[JumpBack]夜莺助手向下翻页")

    def test_guild_war_wired_into_guild_and_standalone_flows(self):
        main_ops = self.guild.get("秘盟主界面操作")
        self.assertIsNotNone(main_ops)
        self.assertEqual(main_ops["next"][0], "[JumpBack]灰烬之潮一键提交")
        self.assertIn("捐赠入口", main_ops["next"])

        self.assertEqual(self.guild["密盟签到"]["next"][1], "秘盟主界面操作")
        self.assertEqual(self.guild["秘盟签到奖励确认"]["next"], ["秘盟主界面操作"])
        self.assertEqual(self.guild["秘盟签到检查"]["next"], ["密盟签到", "秘盟主界面操作"])
        self.assertIn("[JumpBack]灰烬之潮一键提交", self.guild["秘盟流程开始"]["next"])

        standalone = self.guild.get("灰烬之潮流程开始")
        self.assertIsNotNone(standalone)
        self.assertEqual(
            standalone["next"],
            [
                "[JumpBack]灰烬之潮进入奖励确认",
                "[JumpBack]灰烬之潮密盟签到",
                "[JumpBack]灰烬之潮一键提交",
                "灰烬之潮已提交完成",
            ],
        )
        self.assertEqual(self.guild["灰烬之潮已提交完成"]["next"], ["主菜单"])
        submit_node = self.guild["灰烬之潮一键提交"]
        self.assertEqual(submit_node["recognition"]["param"]["roi"], [840, 455, 240, 95])
        self.assertIn("键提交", submit_node["recognition"]["param"]["expected"])


class NightingaleAndGuildWarNativeOcrTest(unittest.TestCase):
    def test_native_ocr_and_agent_action_end_to_end(self):
        required = [
            SCRATCH_PHONE_DIR / "nightingale_20261206.png",
            SCRATCH_PHONE_DIR / "live_07.png",
            SCRATCH_PHONE_DIR / "live_08.png",
            SCRATCH_PHONE_DIR / "live_10.png",
            UPLOADED_GUILD_WAR_IMG,
        ]
        missing = [str(p) for p in required if not p.exists()]
        if missing:
            self.skipTest(f"Offline screenshots missing: {missing}")

        probe = subprocess.run(
            [sys.executable, "-c", "import maa.resource, maa.agent_client"],
            capture_output=True,
            text=True,
        )
        if probe.returncode != 0:
            self.skipTest("MaaFramework Python bindings not available")

        res = subprocess.run(
            [
                sys.executable,
                "-c",
                _NATIVE_CHILD_SCRIPT,
                str(ROOT),
                str(SCRATCH_PHONE_DIR),
                str(UPLOADED_GUILD_WAR_IMG),
                VSCODE_MAA_VERSION,
                str(VSCODE_MAA_DIR),
            ],
            capture_output=True,
            text=True,
            timeout=60,
        )
        self.assertEqual(
            res.returncode,
            0,
            f"Native OCR E2E subprocess failed:\nSTDOUT:\n{res.stdout}\nSTDERR:\n{res.stderr}",
        )
        self.assertIn("NATIVE_OCR_E2E_OK", res.stdout)


if __name__ == "__main__":
    unittest.main()
