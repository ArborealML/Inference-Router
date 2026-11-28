namespace Arboreal.InferenceRouter;

internal sealed partial class CommercialSpendStore
{
    private const string SubscriptionUnavailableCode = "commercial_subscription_authority_unavailable";
    private const string SubscriptionRecheckCode = "commercial_subscription_recheck";
    private const string SubscriptionFitCode = "commercial_subscription_fit_unavailable";
    private const string SubscriptionNoOverageCode = "commercial_subscription_no_overage_unproved";

    internal bool HasSubscriptionPlan(DirectChatProvider provider) => _enrollment.Subscription(provider.Account) is not null;
    internal SubscriptionQuote? QuoteSubscription(DirectChatProvider provider, string model, byte[] projection) =>
        _enrollment.QuoteSubscription(provider, model, projection);

    internal SubscriptionPrediction PreviewSubscription(CommercialScopeIdentity scope, long maximum, SubscriptionQuote quote, bool overflow)
    {
        lock (_gate)
            return Blocker(scope, maximum, _enrollment.Vector(scope)) is null &&
                CheckSubscription(_accounts[scope.Account], quote, overflow).Reservation is { } reservation
                ? reservation.Prediction : SubscriptionPrediction.NotEnrolled;
    }

    private (SubscriptionAttemptRecord? Reservation, string? Refusal) CheckSubscription(AccountJournal account,
        SubscriptionQuote? quote, bool overflow, Reservation? prepared = null)
    {
        if (_enrollment.Subscription(account.Snapshot.Account) is not { } enrollment)
            return account.Snapshot.Subscription is null ? (null, null) : (null, SubscriptionUnavailableCode);
        if (quote is null || quote.PlanStamp != enrollment.Stamp || account.Snapshot.Subscription is not { } observed ||
            observed.PlanStamp != enrollment.Stamp || _pendingSubscriptions.Any(pending => pending.Account == account.Snapshot.Account) ||
            _writer is not ICommercialSubscriptionWriter authority || !authority.IsSubscriptionCurrent(account.Snapshot.Account))
            return (null, SubscriptionUnavailableCode);
        if (enrollment.Plan.Mode == SubscriptionMode.IncludedOnly && !enrollment.Plan.VerifiedNoOverage)
            return (null, SubscriptionNoOverageCode);

        var now = _subscriptionClock.GetUtcNow();
        var commitment = new SubscriptionCommitment[CommercialSubscription.Meters.Length];
        var fits = true;
        for (var index = 0; index < commitment.Length; index++)
        {
            var meter = CommercialSubscription.Meters[index];
            var fact = observed.Windows.FirstOrDefault(row => row.Observation.Window.Meter == meter)?.Observation;
            if (fact is null || !fact.Window.Current(now) || fact.Window.Availability == SubscriptionAvailability.Unknown)
                return (null, SubscriptionRecheckCode);
            var max = quote.MaximumFor(meter);
            commitment[index] = new(meter, fact.Window.Epoch, max);
            if (fact.Window.Availability == SubscriptionAvailability.Inapplicable) continue;
            if (!TryGetExposure(account, fact, prepared, out var exposure)) return (null, SubscriptionUnavailableCode);
            if (fact.Window.Remaining is { } remaining && exposure + (ulong)max > (ulong)remaining) fits = false;
        }
        if (!fits && (!overflow || enrollment.Plan.Mode == SubscriptionMode.IncludedOnly)) return (null, SubscriptionFitCode);
        return (new(quote, fits ? SubscriptionPrediction.Included : SubscriptionPrediction.PaidOverflow, commitment), null);
    }

    private bool TryGetExposure(AccountJournal account, SubscriptionObservation observation, Reservation? prepared, out UInt128 exposure)
    {
        exposure = 0;
        var meter = observation.Window.Meter;
        var epoch = observation.Window.Epoch;
        foreach (var row in account.Snapshot.Attempts)
        {
            if (row.Attempt == prepared?.Attempt.Id || row.Phase == CommercialSpendPhase.NeverSent ||
                observation.Covers(row.Attempt)) continue;
            // Epoch at arming predicts where this would fall. Only verified request evidence
            // can exclude a possible submission from the currently open period.
            if (row.Subscription is not { } subscription) return false;
            var usage = subscription.Settlement?.Usage.FirstOrDefault(item => item.Meter == meter && item.CompleteExclusive);
            if (usage is { } actual)
            {
                if (actual.Epoch == epoch) exposure += (ulong)actual.Consumed;
                continue;
            }
            exposure += (ulong)subscription.Quote.MaximumFor(meter);
        }
        foreach (var live in _active.Values)
        {
            if (live != prepared && live.Account == account && live.Record is null && live.Subscription is { } subscription &&
                !account.Snapshot.Attempts.Any(row => row.Attempt == live.Attempt.Id))
                exposure += (ulong)subscription.Quote.MaximumFor(meter);
        }
        return true;
    }

