namespace Velocity;

internal sealed class QueueProgress
{
    int first, current;
    double joined, lastMove, secondsPerPlace;
    double progress;

    public void Observe(int position, double now)
    {
        if (position <= 0) return;
        if (first == 0)
        {
            first = current = position;
            joined = lastMove = now;
        }
        else if (position < current)
        {
            double sample = (now - lastMove) / (current - position);
            secondsPerPlace = secondsPerPlace == 0 ? sample : 0.7 * secondsPerPlace + 0.3 * sample;
            current = position;
            lastMove = now;
        }
    }

    public (string Label, string Estimate, string Detail, double Fill) Read(double now)
    {
        if (first == 0)
            return ("GEFORCE NOW FREE", "Getting ready…", "Waiting for a queue position", 0.04 + 0.04 * (1 - Math.Exp(-now / 10)));

        double elapsed = now - joined;
        double idle = now - lastMove;
        double rate = Math.Max(secondsPerPlace, elapsed / Math.Max(1, first - current));
        // Animate part of one position between updates. Only a confirmed seat fills the bar.
        double partial = 0.8 * (1 - Math.Exp(-idle / Math.Max(3, secondsPerPlace)));
        progress = Math.Max(progress, 0.08 + 0.87 * (first - current + partial) / first);
        string estimate = "Estimating wait…";
        if (first > current && elapsed >= 5)
        {
            if (idle > Math.Max(30, secondsPerPlace * 3)) estimate = "Recalculating…";
            else
            {
                double seconds = current * rate;
                estimate = seconds < 60 ? "Under 1 min" : $"About {Math.Ceiling(seconds / 60):0} min";
            }
        }
        return ($"QUEUE POSITION   #{current}", estimate,
            $"Elapsed   {(int)elapsed / 60}:{(int)elapsed % 60:00}    ·    Based on queue movement", progress);
    }
}
