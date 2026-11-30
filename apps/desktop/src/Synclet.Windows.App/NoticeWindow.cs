using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Synclet.Windows.App.Localization;

namespace Synclet.Windows.App;

/// <summary>A short message to the user (e.g. the sync folder was kept after signing out).</summary>
internal sealed class NoticeWindow : Window
{
    public NoticeWindow(string title, string message)
    {
        Title = title;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        try
        {
            using var icon = AssetLoader.Open(new Uri("avares://Synclet.Desktop.UI/Assets/synclet.ico"));
            Icon = new WindowIcon(icon);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
        }
        var ok = new Button
        {
            Content = AppStrings.Get("Notice_Ok"),
            HorizontalAlignment = HorizontalAlignment.Right,
            IsDefault = true,
            IsCancel = true,
            MinWidth = 80,
        };
        ok.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16,
            Children =
            {
                new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                ok,
            },
        };
    }
}
