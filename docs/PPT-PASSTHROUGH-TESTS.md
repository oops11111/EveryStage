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

## Office 故障与放映切换回归

2026-12-13 对 `1a3da47` 的复审用模拟对象复现了 D1–D6。修复后 [OfficeFailureTests.cs](../src/Tests/EveryStage.WindowsSelfTests/OfficeFailureTests.cs) 在上述专项和 Windows 全套中均会运行。本地 Release 构建、41 项核心测试和连续 5 轮专项均已通过。表内“通过”仅指内存模拟或未显示的控件测试，无法替代真实 Office 及现场输出。

|用例|注入或操作|断言与本地结果|
|---|---|---|
|D1、D6|读取 Saved 时抛异常，或者缺少保存回调、回调抛异常、操作者取消|没有调用文档关闭，保留同一编辑会话，重试能保存并关闭一次。通过|
|D2|保存时抛异常，或 Save 返回后修改仍未保存|不丢弃、不报告关闭，保留编辑器并支持重试。另测明确选择丢弃。通过|
|D3|应用不属于本会话，或无法确认剩余文档数|只有进程归属明确且剩余文档为零时允许请求退出。通过|
|D4|释放最后一个编辑器，在保存提示尚未答复时请求退出|等待已开始的关闭任务，选择取消可阻止退出，重试成功。通过|
|D5|获取放映状态时暂忙一次，下一次返回第 4 页，再模拟明确结束|暂忙不推进活动，恢复后仍 Ready，确认结束后才进入 Ended。通过|
|R1、R2|预开下一份直通文稿并按新起始页接管，模拟切走正在运行的直通放映|预开不启动放映，切走时请求 Office 结束放映一次。通过|
|R3|内存输出端收到放映结束通知，完成动作为黑屏|终端解除直通，释放会话并切回图像层。通过|
|R4|分别提供零个、两个、一个候选窗口|仅接受唯一候选。通过。当前版本的窗口确认条件见下节|

本轮操作变化如下。

- “预热下一份文稿”只打开文稿，实际放映在 Take 时启动。旧设置键保留。切走直通内容后仅记录页码，不能恢复到动画步骤或内嵌媒体的原时间点。
- 直通没有可保留的末帧。结束时先回到黑色图像层，再执行黑屏、主视觉或下一项。当前版本已移除采集式放映，无法确认观众窗口时停止本次放映并尝试静态幻灯片。
- 退出会先停止播控。保存未确认、取消或超时会中止程序退出，已经停止的播放不会自动恢复。Office 归属不明或无响应时不强制结束进程，需核对残留实例。

## 2026-12-15 直通窗口识别复测

故障机日志显示 WPS 12.1.0.29670 完成预热后，在获取观众窗口时等待约 5 秒，随后记录 `passthrough_fallback_static`。原日志没有记录句柄值、窗口归属和屏幕位置，无法区分这些原因。

1. 在隔离的双屏电脑使用扩展显示。记录终端机的完整版本、WPS 版本和两屏的分辨率及缩放比例。使用临时测试稿，在第一页标出“观众画面”，备注中标出“仅演讲者可见”，第二页加入单击动画。不要在使用中的大屏测试。
2. 在“输出与播放”启用 PPT 直通模式，首选 WPS。文件放映方式明确选择“本地直通”。先预览，再上屏。记录大屏是否播放动画、操作屏是否显示演讲者视图，分开判断两项结果。演讲者视图未被激活时，用终端机按钮重试。
3. 检查同一时段的 `%ProgramData%\EveryStage\logs\documents\documents-YYYYMMDD.log`。成功启动记录 `show_started` 及窗口来源。另看 `presenter_activated` 或 `presenter_not_activated`。出现 `show_window_unresolved` 时保留这条记录、`passthrough_fallback_static` 和之前的 `opened`。可遮掉文件路径。日志不能替代对大屏内容的检查。
4. 再测两个目录下的同名文稿、同分辨率双屏、混合缩放、窗口延迟创建。任一时刻备注、控制窗口或其他文稿出现在观众屏都算失败。结束后恢复测试前的设置。

