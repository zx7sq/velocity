using System.Text.Json.Nodes;

namespace Velocity;

// Only one poll may be in flight. Keep the original interval while the queue
// is long and limit faster checks to short transitions near the front.
internal sealed class QueueCadence
{
    int fastChecks;
    int? previousPosition;

    public int DelayMs(JsonNode session, bool adPending)
    {
        int? position = int.TryParse(session["queuePosition"]?.ToString(), out int value)
            && value > 0 ? value : null;
        if (position != previousPosition) fastChecks = 0;
        previousPosition = position;
        int delay = 2500;
        if (!adPending && position is null or <= 3)
        {
            delay = fastChecks++ switch
            {
                < 6 => 500,
                < 12 => 1000,
                _ => 2500
            };
        }
        if (int.TryParse(session["retryAfterMs"]?.ToString(), out int retry))
            delay = Math.Max(delay, retry);
        return delay;
    }
}
