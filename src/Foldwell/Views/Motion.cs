using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Foldwell.Views;

internal static class Motion
{
    internal static bool Reduced { get; set; }
    internal static bool Enabled => !Reduced && SystemParameters.ClientAreaAnimation;

    internal static void Reveal(UIElement element, double offsetX = 0, double offsetY = 0)
    {
        if (!Enabled || element is FrameworkElement { IsLoaded: false }) return;
        element.BeginAnimation(UIElement.OpacityProperty, Enter(.92, 1));
        if (offsetX == 0 && offsetY == 0) return;
        var offset = element.RenderTransform as TranslateTransform;
        if (offset is null || offset.IsFrozen)
        {
            if (element.RenderTransform is { } transform && !transform.Value.IsIdentity) return;
            offset = new TranslateTransform();
            element.RenderTransform = offset;
        }
        if (offsetX != 0) offset.BeginAnimation(TranslateTransform.XProperty, Enter(offsetX, 0));
        if (offsetY != 0) offset.BeginAnimation(TranslateTransform.YProperty, Enter(offsetY, 0));
    }

    private static DoubleAnimation Enter(double from, double to) =>
        new(from, to, TimeSpan.FromMilliseconds(130)) { FillBehavior = FillBehavior.Stop, DecelerationRatio = .82 };
}
