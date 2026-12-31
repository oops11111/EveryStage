using System.Text.Json;

namespace EveryStage.Caster.Logging;

/// <summary>
/// The Caster's cast-session log: one JSON-lines file per day under the same
/// %ProgramData%\EveryStage\logs root the Terminal uses for its device log
/// (Terminal's DeviceConnectionLogger writes logs\device-connection\device-yyyyMMdd.log;
/// this writes logs\cast-session\caster-yyyyMMdd.log), same flat envelope
/// (timestamp + event + fields), same 30-day retention.
///
/// Added 2026-12-31: a real-machine cast presented fine on the Terminal but stopped
/// sending after a few seconds (Terminal log: caster_silent_10s, 20-29 frames decoded),
/// and this app had no persistent log at all, so why the Caster stopped was unknowable
/// from either side. Every stop path in LiveCastSession now records its reason here.
///
/// Logging must never affect a cast: construction and every write swallow their own
/// failures (disk full, permissions, a field the serializer rejects), the same rule
/// Terminal's DailyRollingLogWriter follows. No picture content and no key material is
/// ever logged — only session metadata, counters, and exception text.
/// </summary>
public sealed class CastSessionLogger
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private readonly string _directory;
    private readonly object _gate = new();
    private DateTime _lastCleanupDate;

    /// <param name="logRootOverride">Replaces the %ProgramData%\EveryStage\logs root (tests).</param>
    public CastSessionLogger(string? logRootOverride = null)
    {
        _directory = Path.Combine(
            logRootOverride ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "EveryStage", "logs"),
            "cast-session");
        try
        {
            Directory.CreateDirectory(_directory);
            CleanupOldFiles(DateTime.Now);
        }
        catch (Exception) { /* a logger that cannot be created must not stop the app; Write retries */ }
    }

    /// <summary>Formats an exception the way Terminal's present-error log does:
    /// "TypeName 0xHRESULT: message", so a log line names the failure exactly.</summary>
    public static string FormatError(Exception ex) =>
        $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}";

    public void Write(string eventType, object? fields = null)
    {
        lock (_gate)
        {
            try
            {
                DateTime now = DateTime.Now;
                if (now.Date != _lastCleanupDate)
                {
                    try { CleanupOldFiles(now); }
                    catch (Exception) { /* still write today's line */ }
                }

                var envelope = new Dictionary<string, object?>
                {
                    ["timestamp"] = new DateTimeOffset(now).ToString("O"),
                    ["event"] = eventType,
                };
                if (fields != null)
                {
                    foreach (var prop in fields.GetType().GetProperties())
                        envelope[prop.Name] = prop.GetValue(fields);
                }
                string line = JsonSerializer.Serialize(envelope, JsonOptions);
                string path = Path.Combine(_directory, $"caster-{now:yyyyMMdd}.log");
                try
                {
                    File.AppendAllText(path, line + Environment.NewLine);
                }
                catch (DirectoryNotFoundException)
                {
                    Directory.CreateDirectory(_directory);
                    File.AppendAllText(path, line + Environment.NewLine);
                }
            }
            catch (Exception)
            {
                // Swallowed on purpose: a failed log write must never take a cast down.
            }
        }
    }

    private void CleanupOldFiles(DateTime now)
    {
        _lastCleanupDate = now.Date;
        DateTime cutoff = now.Date - Retention;
        if (!Directory.Exists(_directory)) return;
        foreach (var path in Directory.EnumerateFiles(_directory, "caster-*.log"))
        {
            string datePart = Path.GetFileNameWithoutExtension(path).Substring("caster-".Length);
            if (!DateTime.TryParseExact(datePart, "yyyyMMdd", null,
                    System.Globalization.DateTimeStyles.None, out var fileDate))
                continue;
            if (fileDate < cutoff)
            {
                try { File.Delete(path); }
                catch (Exception) { }
            }
        }
    }
}
