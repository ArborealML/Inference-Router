namespace Arboreal.InferenceRouter.Cli;

internal static partial class AirTuneProgressive
{
    private sealed record PreparedRecipe(ITuneProgressiveResident Lease, TuneWitness Initial, byte[] Target, byte[] Hardware);

    private sealed partial class Search
    {
        private async Task<TuneSearchWave> RunWaveAsync(PreparedRecipe recipe, ReadOnlyMemory<FrozenBody> workItems,
            ReadOnlyMemory<int> counts, CancellationToken work)
        {
            var occupancy = workItems.Length;
            var waveNumber = workItems.Span[0].Record.Coordinate.Wave;
            var before = await ObserveIdleAsync(recipe.Lease, work).ConfigureAwait(false);
            if (!AirTuneSingleModel.SameIdleResident(before, recipe.Initial, recipe.Target) ||
                !AirTuneSingleModel.SameStableHardware(before?.Hardware, recipe.Hardware))
                return Result("inconclusive", "resident_changed", true);
            if (work.IsCancellationRequested) return Result("inconclusive", "budget_exhausted", true);

            var wave = new CancellationTokenSource();
            Task? retirement = null;
            try
            {
                var sendToken = wave.Token;
                var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var adverseExchange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var owned = new (Guid Request, Task<AirTuneSingleModel.SampleExchange> Task)[occupancy];
                for (var index = 0; index < occupancy; index++)
                {
                    var request = Guid.NewGuid();
                    var row = workItems.Span[index];
                    var count = counts.Span[index];
                    owned[index] = (request, Task.Run(() => RunWorkerAsync(request, row, count), CancellationToken.None));
                }

                var whole = Task.WhenAll(owned.Select(static child => child.Task));
                retirement = whole;
                using var waveBudget = new CancellationTokenSource(TimeSpan.FromSeconds(manifest.Policy.RequestSeconds), clock);
                using var awaiting = CancellationTokenSource.CreateLinkedTokenSource(work, waveBudget.Token);
                using var cleanup = new CancellationTokenSource();
                // Give a cancelled exchange time to return and prove cleanup, independently of the
                // caller, while preserving five seconds for the authority's release acknowledgement.
                await using var cleanupTimer = clock.CreateTimer(_ => cleanup.Cancel(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                var cleanupDelay = TimeSpan.FromSeconds(manifest.Policy.AbortDrainReserveSeconds) - AirTuneSingleModel.WitnessTime;
                var drained = true;
                var cleaning = false;
                go.SetResult();
                try
                {
                    await Task.WhenAny(whole, adverseExchange.Task).WaitAsync(awaiting.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (awaiting.IsCancellationRequested) { }
                if (!whole.IsCompletedSuccessfully)
                {
                    var cancellation = wave.CancelAsync();
                    cleanupTimer.Change(cleanupDelay, Timeout.InfiniteTimeSpan);
                    cleaning = true;
                    retirement = Task.WhenAll(whole, cancellation);
                    try { await retirement.WaitAsync(cleanup.Token).ConfigureAwait(false); }
                    catch (Exception error) when (AirTuneSingleModel.IsRecoverableAdapterFailure(error))
                    {
                        drained = whole.IsCompletedSuccessfully && cancellation.IsCompleted;
                    }
                }

                var dispatched = owned.Where(static child => child.Task.IsCompletedSuccessfully && child.Task.Result.DispatchedAt is not null).ToArray();
                var ids = dispatched.Select(static child => child.Request).ToArray();
                if (!drained)
                {
                    // The underlying adapter may still be able to send. Preserve completed samples
                    // and leave exclusion with the authority even if a later passive probe says idle.
                    return Result("inconclusive", "settlement_unproved", false, Samples(null, false, null));
                }
                if (ids.Length == 0) return Result("inconclusive", "budget_exhausted", true);

                if (!cleaning) cleanupTimer.Change(cleanupDelay, Timeout.InfiniteTimeSpan);
                var challenge = Guid.NewGuid();
                TuneWaveWitness? receipt;
                try
                {
                    receipt = await BoundAsync(token => recipe.Lease.ObserveWaveAsync(challenge, Array.AsReadOnly(ids), token).AsTask(),
                        cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (AirTuneSingleModel.IsRecoverableAdapterFailure(error)) { receipt = null; }

                if (receipt?.Idle is not { } idle || idle.Challenge != challenge || idle.Sample is not null)
                    return Result("inconclusive", "settlement_unproved", false, Samples(null, false, null));
                var records = receipt.Samples is { } rows && rows.Length == ids.Length && rows.All(sample =>
                        sample is not null && ids.Contains(sample.Request)) && rows.Select(static sample => sample.Request).Distinct().Count() == ids.Length
                    ? rows.ToDictionary(static sample => sample.Request) : null;
                var same = AirTuneSingleModel.SameIdleResident(idle, recipe.Initial, recipe.Target);
                var stable = AirTuneSingleModel.SameStableHardware(idle.Hardware, recipe.Hardware);
                var settled = same && records is not null && records.Values.All(static sample => sample.Settled);
                var samples = Samples(records, settled, idle, stable);
                var overlap = receipt.OverlappedRequests is { } reported && reported.Length <= ids.Length &&
                    reported.All(ids.Contains) && reported.Distinct().Count() == reported.Length ? reported.ToArray() : null;
                var resources = receipt.Resources ?? TuneRunResources.Unavailable;
                var cache = receipt.CacheCondition is "cold" or "warm" or "steady" ? receipt.CacheCondition : null;
                var load = receipt.LoadMicroseconds is >= 0 ? receipt.LoadMicroseconds : null;
                if (!settled) return Result("inconclusive", "settlement_unproved", false, samples, overlap, resources, load, cache);
                if (!stable) return Result("inconclusive", "resident_hardware_changed", true, samples, overlap, resources, load, cache);
                if (!resources.Valid || receipt.CacheCondition != cache || receipt.LoadMicroseconds != load)
                    return Result("inconclusive", "resource_evidence_invalid", true, samples, overlap);
                if (work.IsCancellationRequested || waveBudget.IsCancellationRequested)
                    return Result("inconclusive", "budget_exhausted", true, samples, overlap, resources, load, cache);

                var adverse = samples.FirstOrDefault(static sample => sample.Status == "inconclusive") ??
                    samples.FirstOrDefault(static sample => sample.Status == "failed");
                if (adverse is not null)
                    return Result(adverse.Status, adverse.Reason, true, samples, overlap, resources, load, cache);
                if (dispatched.Length != occupancy || overlap?.Length != occupancy)
                    return Result("inconclusive", "owned_overlap_unproved", true, samples, overlap, resources, load, cache);

                var first = dispatched.Min(static child => child.Task.Result.DispatchedAt!.Value);
                var duration = dispatched.Max(child => clock.GetElapsedTime(first, child.Task.Result.DispatchedAt!.Value).Ticks +
                    child.Task.Result.Terminal!.Value.Ticks);
                if (duration <= 0) return Result("inconclusive", "wave_clock_invalid", true, samples, overlap, resources, load, cache);
                if (duration > TimeSpan.FromSeconds(manifest.Policy.RequestSeconds).Ticks)
                    return Result("inconclusive", "budget_exhausted", true, samples, overlap, resources, load, cache);
                var output = samples.Sum(static sample => sample.Native!.ServedOutputTokens!.Value);
                var rate = Math.Round(output * (decimal)TimeSpan.TicksPerSecond / duration, RateDecimalPlaces, MidpointRounding.ToEven);
                return new(waveNumber, occupancy, "passed", null, true, overlap, duration, waveNumber == 0 ? null : rate,
                    samples, resources, load, cache);

                async Task<AirTuneSingleModel.SampleExchange> RunWorkerAsync(Guid request, FrozenBody row, int count)
                {
                    await go.Task.ConfigureAwait(false);
                    var submitted = row.Body.ToArray();
                    var prompt = new FittedTunePrompt(submitted, count, MatchedRecords, 0);
                    var token = work.IsCancellationRequested || adverseExchange.Task.IsCompleted
                        ? new CancellationToken(canceled: true) : sendToken;
                    var exchange = await AirTuneSingleModel.ReadSampleAsync(recipe.Lease, request, manifest.Model,
                        prompt, manifest.Policy, clock, token).ConfigureAwait(false);
                    if (AirTuneSingleModel.Digest(submitted) != row.Record.BodySha256)
                        exchange = exchange with { Reason = "matched_body_changed" };
                    if (exchange.Reason is not null) adverseExchange.TrySetResult();
                    return exchange;
                }

                TuneSampleEvidence[] Samples(Dictionary<Guid, TuneNativeSample>? native, bool proved, TuneWitness? current, bool? hardware = null)
                {
                    var result = new List<TuneSampleEvidence>(dispatched.Length);
                    for (var index = 0; index < owned.Length; index++)
                    {
                        var child = owned[index];
                        if (!child.Task.IsCompletedSuccessfully || child.Task.Result.DispatchedAt is null) continue;
                        var settlement = new TuneSettlementEvidence(proved, current?.Generation, current?.Exclusive,
                            current?.Active, current?.Queued, hardware);
                        result.Add(AirTuneSingleModel.RecordSample(child.Request, workItems.Span[index].Record.Coordinate,
                            counts.Span[index], OutputAllowance, child.Task.Result, native?.GetValueOrDefault(child.Request), settlement));
                    }
                    return [.. result];
                }
            }
            finally
            {
                if (retirement is { IsCompleted: false })
                    _ = DisposeRetiredWaveAsync(wave, retirement);
                else
                    wave.Dispose();
            }

            TuneSearchWave Result(string status, string? reason, bool settled, TuneSampleEvidence[]? samples = null,
                Guid[]? overlap = null, TuneRunResources? resources = null, long? load = null, string? cache = null) =>
                new(waveNumber, occupancy, status, reason, settled, overlap, null, null, samples ?? [],
                    resources is { Valid: true } ? resources : TuneRunResources.Unavailable, load, cache);
        }

        private static async Task DisposeRetiredWaveAsync(CancellationTokenSource wave, Task retirement)
        {
#pragma warning disable IDISP007 // RunWaveAsync transfers its source to this retirement task on timeout.
            using (wave)
                await ObserveFaultAsync(retirement).ConfigureAwait(false);
#pragma warning restore IDISP007
        }

        private async Task<TuneWitness?> ObserveIdleAsync(ITuneResident lease, CancellationToken work)
        {
            var challenge = Guid.NewGuid();
            var witness = await BoundAsync(token => lease.ObserveAsync(challenge, null, token).AsTask(), work).ConfigureAwait(false);
            return witness?.Challenge == challenge && witness.Sample is null ? witness : null;
        }

        private async Task<T> BoundAsync<T>(Func<CancellationToken, Task<T>> invoke, CancellationToken work)
        {
            using var timeout = new CancellationTokenSource(AirTuneSingleModel.WitnessTime, clock);
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(work, timeout.Token);
            var token = bound.Token;
            var task = StartAdapter(invoke, token);
            try
            {
                var result = await task.WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _ = ObserveFaultAsync(task);
                throw;
            }
        }

        private async Task<(ITuneResident? Lease, string? Reason)> AcquireAsync(string profile, string digest, CancellationToken work)
        {
            using var timeout = new CancellationTokenSource(AirTuneSingleModel.WitnessTime, clock);
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(work, timeout.Token);
            var token = bound.Token;
            var task = StartAdapter(peer => admission.AcquireAsync(engine, manifest.Model, profile, digest, peer).AsTask(), token);
            try
            {
                var lease = await task.WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return (lease, lease is null ? "admission_refused" : null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _ = RetireLateLeaseAsync(task);
                return (null, "admission_unproved");
            }
            catch (Exception error) when (AirTuneSingleModel.IsRecoverableAdapterFailure(error)) { return (null, "admission_refused"); }
        }

        private async Task RetireLateLeaseAsync(Task<ITuneResident?> pending)
        {
            try
            {
                if (await pending.ConfigureAwait(false) is { } lease)
                    await ReleaseAsync(lease).ConfigureAwait(false);
            }
            catch (Exception error) when (AirTuneSingleModel.IsRecoverableAdapterFailure(error)) { }
        }

        private async Task<bool> ReleaseAsync(ITuneResident lease)
        {
            try { return await BoundAsync(lease.ReleaseAsync, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) when (AirTuneSingleModel.IsRecoverableAdapterFailure(error)) { return false; }
        }

        // A collector may block a callback on its own token. That callback cannot delay the
        // runner's timeout or dispatch cancellation on another request or lease.
        private static Task<T> StartAdapter<T>(Func<CancellationToken, Task<T>> invoke, CancellationToken control) =>
            Task.Run(async () =>
            {
                using var peer = new CancellationTokenSource();
                var cancellation = Task.CompletedTask;
                var registration = control.UnsafeRegister(_ => cancellation = peer.CancelAsync(), null);
                try
                {
                    control.ThrowIfCancellationRequested();
                    return await invoke(peer.Token).ConfigureAwait(false);
                }
                finally
                {
                    await registration.DisposeAsync().ConfigureAwait(false);
                    await ObserveFaultAsync(cancellation).ConfigureAwait(false);
                }
            }, CancellationToken.None);

        private static async Task ObserveFaultAsync(Task pending)
        {
            try { await pending.ConfigureAwait(false); }
            catch (Exception error) when (AirTuneSingleModel.IsRecoverableAdapterFailure(error)) { }
        }
    }
}
