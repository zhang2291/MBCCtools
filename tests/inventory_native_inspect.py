import argparse
import importlib.util
import sys
from pathlib import Path
import tempfile
import time
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/'agent'))
from unittest.mock import patch
from maa.agent.agent_server import AgentServer
with patch.object(AgentServer, 'custom_action', side_effect=lambda name: lambda cls: cls):
    import inventory
from maa.library import Library
import maa
Library.open(Path(maa.__file__).parent / 'bin', agent_server=False)
from maa.controller import CustomController
from maa.custom_action import CustomAction
from maa.resource import Resource
from maa.tasker import Tasker
from maa.toolkit import Toolkit
import numpy as np
from PIL import Image

parser = argparse.ArgumentParser(description="Compare inventory recognition on saved game screenshots.")
parser.add_argument('--baseline', type=Path, help='Optional earlier inventory.py to compare instead of individual template calls.')
parser.add_argument('screenshots', nargs='+', type=Path, help='Saved screenshots. Use consum in filenames for the consumables category.')
args = parser.parse_args()


class Offline(CustomController):
    def connect(self): return True
    def request_uuid(self): return 'inventory-offline'
    def get_features(self): return 0
    def screencap(self): return image
    def click(self,*a): raise AssertionError('read only')
    def swipe(self,*a): return True
    def start_app(self,*a): return False
    def stop_app(self,*a): return False
    def touch_down(self,*a): return False
    def touch_move(self,*a): return False
    def touch_up(self,*a): return False
    def click_key(self,*a): return False
    def input_text(self,*a): return False
    def key_down(self,*a): return False
    def key_up(self,*a): return False


def reference_match_card(context, image, category, catalog, roi):
    candidates = []
    for entry in catalog:
        if entry['category'] != category:
            continue
        detail = context.run_recognition_direct(inventory.JRecognitionType.TemplateMatch,
            inventory.JTemplateMatch(template=[entry['template']], roi=roi,
                                    threshold=[entry.get('threshold', .88)]), image)
        for match in inventory._results(detail):
            score = float(getattr(match, 'score', 0))
            if score >= entry.get('threshold', .88) and inventory._color_matches(image, match, entry['template']):
                candidates.append((score, entry))
    candidates.sort(key=lambda pair: pair[0], reverse=True)
    return candidates


class CountingContext:
    def __init__(self, context):
        self.context = context
        self.calls = 0
        self.templates = 0

    def __getattr__(self, name):
        return getattr(self.context, name)

    def run_recognition_direct(self, *args):
        self.calls += 1
        detail = self.context.run_recognition_direct(*args)
        if args[0] == inventory.JRecognitionType.Or:
            self.templates += len(getattr(getattr(detail, 'best_result', None), 'sub_results', []))
        elif args[0] == inventory.JRecognitionType.TemplateMatch:
            self.templates += len(args[1].template)
        return detail


baseline = reference_match_card
if args.baseline:
    spec = importlib.util.spec_from_file_location('inventory_baseline', args.baseline)
    previous = importlib.util.module_from_spec(spec)
    with patch.object(AgentServer, 'custom_action', side_effect=lambda name: lambda cls: cls):
        spec.loader.exec_module(previous)
    previous.ROOT = inventory.ROOT
    baseline = previous._match_card


comparison_failures = []


class Inspect(CustomAction):
    def run(self,ctx,argv):
        print('TITLE',[(r.text,r.score) for r in inventory._ocr(ctx,image,[260,75,420,80])])
        print('CARDS',inventory._cards(ctx,image))
        inventory.InventoryBegin().run(None, None)
        category = '消耗品' if 'consum' in str(path) else '道具'

        def scan(matcher):
            counted = CountingContext(ctx)
            output = dict(items={}, unknown={})
            candidates_by_card = []

            def record_candidates(context, image, category, catalog, roi):
                candidates = matcher(context, image, category, catalog, roi)
                candidates_by_card.append((roi, [(score, entry['id']) for score, entry in candidates]))
                return candidates

            started = time.perf_counter()
            with patch.object(inventory, '_match_card', record_candidates):
                inventory._scan_page(counted, image, category, inventory._catalog(), output, 0)
            return output, counted.calls, time.perf_counter()-started, counted.templates, candidates_by_card

        reference = scan(baseline)
        optimized = scan(inventory._match_card)
        if reference[0] != optimized[0] or reference[4] != optimized[4]:
            comparison_failures.append(
                f'识别结果不一致: {path}\nREFERENCE {reference[0]} {reference[4]}\nOPTIMIZED {optimized[0]} {optimized[4]}'
            )
        print('MATCHED',[(i['name'],i['quantity']) for i in optimized[0]['items'].values()], 'UNKNOWN',len(optimized[0]['unknown']))
        print(f'PERFORMANCE reference={reference[2]:.3f}s/{reference[1]} calls optimized={optimized[2]:.3f}s/{optimized[1]} calls')
        print(f'TEMPLATE_CHECKS {reference[3]} {optimized[3]}')
        print('MONEY',inventory._number(ctx,image,[866,30,93,37]),inventory._number(ctx,image,[1012,30,114,37]))
        return True
with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp:
    Toolkit.init_option(temp)
    import os
    os.environ['MBCC_DATA_DIR'] = temp
    resource=Resource()
    assert resource.post_bundle(str(inventory.ROOT/'resource/base')).wait().succeeded
    resource.register_custom_action('InventoryInspect',Inspect())
    controller=Offline()
    controller.post_connection().wait()
    tasker=Tasker()
    tasker.bind(resource,controller)
    for path in args.screenshots:
        image=np.array(Image.open(path).convert('RGB').resize((1280,720)))[:,:,::-1].copy()
        print('IMAGE',path)
        assert tasker.post_task('InventoryInspect',{'InventoryInspect':{'action':'Custom','custom_action':'InventoryInspect'}}).wait().succeeded
    if comparison_failures:
        raise AssertionError('\n'.join(comparison_failures))


