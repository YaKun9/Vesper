using System.Runtime.CompilerServices;
using Avalonia;
using StreamMark.Avalonia.Rendering;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Fonts;
using TKCode.Arc.Localization;
using Vesper.Localization;
using Vesper.Settings;

namespace Vesper;

public static class AppSetup
{
    internal static IReadOnlyList<LanguageTag> Languages { get; } = [LanguageTags.ZhCN, LanguageTags.EnUS];

    public static AppBuilder UseArcApp(this AppBuilder builder)
    {
        if (OperatingSystem.IsMacOS())
        {
            // Avalonia.Native 12.2.1 的 Metal 窗口在关窗和首帧绘制时会等待 nextDrawable 约一秒。
            // 只调整 macOS 原有渲染模式的选择顺序，保留平台能力探测。
            builder.With(new AvaloniaNativePlatformOptions
            {
                RenderingMode = [AvaloniaNativeRenderingMode.OpenGl, AvaloniaNativeRenderingMode.Metal, AvaloniaNativeRenderingMode.Software],
            });
        }

        // Arc 1.3.3 的表格先量自然宽度，再按列宽重排。Avalonia 12.2.1 复用整形结果时
        // 会在 ShapedBuffer.SplitAscending 越界。只停用 StreamMark 的整形缓存，保留流式解析和表格。
        SetMarkdownRunCache(null, false);
        return builder.WithInterFont().WithArcFonts()
            .UseArc(arc =>
            {
                arc.UseArcControls()
                    .UseArcDock()
                    .UseArcMarkdown()
                    .UseArcHighlighting()
                    .UsePackage(nameof(Vesper), package => package.AddLanguages([AppLangResources.Catalog]))
                    .UseLanguages(LanguageTag.Parse(AppSettings.Current.Language), Languages)
                    .WithTheme(theme =>
                    {
                        VesperTheme.Configure(theme);
                        InterfaceTypography.Configure(theme, AppSettings.Current);
                        theme.Compact()
                            .Appearance(AppSettings.Current.Appearance)
                            .Token(MarkdownTokens.Identity, nameof(MarkdownTokenKind.BlockGap), "8")
                            .Token(nameof(ArcDesignTokenKind.ControlSizeSM), "28")
                            .Token(nameof(ArcDesignTokenKind.ControlSizeMD), "32")
                            .Token(nameof(ArcDesignTokenKind.RadiusControl), "6")
                            .Token(nameof(ArcDesignTokenKind.RadiusPanel), "8")
                            .Token(nameof(ArcDesignTokenKind.RadiusSurface), "8")
                            .Token(DockLayoutTokens.Identity, nameof(DockLayoutTokenKind.Padding), "3")
                            .Token(DockLayoutTokens.Identity, nameof(DockLayoutTokenKind.Gap), "4")
                            .Token(DockTabTokens.Identity, nameof(DockTabTokenKind.Height), "26")
                            .Token(DockTabTokens.Identity, nameof(DockTabTokenKind.InlinePadding), "7,0")
                            .Token(DockTabTokens.Identity, nameof(DockTabTokenKind.ItemGap), "5")
                            .Token(SelectTokens.Identity, nameof(SelectTokenKind.GhostTriggerPadding), "5,0,1,0")
                            .Token(ButtonTokens.Identity, nameof(ButtonTokenKind.InlinePaddingSM), "8,0")
                            .Token(ButtonTokens.Identity, nameof(ButtonTokenKind.FocusRingRadius), "6")
                            .Token(BadgeTokens.Identity, nameof(BadgeTokenKind.PillHeightSM), "18")
                            .Token(BadgeTokens.Identity, nameof(BadgeTokenKind.InlinePaddingSM), "4,0")
                            // 保持 3px 轨道内边距，并让两种滑块宽度都准确抵达轨道右端。
                            .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.TrackWidth), "34")
                            .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.TrackHeight), "18")
                            .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.ThumbSize), "12")
                            .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.ThumbStretchedWidth), "16")
                            .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.ThumbOnOffset), "16")
                            .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.ThumbOnPressedOffset), "12")
                            .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.LabelMargin), "6,0,0,0");
                    });
            });
    }

    // 锁定的 StreamMark 版本仅提供内部静态开关。用 AOT 可解析的调用绑定，升级时复跑 A04。
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "set_UseRunCache")]
    private static extern void SetMarkdownRunCache(TextSegmentView? _, bool enabled);
}
