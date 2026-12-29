"""Offline Maa replay of Dark Realm stage progression; no device access."""
from pathlib import Path
from tempfile import TemporaryDirectory
import json
import numpy as np
from PIL import Image
from maa.controller import CustomController
from maa.resource import Resource
from maa.tasker import Tasker
from maa.toolkit import Toolkit

ROOT = Path(__file__).resolve().parents[1]
NODES = json.loads((ROOT / "resource/base/pipeline/暗域自动重开.json").read_text(encoding="utf8"))

def scenario():
    frames = []
    def add(node, *same):
        frames.append((node, same))
    for i in range(1, 4):
        p = f"暗域_情报{i}_"
        for n in range(1, 5):
            suffix = "" if n == 1 else f"_{n}"
            prep = p + "作战开始" + suffix
            if n == 1:
                add(prep)  # Simulate one ignored click; same preparation frame.
            add(prep)
            add(p + "开战确认" + suffix)
            add(p + "战斗内" + suffix)
            add(p + ("菜单重开" + suffix if n < 4 else "菜单放弃"))
        add(p + "确认放弃")
        add(p + "挑战失败")
        add(p + "返回主界面", p + "已回详情")
        if i < 3:
            add(f"暗域_情报{i+1}_点卡片", p + "已返回主界面")
    frames.append((None, ("暗域_情报3_已返回主界面",)))
    return frames

class SimController(CustomController):
    def __init__(self, frames, patterns, click_ids, stall=False):
        super().__init__()
        self.frames, self.patterns, self.click_ids = frames, patterns, click_ids
        self.clicks, self.at, self.stall = [], 0, stall
    def connect(self): return True
    def request_uuid(self): return "dark-realm-fixture"
    def get_features(self): return 0
    def screencap(self):
        image = np.zeros((720,1280,3), dtype=np.uint8)
        main, same = self.frames[self.at]
        for i, name in enumerate(([main] if main else []) + list(same)):
            x = 4+24*i
            image[4:20,x:x+16] = self.patterns[name]
        return image
    def click(self,x,y):
        name = self.click_ids.get(x)
        self.clicks.append(name)
        if name != self.frames[self.at][0]:
            return False
        if not self.stall:
            self.at += 1
        return True
    def click_key(self,*args): return True
    def start_app(self,*args): return False
    def stop_app(self,*args): return False
    def swipe(self,*args): return False
    def touch_down(self,*args): return False
    def touch_move(self,*args): return False
    def touch_up(self,*args): return False
    def input_text(self,*args): return False
    def key_down(self,*args): return False
    def key_up(self,*args): return False

def main():
    frames = scenario()
    with TemporaryDirectory(prefix="mbcc-anyu-native-",ignore_cleanup_errors=True) as d:
        folder=Path(d)
        (folder/"pipeline").mkdir()
        (folder/"image").mkdir()
        Toolkit.init_option(d)
        patterns, overrides, click_ids = {}, {}, {}
        names = sorted({name for main, same in frames for name in (main,*same) if name})
        rng=np.random.default_rng(123)
        for i,name in enumerate(names):
            pixel = rng.integers(0,256,(16,16),dtype=np.uint8)
            patterns[name] = np.repeat(pixel[:,:,None],3,axis=2)
            img=f"state-{i}.png"
            Image.fromarray(pixel).convert("RGB").save(folder/"image"/img)
            override={"recognition":{"type":"TemplateMatch","param":{"template":[img],"roi":[0,0,80,28],"threshold":[0.99]}}}
            if NODES[name]["action"]["type"]=="Click":
                x=200+i
                click_ids[x]=name
                override["action"]={"type":"Click","param":{"target":[x,200,1,1]}}
            overrides[name]=override
        # Simulate the already tested card/formation selection without replaying
        # unrelated buff dialogs. Do not replace any of the four fight phases.
        for i in (2,3):
            overrides[f"暗域_情报{i}_点卡片"]["next"]=[f"暗域_情报{i}_作战开始"]
        overrides["暗域_记录运行"]={"action":{"type":"DoNothing"},"next":[]}
        for name, node in NODES.items():
            opts=overrides.setdefault(name,{})
            opts.update(pre_delay=0,post_delay=0,pre_wait_freezes=0,post_wait_freezes=0,timeout=100,rate_limit=10)
        bundle = dict(NODES)
        for node in NODES.values():
            for edge in (*node.get("next", []), *node.get("on_error", [])):
                name = edge.removeprefix("[JumpBack]")
                bundle.setdefault(name, {"enabled": False})
        (folder/"pipeline"/"test.json").write_text(json.dumps(bundle,ensure_ascii=False),encoding="utf8")
        for stall in (False,True):
            resource=Resource()
            assert resource.post_bundle(str(folder)).wait().succeeded
            ctl=SimController(frames,patterns,click_ids,stall)
            assert ctl.post_connection().wait().succeeded
            tasker=Tasker(); tasker.bind(resource,ctl)
            job=tasker.post_task("暗域_情报1_作战开始",overrides).wait()
            if stall:
                assert job.status.failed and ctl.clicks == [frames[0][0]]*3, (job.status,ctl.clicks)
            else:
                assert job.status.succeeded and ctl.at==len(frames)-1, (job.status,ctl.at,ctl.clicks)
                assert ctl.clicks == [name for name,_ in frames if name], ctl.clicks
        print("PASS: Maa native 3x4 confirmed entries, 9 restarts, 3 confirmed abandons; three stuck clicks fail.")
if __name__=="__main__":
    main()
