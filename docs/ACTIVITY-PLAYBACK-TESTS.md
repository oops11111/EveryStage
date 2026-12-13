# 活动播控回归测试

在 Windows 仓库根目录执行。测试入口使用临时目录、内存中的界面控件和空视频输出，不连接投屏设备，不创建播出窗口，不播放媒体。

```powershell
dotnet build EveryStage.sln -c Release -warnaserror
if ($LASTEXITCODE) { throw 'Build failed' }
$old = $env:ES_SELFTEST_SUITE
try {
    $env:ES_SELFTEST_SUITE = 'activity'
    & 'src/Tests/EveryStage.WindowsSelfTests/bin/Release/net8.0-windows10.0.22621.0/win-x64/EveryStage.WindowsSelfTests.exe'
    if ($LASTEXITCODE) { throw 'Activity tests failed' }
} finally {
    $env:ES_SELFTEST_SUITE = $old
}
```

## 自动化断言

`ActivityPlaybackTests` 使用无视频表面的播放引擎，模拟请求获准后同步启动失败。测试直接注入完成通知，以检查队列和状态变化。完整 Windows 自测也执行本组 11 个场景，日志汇总为一行。

|场景|预期|
|---|---|
|保存快照后在原文件前插入项目|按原对象找回所在活动和新索引|
|删除快照对应项目|恢复原文件，退出原队列，不播放占据原位置的其他文件|
|拒绝新活动与独立文件请求|原活动和当前文件保持一致|
|手动下一项被拒绝|返回失败，索引不变|
|自动下一项被拒绝|只提示一次，不跨活动尝试|
|循环重播同步失败|保留失败状态，不覆盖成已完成|
|停留在最后画面|进入已完成和暂停状态|
|自动跨活动|跳过空活动，选择后续第一个可播放文件|
|关闭跨活动|留在当前活动末尾|
|手动下一项到达活动末尾|不跨活动|
|手动点选模式下收到完成通知|保持原项目|

## 设备验收

获准后用隔离双屏与临时媒体重复上述步骤。额外记录暂停位置、背景音乐、失败后等待时间和下一项首帧。检查文件重排后投屏回退的实际页码或时间，检查循环视频加载失败时错误提示是否保留。未进行这些操作时记录未测。
