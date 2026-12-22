using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LloydsTracker;

/// <summary>JSON storage in %APPDATA%\LloydsTracker\ — mirrors the macOS
/// ~/Library/Application Support/LloydsTracker/ layout and schema. The daily logs can also live
/// in the folder from the settings (AppSettings.LogFolder); the settings, the history and the
/// session are always here.</summary>
internal static class Store
{
    public static string Directory
    {
        get
        {
            string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dir = Path.Combine(baseDir, "LloydsTracker");
            System.IO.Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        // Emit Croatian characters (č, š, ž, đ) raw instead of \uXXXX, matching Swift's output.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters =
        {
            new IsoDateTimeConverter(),
            new UpperGuidConverter(),
            new LowercaseEnumConverter<EntryKind>(),
            new LowercaseEnumConverter<PromptStyle>(),
        }
    };

    public static string DayKey(DateTime date) => Fmt.DayKey(date);

    public static string DayPath(string key) => Path.Combine(LogDirectory, $"{key}.json");

    public static List<Entry> LoadDay(string key)
    {
        // A folder that's gone (unplugged disk) isn't an empty day — otherwise the next write,
        // once the disk is back, would overwrite the whole day with just the new entry.
        if (LogDirectory != Directory && !System.IO.Directory.Exists(LogDirectory)) FallBackToDefaultFolder();
        var entries = Load<List<Entry>>(DayPath(key)) ?? new List<Entry>();
        return entries.OrderBy(e => e.Start).ToList();
    }

    public static void SaveDay(string key, IEnumerable<Entry> entries)
    {
        var list = entries.ToList();
        if (WriteDay(key, list) || LogDirectory == Directory) return;
        // The chosen folder can't be written to — the day is saved to the default one and moves
        // back as soon as the folder is available again (UseLogFolder).
        FallBackToDefaultFolder();
        WriteDay(key, Merged(list, LoadDay(key)));
    }

    private static bool WriteDay(string key, IEnumerable<Entry> entries)
    {
        var sorted = entries.OrderBy(e => e.Start).ToList();
        return WriteAtomic(DayPath(key), JsonSerializer.Serialize(sorted, Options));
    }

    // MARK: Log folder

    /// <summary>The folder the daily logs are currently written to — the chosen one, or the
    /// default while the chosen one isn't available.</summary>
    public static string LogDirectory { get; private set; } = Directory;

    /// <summary>The chosen folder isn't available (unplugged disk, deleted, not writable) — the
    /// logs temporarily go to the default one.</summary>
    public static bool LogFolderUnavailable { get; private set; }

    /// <summary>Switch the logs to <paramref name="path"/> (empty = the default folder) and move
    /// there the ones in the default folder — both when the location changes and when an
    /// unavailable folder comes back. Returns the number of logs that couldn't be moved.</summary>
    public static int UseLogFolder(string path)
    {
        LogDirectory = Directory;
        LogFolderUnavailable = false;
        if (string.IsNullOrEmpty(path)) return 0;
        if (!IsWritableFolder(path))
        {
            LogFolderUnavailable = true;
            return 0;
        }
        LogDirectory = path;
        return MoveLogs(Directory, LogDirectory);
    }

    /// <summary>The folder exists and can really be written to (a probe write — the permissions
    /// alone say nothing about a network disk or ransomware protection). It's never created: a
    /// missing folder is most often an unplugged disk.</summary>
    public static bool IsWritableFolder(string path)
        => Path.IsPathFullyQualified(path) && System.IO.Directory.Exists(path)
            && WithProbe(path, _ => true) == true;

    /// <summary>The same folder, even through a different path (junction, subst, letter case).
    /// null = <paramref name="a"/> can't be written to.</summary>
    public static bool? IsSameFolder(string a, string b)
        => WithProbe(a, name => File.Exists(Path.Combine(b, name)));

    /// <summary>Move the daily logs. A day that already exists in the target is merged, nothing is
    /// overwritten; a file that isn't a valid log stays where it is. Returns the number of logs
    /// that weren't moved.</summary>
    public static int MoveLogs(string source, string target)
    {
        List<string> logs;
        try
        {
            logs = System.IO.Directory.EnumerateFiles(source).Select(f => Path.GetFileName(f)!)
                .Where(IsLogName).OrderBy(n => n, StringComparer.Ordinal).ToList();
        }
        catch { return 0; }
        if (logs.Count == 0) return 0;
        if (IsSameFolder(target, source) is not bool same) return logs.Count;
        if (same) return 0;
        return logs.Count(n => !MoveLog(Path.Combine(source, n), Path.Combine(target, n)));
    }

    private static bool MoveLog(string source, string target)
    {
        try
        {
            string data = ReadText(source);
            var entries = JsonSerializer.Deserialize<List<Entry>>(data, Options);
            if (entries == null) return false;
            if (File.Exists(target))
            {
                var existing = JsonSerializer.Deserialize<List<Entry>>(ReadText(target), Options);
                if (existing == null) return false;
                data = JsonSerializer.Serialize(Merged(entries, existing), Options);
            }
            // The original is deleted only once the write to the target has succeeded.
            if (!WriteAtomic(target, data)) return false;
            File.Delete(source);
            return true;
        }
        catch { return false; }
    }

    /// <summary>The entries of both lists; for the same id <paramref name="entries"/> wins.</summary>
    private static List<Entry> Merged(List<Entry> entries, List<Entry> other)
    {
        var ids = entries.Select(e => e.Id).ToHashSet();
        return entries.Concat(other.Where(e => !ids.Contains(e.Id))).OrderBy(e => e.Start).ToList();
    }

    private static void FallBackToDefaultFolder()
    {
        System.Diagnostics.Debug.WriteLine($"LloydsTracker: log folder not available: {LogDirectory}");
        LogDirectory = Directory;
        LogFolderUnavailable = true;
    }

    /// <summary>2026-07-15.json</summary>
    private static bool IsLogName(string name)
        => Regex.IsMatch(name, @"^[0-9]{4}-[0-9]{2}-[0-9]{2}\.json\z");

    /// <summary>Write an empty probe file, call <paramref name="body"/> with its name and delete
    /// it. null = the folder can't be written to.</summary>
    private static bool? WithProbe(string folder, Func<string, bool> body)
    {
        string name = $".lloyds-tracker-{Guid.NewGuid():N}";
        string probe = Path.Combine(folder, name);
        try { File.WriteAllBytes(probe, Array.Empty<byte>()); }
        catch { return null; }
        try { return body(name); }
        finally
        {
            try { File.Delete(probe); } catch { /* best effort */ }
        }
    }

    // MARK: Settings

    private static string SettingsPath => Path.Combine(Directory, "settings.json");

    public static AppSettings LoadSettings() => Load<AppSettings>(SettingsPath) ?? new AppSettings();

    public static void SaveSettings(AppSettings settings)
        => WriteAtomic(SettingsPath, JsonSerializer.Serialize(settings, Options));

    // MARK: History

    private static string HistoryPath => Path.Combine(Directory, "history.json");

    public static List<string> LoadHistory() => Load<List<string>>(HistoryPath) ?? new List<string>();

    public static void SaveHistory(IEnumerable<string> history)
        => WriteAtomic(HistoryPath, JsonSerializer.Serialize(history.ToList(), Options));

    // MARK: Session

    private static string SessionPath => Path.Combine(Directory, "session.json");

    public static SavedSession? LoadSession() => Load<SavedSession>(SessionPath);

    /// <summary>null deletes the file — tracking isn't in progress.</summary>
    public static void SaveSession(SavedSession? session)
    {
        if (session == null)
        {
            try { File.Delete(SessionPath); } catch { /* best effort, like every write */ }
            return;
        }
        WriteAtomic(SessionPath, JsonSerializer.Serialize(session, Options));
    }

    // MARK: Corrupt files

    /// <summary>Missing file → null. A file that can't be read or deserialized (truncated,
    /// hand-edited, newer schema) is moved aside before returning null — otherwise the next
    /// save would overwrite it with an empty day / default settings.</summary>
    private static T? Load<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            // "null" isn't something we ever write — treat it as corrupt, like Swift/serde do.
            return JsonSerializer.Deserialize<T>(ReadText(path), Options)
                ?? throw new JsonException("null");
        }
        catch
        {
            Quarantine(path);
            return null;
        }
    }

    /// <summary>2026-07-20.json → 2026-07-20.json.corrupt-20260720-143000 (doesn't end in
    /// .json, so the app never reads or overwrites it again).</summary>
    private static void Quarantine(string path)
    {
        string target = $"{path}.corrupt-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
        try
        {
            File.Move(path, target);
            System.Diagnostics.Debug.WriteLine($"LloydsTracker: corrupt {Path.GetFileName(path)} moved to {Path.GetFileName(target)}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"LloydsTracker: corrupt {Path.GetFileName(path)} could not be moved: {ex.Message}");
        }
    }

    private static string ReadText(string path) => Retrying(() => File.ReadAllText(path));

    /// <summary>Write via a temp file + move, so a crash mid-write can't corrupt the target.
    /// Best-effort persistence; never crash the tracker over a failed write (false).</summary>
    private static bool WriteAtomic(string path, string contents)
    {
        string tmp = path + ".tmp";
        try
        {
            return Retrying(() =>
            {
                File.WriteAllText(tmp, contents);
                // Not File.Replace: that one fails on some network disks.
                File.Move(tmp, path, overwrite: true);
                return true;
            });
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            return false;
        }
    }

    /// <summary>OneDrive/Dropbox and antivirus briefly lock a file right after it changes — try a
    /// few times before giving up.</summary>
    private static T Retrying<T>(Func<T> action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return action(); }
            catch (Exception ex) when (attempt < 5
                && ex is IOException or UnauthorizedAccessException
                && ex is not (DirectoryNotFoundException or FileNotFoundException))
            {
                Thread.Sleep(40);
            }
        }
    }
}

/// <summary>ISO-8601 UTC ("2026-07-20T14:30:00Z"), stored in UTC, surfaced as local time —
/// matches Swift's .iso8601 Date strategy.</summary>
internal sealed class IsoDateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? s = reader.GetString();
        if (string.IsNullOrEmpty(s)) return DateTime.MinValue;
        // Lenient: accepts with/without fractional seconds and any offset; normalizes to local.
        var dto = DateTimeOffset.Parse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        return dto.LocalDateTime;
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
}

/// <summary>Uppercase, hyphenated GUID to match Swift's UUID string form.</summary>
internal sealed class UpperGuidConverter : JsonConverter<Guid>
{
    public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? s = reader.GetString();
        return Guid.TryParse(s, out var g) ? g : Guid.NewGuid();
    }

    public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString("D").ToUpperInvariant());
}

/// <summary>Enum as its lowercase name ("work"/"pause", "floating"/"fullscreen"),
/// matching Swift's String-backed enums.</summary>
internal sealed class LowercaseEnumConverter<TEnum> : JsonConverter<TEnum> where TEnum : struct, Enum
{
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? s = reader.GetString();
        return Enum.TryParse<TEnum>(s, ignoreCase: true, out var v) ? v : default;
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString().ToLowerInvariant());
}
