using Avalonia.Threading;
using TKCode.Arc;

namespace Vesper.Views;

public partial class FullAccessDialog : Dialog
{
    public FullAccessDialog()
    {
        InitializeComponent();
        CancelButton.Loaded += (_, _) => Dispatcher.UIThread.Post(() => CancelButton.Focus(), DispatcherPriority.Input);
    }
}
