# 设备重连与信号源切换回归

## 无输出自动化

在 Windows 仓库根目录执行。此入口只测试内存中的请求与应答，不启动发现服务、媒体设备、显示器或 Office。

```powershell
dotnet build EveryStage.sln -c Release -warnaserror
if ($LASTEXITCODE) { throw 'Build failed' }
$old = $env:ES_SELFTEST_SUITE
try {
    $env:ES_SELFTEST_SUITE = 'cast-replies'
    & 'src/Tests/EveryStage.WindowsSelfTests/bin/Release/net8.0-windows10.0.22621.0/win-x64/EveryStage.WindowsSelfTests.exe'
    if ($LASTEXITCODE) { throw 'Cast reply tests failed' }
} finally {
    $env:ES_SELFTEST_SUITE = $old
}
```

正常 Windows 自测也会执行此项。检查同消息号不同设备、同设备新请求、旧回调晚到、撤回后的旧答复。新请求在获得最终答复前只能返回等待，旧请求结束不得修改新答复。

## 控制器与实机验收

完整 Windows 套件中的 `TestDeviceCastControllerFlow` 使用测试接收器及真实 VideoSurface。缺少 GPU 视频处理能力时会跳过。新增重复投屏、同设备重连启动失败及本地恢复检查。模拟结果不能验证现场音画。

以下操作仅限允许输出的隔离环境。准备扩展屏、两台测试投屏机 A/B 和可区分的临时本地文件。每项同时记录终端、投屏机、扩展屏、声音及日志，保留测试前的设置。

|操作|预期|
|---|---|
|本地暂停在可辨认的位置，A 接管后再点一次投屏，然后回退|只接管一次，回到原文件、位置和暂停状态|
|A 在播出时同设备重连，再回退|无需替换确认，重连后仍在播出，回退点不变|
|在测试接收器中分别让启动和接入播出画面失败|只返回一次最终失败，释放新接收器及预览画布。此前是本地文件则恢复，此前闲置则返回闲置|
|A 在预览时重连失败|本地输出不受影响，失败连接不占用预览画布|
|B 请求接管 A，分别接受、拒绝、撤回、停止 A，或在决定期间改变输出角色或显示器|仅有效的接受可以替换 A。B 首先进入静音预览，失效的请求不能接管|
|A 触发超时或持续解码失败，随后重新连接|恢复本地或闲置，旧接收器被释放，新会话重新统计帧数|
|恢复文件失败后点击重试，再分别在停止、本地接管或新一次失败后点击旧重试|仅当前恢复点能生效。旧按钮不能启动播放或替另一份文件重试|
|已解码首帧后停止更新，保持连接|在停帧阈值后显示中断，后续新帧清除提示。尚无首帧的连接按启动中处理|

结束后停止临时信号并还原测试前的设置。未获现场许可时只运行无输出测试，其余项目记录未测。
