using System.Runtime.ExceptionServices;
using System.Windows;
using LingoCaption.Models;

namespace LingoCaption.Tests;

public sealed class OverlayWindowSmokeTests
{
    [Fact]
    public async Task ShowPreview_LoadsXamlAndDisplaysSubtitlePanel()
    {
        var completed = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var window = new OverlayWindow();
                window.Configure(
                    TranslationSessionOptions.SessionMode.Translation,
                    showSource: false,
                    fontSize: 34);
                window.ShowPreview();

                Assert.True(window.IsVisible);
                Assert.Equal("LingoCaption 字幕", window.Title);
                Assert.Equal(Visibility.Visible, window.SubtitlePanel.Visibility);
                window.Close();
                completed.TrySetResult(null);
            }
            catch (Exception ex)
            {
                completed.TrySetResult(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        var exception = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        thread.Join(TimeSpan.FromSeconds(5));
        if (exception is not null)
        {
            ExceptionDispatchInfo.Capture(exception).Throw();
        }
    }
}
