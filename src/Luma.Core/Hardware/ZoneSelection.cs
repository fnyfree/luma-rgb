namespace Luma.Core.Hardware;

internal static class ZoneSelection
{
    private const string SharedId = "ene-77";
    private static bool Slot(string id) => id is "ene-70" or "ene-71" or "ene-72" or "ene-73";

    internal static bool MatchesLinkedMemory(string id, HashSet<string> connected) =>
        id == SharedId && connected.Any(Slot) || Slot(id) && connected.Contains(SharedId);

    // The shared address may be replaced by separate addresses on the next boot.
    // Preserve blackout across that transition in both the UI and the writer.
    internal static bool Muted(string id, string[] excluded) => excluded.Length != 0 &&
        (excluded.Contains(id) || Slot(id) && excluded.Contains(SharedId) ||
            id == SharedId && Array.Exists(excluded, Slot));

    internal static string[] SetEnabled(string id, string[] excluded, bool on)
    {
        var result = excluded.Where(other => other != id).ToList();
        if (!on) result.Add(id);
        else if (id == SharedId) result.RemoveAll(Slot);
        else if (Slot(id) && result.Remove(SharedId))
        {
            foreach (var address in EneMemory.Candidates)
            {
                string other = $"ene-{address:x2}";
                if (other != id && !result.Contains(other)) result.Add(other);
            }
        }
        return result.ToArray();
    }
}
