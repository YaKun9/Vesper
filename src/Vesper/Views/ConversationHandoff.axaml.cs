using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.ComponentModel;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Views;

public sealed partial class ChatExcerpt : ObservableObject
{
    internal ChatExcerpt(AgentChatMessage message)
    {
        var author = AppLangResources.Get(message.IsUser ? HandoffUser : HandoffAssistant);
        Source = $"{message.Timestamp} · {author} · {message.SourceModel?.ModelId}";
        Text = SensitiveDataRedactor.Redact(message.Text);
    }

    public string Text { get; }
    public string Source { get; }

    [ObservableProperty]
    public partial bool Included { get; set; }
}

public partial class ConversationHandoff : ArcWindow
{
    public ConversationHandoff() => InitializeComponent();

    internal void Prepare(AgentConversation item, AiSettings settings)
    {
        var choices = item.ChatMessages.Where(m => m.Transferable && !m.IsStreaming && m.Text.HasValue()).Select(m => new ChatExcerpt(m)).ToArray();
        foreach (var row in choices)
        {
            row.PropertyChanged += (_, _) =>
            {
                Preview.Text = string.Join("\n\n", choices.Where(x => x.Included).Select(x => $"{x.Source}\n{x.Text}"));
            };
        }
        Excerpts.ItemsSource = choices;
        Preview.Text = item.Draft.Handoff ?? string.Empty;
        Recipient.Text = AppLangResources.Format(HandoffRecipient, settings.ServiceName, settings.Model);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();

    private void OnConfirm(object? sender, RoutedEventArgs e)
    {
        if (Preview.Text?.Trim() is { Length: > 0 } text)
        {
            Close(text);
        }
    }
}
