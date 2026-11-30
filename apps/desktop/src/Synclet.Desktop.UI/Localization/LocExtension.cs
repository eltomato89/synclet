namespace Synclet.Desktop.UI.Localization;

/// <summary>XAML: <c>Text="{l:Loc App_Title}"</c> → <see cref="Strings.Get"/> of the key.</summary>
public sealed class LocExtension(string key)
{
    public string Key { get; } = key;

    public string ProvideValue(IServiceProvider serviceProvider) => Strings.Get(Key);
}
