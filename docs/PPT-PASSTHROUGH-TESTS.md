# PPT 直通放映、黑场与停止输出回归测试

适用于 EveryStage Terminal。首次验证基线为 `main@a72c358` 加本次改动，日期为 2026-12-13。每次复测记录实际提交和安装包来源。旧版 PR #18 的安装包与本次验证分开归档。

## 本地自动化

在 Windows 上用 .NET 8 和 PowerShell 运行。首次构建先执行 `dotnet restore EveryStage.sln`。专项入口在音频、网络和操作界面测试之前返回。若要保持现场安静，仅在包含该入口的版本上执行以下命令。

```powershell
$ErrorActionPreference = 'Stop'
dotnet build EveryStage.sln -c Release --no-restore -warnaserror -m:1 -nr:false
if ($LASTEXITCODE) { throw 'Release build failed' }
& ./src/Tests/EveryStage.CoreSelfTests/bin/Release/net8.0/EveryStage.CoreSelfTests.exe
if ($LASTEXITCODE) { throw 'Core tests failed' }
$previous = $env:ES_SELFTEST_SUITE
try {
    $env:ES_SELFTEST_SUITE = 'passthrough'
    foreach ($round in 1..5) {
        & ./src/Tests/EveryStage.WindowsSelfTests/bin/Release/net8.0-windows10.0.22621.0/win-x64/EveryStage.WindowsSelfTests.exe
        if ($LASTEXITCODE) { throw "Passthrough tests failed in round $round" }
    }
} finally {
    $env:ES_SELFTEST_SUITE = $previous
}
```

首次本地结果为 Release 构建 0 警告、0 错误，核心自测 41 项通过，专项连续 5 轮通过。未运行本地完整 Windows 套件。CI 的 Windows 全套测试也会执行 [PassthroughTests.cs](../src/Tests/EveryStage.WindowsSelfTests/PassthroughTests.cs)。CI 结论以对应提交的 Actions 运行记录为准。

|用例|构造条件|期望及本地结果|
|---|---|---|
|A01 预热开关|遍历总开关、文档预热和下一份放映预热的 8 种组合|两个入口分别受总开关与各自选项控制。通过|
|A02 并发|模拟文档打开延迟，预热和 Take 同时等待，启动中取消预热|启动一次，双方都等待启动结束，Take 仍可成功。通过|
|A03 停止|分别在打开和验证期间令请求失效|过期请求不能启动放映。通过|
|A04 超时|两个等待者共享一次启动超时|两个调用都报告失败，无虚假就绪。通过|
|A05 会话|未打开文稿，重复申请同一路径，修改页段与循环，另申请不同套件及采集模式|可共享的会话使用新设置，其他会话隔离，全部引用释放。通过|
|A06 停止顺序|空输出对象，模拟同步 Idle、嵌套停止和停止异常|先请求遮罩，再停止来源，最后仅复位一次。通过|

## 隔离环境实机验收

以下项目本次均**未测**。现场仅允许界面检查。须另用获准输出的测试电脑、扩展屏与独立音频设备。使用临时活动和自制副本，不使用用户项目。准备两份有醒目页码的 PPT，其中一份含首屏自动播放的声音、视频及定时翻页。分别记录 PowerPoint 和 WPS 的版本、测试设置、屏幕缩放和音频去向。预热检查须在隔离环境中进行，Office 自身可能提前播放媒体。

|编号|步骤|期望与记录|
|---|---|---|
|M01|在顺序活动第一项播放期间观察下一份含自动媒体的 PPT，等待超过其首屏时长，再 Take|记录 Take 前声音、焦点、页码和大屏是否改变，以及 Take 后首帧。任何提前出声或上屏均记为失败|
|M02|在打开中立即 Take，再分别在打开中停止、换活动、切到设备来投|有效请求只启动一次。已取消的放映不能重新出现|
|M03|同一文件先设 1–3 页不循环，后设 4–8 页循环。分别从头、从当前位置 Take|记录首尾页、循环、暂停及演讲者视图焦点。检查两种 Take 的起点|
|M04|正常结束放映，再用独立测试实例模拟演示程序退出或断屏|记录结束通知与降级提示，检查旧窗口、空画面和错误的播放状态|
|M05|本地播放中黑场，分别在渐变中及全黑时切设备，最后退出设备|设备接管后遮罩消失，黑场按钮禁用。记录设备声音及本地恢复后的音量|
|M06|直通和本地黑场时分别停止输出。全局急停需另行确认测试环境|逐帧检查停止时有无原画闪回，记录声音、两个预览窗和下次输出状态|
|M07|在隔离账户打开另一个临时文档，再让终端打开受保护文稿、无效文稿和正常文稿|其他文档、编辑状态和进程保持完好。记录每个 Office 实例的进程号和启动时间，核对残留实例|

## 证据与恢复

1. 记录 Git SHA、Actions 链接、产物名、安装路径、应用版本及 `Get-FileHash -Algorithm SHA256` 结果。来源不明时不得归属于某个提交。
2. 每个用例记录实际步骤、期望、实测结果、通过／失败／未测／阻塞、截图或日志路径。设备缺失时具体注明受影响用例。自动化结果不能替代实机观察。
3. 停止测试内容，恢复原主题、预热、热键、显示和音频设置，核对原有文件。仅清理本轮创建的临时数据。
