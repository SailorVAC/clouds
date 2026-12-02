using SPS.Abstractions;

namespace SPS.Student;

public sealed class MySystemPolicy : ISystemPolicy
{
    private readonly Dictionary<string, (double Score, TimeSpan LastUpdate)> popularity = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TimeSpan> maxObservedAge = new(StringComparer.Ordinal);
    private readonly Dictionary<long, TimeSpan> blockedUntil = new();
    private readonly Dictionary<long, TimeSpan> readyAt = new();

    private TimeSpan lastWorkerNeedTime = TimeSpan.Zero;
    private TimeSpan lastApiNeedTime = TimeSpan.Zero;
    private TimeSpan heartbeatInterval = TimeSpan.FromMilliseconds(500);

    public IRequestPolicy RpcPolicy { get; } = new Rpc();

    public CacheReadDecision OnCacheRead(CacheReadContext c, Random random)
    {
        double decayed = GetDecayedPopularity(c.Request.ResourceKey, c.Now);
        popularity[c.Request.ResourceKey] = (Math.Min(100.0, decayed + 1.0), c.Now);

        if (!maxObservedAge.TryGetValue(c.Request.ResourceKey, out var seenMaxAge) || c.Request.MaxDataAge > seenMaxAge)
            maxObservedAge[c.Request.ResourceKey] = c.Request.MaxDataAge;

        if (c.Entry != null && c.Entry.ExpiresAt > c.Now &&
            c.Now - c.Entry.SourceObservedAt + TimeSpan.FromMilliseconds(20) <= c.Request.MaxDataAge)
            return CacheReadDecision.ServeCached();

        var fetch = c.PendingFetches.OrderByDescending(f => f.StartedAt).FirstOrDefault();
        if (fetch != null && c.Now - fetch.StartedAt < c.Request.MaxDataAge / 2)
            return CacheReadDecision.JoinFetch(fetch.Id);

        return CacheReadDecision.StartFetch();
    }

    public CacheWriteDecision OnCacheFill(CacheFillContext c, Random random)
    {
        if (c.Value.SizeBytes > c.CapacityBytes) return CacheWriteDecision.Skip();

        long size = c.Value.SizeBytes + c.Entries.Where(e => e.Key != c.Value.Key).Sum(e => e.SizeBytes);
        var evict = new List<string>();
        foreach (var entry in c.Entries.Where(e => e.Key != c.Value.Key)
                     .OrderBy(e => IsLikelyStale(e, c.Now) ? 0 : 1)
                     .ThenBy(e => GetDecayedPopularity(e.Key, c.Now) / Math.Max(1L, e.SizeBytes)))
        {
            if (size <= c.CapacityBytes) break;
            size -= entry.SizeBytes;
            evict.Add(entry.Key);
        }

        var ttl = maxObservedAge.TryGetValue(c.Value.Key, out var maxAge) ? maxAge : TimeSpan.FromSeconds(5);
        if (ttl < TimeSpan.FromSeconds(2)) ttl = TimeSpan.FromSeconds(2);
        if (ttl > TimeSpan.FromSeconds(30)) ttl = TimeSpan.FromSeconds(30);

        return CacheWriteDecision.Retain(ttl, evict.ToArray());
    }

    public EndpointSelectionDecision? SelectEndpoint(RoutingContext c, Random random)
    {
        var endpoint = c.Endpoints
            .Where(e => e.State == InstanceState.Ready && e.Mode == EndpointMode.AllowTraffic)
            .OrderBy(e => (e.OutstandingCalls + 1.0) / Math.Max(0.01, e.Speed * e.Slots))
            .FirstOrDefault();
        return endpoint == null ? null : EndpointSelectionDecision.Assign(endpoint.Id);
    }