实现先查放映返回对象，再查 WPS 的[当前文稿放映窗口](https://open.wps.cn/documents/app-integration-dev/wps365/client/wpsoffice/jsapi/wpp/Presentation/member/SlideShowWindow)和[放映窗口集合](https://open.wps.cn/documents/app-integration-dev/wps365/client/wpsoffice/jsapi/wpp/SlideShowWindow/obj)。集合需完整路径唯一匹配。未获得有效句柄时，补充检查已在指定扩展屏上的新窗口，要求放映状态可读、窗口特征符合、候选唯一且连续两次匹配。不能仅凭窗口大小选择；WPS 12.8 的 Qt 放映窗（`Qt5QWindowIcon`）在候选唯一且 COM 放映几何与扩展屏一致时可确认，几何不一致或候选不唯一仍拒绝。

本地 `passthrough` 套件覆盖替身对象、进程路径匹配、窗口筛选、预热互斥和暂忙重试。另用左侧扩展屏坐标 `(-2560, 0, 2560, 1440)` 模拟 Qt 窗口延迟激活，验证只凭位置不能认定观众窗口、唯一 Qt 窗口加 COM 几何一致可确认、超时后的前台切换不能作为激活证据。真实 WPS 窗口创建、激活与大屏画面均需另行验收。

### WPS 演讲者视图单独验收

2026-12-15 的故障机日志 `documents-2.log` 记录了 WPS 12.1.0.29670 的 3 次直通启动、8 次 `accepted=True`、4 次 `presenter_not_activated`，未记录 `presenter_activated`。旧日志缺少候选窗口和前台状态，无法区分未创建、识别失败或前台激活被拒绝。17:45:12 另有一次扩展屏位置匹配但激活未匹配，随后降级静态播放。

本地兼容版 `0.9.1+eb3a8c8.local-wps-presenter-v2.f625e2f0a82b13a161` 采用工作区源码构建。Release 零警告、零错误，核心 41 项通过，`passthrough` 连续 5 轮通过，`file-settings`、`activity` 和 `document-bounds` 均通过。没有在本机启动 WPS 或投放内容。以下实机步骤待验证。

2026-12-16 最新头构建、兼容模式开启的实机日志（WPS 12.8.2.18913，扩展屏在左 `(-2560, 0, 2560, 1440)`）：兼容模式轮次 `visiblePresenterDocument=True`，仍 `presenter_not_activated status=NotFound windows=0`，`liveCommand` 恒为 `no-menu`，WPS 未创建演讲者窗口。同日志 5 次直通启动有 3 次观众窗口未确认而降级静态，均为唯一 `Qt5QWindowIcon` 窗口精确覆盖扩展屏、COM 几何一致、激活观察未命中；其后已按上节规则放宽确认，并给 `no-menu` 与 `presenter_not_activated` 增加探测诊断。WPS 自身「显示演讲者视图/放映到」设置是否开启仍待手动核对。

同日后续日志（兼容模式开）探测证实 WPS 放映弹出菜单 14 个控件无演讲者项，过滤前窗口清单无演讲者窗、编辑器框隐藏；用户确认 WPS 演讲者模式已勾选，COM `Run()` 仍不建窗。兼容模式其后按外部调用配方对齐：应用先设可见、文稿带窗口可写打开、`ShowPresenterView` 先写布尔 `true`，放映结束隐藏应用。2026-12-16 真机确认演讲者窗已出、观众屏干净、托盘退出正常，兼容模式改默认开启。

本项只在允许切换大屏的隔离双屏环境下执行。直通画面、演讲者视图分别记录结果。测试前记录原设置，测试后恢复。

1. 使用上一步的两页测试稿，从 WPS 的「放映」菜单检查「显示演讲者视图」和「放映到」的目标屏，按 [WPS 双屏说明](https://helpdesk.wps.cn/detail?art_index=0&id=3108&module_title=%E6%90%9C%E7%B4%A2) 确认 WPS 自身可以显示两窗。退出测试放映。
2. 在「设置 → 输出与播放 → PPT 直通模式」选择 WPS，「WPS 演讲者兼容模式」保持默认开启。从终端机直通上屏，等待 8 秒。记录操作屏有无出现 WPS 的下一页、备注和计时。查看大屏是否始终只有幻灯片。仅看到大屏画面不能判定此项通过。
3. 翻到第 2 页，将 WPS 的演讲者窗口最小化，再点击 EveryStage 的「演讲者视图」。期望恢复原窗口、页码和动画位置不变。记录是否另开了放映或切回了第 1 页。
4. 记录终端机的提示。停止本次放映，关闭测试副本，再关闭「WPS 演讲者兼容模式」对照重复第 2、3 步，确认关闭后直通仍可用但无演讲者视图。分别记录两次上屏耗时、窗口位置、页码，以及有无短暂露出编辑界面。该模式跳过 WPS 活动预热，上屏时才以可见的 WPS 窗口打开文稿。若观众屏露出编辑界面或备注，请停止测试并记录失败。测后恢复兼容模式开启。
5. 记录 `wps_presenter_document`、`show_started`、`presenter_requested` 和最终激活结果。若发生降级，保留 `show_window_unresolved` 与降级原因。日志可遮盖文件路径。停止测试放映，确认测试稿未改动，恢复原设置。

| 日志字段 | 能够证明的事实 |
| --- | --- |
| `wps_presenter_document` / `visiblePresenterDocument=True` | 此次 WPS 打开请求使用了可见应用与带窗口的[打开参数](https://open.wps.cn/documents/app-integration-dev/wps365/client/wpsoffice/jsapi/wpp/Presentations/member/Open)。实际窗口仍需观察。 |
| `presenterRequested=True` 或 `accepted=True` | [ShowPresenterView](https://open.wps.cn/documents/app-integration-dev/wps365/client/wpsoffice/jsapi/wpp/SlideShowSettings/member/ShowPresenterView) 设置已读回。不能据此判断窗口已经出现。 |
| `manual=False` / `manual=True` | 本次调用由自动流程或手动点击发起。 |
| `liveCommand=executed` | 尝试执行了一次当前放映中匹配的 [WPS 内置按钮命令](https://open.wps.cn/documents/app-integration-dev/wps365/client/wpsoffice/jsapi/kso/CommandBarButton/obj)。仍需确认窗口。 |
| `no-menu` / `unavailable-…` | 当前版本未找到匹配的菜单项，或接口调用不可用。`no-menu` 后附 CommandBars 探测结果（条数、各菜单名缺失或控件文案），用于区分接口缺失与文案未知。没有发送快捷键或重启放映。 |
| `other-show` / `ambiguous` / `disabled-or-on` | 无法唯一匹配当前放映或指令，或者按钮已开启、不可用，未执行菜单动作。 |
| `status=NotFound` / `Ambiguous` | 没找到可激活的窗口，或者窗口归属、位置存在歧义。诊断附过滤前套件窗口清单（进程、类名、位置、可见状态），用于区分未创建与被过滤。 |
| `status=UnsafeDisplay` / `FocusDenied` | 无法安全区分两块屏幕或观众窗口已失效，或者窗口已找到但没有成功切到前台。 |
| `presenter_activated` | 找到候选窗口且它处于前台。最后仍要人工核对备注与观众画面。 |

## 隔离环境实机验收

以下项目本次均**未测**。现场仅允许界面检查。须另用获准输出的测试电脑、扩展屏与独立音频设备。使用临时活动和自制副本，不使用用户项目。准备两份有醒目页码的 PPT，其中一份含首屏自动播放的声音、视频及定时翻页。分别记录 PowerPoint 和 WPS 的版本、测试设置、屏幕缩放和音频去向。预热检查须在隔离环境中进行，同时验证 Office 自身是否产生可见窗口和声音。

|编号|步骤|期望与记录|
|---|---|---|
|M01|在顺序活动第一项播放期间观察下一份含自动媒体的 PPT，等待超过其首屏时长，再 Take|记录 Take 前声音、焦点、页码和大屏是否改变，以及 Take 后首帧。任何提前出声或上屏均记为失败|
|M02|在打开中立即 Take，再分别在打开中停止、换活动、切到设备来投|有效请求只启动一次。已取消的放映不能重新出现|
|M03|同一文件先设 1–3 页不循环，后设 4–8 页循环。分别从头、从当前位置 Take|记录首尾页、循环、暂停及演讲者视图焦点。检查两种 Take 的起点|
|M04|正常结束放映，再用独立测试实例模拟演示程序退出或断屏|记录结束通知与降级提示，检查旧窗口、空画面和错误的播放状态|
|M05|本地播放中黑场，分别在渐变中及全黑时切设备，最后退出设备|设备接管后遮罩消失，黑场按钮禁用。记录设备声音及本地恢复后的音量|
|M06|直通和本地黑场时分别停止输出。全局急停需另行确认测试环境|逐帧检查停止时有无原画闪回，记录声音、两个预览窗和下次输出状态|
|M07|在隔离账户打开另一个临时文档，再让终端打开受保护文稿、无效文稿和正常文稿|其他文档、编辑状态和进程保持完好。记录每个 Office 实例的进程号和启动时间，核对残留实例|
|M08|在临时副本中编辑 Word 或 PPT，分别触发保存失败、取消另存、关闭提示、重试保存和退出等待超时|失败时文稿和修改仍在，未选择丢弃时不关闭文档。检查托盘仍可用，重试保存后核对文件内容|
|M09|设置直通自然结束后停留、黑屏、回主视觉或下一项，分别测试自然结束与手动结束|确认终端已收回画面，停留或手动结束时显示黑底，不露桌面或演讲者备注|
|M10|两块同分辨率屏幕，用有醒目标记的演讲者备注和不同套件测试直通|记录是否确认观众窗口、是否回退及回退路径。任何演讲者备注上屏均记失败|

## 证据与恢复

1. 记录 Git SHA、Actions 链接、产物名、安装路径、应用版本及 `Get-FileHash -Algorithm SHA256` 结果。来源不明时不得归属于某个提交。
2. 每个用例记录实际步骤、期望、实测结果、通过／失败／未测／阻塞、截图或日志路径。设备缺失时具体注明受影响用例。自动化结果不能替代实机观察。
3. 停止测试内容，恢复原主题、预热、热键、显示和音频设置，核对原有文件。仅清理本轮创建的临时数据。
