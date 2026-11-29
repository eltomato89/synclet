using Avalonia;
using Avalonia.Markup.Xaml;

namespace Synclet.Desktop.UI;

public class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
}
