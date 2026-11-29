using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Arboreal.InferenceRouter;

internal sealed record CommercialBudget(string Name, CommercialScope? Scope, long LimitMicroUsd);

// The controlled authority attests that this exact provider/configuration bills at most the
// stated projected-input bound, honors the one aggregate output cap, and charges no
// additional component beyond the certified fees and cache ceiling.
internal sealed record CommercialTariff(DirectChatProvider Provider, string OutputCapField, int MaxProjectedBytes,
    int InputTokensPerByte, int InputTemplateTokens, int MaxOutputTokens, long MaximumCacheMicroUsd, long MaximumFeesMicroUsd)
{
    internal bool Valid => OutputCapField is "max_completion_tokens" or "max_tokens" &&
        !Provider.AllowsReasoning && !Provider.AllowsTools && Provider.InputPriceMicroUsdPerMillion >= 0 &&
        Provider.OutputPriceMicroUsdPerMillion >= 0 && Provider.MaximumAttemptMicroUsd > 0 && MaxProjectedBytes is >= 256 and <= 256 * 1024 && InputTokensPerByte is >= 1 and <= 64 &&
        InputTemplateTokens is >= 0 and <= 65_536 && MaxOutputTokens is >= 1 and <= 1_048_576 &&
        MaximumCacheMicroUsd >= 0 && MaximumFeesMicroUsd >= 0;

    internal long? Quote(InferenceRequest request)
    {
        return request.IsLegacyCompletionHttp ? null : QuoteProjection(request.Body);
    }

    internal long? QuoteProjected(byte[] projection) => QuoteProjection(projection);

    internal SubscriptionQuote? QuoteSubscription(byte[] projection, string planStamp, int factor)
    {
        if (projection.Length > MaxProjectedBytes) return null;
        using var doc = DirectChatProtocol.Parse(projection);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !TryReadCap(doc.RootElement, out var output)) return null;
        var input = checked(projection.Length * InputTokensPerByte + InputTemplateTokens);
        var weightedInput = CommercialSubscription.RoundUp((UInt128)(uint)input * (uint)factor, 1000);
        var weightedOutput = CommercialSubscription.RoundUp((UInt128)(uint)output * (uint)factor, 1000);
        var listPrice = RoundUp((UInt128)(uint)input * (ulong)Provider.InputPriceMicroUsdPerMillion) +
            RoundUp((UInt128)(uint)output * (ulong)Provider.OutputPriceMicroUsdPerMillion) + (ulong)MaximumCacheMicroUsd;
        return weightedInput is { } wi && weightedOutput is { } wo && listPrice <= long.MaxValue
            ? new(planStamp, Convert.ToHexStringLower(SHA256.HashData(projection)), input, output, factor, wi, wo, (long)listPrice, MaximumFeesMicroUsd)
            : null;
    }

    private long? QuoteProjection(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > MaxProjectedBytes) return null;
        try
        {
            using var doc = DirectChatProtocol.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !TryReadCap(root, out var output)) return null;
            // Calculate against the entire enrolled projection envelope. The final owned
            // projection must fit the same envelope before persistence and handoff.
            var input = (UInt128)(uint)MaxProjectedBytes * (uint)InputTokensPerByte + (uint)InputTemplateTokens;
            var maximum = RoundUp(input * (ulong)Provider.InputPriceMicroUsdPerMillion) +
                RoundUp((UInt128)(uint)output * (ulong)Provider.OutputPriceMicroUsdPerMillion) +
                (ulong)MaximumCacheMicroUsd + (ulong)MaximumFeesMicroUsd;
            return maximum <= (ulong)Provider.MaximumAttemptMicroUsd ? (long)maximum : null;
        }
        catch (JsonException) { return null; }
    }

    private bool TryReadCap(JsonElement root, out int output)
    {
        output = 0;
        if (!root.TryGetProperty(OutputCapField, out var cap) || cap.ValueKind != JsonValueKind.Number ||
            !cap.TryGetInt32(out output) || output < 1 || output > MaxOutputTokens) return false;
        if (root.TryGetProperty("n", out var choices) &&
            (choices.ValueKind != JsonValueKind.Number || !choices.TryGetInt32(out var count) || count != 1)) return false;
        foreach (var field in root.EnumerateObject())
            if (field.Name is "reasoning_effort" or "tools" or "tool_choice" or "parallel_tool_calls") return false;
        return root.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array &&
            messages.EnumerateArray().All(static entry => entry.ValueKind == JsonValueKind.Object &&
                entry.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String &&
                entry.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.String && !role.ValueEquals("tool"u8) &&
                !entry.TryGetProperty("tool_calls", out _) && !entry.TryGetProperty("tool_call_id", out _));
    }

    private static UInt128 RoundUp(UInt128 numerator) => (numerator + 999_999) / 1_000_000;
}

