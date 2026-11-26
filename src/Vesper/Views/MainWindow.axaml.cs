using Avalonia.Controls;
using TKCode.Arc;
using Vesper.Settings;

namespace Vesper.Views;

public partial class MainWindow : ArcWindow
{
    public MainWindow()
    {
        InitializeComponent();
        AppSettings.Current.TrackWindow(this);
    }
}
