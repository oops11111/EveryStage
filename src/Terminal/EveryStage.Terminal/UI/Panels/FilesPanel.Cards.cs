using System.Drawing.Drawing2D;
using EveryStage.Terminal.Data;
using EveryStage.Terminal.Logging;
using EveryStage.Terminal.Playback;

namespace EveryStage.Terminal.UI.Panels;

public sealed partial class FilesPanel
{
    private const int CardGap = 10;
    private const int NameRowHeight = 20;
    private const int MetaRowHeight = 16;

    // P-06: the card fonts are created once for the app's lifetime instead of per card per
    // paint (DrawMediaCard runs for every visible card on every grid repaint). Deliberately
    // never disposed — they live as long as the process, like ActivityRowView's static fonts.
    private static readonly Font CardBadgeFont = new(ModernUi.UiFont, 8F, FontStyle.Bold);
    private static readonly Font CardNameFont = new(ModernUi.UiFont, 9.5F);
    private static readonly Font CardMetaFont = new(ModernUi.UiFont, 8F);

    private readonly record struct CardGeometry(Rectangle Thumb, Rectangle Name, Rectangle Meta,
        Rectangle More, Rectangle Completion, int Inset);

    // The reference uses a 7:5 image and a footer roughly 30% of the card width.
    // Keep two readable lines and a usable button even at the smallest size.
    private CardGeometry CardLayout(Rectangle tile)
    {
        bool small = tile.Width < S(120);
        int pad = S(small ? 5 : 9);
        int inset = S(small ? 3 : 6);
        int button = Math.Clamp(tile.Width / 6, S(24), S(32));
        int footer = Math.Max(S(NameRowHeight + MetaRowHeight + 6), tile.Width * 3 / 10);
        int row = Math.Max(S(24), footer / 2);
        var thumb = new Rectangle(tile.Left, tile.Top, tile.Width, tile.Width * 5 / 7);
        var completion = new Rectangle(tile.Right - inset - button, tile.Top + inset, button, button);
        var more = new Rectangle(tile.Right - button - inset / 2, thumb.Bottom, button, row);
        var name = Rectangle.FromLTRB(tile.Left + pad, more.Top, more.Left, more.Bottom);
        var meta = new Rectangle(name.Left, name.Bottom, tile.Width - 2 * pad, footer - row - S(1));
        return new CardGeometry(thumb, name, meta, more, completion, inset);
    }

    private int TileHeightFor(int tileWidth) =>
        CardLayout(new Rectangle(0, 0, tileWidth, 0)).Meta.Bottom + S(1);

    private static bool SameFile(MediaFile a, MediaFile b) =>
        ReferenceEquals(a, b) || string.Equals(a.SourcePath, b.SourcePath, StringComparison.OrdinalIgnoreCase);

