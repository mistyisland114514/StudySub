using System.Text.Json;

namespace StudySub.Captions.Core;

public enum UiThemeChoice
{
    System,
    PureLight,
    PureDark,
    NeonLime,
    VioletSignal,
    GrayLight,
    CrimsonTrial,
    ElectricHeart
}

public sealed record UiThemePalette(
    string AppBackground,
    string Surface,
    string RaisedSurface,
    string TextPrimary,
    string TextSecondary,
    string Border,
    string Accent,
    string AccentForeground,
    string InputBackground,
    string Selection,
    string StatusBackground);

public static class UiThemeResolver
{
    public static UiThemeChoice Parse(string? value) =>
        Enum.TryParse<UiThemeChoice>(value, true, out var choice) && Enum.IsDefined(choice)
            ? choice is UiThemeChoice.CrimsonTrial or UiThemeChoice.ElectricHeart ? UiThemeChoice.GrayLight : choice
            : UiThemeChoice.GrayLight;

    public static string ToWireName(UiThemeChoice choice) => choice switch
    {
        UiThemeChoice.PureLight => "light-blue",
        UiThemeChoice.GrayLight => "light-gray",
        UiThemeChoice.PureDark => "pure-dark",
        UiThemeChoice.NeonLime => "neon-lime",
        UiThemeChoice.VioletSignal => "violet-signal",
        UiThemeChoice.CrimsonTrial or UiThemeChoice.ElectricHeart => "light-gray",
        _ => "system"
    };

    public static bool TryParseWireName(string? value, out UiThemeChoice choice)
    {
        choice = value switch
        {
            "system" => UiThemeChoice.System,
            "light-blue" => UiThemeChoice.PureLight,
            "light-gray" => UiThemeChoice.GrayLight,
            "pure-dark" => UiThemeChoice.PureDark,
            "neon-lime" => UiThemeChoice.NeonLime,
            "violet-signal" => UiThemeChoice.VioletSignal,
            "crimson-trial" or "electric-heart" => UiThemeChoice.GrayLight,
            _ => UiThemeChoice.System
        };
        return value is "system" or "light-blue" or "light-gray" or "pure-dark" or "neon-lime" or "violet-signal";
    }

    public static UiThemePalette Resolve(UiThemeChoice choice, bool systemIsLight) => choice switch
    {
        UiThemeChoice.System => Resolve(systemIsLight ? UiThemeChoice.PureLight : UiThemeChoice.PureDark, systemIsLight),
        UiThemeChoice.PureLight => new("#FFFFFF", "#F8FAFF", "#F2F6FC", "#17212F", "#536478", "#D9E3EF", "#0067C0", "#FFFFFF", "#FFFFFF", "#E2F0FF", "#F8FAFF"),
        UiThemeChoice.GrayLight => new("#FFFFFF", "#FAFAFA", "#F5F5F5", "#111111", "#666666", "#E5E5E5", "#111111", "#FFFFFF", "#FFFFFF", "#EDEDED", "#FAFAFA"),
        UiThemeChoice.PureDark => new("#000000", "#191919", "#111111", "#F5F5F5", "#AAAAAA", "#303030", "#F5F5F5", "#111111", "#101010", "#292929", "#101010"),
        UiThemeChoice.NeonLime => new("#080A09", "#191D1B", "#111613", "#F2F5F1", "#A6ADA8", "#3A443E", "#D8FF3E", "#080A09", "#101411", "#46512B", "#191D1B"),
        UiThemeChoice.VioletSignal => new("#09080D", "#1B1723", "#14111A", "#F3F0F8", "#C4BCCC", "#3C3445", "#9B61F5", "#160E22", "#15121C", "#30273B", "#1B1723"),
        UiThemeChoice.CrimsonTrial or UiThemeChoice.ElectricHeart => Resolve(UiThemeChoice.GrayLight, systemIsLight),
        _ => throw new ArgumentOutOfRangeException(nameof(choice))
    };
}

public sealed record UiThemePreferenceSnapshot(UiThemeChoice Theme, long Revision);

/// <summary>Shared, revisioned theme preference for the desktop and Native Messaging host.</summary>
public sealed class UiThemePreferenceStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private readonly string _path;

    public UiThemePreferenceStore(string configDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        _path = Path.Combine(Path.GetFullPath(configDirectory), "ui-preferences.json");
    }

    public UiThemeChoice Load()
        => LoadSnapshot().Theme;

    public UiThemePreferenceSnapshot LoadSnapshot()
    {
        using var gate = AcquireLock();
        return ReadSnapshot();
    }

    private UiThemePreferenceSnapshot ReadSnapshot()
    {
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists || info.Length is <= 0 or > 4096) return new(UiThemeChoice.GrayLight, 0);
            using var document = JsonDocument.Parse(File.ReadAllBytes(_path));
            var theme = document.RootElement.TryGetProperty("theme", out var value) && value.ValueKind == JsonValueKind.String
                ? UiThemeResolver.Parse(value.GetString()) : UiThemeChoice.GrayLight;
            var revision = document.RootElement.TryGetProperty("revision", out var revisionElement) && revisionElement.TryGetInt64(out var parsed) && parsed >= 0 ? parsed : 0;
            return new(theme, revision);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return new(UiThemeChoice.GrayLight, 0); }
    }

    public UiThemePreferenceSnapshot Save(UiThemeChoice choice)
    {
        SaveCore(choice, null, out var snapshot);
        return snapshot;
    }

    public bool TrySave(UiThemeChoice choice, long expectedRevision, out UiThemePreferenceSnapshot snapshot)
    {
        var result = SaveCore(choice, expectedRevision, out snapshot);
        return result;
    }

    private bool SaveCore(UiThemeChoice choice, long? expectedRevision, out UiThemePreferenceSnapshot snapshot)
    {
        if (!Enum.IsDefined(choice)) choice = UiThemeChoice.System;
        if (choice is UiThemeChoice.CrimsonTrial or UiThemeChoice.ElectricHeart) choice = UiThemeChoice.GrayLight;
        using var gate = AcquireLock();
        var current = ReadSnapshot();
        if (expectedRevision is { } expected && expected != current.Revision)
        {
            snapshot = current;
            return false;
        }
        var next = new UiThemePreferenceSnapshot(choice, checked(current.Revision + 1));
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new { theme = choice.ToString(), revision = next.Revision }, JsonOptions));
            File.Move(temporary, _path, true);
        }
        finally { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        snapshot = next;
        return true;
    }

    private sealed class LockHandle(Mutex mutex) : IDisposable
    {
        public void Dispose() { try { mutex.ReleaseMutex(); } finally { mutex.Dispose(); } }
    }

    private LockHandle AcquireLock()
    {
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
        var mutex = new Mutex(false, "Local\\StudySubTheme_" + digest);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) { mutex.Dispose(); throw new IOException("等待主题设置锁超时。"); } }
        catch (AbandonedMutexException) { }
        return new LockHandle(mutex);
    }
}