    public EndpointDecision ReviewEndpoint(EndpointContext c, Random random)
    {
        if (c.Endpoint.State == InstanceState.Draining)
            return EndpointDecision.Allow();

        if (c.Endpoint.Role == InstanceRole.Worker)
        {
            var lastSeen = c.Endpoint.LastHeartbeat ?? readyAt.GetValueOrDefault(c.Endpoint.Id, c.Now);
            if (c.Now - lastSeen > TimeSpan.FromTicks(heartbeatInterval.Ticks * 5))
                return EndpointDecision.Block();
            return EndpointDecision.Allow();
        }

        if (c.Endpoint.Mode == EndpointMode.Probe)
        {
            if (c.Endpoint.ProbeOutstanding)
                return EndpointDecision.Probe();

            var lastResult = c.RecentResults.Count > 0 ? c.RecentResults[^1] : null;
            if (lastResult != null && lastResult.IsProbe && lastResult.Outcome == RequestOutcome.Success)
                return EndpointDecision.Allow();

            blockedUntil[c.Endpoint.Id] = c.Now + TimeSpan.FromSeconds(1.5);
            return EndpointDecision.Block();
        }

        if (c.Endpoint.Mode == EndpointMode.BlockTraffic)
        {
            if (blockedUntil.TryGetValue(c.Endpoint.Id, out var until) && c.Now >= until)
                return EndpointDecision.Probe();
            return EndpointDecision.Block();
        }

        int consecutiveFailures = 0;
        for (int i = c.RecentResults.Count - 1; i >= 0 && consecutiveFailures < 3; i--)
        {
            var res = c.RecentResults[i];
            if (c.Now - res.Time > TimeSpan.FromSeconds(3)) break;
            if (res.Outcome is RequestOutcome.Timeout or RequestOutcome.Unavailable or RequestOutcome.Rejected)
                consecutiveFailures++;
            else
                break;
        }

        if (consecutiveFailures >= 3)
        {
            blockedUntil[c.Endpoint.Id] = c.Now + TimeSpan.FromSeconds(1.5);
            return EndpointDecision.Block();
        }

        return EndpointDecision.Allow();
    }

    public JobAssignmentDecision? SelectJobAssignment(JobSchedulingContext c, Random random)
    {
        var worker = c.AvailableWorkers.OrderByDescending(w => w.Speed).FirstOrDefault();
        var job = c.QueuedJobs.OrderByDescending(j => (double)j.Request.Revenue /
            Math.Max(0.1, j.Request.EstimatedWorkSeconds)).FirstOrDefault();
        return worker == null || job == null ? null : JobAssignmentDecision.Assign(job.Id, worker.Id);
    }

    public JobRecoveryDecision ReviewJob(JobRecoveryContext c, Random random)
    {
        var last = c.Job.LastHeartbeat ?? c.Job.AssignedAt;
        var threshold = TimeSpan.FromTicks(heartbeatInterval.Ticks * 7);
        return last.HasValue && c.Now - last.Value > threshold
            ? JobRecoveryDecision.RequeueAfter(TimeSpan.Zero)
            : JobRecoveryDecision.KeepWaiting();
    }

