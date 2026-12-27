using System.Numerics;
using ADS.Localization;
using ADS.Models;
using AethertekUI;
using AethertekUI.Dalamud;
using Dalamud.Bindings.ImGui;

namespace ADS.Windows;

internal enum UiFontRole { Body, BodyStrong, Title, PluginName, Counter, Action, CompactTitle, Caption, CompactAction }

internal static class AdsPresentation
{
    // Dalamud owns the shared texture through render submission; callers borrow its wrapper.
    internal static Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap? OriginalIcon
        => Plugin.TextureProvider.GetFromManifestResource(typeof(Plugin).Assembly, "ADS.images.icon.png").GetWrapOrDefault();

    internal static void DrawPluginIcon(ImDrawListPtr drawList, Vector2 min, Vector2 max)
    {
        var texture = OriginalIcon;
        if (texture is not null)
            MaterialCanvas.DrawImage(drawList, texture.Handle, new Vector2(texture.Width, texture.Height), min, max);
    }

    // Approved ADS-review-v2 and ADS-compact-review-v1, measured in logical pixels.
    internal const uint ReferenceAccent = 0x0067FF;
    internal static readonly float[] FontSizes = [14, 16, 32, 20, 18, 16, 18, 12, 14];
    internal static readonly MaterialFontWeight[] FontWeights =
    [
        MaterialFontWeight.Regular, MaterialFontWeight.Semibold, MaterialFontWeight.Bold,
        MaterialFontWeight.Semibold, MaterialFontWeight.Semibold, MaterialFontWeight.Semibold,
        MaterialFontWeight.Bold, MaterialFontWeight.Regular, MaterialFontWeight.Semibold,
    ];
    internal static float AtlasHeight(UiFontRole role) => FontSizes[(int)role] * 4 / 3;
    internal static bool Compact => MaterialTheme.Current.Density == MaterialDensity.Compact;
    internal static bool IsMaterial => MaterialTheme.Current.IsGlassmorphism
        || MaterialTheme.Current.IsSpatial || MaterialTheme.Current.IsCyberpunk;
    internal static float HeaderHeight => Compact ? 32 : 68;
    internal static float Gap => Compact ? 6 : 14;
    internal static float ControlHeight => Compact ? 28 : 66;
    internal static Vector4 Rgb(uint rgb) => new(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, 1);

    internal static MaterialTheme Theme(uint accent) => Theme(accent, new MaterialColorSettings());

    internal static MaterialTheme Theme(uint accent, MaterialColorSettings colorSettings)
    {
        accent &= 0xFFFFFF;
        var selected = Rgb(accent);
        var reference = Rgb(ReferenceAccent);
        var seed = MaterialColor.LabToLch(MaterialColor.SrgbToOklab(new(selected.X, selected.Y, selected.Z)));
        var original = MaterialColor.LabToLch(MaterialColor.SrgbToOklab(new(reference.X, reference.Y, reference.Z)));
        var hue = seed.Y < .001f ? 0 : seed.Z - original.Z;
        var chroma = seed.Y < .001f ? 0 : seed.Y / original.Y;
        Vector4 Relative(uint rgb)
        {
            var color = Rgb(rgb);
            if (accent == ReferenceAccent) return color;
            var lch = MaterialColor.LabToLch(MaterialColor.SrgbToOklab(new(color.X, color.Y, color.Z)));
            return new(MaterialColor.GamutMap(lch.X, lch.Y * chroma, lch.Z + hue), 1);
        }
        var background = Relative(0x0C1A26);
        var foreground = Relative(0xF2F4F9);
        var primary = Relative(ReferenceAccent);
        var colors = new MaterialColorScheme(new OklchPaletteGenerator().Generate(new(selected.X, selected.Y, selected.Z)))
        {
            Background = background, OnBackground = foreground,
            Surface = Relative(0x10202D), OnSurface = foreground,
            SurfaceContainerLowest = Relative(0x0D1C28), SurfaceContainerLow = Relative(0x10212E),
            SurfaceContainer = Relative(0x142634), SurfaceContainerHigh = Relative(0x182B3B), SurfaceContainerHighest = Relative(0x203344),
            SurfaceVariant = Relative(0x233B4D), OnSurfaceVariant = Relative(0xBCD5ED),
            Outline = Relative(0x4A647A), OutlineVariant = Relative(0x304C60),
            Primary = primary, OnPrimary = MaterialColor.Contrast(primary, background) >= MaterialColor.Contrast(primary, foreground) ? background : foreground,
            PrimaryContainer = Relative(0x0047AF), OnPrimaryContainer = foreground,
            Secondary = Relative(0xBCD5ED), OnSecondary = background, SecondaryContainer = Relative(0x203344), OnSecondaryContainer = foreground,
            Tertiary = Relative(0xB3CAE4), OnTertiary = background, TertiaryContainer = Relative(0x21354C), OnTertiaryContainer = foreground,
            InverseSurface = foreground, InverseOnSurface = background, InversePrimary = Relative(0x004CC1),
        };
        return new(colorSettings.Apply(colors), MaterialDensity.Standard) { SurfaceOpacity = 1 };
    }

