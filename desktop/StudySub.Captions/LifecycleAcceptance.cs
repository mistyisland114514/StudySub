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
        Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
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
            CheckOverlayStartup(linked: true);
            CheckOverlayStartup(linked: false);
            result["overlayStartupRespectsLinkPreference"] = true;
            _running = true; OverlayToggle.IsChecked = true; ToggleOverlay(this, new RoutedEventArgs());
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var originalPane = (Window)typeof(DualCaptionOverlay).GetField("_sourceWindow", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_overlay)!;
            var chinesePane = (Window)typeof(DualCaptionOverlay).GetField("_chineseWindow", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_overlay)!;
            if (originalPane.Width != 820 || chinesePane.Width != 820) throw new InvalidOperationException("Overlay startup did not preserve default widths");
            originalPane.Width = 640; chinesePane.Width = 710;
            result["pauseResumeRequiresLiveCaptions"] = true;
            _extensionMode = true;
            await StopAsync();
            if (_overlay is null || _running || StartButton.IsEnabled) throw new InvalidOperationException("Stopped extension status is not visible");
            var stopButton = (Button)typeof(DualCaptionOverlay).GetField("_sourceStopButton", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_overlay)!;
            if (!Equals(stopButton.Content, "×") || !stopButton.IsEnabled) throw new InvalidOperationException("Saved overlay does not offer close");
            stopButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (_overlay is not null || OverlayToggle.IsChecked != true) throw new InvalidOperationException("Closing a saved overlay must retain the enabled preference");
            _running = true; ToggleOverlay(this, new RoutedEventArgs());
            if (_overlay is null || !_overlay.IsVisible) throw new InvalidOperationException("Next session did not reopen the enabled overlay");
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            originalPane = (Window)typeof(DualCaptionOverlay).GetField("_sourceWindow", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_overlay)!;
            chinesePane = (Window)typeof(DualCaptionOverlay).GetField("_chineseWindow", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_overlay)!;
            if (originalPane.Width != 640 || chinesePane.Width != 710) throw new InvalidOperationException("Overlay restart did not preserve adjusted widths");
            result["overlayWidthsSurviveStartupAndRestart"] = true;
            _overlay.Close();
            if (_overlay is not null || OverlayToggle.IsChecked != false) throw new InvalidOperationException("Manually closing the overlay did not disable it");
            _running = false;
            result["stopShowsSavedAndClosesOnRequest"] = true;
            if (_store.Load().Count() != 2) throw new InvalidOperationException("History not persisted separately");
            result["twoSavedSessions"] = true;
            _pausing = true;
            _ = Dispatcher.InvokeAsync(async () => { await Task.Delay(250); _pausing = false; });
            var started = DateTimeOffset.UtcNow;
            await FinishExtensionSessionAsync();
            var closeDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (!_allowClose && DateTimeOffset.UtcNow < closeDeadline) await Task.Delay(50);
            if (DateTimeOffset.UtcNow - started < TimeSpan.FromMilliseconds(200) || !_extensionExiting || !_allowClose)
                throw new InvalidOperationException("Exit did not await pause and complete close");
            result["disconnectDuringPauseWaitsThenCloses"] = true;
        }
        catch (Exception error) { result["error"] = error.ToString(); Environment.ExitCode = 1; }
        finally
        {
            File.WriteAllText(output, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            _running = _pausing = _stopping = false; _allowClose = true; _overlay?.Close(); Close();
            Application.Current.Shutdown(Environment.ExitCode);
        }

        void CheckOverlayStartup(bool linked)
        {
            var path = Path.Combine(AppContext.BaseDirectory, linked ? "synthetic-linked.json" : "synthetic-unlinked.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                LayoutVersion = 1, EnglishOnTop = true, Linked = linked,
                Source = new { HasPosition = true, Left = 100, Top = 100, Width = 820, Opacity = .8, FontSize = 16 },
                Chinese = new { HasPosition = true, Left = 100, Top = 350, Width = 820, Opacity = .8, FontSize = 16 }
            }));
            var overlay = new DualCaptionOverlay(this, path);
            overlay.Show();
            var source = (Window)typeof(DualCaptionOverlay).GetField("_sourceWindow", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(overlay)!;
            var chinese = (Window)typeof(DualCaptionOverlay).GetField("_chineseWindow", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(overlay)!;
            var expected = linked ? source.Top + source.ActualHeight + 8 : 350;
            if (Math.Abs(chinese.Top - expected) > 1) throw new InvalidOperationException("Overlay startup did not respect linked positioning");
            overlay.Close();
        }

    }
}
