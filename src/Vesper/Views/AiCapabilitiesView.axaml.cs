using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.Models;
using Vesper.ViewModels;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Views;

public partial class AiCapabilitiesView : UserControl
{
    public AiCapabilitiesView() => InitializeComponent();

    private static string Source(bool? state, bool declared)
    {
        if (declared)
        {
            return AppLangResources.Get(ModelDeclared);
        }
        return AppLangResources.Get(state.HasValue ? ModelOverride : ModelAutomatic);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        var item = (AiModelDraft)DataContext!;
        ShowLevels(item);
        RefreshSources(item);
        item.PropertyChanged += OnModelChanged;
        Unloaded += OnUnloaded;

        void OnUnloaded(object? source, RoutedEventArgs args)
        {
            item.PropertyChanged -= OnModelChanged;
            Unloaded -= OnUnloaded;
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        var item = (AiModelDraft)sender!;
        if (e.PropertyName == nameof(AiModelDraft.EffortOptions))
        {
            ShowLevels(item);
        }
        if (e.PropertyName is nameof(AiModelDraft.Images) or nameof(AiModelDraft.Tools) or nameof(AiModelDraft.DeclaredImages) or nameof(AiModelDraft.DeclaredTools))
        {
            RefreshSources(item);
        }
    }

    private void ShowLevels(AiModelDraft item)
    {
        Levels.Children.Clear();
        foreach (var level in item.EffortOptions)
        {
            var option = new Checkbox { Padding = default, Content = AiReasoning.Label(level), Tag = level, IsChecked = item.HasEffort(level) };
            option.Click += (_, _) => item.SetEffort(level, option.IsChecked == true);
            Levels.Children.Add(option);
        }
    }

    private void RefreshSources(AiModelDraft item)
    {
        ToolTip.SetTip(Images, Source(item.Images, item.DeclaredImages));
        ToolTip.SetTip(Tools, Source(item.Tools, item.DeclaredTools));
    }
}
