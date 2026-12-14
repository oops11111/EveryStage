using EveryStage.Terminal.Data;
using EveryStage.Terminal.Playback;

namespace EveryStage.Terminal.UI.Panels;

public sealed partial class FilesPanel
{
    // Freeze the displayed order at play time. Keep library references so a subsequent
    // badge change on a queued file is honored, including after a preview is taken.
    internal PlaybackEngine.Snapshot LibrarySnapshot(MediaFile file)
    {
        var files = _grid.Items.Select(i => i.File).ToList();
        int index = files.IndexOf(file);
        if (index < 0) return new(file, null, -1, TimeSpan.Zero, false);
        var queue = new Activity { Name = "文件库", DefaultPlayMode = PlayMode.GroupOnce, Files = files };
        return new(file, queue, index, TimeSpan.Zero, false);
    }

    private void AddPlaybackGroupMenu(ContextMenuStrip menu)
    {
        var create = new ToolStripMenuItem("创建播放组");
        foreach (var mode in new[] { PlayMode.GroupOnce, PlayMode.GroupLoop })
            create.DropDownItems.Add(mode.Label(), null, (_, _) => CreatePlaybackGroup(mode));
        menu.Items.Add(create);
        menu.Opening += (_, _) =>
        {
            int count = _grid.SelectedItems.Count;
            create.Enabled = count >= 2;
            create.Text = count >= 2 ? $"创建播放组（{count} 项）" : "创建播放组（请多选）";
        };
    }

    private void CreatePlaybackGroup(PlayMode mode)
    {
        var files = SelectedFiles();
        if (files.Count < 2) return;
        string? name = TextInputDialog.Prompt(this, "创建播放组", $"将 {files.Count} 个文件按当前顺序加入活动", "播放组");
        if (name == null) return;
        var scenario = _scenarioStore.Scenarios.FirstOrDefault(s => s.Id == _scenarioStore.CurrentScenarioId)
            ?? _scenarioStore.Scenarios.FirstOrDefault();
        if (scenario == null)
        {
            MessageBox.Show(this, "请先在活动页创建方案。", "创建播放组");
            return;
        }

        var group = BuildPlaybackGroup(name, mode, files);
        scenario.Activities.Add(group);
        try { _scenarioRepository.Save(_scenarioStore); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            scenario.Activities.Remove(group);
            MessageBox.Show(this, $"播放组未保存：{DataDirectory.Describe(ex)}", "方案保存失败",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _fileOpLog.LogActivityModified(scenario.Id, group.Id, group.Name);
        ContentChanged?.Invoke();
        ShowSuccessNotice($"已创建「{name}」，在活动页可调整顺序和播放方式。", "创建播放组");
    }

    internal static Activity BuildPlaybackGroup(string name, PlayMode mode, IEnumerable<MediaFile> files)
    {
        var group = new Activity { Name = name, DefaultPlayMode = mode };
        foreach (var file in files)
        {
            // Independent copies make the group sequential even when the original card loops.
            var copy = file.Clone();
            copy.PlayModeOverride = null;
            copy.OnCompletion = CompletionAction.NextItem;
            group.Files.Add(copy);
        }
        return group;
    }
}
