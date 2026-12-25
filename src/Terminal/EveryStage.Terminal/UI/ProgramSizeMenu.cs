using EveryStage.Terminal.Data;

namespace EveryStage.Terminal.UI;

/// <summary>
/// The 「画面尺寸」 right-click submenu, shared by the file library, the activity
/// list and the PGM monitor so the three entries can never drift apart. File-level menus pass
/// <c>includeFollow: true</c> and the file's override (null = 跟随全局）; the PGM menu passes the
/// global value and no follow entry. Items are built at menu-open time by the caller, so
/// <c>current</c> is always the live value and the check mark is honest.
/// </summary>
internal static class ProgramSizeMenu
{
    public static ToolStripMenuItem ModeItem(ProgramVideoMode? current, bool includeFollow,
        Action<ProgramVideoMode?> apply)
    {
        var menu = new ToolStripMenuItem("画面尺寸");
        if (includeFollow) Add(menu, "跟随全局", current == null, () => apply(null));
        foreach (var mode in new[] { ProgramVideoMode.Fit, ProgramVideoMode.Fill, ProgramVideoMode.Stretch })
        {
            var captured = mode;
            Add(menu, ProgramSize.Caption(captured), current == captured, () => apply(captured));
        }
        return menu;
    }

    private static void Add(ToolStripMenuItem menu, string text, bool isChecked, Action apply)
    {
        var item = new ToolStripMenuItem(text) { Checked = isChecked };
        item.Click += (_, _) => apply();
        menu.DropDownItems.Add(item);
    }
}
