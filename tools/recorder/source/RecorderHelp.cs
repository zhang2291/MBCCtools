using System.Text.Json;

namespace MBCCtools.Recorder;
internal static class RecorderHelp
{
    internal static string NormalizedEntry(string? entry)
    {
        var value=entry?.Trim()??"";
        return string.IsNullOrWhiteSpace(value)||value.IndexOfAny(['\r','\n','/','\\',':'])>=0?"录制_领取奖励":value;
    }
    internal static string TaskSnippet(string? entry)
    {
        var id=NormalizedEntry(entry);
        return JsonSerializer.Serialize(new {name=id,entry=id,resource=new[]{"官服"},default_check=false}, Project.Json);
    }
    internal const string Use = """
【录制】
查找模拟器：找到 MuMu 等已连接设备；多台时先选目标。
仅预览：看设备画面，不点击游戏、不新增步骤。
开始／停止录制：只在录制台右侧画面点，实际点击成功才加一步。停止后点左栏选步骤。

【改单步】
改点击点：绿点决定固定坐标；不会点击游戏。
画识别范围（蓝框）：限制到哪里找字或找图，不是点击区。
裁模板（黄框）：保存一小块用于找图。只出现一次的有辨识度图案更适合做模板。
补这帧：只用当前设备画面替换选中步骤的截图，保留能对应的标记。
导入截图：从文件替换截图，没选步骤时会新建一步；不操作游戏。
清除：只清除当前选的蓝框、黄框或绿点。
试识别：用 MaaFramework 在这张存图上检查命中，不点游戏。
添加／上移／删除：添加空步骤；改默认顺序；删除会清除指向它的分支。

【保存和修改】
打开／保存录制工程：保存截图、标记、顺序，供以后继续改，不是游戏的资源包。
在项目找步骤：只选一次 MBCCtools 项目，之后按任务、节点名或按钮文字定位。跨文件查找并告诉你从入口怎么走到它；仅改常用字段，另存副本。
检查并导出：生成 Pipeline v2 JSON 和用到的模板 PNG，不写入 MBCCtools。
""";
    internal static string ImportGuide(string? entry,bool images=true,string? root=null)
    {
        var id=NormalizedEntry(entry);
        var folder=string.IsNullOrWhiteSpace(root)?"<MBCCtools>":root;
        return $"""
把 ZIP 解压到临时目录。检查过后，将：
pipeline/{id}.json
  → {folder}/resource/base/pipeline/{id}.json
{(images?$"image/{id}/ 下的模板 → {folder}/resource/base/image/{id}/（保留相对路径）":"这次没有图像模板，不需要复制 image 文件。")}

• 如果想多一个独立任务：把「复制任务条目」得到的对象加入根目录 interface.json 的 task 数组，资源选「官服」。不要用它替换整个 interface.json。
• 如果要接到已有流程：找到原来「上一步 → 旧下一步」那条普通 next。在你审阅的副本里把这一项改为「{id}」，让录制片段正常结尾的 next 指回「旧下一步」。不要把录制片段的所有失败出口都接回主线。
• 如果原 next 有多个候选，保持其余项及顺序；不要直接用默认直通的录制入口替换一个有识别条件的候选，否则它会先命中并挡住后面的候选。复杂的 [JumpBack]、锚点、跨文件改线，可在 MPE 查看全图后处理。
• 如果只是改已有节点：用「修改已有 Pipeline」另存、先比较差异，再替换原文件。不要在 resource/base/pipeline 同时放原文件和同节点名副本。

本工具保持独立。以后可在 MBCCtools「开发工具」加启动入口，不必把录制或编辑组件塞进主界面。
""";
    }
}
