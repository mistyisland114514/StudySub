using System.Text.Json;

namespace StudySub.Captions.Core;

/// <summary>Reads both legacy and terminal-reason extension startup errors.</summary>
public static class ExtensionStartupErrorProtocol
{
    public const string GenericFailure = "本机翻译组件启动失败。";

    public static string GetMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return GenericFailure;
        if (TryReadString(root, "error", out var error)) return error;
        if (root.TryGetProperty("terminalReason", out var reason) && reason.ValueKind == JsonValueKind.Object &&
            TryReadString(reason, "safeDescription", out var description)) return description;
        return GenericFailure;
    }

    private static bool TryReadString(JsonElement root, string name, out string value)
    {
        value = "";
        return root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(value = property.GetString()!);
    }
}
