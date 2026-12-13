# 文件页与设置页回归

## 文件和音频

文件页只显示全部、图片、视频和文档。主工具栏下直接显示素材网格，底部保留跨页的背景音乐条和歌单。单独拖入音频或混合导入时，音频进入歌单，其余文件进入素材库。历史音频记录不会被迁移或删除，不再在文件网格中展示。旧版文件页播放器的单独组件测试不能证明文件页仍加载该组件。

## 配色和设置

原有 Light、Dark、Tech 设置值分别对应冰川白、石墨黑、舞台蓝。跟随系统保留为自动选项。Windows 高对比度优先。监看区使用独立深色底，预览、播出和危险操作保留独立的状态色。

1. 依次切换三个主题，再回到跟随系统。检查左侧导航、文件分类、搜索框、设置分区选中态、卡片勾选与文字对比度。
2. 打开外观页，确认不会枚举音频设备。打开输出与播放，确认首次后台读取结束前页面仍可操作。多次刷新应合用同一次读取，不能覆盖现有设备选择或触发保存。打开诊断才统计日志。
3. 切换文件和设置页面，检查网格没有顶部音频框，背景音乐条和歌单可见。小窗允许纵向滚动。检查高 DPI、系统高对比度和设备离线场景。

## 定向测试

在当前版本构建成功后运行以下 Windows 测试，使用临时目录与模拟音频端点。不要将筛选变量用于缺少该入口的旧版本。

```powershell
dotnet build EveryStage.sln -c Release -warnaserror
if ($LASTEXITCODE) { throw '构建失败' }
$prior = $env:ES_SELFTEST_SUITE
try {
    $env:ES_SELFTEST_SUITE = 'file-settings'
    & 'src/Tests/EveryStage.WindowsSelfTests/bin/Release/net8.0-windows10.0.22621.0/win-x64/EveryStage.WindowsSelfTests.exe'
    if ($LASTEXITCODE) { throw '测试失败' }
} finally { $env:ES_SELFTEST_SUITE = $prior }
```

性能对比采用同一台机器、同尺寸的独立设置面板，测量挂载、刷新和 DrawToBitmap 的时间，预热一次后取 25 次中位数。该结果不等于完整程序启动或大屏延迟。
