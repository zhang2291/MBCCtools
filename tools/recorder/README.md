# MBCCtools 录制台 · C# / Avalonia 版 1.1

独立 Windows x64 程序。不打开浏览器，不启动 PowerShell 或 Python，包内附 .NET 10 运行时、MaaFramework 原生组件和中文 OCR 模型。无需手工把 adb.exe 加入 PATH。程序不改 MBCCtools 文件或仓库。

1. 完整解压，在文件夹内双击 **MBCCtools.Recorder.exe**。
2. 打开 MuMu，点「查找模拟器」。和 MFAAvalonia 一样，设备发现使用 MaaFramework 的 AdbDevice.Find；若找到多个，只选择用于录制的实例。只想看当前画面时点「查看画面」。
3. 点「开始录制」，接着在**录制台右侧画面**点游戏按钮。坐标按预览实际比例映射，黑边不算，不用 F8/F9。直接点击原 MuMu 窗口不会记录。
4. 停止后选一条步骤：框识别区域、裁模板或填 OCR 文字，设置成功和失败路线。支持导入先前录制台 v1 工程；保存不需要改动原文件。「试识别」使用 MaaFramework 的只读离线截图，不点模拟器。
5. 「检查并导出」生成 Pipeline v2 与模板 PNG 的资源包。缺少必填项会拦；循环、固定坐标和不可达节点仅提醒。审核后再手动合入原项目。

若 Maa 找不到设备，可先检查 MFAAvalonia 能否找到同一实例。在「高级」里可以选 MFAAvalonia 或模拟器已使用的 adb.exe（仍由 Maa 的指定 ADB 发现接口查找）。若 OCR 模型应与现有资源严格一致，可在「高级」里选项目根目录或 model/ocr。若提示本机 Maa DLL 加载失败，检查是否完整解压，以及 Microsoft Visual C++ x64 运行库是否存在。

详细按钮说明、资源放置、新建任务与接入旧任务的区别，见窗口中的「使用说明」或包内《维护指南》。新增「在项目找步骤」可以按任务入口跨文件搜索节点和匹配文字，打开定位到的节点后调整现有普通候选顺序和常用字段，并另存副本；它不是 MPE 的完整替代，也不会自动接线。

## 验证范围

- Avalonia 控件树与“新增步骤”实际界面事件通过 headless 测试；
- 用 MaaFramework 原生 Toolkit 和 Controller 桥接离线 ADB 测试端，执行了发现、连接、截图和点击调用；
- 用原生 MaaFramework 在固定截图上实测找图和中文 OCR 命中，不使用模拟的识别返回值；
- 回归覆盖点击/帧配对、点击失败不加步骤、画面缩放与黑边、501 步旧工程重开、失败分支和资源 ZIP；
- Windows x64 自包含发行已构建并检查 Win64 文件结构和原生组件。未连接实际 Windows/MuMu 的设备，不能据此断言每种 MuMu 安装都已实机兼容。

## 源码与第三方材料

/source 是项目源码。使用 .NET 10 SDK，可从该目录运行 `dotnet publish -c Release -p:RuntimeIdentifier=win-x64 -p:SelfContained=true`。依赖版本固定在 .csproj 中。

- Avalonia / Fluent 11.3.12，与当前 MFAAvalonia fork 所用版本相同。
- MaaFramework C# binding 5.10.0、原生运行时 5.12.3、代理资源包，均取自官方 NuGet。
- 中文模型来自 MaaCommonAssets 的 PP-OCRv4 Mobile，由 PaddleOCR 转换。详见 models/ocr 中的原始说明和许可证。
- 其他已附的许可证位于 licenses 目录。
