using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TKCode.Arc;
using TKCode.Arc.Localization;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Views;

public partial class MainView : UserControl
{
    private readonly string _declaredLayout;
    private MainViewModel? _vm;

    public MainView()
    {
        InitializeComponent();
        LanguagePicker.TextSelector = item => AppSetup.Languages[(LanguageTag)item!];
        LanguagePicker.ItemsSource = AppSetup.Languages.Keys.ToArray();
        LanguagePicker.SelectedItem = ArcLanguage.Current;
        LanguagePicker.SelectionChanged += (_, _) =>
        {
            var language = (LanguageTag)LanguagePicker.SelectedItem!;
            ArcLanguage.Set(language);
            AppSettings.Current.Language = language.Value;
            AppSettings.Current.TrySavePreferences();
        };

        _declaredLayout = Dock.SaveLayout();

        if (AppSettings.Current.DockLayout is { } saved)
        {
            Dock.LoadLayout(saved);
        }

        Dock.LayoutChanged += (_, _) =>
        {
            AppSettings.Current.DockLayout = Dock.SaveLayout();
            AppSettings.Current.TrySavePreferences();
        };

        Dock.ActivePaneChanged += OnDockActivePaneChanged;
        ChatScrollViewer.ScrollChanged += OnChatScrollChanged;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.SessionManager.ActivationRequested -= OnSessionActivationRequested;
            _vm.SessionManager.Logs.CollectionChanged -= OnLogsCollectionChanged;
        }

        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.SessionManager.ActivationRequested += OnSessionActivationRequested;
            _vm.SessionManager.Logs.CollectionChanged += OnLogsCollectionChanged;
            if (_vm.SessionManager.ActiveSession is { } initial)
            {
                Dispatcher.UIThread.Post(() => OnSessionActivationRequested(initial), DispatcherPriority.Loaded);
            }
        }
    }

    private void OnChatScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentDelta.Y > 0)
        {
            ChatScrollViewer.ScrollToEnd();
        }
    }

    private void OnLogsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add)
        {
            Dispatcher.UIThread.Post(() => LogsScrollViewer.ScrollToEnd(), DispatcherPriority.Background);
        }
    }

    private void OnDockActivePaneChanged(object? sender, DockPaneEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }

        // 当用户在 DockDocumentArea 切换或点击某个终端会话标签页时，同步切换当前激活的会话与右侧 AI 上下文
        if (e.Pane?.DataContext is SshSessionService session)
        {
            _vm.SessionManager.ActiveSession = session;
        }
        else if (e.Pane?.Id is { } paneId)
        {
            var matched = _vm.SessionManager.Sessions.FirstOrDefault(s => s.DockId == paneId);
            if (matched is not null)
            {
                _vm.SessionManager.ActiveSession = matched;
            }
        }
    }

    private void OnSessionActivationRequested(SshSessionService session)
    {
        if (Dock.Workspace.FindPane(session.DockId) is { } pane)
        {
            Dock.Activate(pane);
        }
    }

    private void OnAgentPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _vm is not null)
        {
            if (_vm.SendAgentPromptCommand.CanExecute(null))
            {
                _vm.SendAgentPromptCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void OnResetLayout(object? sender, RoutedEventArgs e) => Dock.LoadLayout(_declaredLayout);
}
