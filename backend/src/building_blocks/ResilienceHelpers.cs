namespace BuildingBlocks;

public static class ResilienceHelpers
{
    public static TimeSpan ComputeBackoffWithJitter(
        int attempt,
        int baseDelayMs,
        int maxDelayMs,
        Random? rng = null)
    {
        var safeAttempt = Math.Max(0, attempt);
        var random = rng ?? Random.Shared;

        var exponentialMs = baseDelayMs * Math.Pow(2, safeAttempt);
        var cappedMs = Math.Min(exponentialMs, maxDelayMs);
        var jitterMs = random.NextDouble() * cappedMs * 0.3;

        return TimeSpan.FromMilliseconds(cappedMs + jitterMs);
    }
}