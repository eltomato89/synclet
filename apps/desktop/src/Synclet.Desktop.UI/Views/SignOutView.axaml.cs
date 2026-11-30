using Avalonia.Controls;
using Avalonia.Threading;

namespace Synclet.Desktop.UI.Views;

public partial class SignOutView : UserControl
{
    public SignOutView()
    {
        InitializeComponent();
        // The content behind the prompt is disabled; move the keyboard focus into the prompt.
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => CancelButton.Focus());
    }
}
