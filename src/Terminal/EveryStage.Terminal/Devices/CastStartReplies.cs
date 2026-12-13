namespace EveryStage.Terminal.Devices;

internal readonly record struct CastStartResult(bool Ready, string? Error, bool Pending);

/// <summary>The receive loop and UI thread may finish requests in different orders.
/// Keep the reply on its own request so a late decision cannot change the next reply.</summary>
internal sealed class CastStartReplies
{
    internal sealed class Entry(Guid deviceId, Guid messageId)
    {
        public Guid DeviceId { get; } = deviceId;
        public Guid MessageId { get; } = messageId;
        public volatile Task<CastStartResult> Result = Task.FromResult(new CastStartResult(false, null, true));
    }

    private Entry? _last;

    public Entry Begin(Guid deviceId, Guid messageId)
    {
        var entry = new Entry(deviceId, messageId);
        Volatile.Write(ref _last, entry);
        return entry;
    }

    public Entry? Find(Guid deviceId, Guid messageId)
    {
        var entry = Volatile.Read(ref _last);
        return entry != null && entry.DeviceId == deviceId && entry.MessageId == messageId ? entry : null;
    }

    public void Retire(Guid deviceId)
    {
        var entry = Volatile.Read(ref _last);
        if (entry?.DeviceId == deviceId) Interlocked.CompareExchange(ref _last, null, entry);
    }
}
