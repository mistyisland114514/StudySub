using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using StudySub.Captions.Core;

namespace StudySub.Captions;

internal sealed class BrowserControlClient
{
    private readonly string _dataDirectory;
    private readonly string _hostPath;
    private string? _selectedGeneration;

    internal sealed record ConnectionChoice(string Generation, string Label);

    public BrowserControlClient(RuntimePaths paths, string programDirectory)
    {
        _dataDirectory = paths.DataDirectory;
        _hostPath = Path.Combine(programDirectory, "StudySub.ExtensionHost.exe");
    }

    public async Task<IReadOnlyList<ConnectionChoice>> DiscoverConnectionsAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.Combine(_dataDirectory, "control");
        if (!Directory.Exists(directory)) return Array.Empty<ConnectionChoice>();
        var result = new List<ConnectionChoice>();
        foreach (var path in Directory.EnumerateFiles(directory, "browser-control-*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                if (info.Length is <= 0 or > BrowserControlProtocol.MaximumFrameBytes) continue;
                var descriptor = JsonSerializer.Deserialize<BrowserControlDiscovery>(await File.ReadAllBytesAsync(path, cancellationToken),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (BrowserControlProtocol.ValidateDiscovery(descriptor, _hostPath, DateTimeOffset.UtcNow, out _))
                    result.Add(new ConnectionChoice(descriptor!.Generation, $"本地扩展实例 PID {descriptor.ServerProcessId}"));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException)
            { if (error is OperationCanceledException) throw; }
        }
        return result.OrderBy(item => item.Label, StringComparer.CurrentCulture).ToArray();
    }

    public void SelectConnection(string generation)
    {
        if (string.IsNullOrWhiteSpace(generation)) throw new ArgumentException("Control connection id is required.", nameof(generation));
        _selectedGeneration = generation;
    }

    public async Task<BrowserControlResponse> RequestAsync(string operation, string? sessionId = null,
        object? data = null, CancellationToken cancellationToken = default)
    {
        if (!BrowserControlProtocol.IsAllowedOperation(operation)) throw new InvalidOperationException("不支持的浏览器控制请求。");
        var connections = await DiscoverConnectionsAsync(cancellationToken);
        var selected = _selectedGeneration is null ? connections.Count == 1 ? connections[0] : null : connections.FirstOrDefault(item => item.Generation == _selectedGeneration);
        if (selected is null)
            throw new InvalidOperationException(connections.Count > 1
                ? "发现多个扩展控制连接，请先在连接列表中选定实例，再刷新标签页。"
                : "浏览器控制连接尚未就绪或已过期，请先打开扩展面板并重新选择连接。 ");
        var descriptorPath = Path.Combine(_dataDirectory, "control", $"browser-control-{selected.Generation}.json");
        BrowserControlDiscovery? descriptor;
        try
        {
            var descriptorInfo = new FileInfo(descriptorPath);
            if (descriptorInfo.Length is <= 0 or > BrowserControlProtocol.MaximumFrameBytes)
                throw new InvalidDataException("Browser control descriptor too large.");
            var bytes = await File.ReadAllBytesAsync(descriptorPath, cancellationToken);
            descriptor = JsonSerializer.Deserialize<BrowserControlDiscovery>(bytes,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (FileNotFoundException) { throw new InvalidOperationException("浏览器控制连接已关闭，请重新选择扩展实例。 "); }
        if (!BrowserControlProtocol.ValidateDiscovery(descriptor, _hostPath, DateTimeOffset.UtcNow, out var failure))
            throw new InvalidOperationException("浏览器控制连接不可用（" + failure + "），请重新打开扩展面板。 ");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(operation is "stop_save" or "set_paused" ? TimeSpan.FromSeconds(85) : operation == "prepare_start" ? TimeSpan.FromSeconds(25) : TimeSpan.FromSeconds(12));
        using var pipe = new NamedPipeClientStream(".", descriptor!.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous);
        try { await pipe.ConnectAsync(3000, timeout.Token); }
        catch (TimeoutException) { throw new InvalidOperationException("浏览器控制管道连接超时；扩展可能已关闭。 "); }
        if (!BrowserControlPipeIdentity.IsExpectedServer(pipe, descriptor))
            throw new InvalidOperationException("浏览器控制服务身份与发现信息不一致。 ");
        using var process = Process.GetCurrentProcess();
        var requestId = BrowserControlProtocol.CreateRequestId();
        var request = new BrowserControlRequest(requestId, descriptor.Generation, operation, sessionId,
            data is null ? default : JsonSerializer.SerializeToElement(data));
        await BrowserControlProtocol.WriteFrameAsync(pipe, new BrowserControlHandshake(descriptor.Nonce,
            descriptor.Generation, process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc(),
            Environment.ProcessPath ?? throw new InvalidOperationException("无法确认桌面程序路径。")), timeout.Token);
        await BrowserControlProtocol.WriteFrameAsync(pipe, new BrowserControlPipeCall(descriptor.Nonce, request), timeout.Token);
        var response = await BrowserControlProtocol.ReadFrameAsync<BrowserControlResponse>(pipe, timeout.Token);
        if (!StringComparer.Ordinal.Equals(response.RequestId, requestId) ||
            !StringComparer.Ordinal.Equals(response.Generation, descriptor.Generation))
            throw new InvalidDataException("Browser control response correlation mismatch.");
        return response;
    }
}
