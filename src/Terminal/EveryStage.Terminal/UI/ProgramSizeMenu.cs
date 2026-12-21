using EveryStage.Terminal.Data;

namespace EveryStage.Terminal.UI;

/// <summary>
/// The 「画面尺寸」/「画面百分比」 right-click submenus, shared by the file library, the activity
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

    public static ToolStripMenuItem PercentItem(int? current, bool includeFollow, Action<int?> apply)
    {
        var menu = new ToolStripMenuItem("画面百分比");
        if (includeFollow) Add(menu, "跟随全局", current == null, () => apply(null));
        foreach (int percent in ProgramSize.MenuPercents)
        {
            int captured = percent;
            Add(menu, $"{captured}%", current == captured, () => apply(captured));
        }
        // A percent set from the settings page need not be a menu step (e.g. 85%): show it
        // checked rather than leaving every entry unchecked and the value invisible.
        if (current is { } value && !ProgramSize.MenuPercents.Contains(value))
            Add(menu, $"{value}%", true, () => apply(value));
        return menu;
    }

    private static void Add(ToolStripMenuItem menu, string text, bool isChecked, Action apply)
    {
        var item = new ToolStripMenuItem(text) { Checked = isChecked };
        item.Click += (_, _) => apply();
        menu.DropDownItems.Add(item);
    }
}