    public CapacityPlan ReviewCapacity(CapacityContext c, Random random)
    {
        var activeWorkers = c.Instances
            .Where(i => i.Role == InstanceRole.Worker && i.State is InstanceState.Ready or InstanceState.Starting)
            .ToList();
        var readyWorkers = activeWorkers.Where(i => i.State == InstanceState.Ready).ToList();
        var healthyReadyWorkers = readyWorkers.Where(i => i.Mode == EndpointMode.AllowTraffic).ToList();

        int currentWorkers = activeWorkers.Count;
        int startingWorkers = currentWorkers - readyWorkers.Count;
        int workerSlotsPerInstance = Math.Max(1, c.Settings.Worker.Slots);
        int usableWorkerSlots = healthyReadyWorkers.Sum(w => w.Slots);
        int busyWorkerSlots = readyWorkers.Sum(w => w.AssignedJobs);
        int queuedJobs = c.QueuedJobs.Count;
        int blockedWorkers = readyWorkers.Count(w => w.Mode != EndpointMode.AllowTraffic);

        int neededWorkerSlots = busyWorkerSlots + queuedJobs;
        int neededWorkers = (int)Math.Ceiling(neededWorkerSlots / (double)workerSlotsPerInstance) + blockedWorkers;
        if (queuedJobs > 0 && usableWorkerSlots <= busyWorkerSlots)
            neededWorkers = Math.Max(neededWorkers, currentWorkers + 1);
        neededWorkers = Math.Min(neededWorkers, c.Settings.MaximumWorkers);

        if (neededWorkers > currentWorkers || queuedJobs > 0 || busyWorkerSlots >= Math.Max(1, usableWorkerSlots))
            lastWorkerNeedTime = c.Now;

        int desiredWorkers;
        if (neededWorkers >= currentWorkers)
        {
            desiredWorkers = neededWorkers;
        }
        else if (startingWorkers == 0 && c.Now - lastWorkerNeedTime > TimeSpan.FromSeconds(8))
        {
            int minWorkers = c.Now < TimeSpan.FromSeconds(10) ? Math.Min(2, c.Settings.MaximumWorkers) : 1;
            desiredWorkers = Math.Max(Math.Max(minWorkers, neededWorkers), currentWorkers - 1);
            lastWorkerNeedTime = c.Now - TimeSpan.FromSeconds(5);
        }
        else
        {
            desiredWorkers = currentWorkers;
        }

        var activeApis = c.Instances
            .Where(i => i.Role == InstanceRole.Api && i.State is InstanceState.Ready or InstanceState.Starting)
            .ToList();
        var readyApis = activeApis.Where(i => i.State == InstanceState.Ready).ToList();
        var healthyReadyApis = readyApis.Where(i => i.Mode == EndpointMode.AllowTraffic).ToList();

        int currentApis = activeApis.Count;
        int startingApis = currentApis - readyApis.Count;
        int apiSlotsPerInstance = Math.Max(1, c.Settings.Api.Slots);
        int usableApiSlots = healthyReadyApis.Sum(a => a.Slots);
        int outstandingCalls = readyApis.Sum(a => a.OutstandingCalls);
        int apiDemand = Math.Max(c.PendingCalls, outstandingCalls);
        int blockedApis = readyApis.Count(a => a.Mode != EndpointMode.AllowTraffic);

        int neededApis = Math.Max(2, (int)Math.Ceiling((apiDemand + 1) / (double)apiSlotsPerInstance) + blockedApis);
        if (usableApiSlots > 0 && apiDemand > usableApiSlots * 0.75)
            neededApis = Math.Max(neededApis, currentApis + 1);
        neededApis = Math.Min(neededApis, c.Settings.MaximumApis);

        if (neededApis > currentApis || apiDemand > usableApiSlots * 0.5)
            lastApiNeedTime = c.Now;

        int desiredApis;
        if (neededApis >= currentApis)
        {
            desiredApis = neededApis;
        }
        else if (startingApis == 0 && c.Now - lastApiNeedTime > TimeSpan.FromSeconds(10))
        {
            desiredApis = Math.Max(Math.Max(2, neededApis), currentApis - 1);
            lastApiNeedTime = c.Now - TimeSpan.FromSeconds(6);
        }
        else
        {
            desiredApis = currentApis;
        }

        int apiCu = c.Settings.Api.ComputeUnits;
        int workerCu = c.Settings.Worker.ComputeUnits;
        int limit = c.Settings.ComputeUnitLimit;
        desiredApis = Math.Clamp(desiredApis, 0, c.Settings.MaximumApis);
        desiredWorkers = Math.Clamp(desiredWorkers, 0, c.Settings.MaximumWorkers);

        while ((long)desiredApis * apiCu + (long)desiredWorkers * workerCu > limit)
        {
            if (queuedJobs > 0)
            {
                if (desiredApis > 2) desiredApis--;
                else if (desiredWorkers > 2) desiredWorkers--;
                else if (desiredApis > 1) desiredApis--;
                else if (desiredWorkers > 0) desiredWorkers--;
                else if (desiredApis > 0) desiredApis--;
                else break;
            }
            else
            {
                if (desiredWorkers > neededWorkers && desiredWorkers > 0) desiredWorkers--;
                else if (desiredApis > 2) desiredApis--;
                else if (desiredWorkers > 0) desiredWorkers--;
                else if (desiredApis > 0) desiredApis--;
                else break;
            }
        }

        return new CapacityPlan(desiredApis, desiredWorkers);
    }

    public void Observe(SystemObservation observation)
    {
        if (observation.Kind == ObservationKind.SimulationStarted && observation.Settings != null)
        {
            heartbeatInterval = observation.Settings.HeartbeatInterval;
        }
        else if (observation.Kind == ObservationKind.InstanceReady && observation.EndpointId is { } readyId)
        {
            readyAt[readyId] = observation.Now;
        }
        else if (observation.Kind == ObservationKind.InstanceStopped && observation.EndpointId is { } stoppedId)
        {
            readyAt.Remove(stoppedId);
            blockedUntil.Remove(stoppedId);
        }
    }

    private double GetDecayedPopularity(string key, TimeSpan now)
    {
        if (!popularity.TryGetValue(key, out var entry)) return 0.0;
        double dt = Math.Max(0.0, (now - entry.LastUpdate).TotalSeconds);
        return entry.Score * Math.Exp(-dt / 20.0);
    }

    private bool IsLikelyStale(CacheEntryInfo entry, TimeSpan now)
    {
        return maxObservedAge.TryGetValue(entry.Key, out var maxAge) && now - entry.SourceObservedAt > maxAge;
    }

    private sealed class Rpc : IRequestPolicy
    {
        public TimeSpan GetTimeout(RequestContext c, Random random) =>
            TimeSpan.FromMilliseconds(400 * Math.Pow(2, Math.Min(2, Math.Max(0, c.Attempt - 1))));

        public RetryDecision OnResult(RequestObservation o, Random random) =>
            o.Attempt < 3 && o.Outcome is RequestOutcome.Timeout or RequestOutcome.Unavailable or RequestOutcome.Rejected
                ? RetryDecision.RetryAfter(TimeSpan.FromMilliseconds(30 + random.Next(40)))
                : RetryDecision.NoRetry();
    }
}
