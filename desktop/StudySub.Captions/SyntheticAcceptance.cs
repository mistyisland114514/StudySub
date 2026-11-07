using System.IO;
using System.Text.Json;
using System.Windows;
using StudySub.Captions.Core;

namespace StudySub.Captions;

public partial class MainWindow
{
    // Development-only explicit CLI entry: no injected captions or fake translations.
    // Run from a fresh, separate build directory, never against existing history.
    private async Task RunSyntheticAcceptanceAsync()
    {
        var output = Path.Combine(AppContext.BaseDirectory, "synthetic-acceptance");
        void Report(string name, object value) => File.WriteAllText(Path.Combine(output, name),
            JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
        try
        {
            if (_sessions.Count != 0 || Directory.Exists(output))
                throw new InvalidOperationException("Synthetic acceptance requires a fresh application directory and no history");
            Directory.CreateDirectory(output);
            TitleBox.Text = "合成英语浏览器端到端验收";
            var targetFile = Path.Combine(AppContext.BaseDirectory, "synthetic-target.json");
            if (File.Exists(targetFile))
            {
                var selected = JsonSerializer.Deserialize<AudioApplication>(File.ReadAllText(targetFile))
                    ?? throw new InvalidDataException("No synthetic target identity");
                SourceMode.SelectedIndex = selected.MicrophoneId is null ? 1 : 2;
                ApplicationBox.ItemsSource = new[] { selected }; ApplicationBox.SelectedIndex = 0;
            }
            OverlayToggle.IsChecked = true;
            StartClick(this, new RoutedEventArgs());
            var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (_starting && DateTimeOffset.UtcNow < deadline) await Task.Delay(100);
            if (!_running) throw new InvalidOperationException("Acceptance start failed: " + StatusText.Text);
            Report("ready.json", new { running = true, source = "real Windows captions bridge", syntheticTextInjected = false });
            deadline = DateTimeOffset.UtcNow.AddSeconds(90);
            var previews = new List<object>();
            while (!File.Exists(Path.Combine(output, "stop.signal")) && DateTimeOffset.UtcNow < deadline)
            {
                if (File.Exists(Path.Combine(output, "pause.signal")) && !_paused && !File.Exists(Path.Combine(output, "paused.json")))
                {
                    PauseClick(this, new RoutedEventArgs());
                    while (_pausing) await Task.Delay(100);
                    Report("paused.json", new { paused = _paused, microphoneReleased = _audioRoute is null, status = StatusText.Text });
                }
                if (File.Exists(Path.Combine(output, "resume.signal")) && _paused && !File.Exists(Path.Combine(output, "resumed.json")))
                {
                    PauseClick(this, new RoutedEventArgs());
                    while (_pausing) await Task.Delay(100);
                    Report("resumed.json", new { resumed = !_paused, microphoneConnected = _audioRoute is not null, status = StatusText.Text });
                }
                if (!string.IsNullOrWhiteSpace(LiveChinese.Text))
                    previews.Add(new { source = LiveOriginal.Text, chinese = LiveChinese.Text });
                if (previews.Count > 50) previews.RemoveAt(0);
                await Task.Delay(300);
            }
            await StopAsync();
            if (_active is null) throw new InvalidOperationException("No synthetic session recorded");
            foreach (var format in new[] { "md", "txt", "csv", "json", "docx" })
                SessionExporter.Write(_active, Path.Combine(output, "browser-test." + format), format);
            Report("result.json", new { sessionId = _active.Id, records = _active.Records.Count,
                translated = _active.Records.Count(r => !string.IsNullOrWhiteSpace(r.TranslationText)),
                previewObserved = previews.Count > 0, previews, syntheticTextInjected = false,
                exportFormats = new[] { "md", "txt", "csv", "json", "docx" } });
        }
        catch (Exception error)
        {
            if (Directory.Exists(output)) Report("error.json", new { error = error.ToString() });
        }
        finally
        {
            if (_running) await StopAsync();
            Close();
        }
    }
}
