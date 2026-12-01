using System.Text.Json;
using System.Text.Json.Nodes;

namespace EveryStage.Terminal.Data;

/// <summary>
/// JSON persistence for <see cref="AppSettings"/>, the same atomic-write pattern as
/// <see cref="ScenarioRepository"/>/<see cref="FileLibraryStore"/>/<c>Devices.PairedDeviceStore</c>:
/// temp file then <see cref="File.Replace(string, string, string?)"/>, so a crash mid-write can't
/// corrupt the settings an unattended Terminal reads at every startup.
/// </summary>
public sealed partial class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _storePath;
    private bool _loadFailed;

    /// <summary>The settings file was written by a newer EveryStage (a higher
    /// <see cref="AppSettings.SchemaVersion"/>; the app version is not compared). This run uses defaults,
    /// keeps a copy of that file as <c>settings.json.newer</c> and refuses every <see cref="Save"/>, so a
    /// downgrade can never overwrite settings it does not understand.</summary>
    public bool ReadOnlyNewerSchema { get; private set; }

    /// <summary>The live settings object. Callers that only read a value (e.g.
    /// <c>PlaybackEngine</c>'s stay-duration fallback) can hold onto this <see cref="SettingsStore"/>
    /// and read <see cref="Current"/> fresh each time, so a change made through the 设置 panel is
    /// visible immediately without re-wiring anything. Mutate a copy and pass it to <see cref="Save"/>
    /// rather than mutating this instance in place, so a half-edited settings object is never what
    /// another reader sees mid-edit.</summary>
    public AppSettings Current { get; private set; }
    public event Action<AppSettings>? SettingsChanged;
    public event Action<string>? AudioOutputFallback;
    internal event Action<string>? DefaultAudioOutputChanged;

    internal void NotifyDefaultAudioOutputChanged(string deviceId)
    {
        if (DefaultAudioOutputChanged is not { } handlers) return;
        foreach (Action<string> handler in handlers.GetInvocationList())
            try { handler(deviceId); } catch (Exception) { }
    }

    internal void NotifyAudioOutputFallback(string message)
    {
        try { AudioOutputFallback?.Invoke(message); }
        catch (Exception) { /* Notification must never interrupt audio output. */ }
    }

    public SettingsStore(string? storePathOverride = null)
    {
        _storePath = storePathOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "EveryStage", "settings.json");
        Current = Load();
    }

    /// <summary>Replaces and persists the settings. Takes the whole object rather than a partial
    /// update — <see cref="AppSettings"/> is small enough that "load, copy, edit, save" (the
    /// pattern <c>UI/Panels/SettingsPanel</c> uses) doesn't need a more granular API yet.</summary>
    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (_loadFailed) throw new IOException("设置文件读取失败，已阻止覆盖原文件；请先修复文件或重启后重试。");
        if (ReadOnlyNewerSchema) throw new IOException("设置文件由更新版本的 EveryStage 写入，本版本以只读方式运行，不会覆盖它；请升级后再修改设置。");

        string directory = Path.GetDirectoryName(_storePath)!;
        Directory.CreateDirectory(directory);

        string tempPath = _storePath + ".tmp";
        try
        {
            using (var stream = File.Create(tempPath))
            {
                JsonSerializer.Serialize(stream, settings, JsonOptions);
                // Flushed all the way to the device, not just out of the .NET buffer. File.Replace's rename is a
                // journalled NTFS metadata operation, but the temp file's DATA blocks are not journalled with it -
                // closing the stream only hands them to the OS cache. Lose power in the window where the rename is
                // durable and the contents are not, and a zero-length or truncated file has atomically replaced a
                // good one: exactly the outcome this class's atomic-write comment promises cannot happen. One
                // FlushFileBuffers closes that window.
                stream.Flush(flushToDisk: true);
            }

            // The replaced file is kept as .bak (rather than discarded) so Load can fall back
            // to the previous version if this one is later found corrupt.
            if (File.Exists(_storePath)) File.Replace(tempPath, _storePath, destinationBackupFileName: _storePath + ".bak");
            else File.Move(tempPath, _storePath);
            Current = settings;
            SettingsChanged?.Invoke(Current);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    /// <summary>Parses one settings file — schema-version detection and <see cref="Migrate"/>
    /// included — so <see cref="Load"/> can run the exact same logic over the main file and, when
    /// that file is corrupt, over the .bak <see cref="Save"/> kept from the previous version. A
    /// backup never triggers the .newer copy: that copy exists to preserve the MAIN file a newer
    /// build wrote, and it is made from the main file's own path.</summary>
    private AppSettings ParseSettings(string path, bool keepNewerCopy)
    {
        using var stream = File.OpenRead(path);
        // Hotkey keys serialize by enum NAME, and System.Text.Json throws on a name it cannot
        // map: a file saved before a hotkey was retired (TakeFromCurrentPosition) would
        // otherwise discard every setting as corrupt on upgrade. Drop unknown Hotkeys names
        // first, so an upgrade keeps everything else. A non-object root still throws, as
        // before, so a genuinely corrupt file keeps the .bak/defaults fallback in Load.
        var root = JsonNode.Parse(stream) as JsonObject ?? throw new JsonException("Settings root is not a JSON object.");
        if (root["Hotkeys"] is JsonObject hotkeys)
        {
            var defined = new HashSet<string>(Enum.GetNames<HotkeyAction>());
            var stale = new List<string>();
            foreach (var pair in hotkeys)
                if (!defined.Contains(pair.Key)) stale.Add(pair.Key);
            foreach (var key in stale) hotkeys.Remove(key);
        }
        var settings = root.Deserialize<AppSettings>(JsonOptions) ?? new AppSettings();
        if (!root.ContainsKey(nameof(AppSettings.SchemaVersion)))
            settings.SchemaVersion = 0;
        if (settings.SchemaVersion > AppSettings.CurrentSchemaVersion)
        {
            ReadOnlyNewerSchema = true;
            if (keepNewerCopy)
            {
                try { File.Copy(path, path + ".newer", overwrite: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return Migrate(settings);
    }

    private AppSettings Load()
    {
        if (!File.Exists(_storePath)) return new AppSettings();

        try
        {
            return ParseSettings(_storePath, keepNewerCopy: true);
        }
        catch (JsonException)
        {
            // Same fail-safe as ScenarioRepository/PairedDeviceStore: an unattended device must not
            // crash-loop on a corrupt settings file. Keep the bad file around (renamed) rather than
            // silently discard it, and fall back to defaults instead.
            File.Copy(_storePath, _storePath + $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}", overwrite: true);
            // Before giving up to defaults, try the previous version Save kept as .bak — one
            // corrupted write then costs nothing but the last settings change. The backup goes
            // through the same schema check and migration as the main file, so a newer-schema
            // backup still lands in the read-only guard instead of being partially interpreted.
            try { return ParseSettings(_storePath + ".bak", keepNewerCopy: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return new AppSettings();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _loadFailed = true;
            // Different failure mode from JsonException above, and deliberately NOT treated the same
            // way: File.Exists returning true doesn't mean File.OpenRead can actually succeed —
            // another process can hold an exclusive lock (antivirus scan, backup tool), or a
            // permissions problem can block the read outright. This says nothing about whether the
            // file's content is bad, so renaming it aside like the JsonException branch does would
            // risk permanently hiding perfectly good settings under a filename Load() never looks for
            // again just because it was momentarily locked. Fail safe to defaults for this run only,
            // and leave the file itself untouched so a later restart (once whatever is locking it lets
            // go) has a chance to read it normally.
            return new AppSettings();
        }
    }

    private static AppSettings Migrate(AppSettings settings)
    {
        // Version 3 makes the product's designed dark appearance the default. Earlier builds wrote
        // Light even when the user had never made a theme choice, which caused the modern shell to
        // be recolored back to stock WinForms gray on first launch.
        if (settings.SchemaVersion < 3)
            settings.Theme = AppTheme.Dark;

        // Schema 4: the global 急停 key became F12 and on by default (it was Shift+Esc, off by default,
        // so an older "off" was the untouched default rather than a choice).
        if (settings.SchemaVersion < 4)
            settings.GlobalEmergencyStopEnabled = true;
        settings.Hotkeys ??= new(HotkeyDefaults.Codes);
        // Drop hotkey keys no current member defines (a retired action's numeric key in a
        // hand-edited file): they deserialize as raw values, are never looked up, and must
        // not re-save forever. Name keys a retired action left behind are stripped earlier,
        // in ParseSettings, before deserialization.
        var staleKeys = new List<HotkeyAction>();
        foreach (var key in settings.Hotkeys.Keys)
            if (!Enum.IsDefined(key)) staleKeys.Add(key);
        foreach (var key in staleKeys) settings.Hotkeys.Remove(key);
        // Schema 5 (第二十一轮): Space is the global 播放 / 暂停; the old default P moves to Space.
        if (settings.SchemaVersion < 5 && settings.Hotkeys.TryGetValue(HotkeyAction.PauseProgram, out int pause) && pause == 80)
            settings.Hotkeys[HotkeyAction.PauseProgram] = 32;

        if (settings.SchemaVersion < AppSettings.CurrentSchemaVersion)
            settings.SchemaVersion = AppSettings.CurrentSchemaVersion;

        // A newer application may have written fields this build cannot understand. Preserve the
        // file on disk and use safe defaults for this run instead of partially interpreting it.
        if (settings.SchemaVersion > AppSettings.CurrentSchemaVersion)
            return new AppSettings();

        return settings;
    }
}
