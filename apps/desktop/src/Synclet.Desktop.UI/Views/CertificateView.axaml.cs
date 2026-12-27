using Avalonia.Controls;
using Avalonia.Threading;

namespace Synclet.Desktop.UI.Views;

public partial class CertificateView : UserControl
{
    public CertificateView()
    {
        InitializeComponent();
        // The content behind the prompt is disabled; the keyboard focus starts on the safe answer.
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => CancelButton.Focus());
    }
}
