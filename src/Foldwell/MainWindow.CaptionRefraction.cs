extern alias MercurySearch;

using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using DesktopLens = MercurySearch::Foldwell.Search.DesktopLens;

namespace Foldwell;

public partial class MainWindow
{
    private Image? captionReflection;
    private DesktopLens? captionLens;
    private DispatcherTimer? captionRefresh, captionExposure;

    private void QueueCaptionRefraction()
    {
        captionRefresh?.Stop();
        if (!captionMaterial || !IsVisible || WindowState == WindowState.Minimized)
        {
            captionExposure?.Stop();
            captionLens?.Dispose();
            if (captionReflection is not null) captionReflection.Visibility = Visibility.Collapsed;
            return;
        }

        captionRefresh ??= new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background,
            (_, _) =>
            {
                captionRefresh?.Stop();
                RefreshCaptionRefraction();
            }, Dispatcher);
        captionRefresh.Start();
    }

    private void RefreshCaptionRefraction()
    {
        if (windowCaption is null || captionReflection is null || !windowCaption.IsVisible) return;
        captionReflection.Visibility = Visibility.Visible;
        captionReflection.Opacity = isDark ? .36 : .09;
        captionLens ??= new DesktopLens(captionReflection, captionReflection, radius: 7);
        captionLens.Start(new WindowInteropHelper(this).Handle, Stopwatch.GetTimestamp());
        captionLens.ExposeForScreenshot(false);

        // Stop sampling after the new frame. Leave the workspace visible to screen sharing and screen context.
        captionExposure ??= new DispatcherTimer(TimeSpan.FromMilliseconds(180), DispatcherPriority.Background,
            (_, _) =>
            {
                captionExposure?.Stop();
                if (captionLens?.ExposeForScreenshot(true) == false) captionLens.Dispose();
            }, Dispatcher);
        captionExposure.Stop();
        captionExposure.Start();
    }
}
