using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.Services;
using Vesper.ViewModels;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Views;

/// <summary>管理同一个会话索引。从设置打开也不会另建聊天工作区。</summary>
public partial class ConversationLibrary : ArcWindow
{
    private bool _syncing;
    private bool _writing;

    public ConversationLibrary()
    {
        InitializeComponent();
        Targets.TextSelector = static value => (value as TargetOption)?.Name;
        Query.TextChanged += (_, _) => Refresh();
        Archived.IsCheckedChanged += (_, _) => Refresh();
        Chats.SelectionChanged += (_, _) => ShowSelection();
        Persist.IsCheckedChanged += OnHistory;
        Pinned.IsCheckedChanged += (_, _) =>
        {
            if (!_syncing && Selected is { } item)
            {
                item.Pinned = Pinned.IsChecked == true;
                item.Records.Changed();
                Refresh();
            }
        };
        Targets.PropertyChanged += (_, change) =>
        {
            if (!_syncing && change.Property.Name == nameof(Targets.SelectedItem) && Targets.SelectedItem is TargetOption option && Selected is { } item)
            {
                Manager.Bind(item, option.Terminal);
                ShowSelection();
            }
        };
        Opened += OnOpened;
        Closing += (_, e) => e.Cancel = _writing;
    }

    private MainViewModel Main => (MainViewModel)DataContext!;
    private AgentConversationManager Manager => Main.Conversations;
    private AgentConversation? Selected => Chats.SelectedItem as AgentConversation;

    internal static Task ShowAsync(Window owner, MainViewModel main) => new ConversationLibrary { DataContext = main }.ShowDialog(owner);

    private async void OnOpened(object? sender, EventArgs e)
    {
        try
        {
            if (!Manager.Current.Draft.IsEmpty)
            {
                Manager.Include(Manager.Current);
            }
            await Manager.OpenAsync();
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        Refresh();
    }

    private void Refresh()
    {
        var selected = Selected ?? Manager.Current;
        var query = Query.Text?.Trim() ?? string.Empty;
        var rows = Manager.Items
            .Where(c => c.Archived == (Archived.IsChecked == true))
            .Where(c => c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) || c.HostName.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(c => c.Pinned)
            .ThenByDescending(c => c.Records.Updated)
            .ToArray();
        Chats.ItemsSource = rows;
        Chats.SelectedItem = rows.Contains(selected) ? selected : rows.FirstOrDefault();
        Empty.IsVisible = rows.Length == 0;
        ShowSelection();
    }

    private void ShowSelection()
    {
        var item = Selected;
        Details.IsVisible = item is not null;
        if (item is null)
        {
            return;
        }
        _syncing = true;
        try
        {
            ChatTitle.Text = item.Title;
            Model.Text = item.ModelLabel;
            Pinned.IsChecked = item.Pinned;
            Persist.IsChecked = item.Records.Enabled;
            Targets.ItemsSource = new TargetOption[] { new(null, AppLangResources.Get(PureChat)) }
                .Concat(Main.SessionManager.Sessions.Select(s => new TargetOption(s, $"{s.DockTitle} · {s.EndpointSummary}"))).ToArray();
            Targets.SelectedItem = Targets.ItemsSource.Cast<TargetOption>().SingleOrDefault(x => x.Terminal == item.Terminal);
            Targets.IsEnabled = !item.Archived && item.CanChangeModel && item.Targets.Items.Count <= 1 && item.Terminal?.HasTerminal != false;
            Persist.IsEnabled = item.CanChangeModel;
            Archive.Content = AppLangResources.Get(item.Archived ? RestoreChat : ArchiveChat);
            Archive.IsEnabled = item.CanChangeModel;
            OpenChat.IsVisible = !item.Archived;
            DismissChat.IsVisible = item == Manager.Current;
            DismissChat.IsEnabled = item.CanChangeModel;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnPureChat(object? sender, RoutedEventArgs e) => Create(null);

    private void OnNew(object? sender, RoutedEventArgs e) => Create(Main.SessionManager.ActiveSession);

    private void Create(SshSessionService? target)
    {
        Manager.New(target);
        Close();
    }

    private void OnRename(object? sender, RoutedEventArgs e)
    {
        if (Selected is { } item && ChatTitle.Text?.Trim() is { Length: > 0 } title)
        {
            item.Named = true;
            item.Title = title;
            item.Records.Changed();
        }
    }

    private async void OnHistory(object? sender, RoutedEventArgs e)
    {
        if (_syncing || _writing || Selected is not { } item)
        {
            return;
        }
        var enable = Persist.IsChecked == true;
        _writing = true;
        try
        {
            var notice = AppLangResources.Get(enable ? EnableChatHistory : DisableChatHistory);
            var action = AppLangResources.Get(enable ? Save : Delete);
            if (await Dialog.ConfirmAsync(this, AppLangResources.Get(LocalChatHistory), notice, action, AppLangResources.Get(Cancel), isDanger: !enable) && item.CanChangeModel)
            {
                await (enable ? item.Records.EnableAsync() : item.Records.DeleteAsync());
            }
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            _writing = false;
            ShowSelection();
        }
    }

    private void OnCloseChat(object? sender, RoutedEventArgs e)
    {
        if (Selected is { } item)
        {
            Manager.Close(item);
            Close();
        }
    }

    private void OnArchive(object? sender, RoutedEventArgs e)
    {
        if (Selected is { } item)
        {
            Manager.Archive(item, !item.Archived);
            Refresh();
        }
    }

    private async void OnDelete(object? sender, RoutedEventArgs e)
    {
        if (Selected is not { } item || _writing)
        {
            return;
        }
        _writing = true;
        try
        {
            var notice = AppLangResources.Format(DeleteChatPrompt, item.Title);
            if (await Dialog.ConfirmAsync(this, AppLangResources.Get(DeleteChat), notice, AppLangResources.Get(Delete), AppLangResources.Get(Cancel), isDanger: true))
            {
                await Manager.DeleteAsync(item);
                Refresh();
            }
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            _writing = false;
        }
    }

    private async void OnDoubleTapped(object? sender, TappedEventArgs e) => await OpenAsync();

    private async void OnOpen(object? sender, RoutedEventArgs e) => await OpenAsync();

    private async Task OpenAsync()
    {
        if (Selected is not { Archived: false } item || _writing)
        {
            return;
        }
        _writing = true;
        try
        {
            if (!item.HasChatMessages)
            {
                await item.Records.LoadEarlierAsync();
            }
            Manager.Select(item);
        }
        catch (Exception ex)
        {
            ShowError(ex);
            return;
        }
        finally
        {
            _writing = false;
        }
        Close();
    }

    private void ShowError(Exception error) => ErrorText.Text = SensitiveDataRedactor.Redact(error.Message);

    private sealed record TargetOption(SshSessionService? Terminal, string Name);
}
