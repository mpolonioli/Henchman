using Dalamud.Bindings.ImGui;

namespace Henchman.Helpers;

internal static class AutoRetainerUiRoster
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan RefreshLead = TimeSpan.FromMilliseconds(200);
    private static IReadOnlyList<OfflineCharacterData> current = [];
    private static List<OfflineCharacterData>? pending;
    private static ulong[] ids = [];
    private static IReadOnlyList<ulong> registeredIds = [];
    private static DateTime registeredIdsDue;
    private static DateTime publishedAt;
    private static DateTime refreshStarted;
    private static int lastFrame = -1;

    internal static IReadOnlyList<ulong> ReadRegisteredIds()
    {
        var now = DateTime.UtcNow;
        if (now >= registeredIdsDue) RefreshRegisteredIds(now);
        return registeredIds;
    }

    private static ulong[] RefreshRegisteredIds(DateTime now)
    {
        ulong[] snapshot = [.. AutoRetainer.GetRegisteredCIDs.Invoke([])];
        registeredIds = snapshot;
        registeredIdsDue = now + RefreshInterval;
        return snapshot;
    }

    internal static IReadOnlyList<OfflineCharacterData> Read() => Read(RefreshInterval);

    internal static IReadOnlyList<OfflineCharacterData> Read(TimeSpan refreshInterval)
    {
        var frame = ImGui.GetFrameCount();
        if (frame == lastFrame) return current;
        lastFrame = frame;

        var now = DateTime.UtcNow;
        var refreshDue = publishedAt + refreshInterval;
        if (refreshDue - now > RefreshLead) return current;
        if (pending == null || now - refreshStarted >= RefreshInterval)
        {
            ids = RefreshRegisteredIds(now);
            pending = new List<OfflineCharacterData>(ids.Length);
            refreshStarted = now;
        }

        // Spread the reads before the deadline and publish only a complete snapshot.
        var framesLeft = now >= refreshDue ? 1 : (int)Math.Ceiling((refreshDue - now).TotalMilliseconds / 25);
        var count = (int)Math.Ceiling((ids.Length - pending.Count) / (double)framesLeft);
        for (var i = 0; i < count; i++)
            pending.Add(AutoRetainer.GetOfflineCharacterData.Invoke(ids[pending.Count]));

        if (pending.Count == ids.Length && now >= refreshDue)
        {
            current = pending;
            pending = null;
            publishedAt = now;
        }
        return current;
    }
}