internal sealed class CommercialSpendEnrollment
{
    private readonly FrozenDictionary<string, CommercialTariff> _tariffs;
    private readonly FrozenDictionary<string, DirectChatProvider> _declarations;
    private readonly CommercialBudget[] _budgets;
    private readonly FrozenDictionary<string, (CommercialScopeIdentity Identity, CommercialScopeKind[] RateScopes)> _capacityProofs;
    private readonly byte[] _bindingKey;
    private readonly FrozenDictionary<string, (SubscriptionPlan Plan, string Stamp, Dictionary<(string Provider, string Model), int> Factors)> _subscriptions;
    internal OwnedPolicyStore Policy { get; }
    internal OwnedPolicyGroup Group { get; }
    internal string Period { get; }
    internal string Stamp { get; }
    internal IReadOnlyList<string> Accounts { get; }
    internal IReadOnlyList<CommercialBudget> Budgets => _budgets;

    internal CommercialSpendEnrollment(OwnedPolicyStore policy, OwnedPolicyGroup group, string period, byte[] bindingKey,
        IEnumerable<CommercialTariff> tariffs, IEnumerable<CommercialBudget> budgets, IEnumerable<DirectChatProvider>? declarations = null,
        bool enrolledHttps = false, SubscriptionPlan[]? subscriptions = null)
    {
        if (!policy.UsesGroupJournals || !OwnedPrivatePolicy.IsIdentifier(period) || bindingKey.Length != 32)
            throw new RouterConfigException("commercial spend requires verified bounded enrollment");
        Policy = policy;
        Group = group;
        Period = period;
        _bindingKey = bindingKey.ToArray();
        _tariffs = tariffs.ToFrozenDictionary(static tariff => tariff.Provider.Name, StringComparer.Ordinal);
        _declarations = (declarations ?? _tariffs.Values.Select(static tariff => tariff.Provider)).ToFrozenDictionary(
            static provider => provider.Name, StringComparer.Ordinal);
        _budgets = budgets.OrderBy(static budget => budget.Name, StringComparer.Ordinal).ToArray();
        if (_declarations.Count > 32 || _declarations.Values.Count(static provider => provider.Enabled) != _tariffs.Count ||
            _declarations.Values.Any(provider => provider.Enabled && Tariff(provider) is null) ||
            _tariffs.Count is < 1 or > 32 || _tariffs.Values.Any(tariff => !tariff.Valid || !tariff.Provider.Enabled ||
                !(enrolledHttps ? tariff.Provider.ChatUri.Scheme == Uri.UriSchemeHttps : DirectChatProvider.IsControlledLoopback(tariff.Provider.ChatUri))) ||
            _budgets.Length is < 1 or > 128 ||
            _budgets.Any(static budget => !OwnedPrivatePolicy.IsIdentifier(budget.Name) || budget.LimitMicroUsd < 0) ||
            _budgets.Select(static budget => budget.Name).Distinct(StringComparer.Ordinal).Count() != _budgets.Length ||
            _budgets.Select(static budget => budget.Scope).Distinct().Count() != _budgets.Length)
            throw new RouterConfigException("invalid commercial spend enrollment");
        Accounts = Array.AsReadOnly(_tariffs.Values.Select(static tariff => tariff.Provider.Account).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray());
        if (Accounts.Any(account => !_budgets.Any(budget => budget.Scope == new CommercialScope(CommercialScopeKind.Account, account))))
            throw new RouterConfigException("every enrolled commercial account requires a hard budget");
        Stamp = Sign(Manifest());
        _subscriptions = BuildSubscriptions(subscriptions ?? []);
        _capacityProofs = _tariffs.Values.SelectMany(static tariff => tariff.Provider.Models.Values.Select(model =>
            (Identity: CommercialScopeIdentity.For(tariff.Provider, model), Kind: tariff.Provider.Limits.RateScope)))
            .GroupBy(static route => route.Identity).ToFrozenDictionary(group => CapacityStamp(group.Key),
                static group => (group.Key, group.Select(static route => route.Kind).Distinct().ToArray()), StringComparer.Ordinal);
    }

