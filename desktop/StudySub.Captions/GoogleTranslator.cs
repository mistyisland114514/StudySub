// Adapted from upstream TranslateAPI.Google, Apache-2.0. No embedded API keys.
using System.Net;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace StudySub.Captions;

public sealed class GoogleTranslator
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(8) };
    public async Task<string> TranslateAsync(string text, string language, CancellationToken token)
    {
        if (text.Length > 6000) throw new InvalidOperationException("单句过长，已保留原文；请停止后拆分或手动补译。");
        var url = "https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl=auto&tl=" + Uri.EscapeDataString(language) + "&q=" + Uri.EscapeDataString(text);
        for (var attempt = 0; ; attempt++)
        {
            using var response = await Client.GetAsync(url, token);
            if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt < 2)
            { await Task.Delay(TimeSpan.FromSeconds(1 << attempt), token); continue; }
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"免费翻译暂不可用（HTTP {(int)response.StatusCode}）。原文已保存，可稍后重译。");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            return json.RootElement[0][0].GetString() ?? throw new InvalidDataException("翻译服务返回了空内容");
        }
    }
}
