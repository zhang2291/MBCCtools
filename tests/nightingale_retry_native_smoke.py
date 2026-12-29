"""Offline native Maa replay: repeated failed row, then next row. No device."""
import json
import os
import subprocess
from pathlib import Path
import sys
from tempfile import TemporaryDirectory

import numpy as np
from PIL import Image
from maa.agent_client import AgentClient
from maa.controller import CustomController
from maa.resource import Resource
from maa.tasker import Tasker
from maa.toolkit import Toolkit

ROOT=Path(__file__).resolve().parents[1]
CHILD_ENTRY="夜莺助手_子任务入口"
RECOVER_HOME="夜莺助手_恢复首页"

FIRST="识别监管系统"
SECOND="识别新邮件"
HOME="夜莺助手_首页已确认"
BACK="夜莺助手_点击主菜单"
ENTRY1="关闭界面"
ENTRY2="领取邮件"


class OfflineController(CustomController):
    def __init__(self, frames):
        super().__init__()
        self.frames=frames
        self.screen="closed"
        self.clicks=[]
        self.first_count=0
        self.second_count=0

    def connect(self): return True
    def request_uuid(self): return "nightingale-offline-retry"
    def get_features(self): return 0
    def screencap(self): return self.frames[self.screen]
    def click(self,x,y):
        self.clicks.append(x)
        if x==205 and self.screen=="closed":
            self.screen="home"
            return True
        if x==201 and self.screen=="home":
            self.first_count+=1
            self.screen="blocked"
            return True
        if x==202 and self.screen=="home":
            self.second_count+=1
            self.screen="second"
            return True
        if x==203 and self.screen=="blocked":
            self.screen="home"
            return True
        if x==204 and self.screen=="second":
            self.screen="done"
            return True
        return False
    def swipe(self,*args):return False
    def start_app(self,*args):return False
    def stop_app(self,*args):return False
    def click_key(self,*args):return False
    def touch_down(self,*args):return False
    def touch_move(self,*args):return False
    def touch_up(self,*args):return False
    def input_text(self,*args):return False
    def key_down(self,*args):return False
    def key_up(self,*args):return False


def main():
    ng=json.loads((ROOT/"resource/base/pipeline/夜莺助手快捷任务跳转.json").read_text(encoding="utf-8"))
    with TemporaryDirectory(prefix="mbcc-nightingale-retry-",ignore_cleanup_errors=True) as temp:
        folder=Path(temp)
        (folder/"pipeline").mkdir()
        (folder/"image").mkdir()
        Toolkit.init_option(temp)
        rng=np.random.default_rng(8)
        frames={}
        for name in ("closed","home","blocked","second","done","never"):
            pattern=rng.integers(0,256,(18,18,3),dtype=np.uint8)
            Image.fromarray(pattern[:,:,::-1]).save(folder/"image"/(name+".png"))
            image=np.zeros((720,1280,3),dtype=np.uint8)
            image[4:22,4:22]=pattern
            frames[name]=image

        def reco(name):
            return {"type":"TemplateMatch","param":{"template":[name+".png"],"roi":[0,0,32,32],"threshold":[.99]}}

        def click(x):
            return {"type":"Click","param":{"target":[x,200,1,1]}}

        def node(name, action=None):
            return {"recognition":reco(name),"action":action or {"type":"DoNothing"}}

        bundle={
            "entry":{"next":["[JumpBack]"+FIRST,"[JumpBack]"+SECOND,"[JumpBack]助手模式入口点击","done"]},
            "助手模式入口点击":{**ng["助手模式入口点击"],"action":click(205)},
            "夜莺助手_面板打开":node("home"),
            "夜莺助手_入口按钮":node("closed"),
            FIRST:{**ng[FIRST],**node("home",click(201))},
            SECOND:{**ng[SECOND],**node("home",click(202))},
            ng[FIRST]["next"][0]:ng[ng[FIRST]["next"][0]],
            ng[SECOND]["next"][0]:ng[ng[SECOND]["next"][0]],
            CHILD_ENTRY:ng[CHILD_ENTRY],
            RECOVER_HOME:ng[RECOVER_HOME],
            HOME:node("home"),
            BACK:node("blocked",click(203)),
            "夜莺助手_关闭奖励":{"enabled":False},
            "夜莺助手_点击返回":{"enabled":False},
            # Child #1 cannot find expected page; child #2 succeeds and returns.
            ENTRY1:node("never"),
            ENTRY2:node("second",click(204)),
            "done":node("done"),
        }
        # Once the second row succeeds, done is a valid home state.
        # Use separate recovery recognition that accepts either home screenshot.
        bundle[HOME]["recognition"]["param"]["template"]=["home.png","done.png"]
        bundle[HOME]["recognition"]["param"]["threshold"]=[.99,.99]
        for n in bundle.values():
            n.update(timeout=150,rate_limit=10,pre_delay=0,post_delay=0,pre_wait_freezes=0,post_wait_freezes=0)
        (folder/"pipeline"/"flow.json").write_text(json.dumps(bundle,ensure_ascii=False),encoding="utf-8")
        res=Resource()
        assert res.post_bundle(str(folder)).wait().succeeded
        ctrl=OfflineController(frames)
        assert ctrl.post_connection().wait().succeeded
        client=AgentClient.create_tcp(0)
        assert client.bind(res)
        env=dict(os.environ,PYTHONUTF8="1")
        launcher="import sys;sys.path.insert(0,sys.argv[1]);import nightingale;from maa.agent.agent_server import AgentServer;AgentServer.start_up(sys.argv[2]);AgentServer.join();AgentServer.shut_down()"
        agent_log=folder/"agent.log"
        with agent_log.open("w+",encoding="utf-8") as stream:
            proc=subprocess.Popen([sys.executable,"-c",launcher,str(ROOT/"agent"),client.identifier],
                                  cwd=temp,env=env,stdout=stream,stderr=stream)
            try:
                assert client.connect()
                tasker=Tasker()
                tasker.bind(res,ctrl)
                assert tasker.inited
                result=tasker.post_task("entry").wait()
                assert result.succeeded, (result,ctrl.clicks)
                assert ctrl.clicks==[205,201,203,201,203,201,203,202,204],ctrl.clicks
                assert ctrl.first_count==3 and ctrl.second_count==1
                print("NATIVE_PASS: failed row tried exactly three times; next row completed")
            finally:
                client.disconnect()
                proc.terminate()
                try: proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()
                stream.seek(0)
                print(stream.read())


if __name__=="__main__":
    main()
