using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Clicky.Windows.Overlay;

/// <summary>
/// One keyboard key drawn like a physical key cap (a raised face with a deeper bottom edge), shared by the history peek's empty
/// state and the guide card. A lit cap takes the accent colour while the user holds that key. Colours come from the design
/// tokens of <paramref name="tokenSource"/>'s resources.
/// </summary>
internal static class KeyCapVisual
{
    public static Border Create(string key, FrameworkElement tokenSource, double fontSize = 11)
    {
        Border keyCap = new()
        {
            BorderThickness = new Thickness(1, 1, 1, 2),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(fontSize * 0.6, 1, fontSize * 0.6, 2),
            Child = new TextBlock
            {
                Text = key,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontWeight = FontWeights.SemiBold,
                FontSize = fontSize
            }
        };
        SetLit(keyCap, isLit: false, tokenSource);
        return keyCap;
    }

    public static void SetLit(Border keyCap, bool isLit, FrameworkElement tokenSource)
    {
        keyCap.Background = Token(tokenSource, isLit ? "DS.Accent" : "DS.Surface3");
        keyCap.BorderBrush = Token(tokenSource, isLit ? "DS.AccentHover" : "DS.BorderStrong");
        ((TextBlock)keyCap.Child).Foreground = isLit ? Brushes.White : Token(tokenSource, "DS.TextSecondary");
    }

    private static Brush Token(FrameworkElement tokenSource, string key) => (Brush)tokenSource.FindResource(key);
}
