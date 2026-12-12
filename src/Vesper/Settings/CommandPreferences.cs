namespace Vesper.Settings;

/// <summary>按稳定 ID 保存跨会话排序，历史不包含命令参数、主机或问题正文。</summary>
public sealed class CommandPreferences
{
    public List<string> Pinned { get; init; } = [];
    public List<string> Recent { get; init; } = [];
}