    internal static MaterialControlMetrics Controls(float height = 28)
    {
        var s = MaterialTheme.Metrics.Scale;
        return new() { Height = height * s, Padding = new(10 * s, Math.Max(0, (height * s - ImGui.GetTextLineHeight()) * .5f)),
            Gap = 8 * s, IconSize = 20 * s, Rounding = 4 * s, ItemSpacing = new(8 * s, 6 * s), CellPadding = new(12 * s, 6 * s) };
    }

    internal static void Panel(System.Action draw, uint originalIdRoot, float minimumHeight = 0, bool emphasis = false)
        => Surface(draw, originalIdRoot, minimumHeight,
            new Vector2(Compact ? 8 : 16, Compact ? 6 : 16), false, emphasis);

    internal static void Inset(System.Action draw, uint originalIdRoot)
        => Inset(draw, originalIdRoot, 0);

    internal static void Inset(System.Action draw, uint originalIdRoot, float minimumHeight)
        => Surface(draw, originalIdRoot, minimumHeight, Compact ? new Vector2(6, 4) : new Vector2(12, 8), true);

    internal static void ToolPanel(System.Action draw, uint originalIdRoot)
        => Surface(draw, originalIdRoot, 0, new Vector2(6), true);

    private static void Surface(System.Action draw, uint originalIdRoot, float minimumHeight, Vector2 logicalPadding, bool inner, bool emphasis = false)
    {
        var s = MaterialTheme.Metrics.Scale;
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var padding = (MaterialTheme.Current.IsLcars ? Vector2.Max(logicalPadding, new Vector2(18, 12)) : logicalPadding) * s;
        var dl = ImGui.GetWindowDrawList();
        var splitter = ImGui.ImDrawListSplitter();
        splitter.Split(dl, 2);
        try
        {
            splitter.SetCurrentChannel(dl, 1);
            ImGui.SetCursorScreenPos(start + padding);
            ImGui.BeginGroup();
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + Math.Max(1, width - padding.X * 2));
            ImGui.PushItemWidth(Math.Max(1, width - padding.X * 2));
            ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, Vector2.Zero);
            var visible = ImGui.BeginTable(inner ? "##ADSInsetBounds" : "##ADSPanelBounds", 1,
                ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoSavedSettings,
                new Vector2(Math.Max(1, width - padding.X * 2), 0));
            ImGui.PopStyleVar();
            try
            {
                if (visible)
                {
                    ImGui.TableSetupColumn("Content", ImGuiTableColumnFlags.WidthFixed, Math.Max(1, width - padding.X * 2));
                    ImGui.TableNextColumn();
                    // Bounds may change; existing controls retain their prior native ID root.
                    ImGuiP.PushOverrideID(originalIdRoot);
                    try { draw(); }
                    finally { ImGui.PopID(); }
                }
            }
            finally
            {
                if (visible) ImGui.EndTable();
                ImGui.PopItemWidth();
                ImGui.PopTextWrapPos();
                ImGui.EndGroup();
            }
            var bottom = Math.Max(start.Y + minimumHeight * s, ImGui.GetItemRectMax().Y + padding.Y);
            splitter.SetCurrentChannel(dl, 0);
            var c = MaterialTheme.Current.Colors;
            if (MaterialTheme.Current.IsLcars)
                MaterialLcars.PanelFrame(start, new(start.X + width, bottom), emphasis ? 0 : inner ? 2 : 1);
            else if (IsMaterial)
                MaterialSkin.PanelFrame(start, new(start.X + width, bottom), emphasis ? 0 : 1, inner);
            else
            {
                MaterialCanvas.Surface(start, new(start.X + width, bottom), MaterialSkin.BackgroundFill(emphasis ? c.PrimaryContainer : inner ? c.SurfaceContainerLowest : c.SurfaceContainerHigh),
                    MaterialSkin.BackgroundFill(inner ? c.SurfaceContainerLow : c.Surface), 5 * s);
                dl.AddRect(start, new(start.X + width, bottom), MaterialCanvas.Color(c.OutlineVariant), 5 * s);
            }
            ImGui.SetCursorScreenPos(new(start.X, bottom));
            ImGui.Dummy(new(width, 0));
        }
        finally
        {
            splitter.Merge(dl);
            splitter.Destroy();
        }
    }

    internal static string OwnershipSummary(OwnershipMode mode) => mode switch
    {
        OwnershipMode.OwnedStartOutside => Ui.T("Owned") + " · " + Ui.T("Start Outside"),
        OwnershipMode.OwnedStartInside => Ui.T("Owned") + " · " + Ui.T("Start Inside"),
        OwnershipMode.OwnedResumeInside => Ui.T("Owned") + " · " + Ui.T("Resume"),
        _ => Ui.Display(mode.ToString()),
    };

    internal static void QuickStatus(Func<UiFontRole, IDisposable> pushFont, string headline, string phase, string status)
    {
        using var style = new MaterialStyleScope();
        style.Style(ImGuiStyleVar.ItemSpacing, new Vector2(0, 2) * MaterialTheme.Metrics.Scale);
        Surface(() =>
        {
            var width = ImGui.GetContentRegionAvail().X;
            float phaseWidth;
            using (pushFont(UiFontRole.Caption)) phaseWidth = MaterialText.Measure(phase).X;
            using (pushFont(UiFontRole.BodyStrong)) MaterialText.TextWrapped(headline);
            var headlineWidth = ImGui.GetItemRectSize().X;
            using (pushFont(UiFontRole.Caption))
            {
                if (headlineWidth + phaseWidth + 8 * MaterialTheme.Metrics.Scale <= width)
                    ImGui.SameLine(0, width - headlineWidth - phaseWidth);
                MaterialText.TextWrapped(phase);
            }
            using (pushFont(UiFontRole.Body)) MaterialText.TextWrapped(status);
        }, ImGui.GetID(""), Compact ? 40 : 64, new Vector2(Compact ? 6 : 12, Compact ? 4 : 8), true);
    }

    internal static bool Action(UiFonts fonts, string label, string caption, string id, Vector4? fill = null)
        => Action(fonts.Push, label, caption, id, fill);

    internal static float ActionMinimum(Func<UiFontRole, IDisposable> pushFont, string label, string caption)
    {
        float titleWidth;float captionWidth;
        using (pushFont(Compact ? UiFontRole.CompactAction : UiFontRole.Action)) titleWidth = MaterialText.Measure(label).X;
        if (Compact) return titleWidth + 42 * MaterialTheme.Metrics.Scale;
        using (pushFont(UiFontRole.Caption)) captionWidth = MaterialText.Measure(caption).X;
        return Math.Max(titleWidth, captionWidth) + (Compact ? 66 : 72) * MaterialTheme.Metrics.Scale;
    }

    internal static bool Action(Func<UiFontRole, IDisposable> pushFont, string label, string caption, string id, Vector4? fill = null)
        => ActionCore(pushFont, label, caption, id, fill, ControlHeight);

    internal static float QuickActionMinimum(UiFonts fonts, string label, string caption)
    {
        if (!Compact) return ActionMinimum(fonts.Push, label, caption);
        using var font = fonts.Push(UiFontRole.CompactAction);
        return MaterialText.Measure(label).X + 32 * MaterialTheme.Metrics.Scale;
    }

    internal static bool QuickAction(UiFonts fonts, string label, string caption, string id, Vector4? fill, float width, float compactHeight)
        => ActionCore(fonts.Push, label, caption, id, fill, Compact ? compactHeight : 60, width, quick: true);

    private static bool ActionCore(Func<UiFontRole, IDisposable> pushFont, string label, string caption, string id, Vector4? fill, float height,
        float requestedWidth = -1, bool quick = false)
    {
        var scale = MaterialTheme.Metrics.Scale;
        var colors = MaterialTheme.Current.Colors;
        using var style = new MaterialStyleScope();
        style.Color(ImGuiCol.Button, fill ?? colors.SurfaceContainerHighest);
        style.Color(ImGuiCol.ButtonHovered, fill is null ? colors.SurfaceVariant : Vector4.Lerp(fill.Value, colors.OnSurface, .12f));
        style.Color(ImGuiCol.ButtonActive, fill is null ? colors.SurfaceContainerHigh : Vector4.Lerp(fill.Value, colors.Background, .12f));
        style.Color(ImGuiCol.Border, colors.OutlineVariant);
        style.Style(ImGuiStyleVar.FrameBorderSize, 1 * scale);
        var lcars = MaterialTheme.Current.IsLcars;
        using var material = IsMaterial ? MaterialSkin.NativeButtonStyle() : default(MaterialStyleScope);
        if (lcars)
        {
            style.Color(ImGuiCol.Button, MaterialLcars.Background);
            style.Color(ImGuiCol.ButtonHovered, MaterialColor.Layer(MaterialLcars.Background, fill ?? MaterialLcars.Lilac, .12f));
            style.Color(ImGuiCol.ButtonActive, MaterialColor.Layer(MaterialLcars.Background, fill ?? MaterialLcars.Lilac, .22f));
            style.Color(ImGuiCol.Border, fill ?? MaterialLcars.Lilac);
            style.Style(ImGuiStyleVar.FrameBorderSize, 1.5f * scale);
        }
        var width = requestedWidth > 0 ? requestedWidth : MaterialLayout.FitNextItemWidth(-1f, ActionMinimum(pushFont, label, caption));
        if (Compact)
        {
            using var font = pushFont(UiFontRole.CompactAction);
            var text = MaterialText.Measure(label);
            bool clickedCompact;
            using (var face = IsMaterial ? MaterialSkin.TransparentButtonFace() : default(MaterialStyleScope))
                clickedCompact = ImGui.Button("###" + id, new Vector2(width, Math.Max(height * scale, text.Y + 8 * scale)));
            var start = ImGui.GetItemRectMin(); var end = ImGui.GetItemRectMax();
            if (IsMaterial) MaterialSkin.PaintButton(start, end);
            var foregroundCompact = lcars ? MaterialLcars.Text : fill is null ? colors.OnSurface : MaterialColor.Contrast(fill.Value, colors.Background) > MaterialColor.Contrast(fill.Value, colors.OnSurface) ? colors.Background : colors.OnSurface;
            var iconCompact = id switch { "Start Outside" or "Start Inside" => MaterialIcon.Play, "Resume" => MaterialIcon.Refresh,
                "Leave" => MaterialIcon.DoorExit, "Stop" => MaterialIcon.Stop, _ => MaterialIcon.Wrench };
            var drawing = ImGui.GetWindowDrawList();
            drawing.PushClipRect(start, end, true);
            try
            {
                var iconSize = (quick ? 15 : 18) * scale;
                MaterialIcons.Draw(iconCompact, start + new Vector2((quick ? 6 : 8) * scale, (end.Y - start.Y - iconSize) * .5f), iconSize, foregroundCompact);
                MaterialText.AddText(drawing, new(start.X + (quick ? 26 : 32) * scale, start.Y + (end.Y - start.Y - text.Y) * .5f), MaterialCanvas.Color(foregroundCompact), label);
            }
            finally { drawing.PopClipRect(); }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) MaterialText.SetTooltip(label + "\n" + caption);
            MaterialLcars.Feedback(clickedCompact);
            return clickedCompact;
        }
        var verticalShift = (ControlHeight - height) * scale * .5f;
        var titleTop = (Compact ? 10 : 14) * scale - verticalShift;
        var captionTop = (Compact ? 30 : 38) * scale - verticalShift;
        var buttonHeight = height * scale;
        if(MaterialText.RequiresShaping(label) || MaterialText.RequiresShaping(caption))
        {
            Vector2 titleSize, captionSize; float nativeTitleHeight, nativeCaptionHeight;
            using(pushFont(Compact ? UiFontRole.CompactAction : UiFontRole.Action))
            { titleSize = MaterialText.Measure(label); nativeTitleHeight = ImGui.GetTextLineHeight(); }
            using(pushFont(UiFontRole.Caption))
            { captionSize = MaterialText.Measure(caption); nativeCaptionHeight = ImGui.GetTextLineHeight(); }
            var bottomGap = Math.Max(0,buttonHeight-captionTop-nativeCaptionHeight);
            captionTop = Math.Max(captionTop,titleTop+titleSize.Y+Math.Max(0,captionTop-titleTop-nativeTitleHeight));
            buttonHeight = Math.Max(buttonHeight,captionTop+captionSize.Y+bottomGap);
        }
        bool clicked;
        using (var face = IsMaterial ? MaterialSkin.TransparentButtonFace() : default(MaterialStyleScope))
            clicked = ImGui.Button("###" + id, new Vector2(width, buttonHeight));
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        if (IsMaterial) MaterialSkin.PaintButton(min, max);
        var foreground = lcars ? MaterialLcars.Text : fill is null ? colors.OnSurface : MaterialColor.Contrast(fill.Value, colors.Background) > MaterialColor.Contrast(fill.Value, colors.OnSurface) ? colors.Background : colors.OnSurface;
        var icon = id switch { "Start Outside" or "Start Inside" => MaterialIcon.Play, "Resume" => MaterialIcon.Refresh,
            "Leave" => MaterialIcon.DoorExit, "Stop" => MaterialIcon.Stop, _ => MaterialIcon.Wrench };
        var dl = ImGui.GetWindowDrawList();
        var clippedText = false;
        dl.PushClipRect(min, max, true);
        try
        {
            var iconSize = (Compact ? 26 : 32) * scale;
            MaterialIcons.Draw(icon, min + new Vector2(14 * scale, (max.Y - min.Y - iconSize) / 2), iconSize, foreground);
            var textX = min.X + iconSize + 26 * scale;
            using (pushFont(Compact ? UiFontRole.CompactAction : UiFontRole.Action))
            {
                clippedText = MaterialText.Measure(label).X > max.X - textX - 14 * scale;
                MaterialText.AddText(dl,new Vector2(textX, min.Y + titleTop), MaterialCanvas.Color(foreground), label);
            }
            using (pushFont(UiFontRole.Caption))
            {
                clippedText |= MaterialText.Measure(caption).X > max.X - textX - 14 * scale;
                MaterialText.AddText(dl,new Vector2(textX, min.Y + captionTop), MaterialCanvas.Color(foreground), caption);
            }
        }
        finally { dl.PopClipRect(); }
        if (clippedText && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            MaterialText.SetTooltip($"{label}\n{caption}");
        MaterialLcars.Feedback(clicked);
        return clicked;
    }

    internal static void Summary(MaterialIcon icon, string caption, string value)
        => Summary(null, icon, caption, value);

    internal static void Summary(Func<UiFontRole, IDisposable>? pushFont, MaterialIcon icon, string caption, string value)
    {
        var scale = MaterialTheme.Metrics.Scale;
        var size = (Compact ? 18 : 34) * scale;
        using var style = new MaterialStyleScope();
        style.Style(ImGuiStyleVar.ItemSpacing, new Vector2(0, 2) * scale);
        Surface(() =>
        {
            var min = ImGui.GetCursorScreenPos();
            MaterialIcons.Draw(icon, min + new Vector2(0, 2 * scale), size, MaterialTheme.Current.Colors.OnSurfaceVariant);
            ImGui.Dummy(new Vector2(size));
            ImGui.SameLine(0, (Compact ? 6 : 14) * scale);
            ImGui.BeginGroup();
            using (pushFont?.Invoke(UiFontRole.Caption))
                MaterialText.TextColored(MaterialTheme.Current.Colors.OnSurfaceVariant, caption);
            float captionWidth, valueWidth;
            using (pushFont?.Invoke(UiFontRole.Caption)) captionWidth = MaterialText.Measure(caption).X;
            using (pushFont?.Invoke(UiFontRole.BodyStrong)) valueWidth = MaterialText.Measure(value).X;
            if (Compact && captionWidth + valueWidth + 4 * scale <= ImGui.GetContentRegionAvail().X)
                ImGui.SameLine(0, 4 * scale);
            using (pushFont?.Invoke(UiFontRole.BodyStrong))
                MaterialText.TextWrapped(value);
            ImGui.EndGroup();
        }, ImGui.GetID(""), Compact ? 30 : 68, new Vector2(Compact ? 6 : 12, Compact ? 4 : 10), true);
    }

    internal static void Heading(Func<UiFontRole, IDisposable> pushFont, MaterialIcon icon, string title, string description)
    {
        using var style = new MaterialStyleScope();
        style.Style(ImGuiStyleVar.ItemSpacing, new Vector2(0, 2) * MaterialTheme.Metrics.Scale);
        if (MaterialTheme.Current.IsLcars || MaterialTheme.Current.IsCyberpunk)
        {
            using (pushFont(UiFontRole.BodyStrong))
                MaterialSkin.Heading(MaterialTheme.Current.IsCyberpunk ? title.ToUpper(Ui.Culture) : title, 2);
            MaterialText.TextWrapped(description);
            return;
        }
        var scale = MaterialTheme.Metrics.Scale;var size = (Compact ? 20 : 32) * scale;var min = ImGui.GetCursorScreenPos();
        ImGui.BeginGroup();MaterialIcons.Draw(icon, min, size, MaterialTheme.Current.Colors.OnSurfaceVariant);
        ImGui.Dummy(new Vector2(size));ImGui.SameLine(0, (Compact ? 6 : 16) * scale);ImGui.BeginGroup();
        using (pushFont(UiFontRole.BodyStrong)) MaterialText.Text(title);
        ImGui.PushStyleColor(ImGuiCol.Text, MaterialTheme.Current.Colors.OnSurfaceVariant);
        MaterialText.TextWrapped(description);ImGui.PopStyleColor();ImGui.EndGroup();ImGui.EndGroup();
    }

    internal static void NoOwnershipWarning(string text)
        => NoOwnershipWarning(null, text);

    internal static void NoOwnershipWarning(Func<UiFontRole, IDisposable>? pushFont, string text)
    {
        using var font = pushFont?.Invoke(UiFontRole.BodyStrong);
        var scale = MaterialTheme.Metrics.Scale;var size = (Compact ? 20 : 44) * scale;var gap = (Compact ? 6 : 16) * scale;
        var width = size + gap + MaterialText.Measure(text).X;
        ImGui.Dummy(new Vector2(0, (Compact ? 4 : 48) * scale));
        var min = ImGui.GetCursorScreenPos() + new Vector2(Math.Max(0, (ImGui.GetContentRegionAvail().X - width) * .5f), 0);
        ImGui.SetCursorScreenPos(min);var color = MaterialTheme.Current.Colors.OnSurfaceVariant;
        ImGui.GetWindowDrawList().AddCircle(min + new Vector2(size * .5f), size * .46f, MaterialCanvas.Color(color), 32, 2 * scale);
        MaterialIcons.Draw(MaterialIcon.Check, min + new Vector2(size * .22f), size * .56f, color);
        ImGui.Dummy(new Vector2(size));ImGui.SameLine(0, gap);
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + Math.Max(0, (size - ImGui.GetTextLineHeight()) * .5f));MaterialText.Text(text);
    }
}
