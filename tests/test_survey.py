import importlib.util
import json
import pathlib
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

import numpy as np

ROOT = pathlib.Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("survey_agent", ROOT / "agent/survey.py")
survey = importlib.util.module_from_spec(spec)
spec.loader.exec_module(survey)


def _blank_survey_bgr(h=720, w=1280):
    """Create a white BGR survey canvas with white top header bar."""
    img = np.full((h, w, 3), 255, dtype=np.uint8)
    return img


class SurveyTests(unittest.TestCase):
    def _run_frames(self, frames, rating_rows=()):
        events = []
        sequence = iter(frames)
        controller = Mock()

        def capture():
            events.append(("capture",))
            controller.cached_image, controller.items = next(sequence)
            return SimpleNamespace(succeeded=True)

        def click(x, y):
            events.append(("click", x, y))
            return SimpleNamespace(succeeded=True)

        controller.post_screencap.return_value.wait.side_effect = capture
        controller.post_click.side_effect = lambda x, y: SimpleNamespace(wait=lambda: click(x, y))
        context = SimpleNamespace(tasker=SimpleNamespace(stopping=False, controller=controller))
        argv = SimpleNamespace(custom_action_param={})
        header = {"text": "Survey", "box": [570, 5, 100, 24], "score": .99}
        with patch.object(survey, "_ocr_items", side_effect=lambda *_: [header, *controller.items]), \
                patch.object(survey, "find_rating_rows", side_effect=list(rating_rows) or None, return_value=[]), \
                patch.object(survey, "find_matrix_radio_rows", return_value=[]), \
                patch.object(survey, "find_option_blocks", return_value=[]), \
                patch.object(survey.time, "sleep"):
            result = survey.SurveyAutoFill().run(context, argv)
        return result, events

    def test_webview_header_detection(self):
        white_img = _blank_survey_bgr()
        self.assertTrue(survey.is_survey_webview(white_img))
        dark_img = np.zeros((720, 1280, 3), dtype=np.uint8)
        self.assertFalse(survey.is_survey_webview(dark_img))

    def test_survey_body_uses_one_ocr_call_when_header_is_visible(self):
        frame = _blank_survey_bgr()
        header = {"text": "Survey", "box": [600, 8, 80, 20], "score": .98}
        question = {"text": "满意度", "box": [200, 155, 100, 20], "score": .98}
        with patch.object(survey, "_ocr_items", return_value=[header, question]) as recognize:
            self.assertEqual([question], survey._survey_body(None, frame))
        recognize.assert_called_once()

    def test_survey_body_falls_back_to_header_roi_and_refuses_another_page(self):
        frame = _blank_survey_bgr()
        header = {"text": "Survey", "box": [600, 8, 80, 20], "score": .98}
        other = {"text": "Survey", "box": [600, 155, 80, 20], "score": .98}
        with patch.object(survey, "_ocr_items", side_effect=[[other], [header]]) as recognize:
            self.assertEqual([other], survey._survey_body(None, frame))
        self.assertEqual([512, 0, 256, 50], recognize.call_args.args[2])
        with patch.object(survey, "_ocr_items", side_effect=[[other], []]):
            self.assertIsNone(survey._survey_body(None, frame))

    def test_crimson_button_detection_ignores_paragraph_text(self):
        img = _blank_survey_bgr()
        # Draw a crimson button (RGB ~ 200, 10, 35 -> BGR ~ 35, 10, 200) at [590, 560, 100, 36]
        img[560:596, 590:690] = (35, 10, 200)
        items = [
            {"text": "多次填写、重复提交将不会获得额外奖励", "box": [100, 180, 320, 20], "score": 0.99},
            {"text": "提交", "box": [620, 568, 40, 20], "score": 0.99},
        ]
        btn = survey.find_crimson_button(items, img, survey.SUBMIT_KEYWORDS)
        self.assertIsNotNone(btn)
        self.assertEqual("提交", btn["text"])
        self.assertEqual([620, 568, 40, 20], btn["box"])

    def test_rating_rows_detect_unanswered_and_answered_and_quality_check(self):
        img = _blank_survey_bgr()
        # Row 1 (y=200): answered -> coral pink fill (RGB 250, 130, 130 -> BGR 130, 130, 250)
        img[188:212, 100:800] = (130, 130, 250)
        # Row 2 (y=320): unanswered (pure white)
        # Row 3 (y=440): quality check requesting "非常满意" (5)
        items = [
            {"text": "美术评价", "box": [80, 155, 120, 20], "score": 0.98},
            *[
                {"text": str(n), "box": [150 + (n - 1) * 200, 192, 16, 18], "score": 0.99}
                for n in range(1, 6)
            ],
            {"text": "剧情评价", "box": [80, 275, 120, 20], "score": 0.98},
            *[
                {"text": str(n), "box": [150 + (n - 1) * 200, 312, 16, 18], "score": 0.99}
                for n in range(1, 6)
            ],
            {"text": "质检题：本题请选择非常满意", "box": [80, 395, 280, 20], "score": 0.98},
            *[
                {"text": str(n), "box": [150 + (n - 1) * 200, 432, 16, 18], "score": 0.99}
                for n in range(1, 6)
            ],
        ]
        rows = survey.find_rating_rows(items, img, default_rating=4)
        self.assertEqual(3, len(rows))
        self.assertTrue(rows[0]["answered"])
        self.assertFalse(rows[1]["answered"])
        self.assertEqual(4, rows[1]["target_val"])
        self.assertFalse(rows[2]["answered"])
        self.assertEqual(5, rows[2]["target_val"])

    def test_option_blocks_group_skip_selected_and_avoid_other(self):
        img = _blank_survey_bgr()
        # Draw 3 radio controls at x=80..98 in Block 1 (y=200, 240, 280) with first being '其他'
        for y in (200, 240, 280):
            img[y:y + 18, 80:98] = (200, 200, 200)  # gray border
            img[y + 2:y + 16, 82:96] = (255, 255, 255)  # white interior
        # Draw Block 2 (y=420, 460) with option 1 ALREADY selected (crimson red)
        for y in (420, 460):
            img[y:y + 18, 80:98] = (200, 200, 200)
            img[y + 2:y + 16, 82:96] = (255, 255, 255)
        img[424:434, 84:94] = (30, 20, 210)  # crimson selected dot in BGR

        items = [
            {"text": "第一题：请选择来源", "box": [90, 160, 220, 20], "score": 0.98},
            {"text": "其他（请注明）", "box": [112, 200, 160, 18], "score": 0.98},
            {"text": "游戏内公告", "box": [112, 240, 140, 18], "score": 0.98},
            {"text": "社交媒体", "box": [112, 280, 140, 18], "score": 0.98},
            {"text": "第二题：已答题目", "box": [90, 380, 220, 20], "score": 0.98},
            {"text": "选项A", "box": [112, 420, 80, 18], "score": 0.98},
            {"text": "选项B", "box": [112, 460, 80, 18], "score": 0.98},
        ]
        blocks = survey.find_option_blocks(items, img)
        self.assertEqual(2, len(blocks))
        self.assertFalse(blocks[0]["selected"])
        self.assertEqual("游戏内公告", blocks[0]["pick"]["text"])
        self.assertTrue(blocks[1]["selected"])

    def test_matrix_radio_grid_detection(self):
        img = _blank_survey_bgr()
        # Draw 2 rows x 5 light-gray hollow radio circles on the right side
        for row_y in (250, 310):
            for col_x in (440, 520, 600, 680, 760):
                img[row_y:row_y + 18, col_x:col_x + 18] = (195, 195, 195)
                img[row_y + 2:row_y + 16, col_x + 2:col_x + 16] = (255, 255, 255)
        # Mark row 1 col 4 as already selected (crimson dot)
        img[254:264, 684:694] = (30, 20, 210)
        items = [
            {"text": "关卡画面契合度较高", "box": [80, 250, 200, 18], "score": 0.99},
            {"text": "战斗场景契合度较高", "box": [80, 310, 200, 18], "score": 0.99},
        ]
        mrows = survey.find_matrix_radio_rows(items, img, default_rating=4)
        self.assertEqual(2, len(mrows))
        self.assertTrue(mrows[0]["answered"])
        self.assertFalse(mrows[1]["answered"])
        self.assertEqual(4, mrows[1]["target_col"])
        self.assertAlmostEqual(689, mrows[1]["click"][0], delta=3)

    def test_stopping_flag_aborts_immediately(self):
        from unittest.mock import MagicMock
        ctx = MagicMock()
        ctx.tasker.stopping = True
        ctx.tasker.controller.cached_image = _blank_survey_bgr()
        argv = MagicMock()
        argv.custom_action_param = "{}"
        res = survey.SurveyAutoFill().run(ctx, argv)
        self.assertFalse(res)
        ctx.tasker.controller.post_click.assert_not_called()

    def test_unknown_confirmation_is_left_open(self):
        items = [
            {"text": text, "box": box, "score": .99}
            for text, box in [("关闭问卷", [220, 100, 100, 24]), ("取消", [480, 350, 50, 25]), ("确认", [600, 350, 50, 25])]
        ]
        result, events = self._run_frames([(_blank_survey_bgr(), items)])
        self.assertFalse(result)
        self.assertEqual([("capture",)], events)

    def test_resume_waits_while_previous_modal_overlays_the_new_page(self):
        def item(text, box):
            return {"text": text, "box": box, "score": .99}
        modal = [
            item("次作答?", [493, 360, 61, 23]),
            item("您之前已经回答了部分题目，是否继续上", [494, 338, 282, 23]),
            item("取消", [536, 419, 42, 25]),
            item("确认", [701, 419, 41, 25]),
        ]
        frame = _blank_survey_bgr()
        frame[525:570, 580:700] = (35, 10, 200)
        background = [
            item("若您在填写过程中关闭问卷或退出游戏，可在主界面选择继续上次作答。", [76, 393, 677, 19]),
            item("下一页", [613, 541, 56, 25]),
        ]
        result, events = self._run_frames([
            (frame, modal),
            (frame, [*background, *modal]),
            # The same buttons can outlast their text during the fade.
            (frame, [*background, *modal[-2:]]),
            (frame, background),
            (frame, [item("提交成功", [400, 200, 100, 20])]),
        ])
        self.assertTrue(result)
        self.assertEqual([("click", 721, 431), ("click", 641, 553)],
                         [event for event in events if event[0] == "click"])

    def test_background_resume_explanation_does_not_authorize_unknown_popup(self):
        frame = _blank_survey_bgr()
        items = [
            {"text": text, "box": box, "score": .99}
            for text, box in [
                ("若要继续上次作答，可在主界面打开问卷", [76, 393, 677, 19]),
                ("确认退出", [520, 344, 210, 22]),
                ("确认", [699, 419, 40, 24]),
                ("取消", [536, 419, 42, 25]),
            ]
        ]
        result, events = self._run_frames([(frame, items)])
        self.assertFalse(result)
        self.assertEqual([("capture",)], events)

    def test_submit_uses_fresh_coordinates_and_waits_for_receipt(self):
        def submit(x):
            frame = _blank_survey_bgr()
            frame[545:605, x - 25:x + 115] = (35, 10, 200)
            return frame, [{"text": "提交问卷", "box": [x, 560, 90, 24], "score": .99}]

        rating = {"answered": False, "cy": 200, "target_val": 4, "click": (300, 200)}
        receipt = [{"text": "问卷已提交", "box": [400, 220, 125, 25], "score": .99}]
        result, events = self._run_frames(
            [submit(500), submit(750), (_blank_survey_bgr(), receipt)],
            rating_rows=[[rating], []],
        )
        self.assertTrue(result)
        self.assertEqual([("capture",), ("click", 300, 200), ("capture",), ("click", 795, 572), ("capture",)], events)

    def test_submit_without_receipt_is_not_repeated_or_reported_successful(self):
        frame = _blank_survey_bgr()
        frame[545:605, 545:715] = (35, 10, 200)
        button = {"text": "提交问卷", "box": [590, 560, 80, 24], "score": .99}
        banner = {"text": "感谢您的参与，奖励将通过邮件发放", "box": [230, 180, 300, 24], "score": .99}
        result, events = self._run_frames([(frame, [banner, button])] * 8)
        self.assertFalse(result)
        self.assertEqual([("click", 630, 572)], [event for event in events if event[0] == "click"])

    def test_long_questionnaire_ends_on_submission_not_step_count(self):
        def frame(shade):
            image = _blank_survey_bgr()
            image[140:330, 200:900] = shade
            image[545:605, 545:715] = (35, 10, 200)
            return image

        images = [frame(240), frame(190)]
        next_button = {"text": "下一页", "box": [590, 560, 80, 24], "score": .99}
        submit = dict(next_button, text="提交问卷")
        receipt = {"text": "问卷已提交", "box": [400, 220, 125, 25], "score": .99}
        frames = [
            (images[i % 2], [dict(text=f"第 {i + 1} 页", box=[400, 180, 90, 20]), next_button])
            for i in range(125)
        ]
        frames += [(images[1], [submit]), (_blank_survey_bgr(), [receipt])]
        result, events = self._run_frames(frames)
        self.assertTrue(result)
        self.assertEqual(126, sum(event[0] == "click" for event in events))

    def test_unchanged_next_page_stops_without_submitting(self):
        frame = _blank_survey_bgr()
        frame[545:605, 545:715] = (35, 10, 200)
        next_button = {"text": "下一页", "box": [590, 560, 80, 24], "score": .99}
        result, events = self._run_frames([(frame, [next_button])] * 4)
        self.assertFalse(result)
        self.assertEqual(1, sum(event[0] == "click" for event in events))

    def test_interface_registers_manual_survey_task(self):
        interface = json.loads((ROOT / "interface.json").read_text(encoding="utf-8"))
        task = next(t for t in interface["task"] if t["name"] == "问卷调查")
        self.assertEqual("问卷调查", task["entry"])
        self.assertFalse(task["default_check"])
        pipeline = json.loads((ROOT / "resource/base/pipeline/问卷调查.json").read_text(encoding="utf-8"))
        self.assertIn("问卷_自动作答", pipeline)
        params = pipeline["问卷_自动作答"]["action"]["param"]
        self.assertEqual("SurveyAutoFill", params["custom_action"])
        self.assertNotIn("max_steps", params["custom_action_param"])


if __name__ == "__main__":
    unittest.main()
