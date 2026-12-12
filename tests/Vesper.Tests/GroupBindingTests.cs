using Avalonia.Controls;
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
}
