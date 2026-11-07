using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using StudySub.Captions.Core;

namespace StudySub.Captions;

public partial class MainWindow
{
    // Fixed synthetic records and real WPF button events. No audio, ASR or API.
    private async Task RunLifecycleAcceptanceAsync()
    {
        var output = Path.Combine(AppContext.BaseDirectory, "lifecycle-result.json");
        var result = new Dictionary<string, object> { ["audioOpened"] = false, ["apiCalled"] = false };
        try
        {
            if (_sessions.Count != 0 || File.Exists(output)) throw new InvalidOperationException("Fresh test directory required");
            var first = new CaptionSession { Title = "Synthetic first", EndedAt = DateTimeOffset.Now };
            _active = new CaptionSession { Title = "Synthetic second" };
            _sessions.Add(first); _sessions.Add(_active); _store.Save(first); _store.Save(_active);
            SessionBox.SelectedItem = _active;
            HistorySearch.Text = "Synthetic first";
            if (SessionBox.Items.Count != 1) throw new InvalidOperationException("History filter failed");
            HistorySearch.Text = ""; SessionBox.SelectedItem = _active;
            if (SessionBox.Items.Count != 2 || first.Id == _active.Id) throw new InvalidOperationException("Separate sessions missing");
            result["separateSessionsAndFilter"] = true;
            _running = true; OverlayToggle.IsChecked = true;
            foreach (var field in new[] { "_sourcePauseButton", "_chinesePauseButton" })
            {
                var button = (Button)typeof(DualCaptionOverlay).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_overlay)!;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitPause();
                if (!_paused || !button.IsEnabled) throw new InvalidOperationException("Pause button did not finish");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitPause();
                if (_paused || !button.IsEnabled) throw new InvalidOperationException("Resume button did not finish");
            }
            result["bothOverlayButtonsPauseResume"] = true;
            _extensionMode = true;
            await StopAsync();
            if (_overlay is not null || _running || StartButton.IsEnabled) throw new InvalidOperationException("Stopped extension overlay/control remains active");
            result["stopClosesBothOverlays"] = true;
            if (_store.Load().Count() != 2) throw new InvalidOperationException("History not persisted separately");
            result["twoSavedSessions"] = true;
            _pausing = true;
            _ = Dispatcher.InvokeAsync(async () => { await Task.Delay(250); _pausing = false; });
            var started = DateTimeOffset.UtcNow;
            await FinishExtensionSessionAsync();
            if (DateTimeOffset.UtcNow - started < TimeSpan.FromMilliseconds(200) || !_extensionExiting || !_allowClose)
                throw new InvalidOperationException("Exit did not await pause and complete close");
            result["disconnectDuringPauseWaitsThenCloses"] = true;
        }
        catch (Exception error) { result["error"] = error.ToString(); Environment.ExitCode = 1; }
        finally
        {
            File.WriteAllText(output, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            _running = _pausing = _stopping = false; _allowClose = true; _overlay?.Close(); Close();
        }

        async Task WaitPause()
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (_pausing && DateTimeOffset.UtcNow < deadline) await Task.Delay(50);
            if (_pausing) throw new TimeoutException("Overlay pause transition stuck");
        }
    }
}
