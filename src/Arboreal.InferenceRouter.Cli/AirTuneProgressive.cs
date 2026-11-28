using System.Text;
using System.Text.Json;

namespace Arboreal.InferenceRouter.Cli;

internal static partial class AirTuneProgressive
{
    internal const int MaxRecipes = 16;
    internal const int MaxArtifactBytes = 8_388_608;
    internal const int OutputAllowance = 512;
    internal const int RateDecimalPlaces = 6;
    private const int MatchedRecords = 256;
    private const string CorpusDomain = "matched-grid-v1";
    private static readonly long[] Contexts = [65_536, 98_304, 131_072, 200_704, 262_144, 524_288, 786_432, 1_048_576];

    internal static TuneProgressiveHost? ReadHost(byte[]? bytes, WorkloadManifest manifest)
    {
        if (bytes is null || bytes.Length > AirTuneRecord.MaxBytes) return null;
        try
        {
            var host = JsonSerializer.Deserialize(bytes, AirTuneProgressiveJsonContext.Default.TuneProgressiveHost);
            return host is { Valid: true } && host.Recipes.All(row => manifest.Tiers.Any(tier =>
                tier.Profile == row.Profile)) ? host : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static async Task<TuneProgressiveEvidence> MeasureAsync(ITuneAdmission? admission, EngineDefinition engine,
        WorkloadManifest manifest, TuneProgressiveHost host, bool exhaustive, TimeProvider clock, CancellationToken cancellationToken)
    {
        var workload = FreezeWorkload(manifest);
        var tiers = BuildTiers(manifest, host);
        var digest = AirTuneSingleModel.Digest(Encoding.ASCII.GetBytes(CorpusDomain + "\n" +
            string.Join('\n', workload.Select(static row => row.Record.BodySha256)) + "\n"));
        var evidence = new TuneProgressiveEvidence(Guid.NewGuid().ToString("N"), manifest.Engine, manifest.Model, manifest.Seed,
            manifest.MaxConcurrency, exhaustive, host.Floors, tiers, workload.Select(static row => row.Record).ToArray(), digest);
        if (admission is null)
        {
            evidence.Reason = "admission_unavailable";
            return evidence;
        }
        await new Search(admission, engine, manifest, evidence, workload, clock).RunAsync(cancellationToken).ConfigureAwait(false);
        return evidence;
    }

    private static TuneSearchTier[] BuildTiers(WorkloadManifest manifest, TuneProgressiveHost host)
    {
        var enrollment = host.Recipes.ToDictionary(static recipe => recipe.Profile, static recipe => recipe.RecipeSha256,
            StringComparer.Ordinal);
        return Contexts.Concat(manifest.Tiers.Select(static row => row.ConfiguredContext)).Distinct().Order().Select(context =>
        {
            var supported = Contexts.Contains(context);
            var recipes = manifest.Tiers.Where(row => row.ConfiguredContext == context).Select(row =>
            {
                var digest = enrollment.GetValueOrDefault(row.Profile);
                TuneSearchPoint[] points = supported
                    ? Enumerable.Range(1, row.PlannedCap).Select(static occupancy => new TuneSearchPoint(occupancy)).ToArray()
                    : [];
                var recipe = new TuneSearchRecipe(row.Profile, digest, row.ConfiguredSlots, points);
                if (!supported) (recipe.Status, recipe.Reason) = ("unsupported", "context_outside_ladder");
                else if (digest is null) (recipe.Status, recipe.Reason) = ("unsupported", "recipe_not_enrolled");
                return recipe;
            }).OrderBy(static row => row.RecipeSha256, StringComparer.Ordinal).ThenBy(static row => row.Profile, StringComparer.Ordinal).ToArray();
            var tier = new TuneSearchTier(context, recipes);
            if (!supported) (tier.Status, tier.Reason) = ("unsupported", "context_outside_ladder");
            else if (recipes.All(static recipe => recipe.RecipeSha256 is null))
                (tier.Status, tier.Reason) = ("unsupported", "no_enrolled_recipe");
            return tier;
        }).ToArray();
    }

    private static FrozenBody[] FreezeWorkload(WorkloadManifest manifest)
    {
        var bodies = new List<FrozenBody>();
        Add("warmup", 1, 0, 1);
        for (var occupancy = 1; occupancy <= manifest.MaxConcurrency; occupancy++)
        for (var wave = 1; wave <= 3; wave++)
        for (var worker = 1; worker <= occupancy; worker++)
            Add("grid", occupancy, wave, worker);
        return [.. bodies];

        void Add(string kind, int occupancy, int wave, int worker)
        {
            var generator = new AirTuneTextGenerator(manifest.Seed, CorpusDomain, occupancy, wave, worker);
            var text = generator.Candidate(MatchedRecords, 0);
            var body = AirTunePromptFit.ChatBody(manifest.Model, text, OutputAllowance);
            var record = new TuneFrozenRequest(new(kind, occupancy, wave, worker, generator.Nonce),
                AirTuneSingleModel.Digest(body), AirTuneSingleModel.Digest(text));
            bodies.Add(new(record, body));
        }
    }

    private sealed record FrozenBody(TuneFrozenRequest Record, byte[] Body);

    private sealed partial class Search(ITuneAdmission admission, EngineDefinition engine, WorkloadManifest manifest,
        TuneProgressiveEvidence evidence, FrozenBody[] bodies, TimeProvider clock)
    {
        private TuneWitness? _commonResident;
        private byte[]? _commonHardware;
        private readonly int[] _commonCounts = new int[bodies.Length];

        internal async Task RunAsync(CancellationToken cancellationToken)
        {
            var cap = manifest.MaxConcurrency;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(manifest.Policy.TierSeconds * Contexts.Length -
                manifest.Policy.AbortDrainReserveSeconds), clock);
            using var run = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, cancellationToken);
            foreach (var tier in evidence.Tiers.Where(static row => row.Status != "unsupported"))
            {
                tier.IncomingCap = cap;
                using var time = new CancellationTokenSource(TimeSpan.FromSeconds(
                    manifest.Policy.TierSeconds - manifest.Policy.AbortDrainReserveSeconds), clock);
                using var work = CancellationTokenSource.CreateLinkedTokenSource(run.Token, time.Token);
                foreach (var recipe in tier.Recipes.Where(static row => row.Status != "unsupported"))
                {
                    if (!evidence.Exhaustive && recipe.PhysicalLanes > cap)
                    {
                        recipe.Reason = "physical_lanes_above_cap";
                        foreach (var point in recipe.Points) point.Reason = recipe.Reason;
                        continue;
                    }
                    var testedCap = Math.Min(Math.Min(recipe.PhysicalLanes, manifest.MaxConcurrency), cap);
                    recipe.TestedCap = testedCap;
                    var spec = manifest.Tiers.Single(row => row.Profile == recipe.Profile);
                    await MeasureRecipeAsync(recipe, spec, work.Token).ConfigureAwait(false);
                    if (recipe.Status == "inconclusive" || work.IsCancellationRequested)
                    {
                        evidence.Status = tier.Status = "inconclusive";
                        evidence.Reason = tier.Reason = recipe.Reason ?? "budget_exhausted";
                        break;
                    }
                }
                if (tier.Status == "inconclusive") break;

                tier.Winner = Rank(tier.Recipes.Where(static recipe => recipe.LeaseReleased == true)
                    .SelectMany(recipe => recipe.Points.Where(static point => point.Eligible == true)
                        .Select(point => new TuneSearchWinner(tier.NominalContext, recipe.Profile, recipe.RecipeSha256!,
                            recipe.PhysicalLanes, point.Occupancy, point.MedianOutputTokensPerSecond!.Value, point.P95TtftTicks!.Value))));
                if (tier.Winner is null)
                {
                    var measured = tier.Recipes.Any(static recipe => recipe.LeaseReleased == true);
                    evidence.Status = "failed";
                    tier.Status = measured ? "failed" : "untested";
                    evidence.Reason = tier.Reason = measured ? "no_eligible_point" : "no_recipe_under_cap";
                    break;
                }
                tier.Status = "passed";
                if (!evidence.Exhaustive) cap = tier.Winner.Occupancy;
            }
            if (evidence.Reason is not null)
            {
                foreach (var skipped in evidence.Tiers.Where(static tier => tier.Status == "untested" && tier.Reason is null))
                    skipped.Reason = "propagation_stopped";
                return;
            }
            evidence.Recommendation = Rank(evidence.Tiers.Select(static tier => tier.Winner).OfType<TuneSearchWinner>());
            evidence.Status = evidence.Recommendation is not null ? "passed" : "refused";
            if (evidence.Recommendation is null) evidence.Reason = "no_supported_recipe";
        }

        private async Task MeasureRecipeAsync(TuneSearchRecipe recipe, WorkloadTier spec, CancellationToken work)
        {
            var elapsed = clock.GetTimestamp();
            var (lease, refusal) = await AcquireAsync(spec.Profile, recipe.RecipeSha256!, work).ConfigureAwait(false);
            recipe.AcquisitionTicks = clock.GetElapsedTime(elapsed).Ticks;
            if (lease is null)
            {
                (recipe.Status, recipe.Reason) = ("inconclusive", refusal);
                return;
            }

            // Before any dispatch a lease can be retired. Once a wave starts it needs new settlement proof.
            var releasePermitted = true;
            try
            {
                if (lease is not ITuneProgressiveResident resident)
                {
                    (recipe.Status, recipe.Reason) = ("inconclusive", "wave_instrumentation_unavailable");
                    return;
                }
                var initial = await ObserveIdleAsync(resident, work).ConfigureAwait(false);
                if (initial?.HostId is not { } hostId || !AirTuneRecord.IsRedactedId(hostId) ||
                    !AirTuneSingleModel.ValidResident(initial, manifest.Model, spec, recipe.RecipeSha256!))
                {
                    (recipe.Status, recipe.Reason) = ("inconclusive", "preflight_refusal");
                    return;
                }
                var target = JsonSerializer.SerializeToUtf8Bytes(initial.Target, AirTuneRunJsonContext.Default.TuneTarget);
                var hardware = JsonSerializer.SerializeToUtf8Bytes(initial.Hardware, AirTuneRunJsonContext.Default.TuneHardware);
                if (!AirTuneSingleModel.FitsRecord(target) || !AirTuneSingleModel.FitsRecord(hardware))
                {
                    (recipe.Status, recipe.Reason) = ("inconclusive", "resident_evidence_invalid");
                    return;
                }
                recipe.Resident = initial;
                if (_commonResident is { } first && (!SameWorkPolicy(first, initial) ||
                    !AirTuneSingleModel.SameStableHardware(initial.Hardware, _commonHardware!)))
                {
                    (recipe.Status, recipe.Reason) = ("inconclusive", "matched_environment_changed");
                    return;
                }
                _commonResident ??= initial;
                _commonHardware ??= hardware;

                var cap = recipe.TestedCap!.Value;
                var end = Array.FindLastIndex(bodies, row => row.Record.Coordinate.Concurrency <= cap) + 1;
                var counts = await VerifyCountsAsync(resident, initial, end, work).ConfigureAwait(false);
                if (counts is null)
                {
                    (recipe.Status, recipe.Reason) = ("inconclusive", "matched_work_unverified");
                    return;
                }
                recipe.RenderedCounts = counts;
                var prepared = new PreparedRecipe(resident, initial, target, hardware);
                releasePermitted = false;
                var warmup = await RunWaveAsync(prepared, bodies.AsMemory(0, 1), counts.AsMemory(0, 1), work).ConfigureAwait(false);
                recipe.Warmup = warmup;
                releasePermitted = warmup.SettlementProved;
                if (warmup.Status != "passed")
                {
                    (recipe.Status, recipe.Reason) = (warmup.Status, warmup.Reason);
                    return;
                }
                var offset = 1;
                foreach (var point in recipe.Points)
                {
                    if (point.Occupancy > cap)
                    {
                        point.Reason = "progressive_cap";
                        continue;
                    }
                    for (var wave = 1; wave <= manifest.Policy.WavesPerLevel; wave++)
                    {
                        releasePermitted = false;
                        var measured = await RunWaveAsync(prepared, bodies.AsMemory(offset, point.Occupancy),
                            counts.AsMemory(offset, point.Occupancy), work).ConfigureAwait(false);
                        point.Waves.Add(measured);
                        releasePermitted = measured.SettlementProved;
                        if (measured.Status != "passed")
                        {
                            (point.Status, point.Reason) = (measured.Status, measured.Reason);
                            (recipe.Status, recipe.Reason) = (measured.Status, measured.Reason);
                            return;
                        }
                        offset += point.Occupancy;
                    }
                    Score(point, evidence.Floors);
                }
                recipe.Status = "passed";
            }
            catch (Exception error) when (AirTuneSingleModel.IsRecoverableAdapterFailure(error))
            {
                (recipe.Status, recipe.Reason) = ("inconclusive", work.IsCancellationRequested ? "budget_exhausted" : "measurement_evidence_unavailable");
            }
            finally
            {
                recipe.LeaseReleased = releasePermitted && await ReleaseAsync(lease).ConfigureAwait(false);
                if (recipe.LeaseReleased != true)
                {
                    foreach (var point in recipe.Points)
                    {
                        point.Eligible = null;
                        point.MedianOutputTokensPerSecond = null;
                        for (var index = 0; index < point.Waves.Count; index++)
                            point.Waves[index] = point.Waves[index] with { OutputTokensPerSecond = null };
                    }
                    (recipe.Status, recipe.Reason) = ("inconclusive", releasePermitted ? "admission_release_unproved" : "settlement_unproved");
                }
                foreach (var point in recipe.Points.Where(static point => point.Status == "untested" && point.Reason is null))
                    point.Reason = "failure_limited_prefix";
            }
        }

        private async Task<int[]?> VerifyCountsAsync(ITuneResident lease, TuneWitness initial, int count, CancellationToken work)
        {
            var counts = new int[count];
            for (var index = 0; index < count; index++)
            {
                var body = bodies[index];
                var input = body.Body.ToArray();
                var rendered = await BoundAsync(token => lease.CountAsync(input, token), work).ConfigureAwait(false);
                if (rendered <= 0 || rendered + (long)OutputAllowance > initial.Target.UsableContext.Value ||
                    AirTuneSingleModel.Digest(input) != body.Record.BodySha256 || _commonCounts[index] != 0 && _commonCounts[index] != rendered)
                    return null;
                counts[index] = rendered;
            }
            counts.CopyTo(_commonCounts, 0);
            return counts;
        }

        private static bool SameWorkPolicy(TuneWitness left, TuneWitness right)
        {
            var a = left.Target;
            var b = right.Target;
            return left.HostId == right.HostId && left.ContextReserve == right.ContextReserve && a.Model.Value == b.Model.Value &&
                a.WeightsSha256.Value == b.WeightsSha256.Value && a.Quantization.Value == b.Quantization.Value &&
                a.ExecutableSha256.Value == b.ExecutableSha256.Value && a.RuntimeBuild.Value == b.RuntimeBuild.Value &&
                a.TokenizerSha256.Value == b.TokenizerSha256.Value && a.TemplateSha256.Value == b.TemplateSha256.Value &&
                a.SharedSettingsSha256.Value == b.SharedSettingsSha256.Value && a.CachePolicySha256.Value == b.CachePolicySha256.Value &&
                a.DeadlinePolicySha256.Value == b.DeadlinePolicySha256.Value && a.AdapterSha256.Value == b.AdapterSha256.Value;
        }

        private static TuneSearchWinner? Rank(IEnumerable<TuneSearchWinner> candidates) => candidates
            .OrderByDescending(static row => row.MedianOutputTokensPerSecond).ThenBy(static row => row.Occupancy)
            .ThenBy(static row => row.RecipeSha256, StringComparer.Ordinal).FirstOrDefault();

        private static void Score(TuneSearchPoint point, TuneSearchFloors floors)
        {
            var median = point.Waves.Select(static wave => wave.OutputTokensPerSecond!.Value).Order().ElementAt(1);
            var sorted = point.Waves.SelectMany(static wave => wave.Samples).Select(static sample => sample.TtftTicks!.Value).Order().ToArray();
            var p95 = sorted[(sorted.Length * 95 + 99) / 100 - 1];
            point.MedianOutputTokensPerSecond = median;
            point.P95TtftTicks = p95;
            point.Eligible = median >= floors.MinimumOutputTokensPerSecond && p95 <= TimeSpan.FromMilliseconds(floors.MaximumP95TtftMs).Ticks;
            point.Status = "passed";
            if (point.Eligible == false) point.Reason = "service_floor_missed";
        }
    }
}
