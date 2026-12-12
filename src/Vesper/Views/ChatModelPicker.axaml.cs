using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Views;

public sealed record ChatModelOption(AiModelRef Model, string Name, string Source, string Detail, bool Selected);

public partial class ChatModelPicker : UserControl
{
    private AgentConversation? _owner;
    private ChatModelOption[] _options = [];
    private bool _loading;

    public ChatModelPicker()
    {
        InitializeComponent();
        Search.TextChanged += (_, _) => Filter();
        Menu.AddHandler(KeyDownEvent, OnMenuKeyDown, RoutingStrategies.Tunnel);
        Efforts.TextSelector = static value => (value as Effort)?.Name;
        Efforts.PropertyChanged += (_, change) =>
        {
            if (!_loading && change.Property.Name == nameof(Efforts.SelectedItem) && Efforts.SelectedItem is Effort level && _owner == Main.Conversations.Current)
            {
                _owner.ChangeReasoning(level.Value);
            }
        };
    }

    private MainViewModel Main => (MainViewModel)DataContext!;

    private static Effort ToEffort(string level) => new(level, AppLangResources.Get(level switch
    {
        "low" => ChatReasoningLow,
        "medium" => ChatReasoningMedium,
        "high" => ChatReasoningHigh,
        "xhigh" => ChatReasoningXHigh,
        _ => throw new ArgumentOutOfRangeException(nameof(level)),
    }));

    private void OnChoose(object? sender, RoutedEventArgs e)
    {
        var conversation = Main.Conversations.Current;
        if (!conversation.CanChangeModel)
        {
            Main.Composer.ShowError(ChatModelBusy);
            return;
        }

        _owner = conversation;
        _loading = true;
        try
        {
            Search.Text = string.Empty;
            var choices = new List<ChatModelOption>();
            var favorites = new List<ChatModelOption>();
            foreach (var service in AppSettings.Current.Ai.Services.Where(s => s.Enabled && s.Configured))
            {
                foreach (var model in service.Models.Where(m => m.Enabled))
                {
                    var key = new AiModelRef(service.ServiceId, model.ModelId);
                    var source = model.Favorite ? $"★ {service.Name}" : service.Name;
                    var row = new ChatModelOption(key, model.DisplayName, source, $"{service.Name} · {model.ModelId}", conversation.Model == key);
                    (model.Favorite ? favorites : choices).Add(row);
                }
            }
            _options = [.. favorites, .. choices];
            var levels = conversation.Settings?.Capabilities.ReasoningEfforts ?? [];
            Efforts.IsVisible = levels.Length != 0;
            if (Efforts.IsVisible)
            {
                Effort[] items = [new(null, AppLangResources.Get(ChatReasoningDefault)), .. levels.Select(ToEffort)];
                Efforts.ItemsSource = items;
                Efforts.SelectedItem = items.First(item => item.Value == conversation.Reasoning);
            }
        }
        finally
        {
            _loading = false;
        }
        Filter();
        Picker.IsOpen = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (Picker.IsOpen)
            {
                Search.Focus();
            }
        }, DispatcherPriority.Input);
    }

    private void Filter()
    {
        if (_loading || _owner is null)
        {
            return;
        }
        var query = Search.Text?.Trim() ?? string.Empty;
        var rows = query.IsEmpty() ? _options : [.. _options.Where(row => row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            row.Detail.Contains(query, StringComparison.OrdinalIgnoreCase))];
        Choices.ItemsSource = rows;
        NoResults.IsVisible = rows.Length == 0;
        if (rows.Length != 0)
        {
            Choices.SelectedIndex = Math.Max(0, Array.FindIndex(rows, option => option.Selected));
            Choices.ScrollIntoView(Choices.SelectedIndex);
        }
    }

    private void OnMenuKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Picker.IsOpen = false;
        }
        else if (Efforts.IsKeyboardFocusWithin)
        {
            return;
        }
        else if (e.Key is Key.Up or Key.Down && Choices.ItemCount > 0)
        {
            Choices.SelectedIndex = Math.Clamp(Choices.SelectedIndex + (e.Key == Key.Up ? -1 : 1), 0, Choices.ItemCount - 1);
            Choices.ScrollIntoView(Choices.SelectedIndex);
        }
        else if (e.Key == Key.Enter && Choices.SelectedItem is ChatModelOption option)
        {
            Choose(option);
        }
        else
        {
            return;
        }
        e.Handled = true;
    }

    private void OnPick(object? sender, TappedEventArgs e) => Choose((ChatModelOption)((Control)sender!).DataContext!);

    private void Choose(ChatModelOption option)
    {
        if (_owner is { } item && Main.Conversations.SelectModel(item, option.Model))
        {
            Main.Composer.ShowError(null);
        }
        Picker.IsOpen = false;
    }

    private async void OnManage(object? sender, RoutedEventArgs e)
    {
        Picker.IsOpen = false;
        var dialog = new GlobalSettingsWindow { DataContext = Main.CreateGlobalSettings() };
        dialog.OpenAiSettings(AppSettings.Current.Ai.Services.Count == 0);
        await dialog.ShowDialog<bool>((Window)TopLevel.GetTopLevel(this)!);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _owner = null;
        Choices.ItemsSource = null;
        _options = [];
    }

    private sealed record Effort(string? Value, string Name);
}