    internal bool Covers(IReadOnlyDictionary<string, DirectChatProvider> declarations) => declarations.Count == _declarations.Count &&
        declarations.All(pair => ReferenceEquals(pair.Value, _declarations.GetValueOrDefault(pair.Key)));

    internal CommercialTariff? Tariff(DirectChatProvider provider) => _tariffs.GetValueOrDefault(provider.Name) is { } tariff &&
        ReferenceEquals(tariff.Provider, provider) ? tariff : null;

    internal bool HasSubscriptions => _subscriptions.Count != 0;

    internal (SubscriptionPlan Plan, string Stamp)? Subscription(string account) =>
        _subscriptions.TryGetValue(account, out var entry) ? (entry.Plan, entry.Stamp) : null;

    internal SubscriptionQuote? QuoteSubscription(DirectChatProvider provider, string model, byte[] projection) =>
        _subscriptions.TryGetValue(provider.Account, out var entry) && entry.Factors.TryGetValue((provider.Name, model), out var factor)
            ? Tariff(provider)?.QuoteSubscription(projection, entry.Stamp, factor) : null;

    private FrozenDictionary<string, (SubscriptionPlan Plan, string Stamp, Dictionary<(string Provider, string Model), int> Factors)>
        BuildSubscriptions(SubscriptionPlan[] plans)
    {
        if (plans.Length > Accounts.Count) throw InvalidSubscription();
        var enrolled = new Dictionary<string, (SubscriptionPlan, string, Dictionary<(string, string), int>)>(StringComparer.Ordinal);
        foreach (var plan in plans)
        {
            if (plan is null || !Accounts.Contains(plan.Account, StringComparer.Ordinal) || !Enum.IsDefined(plan.Mode) ||
                plan.Routes is not { Length: > 0 and <= 256 }) throw InvalidSubscription();
            var routes = new Dictionary<(string, string), int>();
            var canonical = new Dictionary<(string, string), int>();
            foreach (var row in plan.Routes)
            {
                if (row is null || row.Provider is null || row.Model is null || row.Factor is not { } factor ||
                    !_tariffs.TryGetValue(row.Provider, out var tariff) || tariff.Provider.Account != plan.Account ||
                    !tariff.Provider.Models.TryGetValue(row.Model, out var model) || !routes.TryAdd((row.Provider, row.Model), factor))
                    throw InvalidSubscription();
                var key = (CommercialScopeIdentity.For(tariff.Provider, model).Provider, model.ServedId);
                if (!canonical.TryAdd(key, factor) && canonical[key] != factor) throw InvalidSubscription();
            }
            if (_tariffs.Values.Where(tariff => tariff.Provider.Account == plan.Account).Sum(tariff => tariff.Provider.Models.Count) != routes.Count)
                throw InvalidSubscription();
            var stamp = Sign(Stamp + "\n" + CommercialSubscription.PlanManifest(plan));
            if (!enrolled.TryAdd(plan.Account, (plan, stamp, routes))) throw InvalidSubscription();
        }
        return enrolled.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static RouterConfigException InvalidSubscription() => new("invalid commercial subscription enrollment");

    internal string[] Vector(CommercialScopeIdentity identity) => _budgets.Where(budget => budget.Scope is not { } scope ||
        identity.Scope(scope.Kind) == scope).Select(static budget => budget.Name).ToArray();

    internal string CapacityStamp(CommercialScopeIdentity scope) => Sign(FormattableString.Invariant(
        $"{Stamp}\ncapacity\n{scope.Provider}\n{scope.Account}\n{scope.Model}\n{scope.Key}"));

    internal CommercialScopeIdentity? ResolveCapacity(string stamp) => _capacityProofs.GetValueOrDefault(stamp).Identity;

    internal CommercialScope[] ResolveRateScopes(string stamp, CommercialScopeKind? kind)
    {
        if (!_capacityProofs.TryGetValue(stamp, out var route)) return [];
        return route.RateScopes.Where(scope => kind is null || kind == scope).Select(route.Identity.Scope).ToArray();
    }

    internal string Bind(DirectChatBinding binding, long max, string[] vector) => Sign(FormattableString.Invariant(
        $"{Stamp}\n{binding.Invocation:N}\n{binding.Writer:N}\n{binding.Ticket}\n{binding.Provider.Name}\n{binding.Provider.Account}\nPOST\n{binding.Provider.ChatUri.AbsoluteUri}\napplication/json\n{binding.Model.RequestId}\n{binding.Model.ServedId}\n{binding.CredentialEpoch}\n{Group.Revision}\n{max}\n{string.Join(',', vector)}\n{binding.BodySha256}"));

    private string Manifest()
    {
        var result = new StringBuilder(FormattableString.Invariant($"commercial-v1\n{Group.Owner}\n{Group.Group}\n{Period}\n"));
        foreach (var provider in _declarations.Values.OrderBy(static value => value.Name, StringComparer.Ordinal))
        {
            var tariff = Tariff(provider);
            var limits = provider.Limits;
            var response = provider.Response;
            result.Append(CultureInfo.InvariantCulture, $"{provider.Name}|{provider.Account}|{provider.ChatUri.AbsoluteUri}|{provider.CredentialReference}|{provider.Enabled}|{provider.AllowsStreaming}|{provider.AllowsTools}|{provider.AllowsReasoning}|{provider.BackupParameter}\n");
            result.Append(CultureInfo.InvariantCulture, $"{provider.InputPriceMicroUsdPerMillion}|{provider.OutputPriceMicroUsdPerMillion}|{provider.MaximumAttemptMicroUsd}|{tariff?.OutputCapField}|{tariff?.MaxProjectedBytes}|{tariff?.InputTokensPerByte}|{tariff?.InputTemplateTokens}|{tariff?.MaxOutputTokens}|{tariff?.MaximumCacheMicroUsd}|{tariff?.MaximumFeesMicroUsd}\n");
            result.Append(CultureInfo.InvariantCulture, $"{provider.FirstOutputDeadline.Ticks}|{provider.SemanticIdleTimeout.Ticks}|{provider.MaximumStreamDuration.Ticks}|{provider.IdentityBufferBytes}|{provider.ResponseBodyBytes}\n");
            result.Append(CultureInfo.InvariantCulture, $"{limits.ProviderScope}|{limits.KeyScope}|{limits.ProviderLimit}|{limits.AccountLimit}|{limits.ModelLimit}|{limits.KeyLimit}|{limits.RateScope}|{limits.RequestsPerWindow}|{limits.RateWindow.Ticks}|{limits.RemainingAfterAttemptHeader}|{limits.MissingRetry.Ticks}|{limits.Preference}\n");
            result.Append(CultureInfo.InvariantCulture, $"{response.ServedModelHeader}|{Scalar(response.RetryAfter)}|{Scalar(response.Prompt)}|{Scalar(response.Completion)}\n");
            if (response.Charge is { } charge)
                result.Append(CultureInfo.InvariantCulture, $"charge:{charge.Source}:{charge.Name}:{charge.Unit}:USD\n");
            if (response.CacheRead is not null || provider.CacheReadPrice is not null)
                result.Append(CultureInfo.InvariantCulture, $"cache_read:{Scalar(response.CacheRead)}:{provider.CacheReadPrice}\n");
            foreach (var (code, category) in response.Codes.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                result.Append(CultureInfo.InvariantCulture, $"{code}|{category}\n");
            foreach (var (model, configuration) in provider.Models.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                result.Append(CultureInfo.InvariantCulture, $"{model}|{configuration.RequestId}|{configuration.ServedId}|{configuration.Equivalence}|{string.Join(',', configuration.ReasoningEfforts)}\n");
                if (configuration.MaxContext is { } window)
                    result.Append(CultureInfo.InvariantCulture, $"context_window:{window}\n");
            }
            if (provider.InferenceHeaders.Stamp is { } headers)
                result.Append(CultureInfo.InvariantCulture, $"inference_headers:{headers}\n");
        }
        foreach (var budget in _budgets)
            result.Append(CultureInfo.InvariantCulture, $"{budget.Name}|{budget.Scope?.Kind}|{budget.Scope?.Primary}|{budget.Scope?.Secondary}|{budget.LimitMicroUsd}\n");
        return result.ToString();

        static string Scalar(DirectChatScalar? scalar) => scalar is null ? string.Empty :
            FormattableString.Invariant($"{scalar.Source}:{scalar.Name}:{scalar.Unit}");
    }

    private string Sign(string value) => Convert.ToHexStringLower(HMACSHA256.HashData(_bindingKey, Encoding.UTF8.GetBytes(value)));
}