    private void DrawMediaCard(Graphics g, MediaGrid.Item item, Rectangle bounds)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var layout = CardLayout(bounds);
        var thumb = layout.Thumb;
        var media = item.File;
        var palette = ModernUi.Palette;
        bool contrast = palette.IsHighContrast;
        bool hovered = _grid.IsHovered(item);
        bool inPreview = _playback is { State: not PlaybackChannelState.Idle, CurrentFile: { } current } && SameFile(media, current);
        bool onProgram = ProgramFile?.Invoke() is { } programFile && SameFile(media, programFile);
        bool flashing = _flashPath != null && string.Equals(media.SourcePath, _flashPath, StringComparison.OrdinalIgnoreCase);
        Color borderColor = onProgram || flashing ? palette.ProgramBorder : inPreview ? palette.Preview :
            item.Selected || hovered ? ModernUi.Accent : ModernUi.Border;
        float borderWidth = flashing ? S(3) : onProgram || inPreview || item.Selected ? S(2) : 1;
        var card = new Rectangle(bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
        using var path = RoundedCard(card, S(9));
        Color surface = !contrast && (item.Selected || hovered)
            ? Blend(ModernUi.Surface, ModernUi.Accent, item.Selected ? 0.18 : 0.08) : ModernUi.Surface;
        using (var fill = new SolidBrush(surface)) g.FillPath(fill, path);

        var state = g.Save();
        using (var frame = RoundedCard(thumb, S(9)))
        {
            g.SetClip(frame, CombineMode.Intersect);
            using var background = new SolidBrush(contrast ? SystemColors.Window : Color.FromArgb(20, 37, 58));
            g.FillRectangle(background, thumb);
            if (_thumbnailByFileId.TryGetValue(media.Id.ToString(), out var image))
            {
                // Fill the frame without stretching or changing the shared thumbnail cache.
                float scale = Math.Max((float)thumb.Width / image.Width, (float)thumb.Height / image.Height);
                float w = image.Width * scale, h = image.Height * scale;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(image, thumb.X + (thumb.Width - w) / 2, thumb.Y + (thumb.Height - h) / 2, w, h);
            }
        }
        g.Restore(state);

        int inset = layout.Inset;
        var (type, typeColor) = FileTypeBadge.For(media);
        if (media.Kind == MediaKind.Video) typeColor = Color.FromArgb(104, 52, 214);
        DrawChip(g, type, new Rectangle(thumb.Left + inset, thumb.Top + inset,
            layout.Completion.Left - thumb.Left - 2 * inset, layout.Completion.Height),
            contrast ? SystemColors.WindowText : typeColor, contrast ? SystemColors.Window : Color.White);
        DrawCompletionBadge(g, layout.Completion, media.OnCompletion, _grid.IsHovered(item, MediaGrid.CardPart.Completion));

        var engine = onProgram ? ProgramPlayback?.Invoke() : inPreview ? _playback : null;
        var progress = item.Unavailable ? null : CardPlaybackProgress(media, engine);
        Color status = contrast ? SystemColors.Highlight : item.Unavailable || onProgram ? palette.DangerFill : palette.Preview;
        Color ink = contrast ? SystemColors.HighlightText : item.Unavailable || onProgram ? palette.DangerFillForeground : palette.PreviewForeground;
        var bottom = Rectangle.FromLTRB(thumb.Left + inset, layout.Completion.Bottom + S(2), thumb.Right - inset,
            thumb.Bottom - Math.Max(inset, S(5)));
        if (bottom.Height >= S(16))
        {
            // Keep the playback label and time in disjoint regions, including at 小.
            if (item.Unavailable || onProgram || inPreview)
            {
                string label = item.Unavailable ? "不可用" : onProgram ? "大屏" : "预览";
                bottom.X += DrawChip(g, label, bottom, status, ink, bottomAlign: true) + S(3);
                bottom.Width = thumb.Right - inset - bottom.X;
            }
            if (progress?.PageLabel is { } page)
                DrawChip(g, page, bottom, status, ink, bottomAlign: true, rightAlign: true);
            else if (!item.Unavailable && media.Kind == MediaKind.Video)
            {
                var duration = VideoDuration(media, engine) ?? VideoDuration(media, _playback);
                string time = duration is { } value
                    ? value.TotalHours >= 1 ? $"{(int)value.TotalHours}:{value:mm\\:ss}" : $"{value:mm\\:ss}"
                    : "";
                Color videoFill = contrast ? SystemColors.WindowText : Color.FromArgb(210, 4, 14, 29);
                Color videoInk = contrast ? SystemColors.Window : Color.White;
                if (DrawChip(g, time.Length == 0 ? "▶" : $"▶ {time}", bottom, videoFill, videoInk,
                    bottomAlign: true, rightAlign: true) == 0 && time.Length > 0)
                    DrawChip(g, time, bottom, videoFill, videoInk, bottomAlign: true, rightAlign: true);
            }
        }
        if (progress?.Fraction is { } fraction)
        {
            var track = new Rectangle(thumb.Left + inset, thumb.Bottom - S(4), thumb.Width - 2 * inset, S(3));
            using var background = new SolidBrush(contrast ? SystemColors.Window : Color.FromArgb(160, 0, 0, 0));
            g.FillRectangle(background, track);
            using var foreground = new SolidBrush(status);
            g.FillRectangle(foreground, track.Left, track.Top, (int)Math.Round(track.Width * fraction), track.Height);
        }

        const TextFormatFlags caption = TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter
            | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(g, Path.GetFileName(media.SourcePath), CardNameFont, layout.Name, ModernUi.Text, caption);
        TextRenderer.DrawText(g, item.Meta, CardMetaFont, layout.Meta,
            item.Unavailable && !contrast ? palette.Danger : ModernUi.Muted, caption);

        bool moreHot = _grid.IsHovered(item, MediaGrid.CardPart.More);
        if (moreHot)
        {
            using var highlight = new SolidBrush(ModernUi.Accent);
            using var button = RoundedCard(Rectangle.Inflate(layout.More, -S(2), -S(2)), S(5));
            g.FillPath(highlight, button);
        }
        using var dots = new SolidBrush(moreHot ? ModernUi.AccentForeground : ModernUi.Muted);
        float d = S(3);
        for (int i = -1; i <= 1; i++)
            g.FillEllipse(dots, layout.More.Left + (layout.More.Width - d) / 2 + i * S(5),
                layout.More.Top + (layout.More.Height - d) / 2, d, d);

        using var border = new Pen(borderColor, borderWidth);
        if (contrast && inPreview && !onProgram && !flashing) border.DashStyle = DashStyle.Dash;
        g.DrawPath(border, path);
        if (item.Selected && (onProgram || inPreview || flashing || contrast))
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(bounds, S(2), S(2)), ModernUi.Text, ModernUi.Background);
    }

    private int S(int value) => LogicalToDeviceUnits(value);

    private static TimeSpan? VideoDuration(MediaFile file, PlaybackEngine? engine) =>
        engine?.CurrentFile is { } current && SameFile(file, current) && engine.Duration is { Ticks: > 0 } duration
            ? duration : null;

    private int DrawChip(Graphics g, string text, Rectangle space, Color fill, Color fore,
        bool bottomAlign = false, bool rightAlign = false)
    {
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        var size = TextRenderer.MeasureText(g, text, CardBadgeFont, Size.Empty, flags);
        if (space.Width < size.Width && rightAlign) return 0;
        int width = Math.Min(space.Width, size.Width + S(9));
        int height = Math.Min(space.Height, size.Height + S(5));
        if (width <= 0 || height <= 0) return 0;
        var chip = new Rectangle(rightAlign ? space.Right - width : space.Left,
            bottomAlign ? space.Bottom - height : space.Top, width, height);
        using var path = RoundedCard(chip, Math.Min(width, height) / 4);
        using var brush = new SolidBrush(fill);
        g.FillPath(brush, path);
        TextRenderer.DrawText(g, text, CardBadgeFont, chip, fore,
            flags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        return width;
    }
    internal readonly record struct CardProgress(double? Fraction, string? PageLabel);

    internal static CardProgress? CardPlaybackProgress(MediaFile? file, PlaybackEngine? engine)
    {
        if (file == null || engine is not { State: PlaybackChannelState.Playing or PlaybackChannelState.Paused, CurrentFile: { } current }
            || !SameFile(file, current)) return null;
        if (engine.DocumentPageInfo is { } page && page.CurrentPage >= 1 && page.CurrentPage <= page.PageCount)
            return new CardProgress(null, $"{page.CurrentPage}/{page.PageCount}");
        if (current.Kind is MediaKind.Video or MediaKind.Audio && engine.Duration is { Ticks: > 0 } duration)
            return new CardProgress(Math.Clamp((double)engine.Position.Ticks / duration.Ticks, 0, 1), null);
        return null;
    }

    /// <summary>The card's muted second line: 「图片 · 4.2 MB」.</summary>
    private static string CardMeta(MediaFile file)
    {
        try
        {
            var info = new FileInfo(file.SourcePath);
            return info.Exists ? $"{KindLabel(file.Kind)} · {FormatBytes(info.Length)}" : $"{KindLabel(file.Kind)} · 文件不可用";
        }
        catch (Exception) { return KindLabel(file.Kind); }
    }

    private static string CardToolTip(MediaFile file)
    {
        string name = Path.GetFileName(file.SourcePath);
        string tip;
        try
        {
            var info = new FileInfo(file.SourcePath);
            tip = info.Exists ? $"{name}\n{info.LastWriteTime:yyyy/MM/dd}    {FormatBytes(info.Length)}" : $"{name}\n文件不可用";
        }
        catch (Exception) { tip = $"{name}\n{KindLabel(file.Kind)}"; }
        // 可能需要转码只放进 ToolTip，不占卡片的元信息行——那一行已经满了，播放前的提醒靠悬停和导入汇总即可。
        return file.NeedsTranscode ? $"{tip}\n可能需要转码：{TranscodeReason(file)}" : tip;
    }

    private static Color Blend(Color from, Color to, double amount) => Color.FromArgb(
        (int)(from.R + (to.R - from.R) * amount),
        (int)(from.G + (to.G - from.G) * amount),
        (int)(from.B + (to.B - from.B) * amount));

    private static System.Drawing.Drawing2D.GraphicsPath RoundedCard(Rectangle r, int radius)
    {
        int d = radius * 2;
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024 * 1024):0.0} GB",
        >= 1024L * 1024 => $"{bytes / (1024d * 1024):0.0} MB",
        >= 1024L => $"{bytes / 1024d:0} KB",
        _ => $"{bytes} B",
    };

    private static string KindLabel(MediaKind kind) => kind switch
    {
        MediaKind.Image => "图片",
        MediaKind.Video => "视频",
        MediaKind.Document => "文档",
        MediaKind.Audio => "音频",
        _ => "文件",
    };

    /// <summary>A clean 240×150 gradient tile for non-image kinds (and the missing-file case). The
    /// colored type badge is drawn separately over the tile by <see cref="DrawMediaCard"/>; only the
    /// missing-file case passes a caption so the operator can see why a tile is blank.</summary>
    private static Bitmap BuildKindTile(string? caption, Color top, Color bottom)
    {
        var bitmap = new Bitmap(240, 150);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var bg = new LinearGradientBrush(new Rectangle(0, 0, 240, 150), top, bottom, 60F))
            graphics.FillRectangle(bg, 0, 0, 240, 150);
        if (caption != null)
        {
            using var captionBrush = new SolidBrush(Color.FromArgb(210, 225, 240));
            using var captionFont = new Font(ModernUi.UiFont, 11F);
            using var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            graphics.DrawString(caption, captionFont, captionBrush, new RectangleF(0, 0, 240, 150), centered);
        }
        return bitmap;
    }
}