    private string? PreparedSubscriptionBlocker(Reservation hold)
    {
        var pinned = hold.Subscription;
        var result = CheckSubscription(hold.Account, pinned?.Quote, pinned?.Prediction == SubscriptionPrediction.PaidOverflow, hold);
        if (result.Refusal is { } refusal) return refusal;
        return pinned is not null && (result.Reservation is not { } next || !pinned.Commitments.SequenceEqual(next.Commitments))
            ? SubscriptionRecheckCode : null;
    }

    internal async Task ApplySubscriptionAsync(SubscriptionUpdate update, CancellationToken cancellationToken)
    {
        if (!update.Valid || _writer is not ICommercialSubscriptionWriter authority ||
            !_accounts.TryGetValue(update.Account, out var account) || _enrollment.Subscription(update.Account) is not { } plan)
            throw InvalidReceipt();
        EnterOperation();
        try
        {
            var ingress = CommercialSubscription.Ingress(update);
            var announced = await authority.ReadPendingSubscriptionsAsync(cancellationToken).ConfigureAwait(false);
            if (announced.Count > MaxRecords || !announced.Contains(ingress) || announced.Any(row => !ValidSubscriptionIngress(row)))
                throw InvalidReceipt();
            lock (_gate)
            {
                foreach (var pending in announced)
                    if (_pendingSubscriptions.Add(pending)) _accounts[pending.Account].SubscriptionIngressRevision++;
                if (_pendingSubscriptions.Count > MaxRecords) throw Unavailable();
            }
            _wake?.Invoke();
            await account.Serial.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_writer.IsCurrent || account.Uncertain ||
                    !await authority.VerifySubscriptionAsync(update, cancellationToken).ConfigureAwait(false)) throw InvalidReceipt();
                var before = account.Snapshot;
                if (before.Subscription is { } prior && prior.PlanStamp != plan.Stamp) throw InvalidReceipt();
                var next = update.Observation is { } observation
                    ? ApplyObservation(before, plan.Stamp, observation, ingress.Stamp)
                    : ApplySettlement(before, update.Settlement!, ingress.Stamp);
                if (!ReferenceEquals(before, next))
                {
                    await WriteSnapshotAsync(account, next, cancellationToken).ConfigureAwait(false);
                    var modified = update.Settlement?.Attempt ?? update.Observation?.ReportingAttempt;
                    if (modified is { } attempt)
                    {
                        var updated = next.Attempts.Single(row => row.Attempt == attempt);
                        lock (_gate) _confirmed[updated.Attempt] = updated;
                    }
                }
                if (!await authority.AcknowledgeSubscriptionAsync(ingress, account.Head, cancellationToken).ConfigureAwait(false)) throw Unavailable();
                lock (_gate)
                    if (_pendingSubscriptions.Remove(ingress)) account.SubscriptionIngressRevision++;
                _wake?.Invoke();
            }
            finally { account.Serial.Release(); }
        }
        finally { LeaveOperation(); }
    }

    private static CommercialSpendSnapshot ApplyObservation(CommercialSpendSnapshot before, string planStamp,
        SubscriptionObservation observed, string stamp)
    {
        var window = observed.Window;
        var all = before.Subscription?.Windows ?? [];
        var prior = all.FirstOrDefault(row => row.Observation.Window.Meter == window.Meter);
        if (prior is not null)
        {
            if (prior.Stamp == stamp || prior.Observation.Revision > observed.Revision) return before;
            if (prior.Observation.Revision == observed.Revision ||
                !ValidPeriodAdvance(prior.Observation.Window, window)) throw InvalidReceipt();
        }
        if (!ValidCoverage(before.Attempts, observed)) throw InvalidReceipt();
        var next = all.Where(row => row.Observation.Window.Meter != window.Meter).Append(new(observed, stamp))
            .OrderBy(static row => row.Observation.Window.Meter).ToArray();
        var attempts = observed.ReportingAttempt is { } reporter ? Array.ConvertAll(before.Attempts, row =>
            row.Attempt == reporter && row.Subscription is { } sub ? row with { Subscription = sub with { ProviderStartObserved = true } } : row) : before.Attempts;
        return before with { Subscription = new(planStamp, next), Attempts = attempts };
    }

    private static bool ValidPeriodAdvance(SubscriptionWindow previous, SubscriptionWindow next) =>
        previous.Epoch == next.Epoch ? previous.StartsAt == next.StartsAt && previous.ResetsAt == next.ResetsAt :
            previous.ResetsAt <= next.StartsAt;

    private static bool ValidCoverage(CommercialSpendRecord[] attempts, SubscriptionObservation observed) =>
        (observed.ReportingAttempt is not { } reporter || attempts.Any(row => row.Attempt == reporter && row.Phase != CommercialSpendPhase.NeverSent)) &&
        observed.CoveredAttempts.All(id => attempts.Any(row => row.Attempt == id));

    private static CommercialSpendSnapshot ApplySettlement(CommercialSpendSnapshot before, SubscriptionSettlement evidence, string stamp)
    {
        var index = Array.FindIndex(before.Attempts, row => row.Attempt == evidence.Attempt);
        if (index < 0 || before.Attempts[index] is not { Subscription: { } prior } row ||
            row.BindingStamp != evidence.BindingStamp || row.Phase == CommercialSpendPhase.NeverSent || !UsageFits(prior.Quote, evidence) ||
            row.Billing is { } billing && evidence.FeesMicroUsd is { } fees && fees != billing.FeesMicroUsd)
            throw InvalidReceipt();
        if (prior.SettlementStamp == stamp) return before;
        // An enriched receipt can fill absent components. It cannot rewrite a known outcome.
        var merged = prior.Settlement is { } known ? MergeSettlement(known, evidence) : evidence;
        if (!merged.Valid || !UsageFits(prior.Quote, merged)) throw InvalidReceipt();
        if (prior.Settlement is { } previous && previous == (merged with { Usage = previous.Usage }) &&
            OrderUsage(previous.Usage).SequenceEqual(merged.Usage)) return before;
        var rows = before.Attempts.ToArray();
        rows[index] = row with { Subscription = prior with { Settlement = merged, SettlementStamp = stamp } };
        return before with { Attempts = rows };
    }

    private static SubscriptionSettlement MergeSettlement(SubscriptionSettlement known, SubscriptionSettlement proposed)
    {
        if (known.Disposition != SubscriptionDisposition.Unknown && proposed.Disposition != SubscriptionDisposition.Unknown &&
            known.Disposition != proposed.Disposition) throw InvalidReceipt();
        var usage = new List<SubscriptionUsage>();
        foreach (var meter in known.Usage.Concat(proposed.Usage).GroupBy(static row => row.Meter))
        {
            var complete = meter.Where(static row => row.CompleteExclusive).Distinct().ToArray();
            if (complete.Length == 0)
            {
                // Partial receipts are lower bounds. Keep the greatest bound for each
                // observed epoch and retain the full possible exposure in every epoch.
                foreach (var epoch in meter.GroupBy(static row => row.Epoch, StringComparer.Ordinal))
                    usage.Add(epoch.MaxBy(static row => row.Consumed)!);
            }
            else if (complete is [var whole] && meter.All(row => row == whole || row.Consumed == 0 ||
                row.Epoch == whole.Epoch && row.Consumed <= whole.Consumed))
            {
                usage.Add(whole);
            }
            else throw InvalidReceipt();
        }
        return known with
        {
            Disposition = known.Disposition == SubscriptionDisposition.Unknown ? proposed.Disposition : known.Disposition,
            Usage = OrderUsage(usage).ToArray(),
            CachedInputTokens = KeepKnown(known.CachedInputTokens, proposed.CachedInputTokens),
            ReasoningTokens = KeepKnown(known.ReasoningTokens, proposed.ReasoningTokens),
            FeesMicroUsd = KeepKnown(known.FeesMicroUsd, proposed.FeesMicroUsd),
        };

        static long? KeepKnown(long? before, long? after) => before is not null && after is not null && before != after
            ? throw InvalidReceipt() : before ?? after;
    }

    private static IOrderedEnumerable<SubscriptionUsage> OrderUsage(IEnumerable<SubscriptionUsage> usage) =>
        usage.OrderBy(static row => row.Meter).ThenBy(static row => row.Epoch, StringComparer.Ordinal);

    private static bool UsageFits(SubscriptionQuote quote, SubscriptionSettlement settlement) =>
        !(settlement.CachedInputTokens > quote.InputTokens || settlement.ReasoningTokens > quote.OutputTokens ||
            settlement.FeesMicroUsd > quote.MaximumFeesMicroUsd) &&
        settlement.Usage.GroupBy(static usage => usage.Meter).All(meter =>
            meter.Aggregate((UInt128)0, static (sum, usage) => sum + (ulong)usage.Consumed) <= (ulong)quote.MaximumFor(meter.Key));

    private bool ValidSubscriptionIngress(SubscriptionIngress? ingress) => ingress is { } received &&
        _accounts.ContainsKey(received.Account) && _enrollment.Subscription(received.Account) is not null && HexDigest(received.Stamp);

    private static bool ValidSubscriptionSnapshot(CommercialSpendSnapshot snapshot)
    {
        var state = snapshot.Subscription;
        if (state is not null && (!HexDigest(state.PlanStamp) || state.Windows is not { Length: >= 1 and <= 5 } ||
            !state.Windows.All(row => row is { Observation.Valid: true } && HexDigest(row.Stamp) && ValidCoverage(snapshot.Attempts, row.Observation)) ||
            state.Windows.Select(static row => row.Observation.Window.Meter).Distinct().Count() != state.Windows.Length)) return false;
        foreach (var row in snapshot.Attempts)
        {
            if (row.Subscription is not { } subscription) continue;
            if (state is null || subscription.Quote is not { } quote || quote.PlanStamp != state.PlanStamp || !HexDigest(quote.BodySha256) ||
                quote.InputTokens <= 0 || quote.OutputTokens <= 0 || quote.FactorMilli <= 0 || quote.WeightedInput <= 0 || quote.WeightedOutput <= 0 ||
                quote.ListPriceMicroUsd < 0 || quote.MaximumFeesMicroUsd < 0 ||
                row.Phase == CommercialSpendPhase.NeverSent && subscription.ProviderStartObserved ||
                subscription.Prediction is not (SubscriptionPrediction.Included or SubscriptionPrediction.PaidOverflow) ||
                subscription.Commitments is not { Length: 5 } || subscription.Commitments.Any(item => item is null ||
                    !Enum.IsDefined(item.Meter) || !OwnedPrivatePolicy.IsIdentifier(item.Epoch) || item.Maximum != quote.MaximumFor(item.Meter)) ||
                subscription.Commitments.Select(static item => item.Meter).Distinct().Count() != subscription.Commitments.Length) return false;
            if (subscription.Settlement is { } evidence ? row.Phase == CommercialSpendPhase.NeverSent || !evidence.Valid ||
                evidence.Attempt != row.Attempt || evidence.BindingStamp != row.BindingStamp || !UsageFits(quote, evidence) ||
                !HexDigest(subscription.SettlementStamp) : subscription.SettlementStamp is not null) return false;
        }
        return true;
    }

    internal static bool IsSubscriptionRefusal(string reason) => reason is SubscriptionUnavailableCode or SubscriptionRecheckCode or
        SubscriptionFitCode or SubscriptionNoOverageCode;

    private static RouterRequestException SubscriptionUnavailable(string code) => new(code, "the commercial subscription reservation could not be confirmed");

    private static string? PredictionName(SubscriptionPrediction? mode) => mode switch
    {
        SubscriptionPrediction.Included => "predicted_included",
        SubscriptionPrediction.PaidOverflow => "paid_overflow",
        _ => null,
    };

    private static string? ObservedName(SubscriptionAttemptRecord? attempt) => attempt is null ? null : attempt.Settlement?.Disposition switch
    {
        SubscriptionDisposition.Included => "included",
        SubscriptionDisposition.Metered => "metered",
        SubscriptionDisposition.IncludedPlusFees => "included_plus_fees",
        _ => "unknown",
    };
}
