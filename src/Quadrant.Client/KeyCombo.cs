using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace Quadrant.Client;

/// <summary>A keyboard shortcut drawn as key caps, from a comma-separated list of keys.</summary>
public sealed partial class KeyCombo : StackPanel
{
    public KeyCombo()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 4;
    }

    public string Keys
    {
        get => string.Join(',', Children.OfType<Border>().Select(b => ((TextBlock)b.Child).Text));
        set
        {
            Children.Clear();
            foreach (var key in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                Children.Add(new Border
                {
                    Style = (Style)Application.Current.Resources["KeyCapStyle"],
                    Child = new TextBlock { Text = key, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center },
                });
            }

            AutomationProperties.SetName(this, value.Replace(',', '+'));
        }
    }
}
