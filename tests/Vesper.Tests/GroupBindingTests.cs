using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TKCode.Arc;
using Vesper.Models;
using Vesper.Services;
using Vesper.ViewModels;
using Vesper.Views;

namespace Vesper.Tests;

public sealed class GroupBindingTests
{
    [AvaloniaFact]
    public void HostPaneBindsBatchSelectionToCurrentFilter()
    {
        using var sessions = new SessionManager();
        var vm = new MainViewModel(sessions, new OpsAgentService(sessions));
        vm.HostList.Reload([new HostProfile { Group = "North" }, new HostProfile { Group = "South" }]);
        var view = new MainView { DataContext = vm };
        var window = new Window { Width = 1150, Height = 750, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var selector = Assert.Single(view.GetVisualDescendants().OfType<Select>(), s => ReferenceEquals(s.ItemsSource, vm.HostList.Groups));
            Assert.Equal(0, selector.SelectedIndex);
            selector.SelectedIndex = 2;
            vm.HostList.ToggleBatchCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var row = Assert.Single(vm.HostList.Rows);
            var checkbox = Assert.Single(view.GetVisualDescendants().OfType<Checkbox>(), c => ReferenceEquals(c.DataContext, row));
            Assert.True(checkbox.IsVisible);
            checkbox.IsChecked = true;
            Assert.Equal(1, vm.HostList.SelectionCount);
            selector.SelectedIndex = 3;
            Assert.False(vm.HostList.HasSelection);
            Assert.Equal("South", Assert.Single(vm.HostList.Rows).Profile.Group);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeyboardNavigationMovesFocusToTheRequestedHost(bool batch)
    {
        using var sessions = new SessionManager();
        var vm = new MainViewModel(sessions, new OpsAgentService(sessions));
        vm.HostList.Reload([.. Enumerable.Range(0, 32).Select(i => new HostProfile { Name = $"host{i:D2}" })]);
        vm.HostList.IsBatchMode = batch;
        var view = new MainView { DataContext = vm };
        var window = new Window { Width = 1150, Height = 750, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var items = Assert.Single(view.GetVisualDescendants().OfType<HostRows>());
            Assert.True(ActionAt(0).Focus());
            foreach (var (key, index) in new[] { (Key.Down, 1), (Key.End, 31), (Key.Up, 30), (Key.Home, 0), (Key.Up, 0) })
            {
                var current = Assert.IsType<Control>(window.FocusManager!.GetFocusedElement(), exactMatch: false);
                current.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
                window.UpdateLayout();
                Assert.Same(ActionAt(index), window.FocusManager.GetFocusedElement());
            }
            Assert.False(vm.HostList.HasSelection);

            Control ActionAt(int index)
            {
                var row = Assert.IsType<Border>(items.ContainerFromIndex(index));
                Assert.Same(vm.HostList.Rows[index], row.DataContext);
                var controls = row.GetVisualDescendants();
                return batch ? Assert.Single(controls.OfType<Checkbox>()) : Assert.Single(controls.OfType<Avalonia.Controls.Button>(), button => button.Command == vm.SelectHostCommand);
            }
        }
        finally
        {
            window.Close();
        }
    }
}
