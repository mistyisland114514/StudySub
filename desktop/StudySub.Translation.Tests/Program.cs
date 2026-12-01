using System.Net;
using System.Text;
using System.Text.Json;
using StudySub.Captions;

var count = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception(label); count++; }
void Reject(Action action, string label) { try { action(); } catch { count++; return; } throw new Exception(label); }
var setting = new TranslationSettings("compatible", "https://api.example.test/v1/chat/completions", "example-model");
Check(new TranslationSettings().Provider == "google", "free default");
Check(JsonSerializer.Deserialize<TranslationSettings>("{\"Provider\":\"google\",\"Endpoint\":\"\",\"Model\":\"\"}")!.IdleStopMinutes == 8, "older settings default idle time to eight minutes");
Check((new TranslationSettings(IdleStopMinutes: 0)).Validate() is not null, "zero disables idle stop");
Reject(() => new TranslationSettings(IdleStopMinutes: -1).Validate(), "invalid idle stop rejected");
foreach (var url in new[] { "http://example.test/v1/chat/completions", "https://user:password@example.test/v1/chat/completions", "https://example.test/v1/chat/completions?key=secret", "file:///tmp/chat", "https://example.test/", "https://example.test/v1/chat/completions#key" })
    Reject(() => (setting with { Endpoint = url }).Validate(), "unsafe endpoint");
Check((setting with { Endpoint = "http://127.0.0.1:2345/v1/chat/completions" }).Validate().IsLoopback, "local provider");
Reject(() => (setting with { Model = "" }).Validate(), "empty model");
Reject(() => (setting with { Provider = "unknown" }).Validate(), "unknown provider");
var handler = new FakeHandler();
using var service = new TranslationService(handler); service.Configure(setting, "synthetic-test-key");
handler.Run = async (request, token) =>
{
    Check(request.Method == HttpMethod.Post && request.RequestUri!.AbsoluteUri == setting.Endpoint, "exact endpoint");
    Check(request.Headers.Authorization!.ToString() == "Bearer synthetic-test-key", "auth header");
    var body = await request.Content!.ReadAsStringAsync(token); using var doc = JsonDocument.Parse(body);
    Check(!body.Contains("synthetic-test-key") && doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() == "ニューラルネットワークはデータから学習します。", "Japanese input separate from instructions");
    Check(doc.RootElement.GetProperty("model").GetString() == "example-model", "model selection");
    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"神经网络从数据中学习。\"}}]}") };
};
Check(await service.TranslateAsync("ニューラルネットワークはデータから学習します。", "zh-CN", default) == "神经网络从数据中学习。", "translated Japanese");
foreach (var status in new[] { 401, 429, 500, 302 })
{
    var before = handler.Calls;
    handler.Run = (_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("sensitive provider error synthetic-test-key") });
    try { await service.TranslateAsync("hello", "zh-CN", default); throw new Exception("unexpected success"); }
    catch (InvalidOperationException ex) { Check(ex.Message.Contains($"HTTP {status}") && !ex.Message.Contains("synthetic-test-key"), "safe error"); }
    Check(handler.Calls == before + 1, "no paid automatic retry/fallback");
}
foreach (var body in new[] { "{}", "{\"choices\":[{\"message\":{\"content\":\"\"}}]}", "{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"content\":\"truncated\"}}]}" })
{
    handler.Run = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    try { await service.TranslateAsync("hello", "zh-CN", default); throw new Exception("unexpected success"); } catch (InvalidOperationException) { count++; }
}
handler.Run = async (_, token) => { await Task.Delay(5000, token); return new HttpResponseMessage(HttpStatusCode.OK); };
using (var cancel = new CancellationTokenSource(30))
{ try { await service.TranslateAsync("hello", "zh-CN", cancel.Token); throw new Exception("no cancellation"); } catch (OperationCanceledException) { count++; } }
Reject(() => service.Configure(setting, ""), "missing key");
Reject(() => service.Configure(setting, "key\nheader"), "header injection");
var path = Path.Combine(Path.Combine(Environment.CurrentDirectory, "build", "translation-validation"), "studysub-config-test-" + Guid.NewGuid().ToString("N"));
try
{
    var store = new TranslationSettingsStore(path); Check(store.Load().Provider == "google", "fresh store default");
    store.Save(setting, "synthetic-test-key");
    Check(store.Load() == setting && store.ReadKey() == "synthetic-test-key", "DPAPI roundtrip");
    Check(!File.ReadAllText(Path.Combine(path, "translation.json")).Contains("synthetic-test-key"), "no plaintext at rest");
    store.Save(new(), ""); Check(store.Load().Provider == "google" && store.ReadKey() == "synthetic-test-key", "free switch retains encrypted key");
    store.ForgetKey(); Check(store.ReadKey() == "", "forget key");
    File.WriteAllText(Path.Combine(path, "translation.json"), "broken");
    store.Save(new(), ""); Check(store.Load().Provider == "google", "repair malformed settings");
}
finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
Console.WriteLine($"PASS {count} translation checks; fake handler only, no paid API called.");
sealed class FakeHandler : HttpMessageHandler
{
    public int Calls;
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Run = null!;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) { Calls++; return Run(request, token); }
}
