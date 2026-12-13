using TKCode.Terminal.Core;
using Vesper.Settings;

namespace Vesper.Services;

/// <summary>仅交互终端分配网格、回滚缓冲和输入编码器，AI 专用连接在接管前不创建这些资源。</summary>
internal sealed class SessionTerminal : IDisposable
{
    internal SessionTerminal(TerminalSize size, ITerminalEffects effects, AppSettings settings)
    {
        var options = new TerminalCoreOptions(size) { ScrollbackMaxLines = settings.TerminalScrollbackLines };
        Core = TerminalCore.Create(in options, effects);
        Colors = settings.ResolveTerminalColors();
        ApplyColors();
    }

    internal TerminalCore Core { get; }
    internal InputEncoder Encoder { get; } = new();
    internal TerminalColors Colors { get; set; }

    public void Dispose()
    {
        Encoder.Dispose();
        Core.Dispose();
    }

    internal void ApplyColors() => Core.SetDefaultColors(Colors.Palette, Colors.Scheme);
}
