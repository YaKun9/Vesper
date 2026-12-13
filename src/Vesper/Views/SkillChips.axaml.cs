using Avalonia.Controls;
using Avalonia.Interactivity;
using Vesper.Skills;
using Vesper.ViewModels;

namespace Vesper.Views;

public partial class SkillChips : UserControl
{
    public SkillChips() => InitializeComponent();

    private void OnRemove(object? sender, RoutedEventArgs e)
    {
        var chip = (SelectedSkill)((Control)sender!).DataContext!;
        var composer = ((MainViewModel)DataContext!).Composer;
        composer.Skills.Remove(chip.Id);
        composer.SelectText(composer.Prompt.Length, composer.Prompt.Length);
    }
}
