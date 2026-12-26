using System.Windows.Threading;
using FastTranslation.Core;
using Xunit;
using static FastTranslation.Platform.Windows.Tests.OverlayTestThread;

namespace FastTranslation.Platform.Windows.Tests;

[Collection("WpfOverlay")]
public class SelectionToolbarTests
{
    [Fact]
    public void DoubleClickPlacement_FollowsCursorNotSelectionRect()
    {
        RunInSta(() =>
        {
            var work = MonitorWorkArea.ForPoint(new ScreenPoint(200, 180)).WorkPhysical;
            var anchor = new ScreenPoint(work.X + Math.Min(180, work.Width / 4), work.Y + Math.Min(150, work.Height / 4));
            var selection = new ScreenRect(work.X + Math.Max(0, work.Width - 220), work.Y + 40, 200, 40);
            var captured = new CapturedSelection(
                "word",
                [selection],
                anchor,
                CaptureMethod.UiAutomation,
                "notepad",
                1,
                null,
                IsWritable: false,
                AnchorAtCursor: true);
            using var toolbar = new SelectionToolbar();
            toolbar.ShowAt(captured);

            Assert.True(toolbar.ContainsPhysical(new ScreenPoint(anchor.X + 10, anchor.Y + 16)));
            Assert.False(toolbar.ContainsPhysical(new ScreenPoint(anchor.X, anchor.Y)));
        });
    }

    [Fact]
    public void DragPlacement_StaysUnderSelectionRect()
    {
        RunInSta(() =>
        {
            var work = MonitorWorkArea.ForPoint(new ScreenPoint(200, 180)).WorkPhysical;
            var right = work.X + Math.Max(0, work.Width - 10);
            var selection = new ScreenRect(right - 200, work.Y + 60, 200, 40);
            var captured = new CapturedSelection(
                "word",
                [selection],
                new ScreenPoint(selection.X + selection.Width, selection.Y + selection.Height),
                CaptureMethod.UiAutomation,
                "notepad",
                1,
                null,
                IsWritable: false);
            using var toolbar = new SelectionToolbar();
            toolbar.ShowAt(captured);

            // 贴选区下方且右缘对齐选区右缘，物理命中区域与离屏点分明。
            Assert.True(toolbar.ContainsPhysical(new ScreenPoint(selection.X + selection.Width - 4, selection.Y + selection.Height + 8)));
            Assert.False(toolbar.ContainsPhysical(new ScreenPoint(200, 180)));
        });
    }
}

internal static class OverlayTestThread
{
    internal static void RunInSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
