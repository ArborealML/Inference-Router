using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;

namespace Arboreal.InferenceRouter.Cli;

internal sealed record OperatorEnrollment(int Version, Uri Origin, string Group, Guid PolicyStore, string LeafSha256, string ReadProofFile);
internal sealed record GroupFunding(long? LimitMicroUsd, long? ProvisionalMicroUsd, long? UnresolvedMicroUsd, long? SettledMicroUsd,
    bool? WriterCurrent, long? HeldAttempts, long? UncertainAccounts, long? QuarantinedAttempts);
internal sealed record OperatorTicket(string Id, string State, string? CostAttempt, long? EstimatedMicroUsd,
    string? EstimateSource, DateTimeOffset? RatesAsOf, decimal? ProviderReportedMicroUsd, string? ReportedSource,
    Guid? LiabilityAttempt, string? Disposition, long? MaximumMicroUsd, long? VerifiedSettlementMicroUsd);
internal sealed record OperatorReadback(Guid PolicyStore, string Group, GroupFunding? CommercialLiability, OperatorTicket? Ticket)
{
    internal JsonElement Gauges { get; init; }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(OperatorEnrollment))]
[JsonSerializable(typeof(OperatorReadback))]
internal sealed partial class OperatorJson : JsonSerializerContext;

internal static partial class ScopedOperator
{
    private sealed record Binding(OperatorEnrollment Enrollment, string Proof);

    internal static async Task<int> RunAsync(string[] args, bool json, CancellationToken ct)
    {
        string? file = null, ticket = null;
        string verb = args[0];
        if (verb is not ("status" or "tickets" or "top")) return Usage();
        for (int i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--json") continue;
            const string option = "--read-enrollment";
            if (arg == option || arg.StartsWith(option + "=", StringComparison.Ordinal))
            {
                if (arg == option && ++i >= args.Length) return Usage();
                var value = arg == option ? args[i] : arg[(option.Length + 1)..];
                if (file is not null || string.IsNullOrEmpty(value) || !Path.IsPathFullyQualified(value)) return Usage();
                file = value;
            }
            else if (verb == "top" && arg == "--ticket" && ticket is null && ++i < args.Length)
                ticket = args[i];
            else if (verb == "tickets" && arg.Length != 0 && arg[0] != '-' && ticket is null)
                ticket = arg;
            else return Usage();
        }
        if (file is null || ticket is null && verb == "tickets" || ticket is not null && !ProtectedIngressProtocol.IsTicket(ticket) ||
            verb == "top" && (json || Console.IsOutputRedirected || Console.IsInputRedirected)) return Usage();
        try
        {
            var binding = Load(file);
            if (verb == "top") return await MonitorAsync(file, binding, ticket, ct).ConfigureAwait(false);
            var result = await ReadAsync(file, binding, ticket, ct).ConfigureAwait(false);
            Console.WriteLine(json ? JsonSerializer.Serialize(result, OperatorJson.Default.OperatorReadback) : Display(result));
            return 0;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            Console.Error.WriteLine("Scoped operator read unavailable. Verify the enrollment and current read permission.");
            return 1;
        }

        static int Usage()
        {
            Console.Error.WriteLine("usage: air status | tickets ID | top [--ticket ID] --read-enrollment ABSOLUTE_FILE");
            return 2;
        }
    }

    private static Binding Load(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path || Path.GetFileName(path).Length == 0)
            throw new InvalidDataException();
        return ProtectedServingFiles.Read(Path.GetDirectoryName(path)!, read =>
        {
            var enrollment = JsonSerializer.Deserialize(read(Path.GetFileName(path)), OperatorJson.Default.OperatorEnrollment);
            if (enrollment is not { Version: 1, Origin: { IsAbsoluteUri: true, Scheme: "https", AbsolutePath: "/", Query.Length: 0 } } ||
                !VerifiedDispatchEnvelope.IsHttpEndpoint(enrollment.Origin) || !OperationHeadProtocol.IsCanonicalDigest(enrollment.LeafSha256) ||
                enrollment.PolicyStore == Guid.Empty || !Guid.TryParseExact(enrollment.Group, "N", out var group) ||
                group == Guid.Empty || group.ToString("N") != enrollment.Group || enrollment.ReadProofFile.Length is 0 or > 128 ||
                !enrollment.ReadProofFile.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') ||
                enrollment.ReadProofFile is "." or ".." || enrollment.ReadProofFile == Path.GetFileName(path))
                throw new InvalidDataException();
            var proof = Encoding.ASCII.GetString(read(enrollment.ReadProofFile)).TrimEnd('\r', '\n');
            if (proof.Length != 43 || !proof.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                throw new InvalidDataException();
            return new Binding(enrollment, proof);
        }, 4096);
    }

    private static async Task<OperatorReadback> ReadAsync(string path, Binding binding, string? ticket, CancellationToken ct,
        Func<HttpClient, CancellationToken, Task>? observe = null)
    {
        if (Load(path) != binding) throw new InvalidDataException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var enrolled = binding.Enrollment;
        using var client = AirTuneWriterAdmission.CreatePinnedClient(enrolled.Origin, enrolled.LeafSha256);
        client.DefaultRequestHeaders.Authorization = new("Bearer", binding.Proof);
        client.DefaultRequestHeaders.Add(ProtectedIngressProtocol.Group, enrolled.Group);
        JsonElement gauges = default;
        var funding = await ReadFundingAsync().ConfigureAwait(false);
        OperatorTicket? detail = null;
        if (ticket is not null)
        {
            using var receipt = await GetAsync("admin/tickets/" + ticket, 65_536).ConfigureAwait(false);
            detail = ReadTicket(receipt.RootElement, ticket);
        }
        if (observe is not null) await observe(client, deadline.Token).ConfigureAwait(false);
        if (ticket is not null || observe is not null)
        {
            // Recheck the store and the group's current financial grant before displaying combined evidence.
            funding = await ReadFundingAsync().ConfigureAwait(false);
        }
        if (Load(path) != binding) throw new InvalidDataException();
        return new(enrolled.PolicyStore, enrolled.Group, funding, detail) { Gauges = gauges };

        async Task<GroupFunding?> ReadFundingAsync()
        {
            using var status = await GetAsync("admin/status", 1_048_576).ConfigureAwait(false);
            var effective = Field(Field(status.RootElement, "Policy"), "Effective");
            if (Field(effective, "PolicyStore") is not { ValueKind: JsonValueKind.String } store ||
                !store.TryGetGuid(out var id) || id != enrolled.PolicyStore) throw new InvalidDataException();
            if (observe is not null) gauges = status.RootElement.Clone();
            return ReadFunding(status.RootElement);
        }

        async Task<JsonDocument> GetAsync(string target, int limit)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(target, UriKind.Relative));
            using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (reply.StatusCode != HttpStatusCode.OK || reply.Headers.CacheControl?.NoStore != true || reply.Content.Headers.ContentType?.MediaType != "application/json" ||
                reply.Content.Headers.ContentLength > limit) throw new InvalidDataException();
            await reply.Content.LoadIntoBufferAsync(limit, deadline.Token).ConfigureAwait(false);
            var bytes = await reply.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
            return JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
    }

    internal static GroupFunding? ReadFunding(JsonElement status)
    {
        var ledger = Field(status, "CommercialLiability");
        if (ledger.ValueKind != JsonValueKind.Object) return null;
        var writer = Field(ledger, "WriterCurrent");
        return new(Integer(ledger, "LimitMicroUsd"), Integer(ledger, "ProvisionalMicroUsd"), Integer(ledger, "UnresolvedMicroUsd"),
            Integer(ledger, "SettledMicroUsd"), writer.ValueKind is JsonValueKind.True or JsonValueKind.False ? writer.GetBoolean() : null,
            Integer(ledger, "HeldAttempts"), Integer(ledger, "UncertainAccounts"), Integer(ledger, "QuarantinedAttempts"));
    }

    internal static OperatorTicket ReadTicket(JsonElement data, string ticket)
    {
        var state = String(data, "State");
        if (String(data, "Id") != ticket || state is not
            ("Queued" or "WaitingForModel" or "Executing" or "Completed" or "Cancelled" or "Failed"))
            throw new InvalidDataException();
        var cost = Field(data, "InferenceCost");
        var liability = Field(data, "CommercialLiability");
        var attempt = String(cost, "Attempt");
        var ledgerAttempt = Field(liability, "Attempt");
        Guid? liabilityId = ledgerAttempt.ValueKind == JsonValueKind.String && ledgerAttempt.TryGetGuid(out var parsed) &&
            parsed != Guid.Empty ? parsed : null;
        var validCost = state == "Completed" && String(cost, "Currency") == "USD" && String(cost, "Unit") == "microusd" &&
            String(data, "Engine") is { Length: > 0 } engine && engine == String(cost, "Route") &&
            (attempt == ticket || liabilityId is { } financial && attempt == financial.ToString("N"));
        var estimateSource = validCost && String(cost, "EstimateSource") == "configured_provider_rates" ? "configured_provider_rates" : null;
        var rates = Field(cost, "RatesAsOf");
        DateTimeOffset? asOf = rates.ValueKind == JsonValueKind.String && rates.TryGetDateTimeOffset(out var time) ? time : null;
        var estimate = estimateSource is not null && asOf.HasValue ? Integer(cost, "Estimated") : null;
        var reportedSource = validCost && String(cost, "Kind") is "provider_reported" or "settled" && String(cost, "ReportedSource") is "header" or "json" ? String(cost, "ReportedSource") : null;
        var raw = Field(cost, "ProviderReported");
        decimal? reported = reportedSource is not null && raw.ValueKind == JsonValueKind.Number && raw.TryGetDecimal(out var number) &&
            number is >= 0 and <= ProviderCostObservation.MaximumAmount ? number : null;
        var disposition = liabilityId.HasValue && String(liability, "Disposition") is
            "provisional" or "armed" or "possibly_sent" or "never_sent" or "publication_uncertain" or "unresolved" or "quarantined" or "settled"
            ? String(liability, "Disposition") : null;
        var maximum = disposition is null ? null : Integer(liability, "MaximumMicroUsd");
        var settled = disposition == "settled" ? Integer(liability, "SettledMicroUsd") : null;
        return new(ticket, state, validCost ? attempt : null, estimate, estimate.HasValue ? estimateSource : null,
            estimate.HasValue ? asOf : null, reported, reported.HasValue ? reportedSource : null, liabilityId, disposition, maximum,
            settled <= maximum ? settled : null);
    }

    private static JsonElement Field(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) ? field : default;
    private static string? String(JsonElement value, string key) =>
        Field(value, key) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
    private static long? Integer(JsonElement value, string key) =>
        Field(value, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var number) && number >= 0 ? number : null;

    internal static string Display(OperatorReadback read, bool receiptFirst = false)
    {
        static string Amount<T>(T? value) where T : struct, IFormattable =>
            value?.ToString(null, CultureInfo.InvariantCulture) ?? "unknown";
        var group = read.CommercialLiability;
        var lines = new StringBuilder();
        if (receiptFirst && read.Ticket is { } first) AppendTicket(lines, first).AppendLine();
        lines.AppendLine(CultureInfo.InvariantCulture, $"Policy group {read.Group}  store {read.PolicyStore:D}").Append("Group ledger (micro USD)")
            .AppendLine().Append(CultureInfo.InvariantCulture, $"  Limit {Amount(group?.LimitMicroUsd)}  Provisional {Amount(group?.ProvisionalMicroUsd)}  Unresolved {Amount(group?.UnresolvedMicroUsd)}  Settled {Amount(group?.SettledMicroUsd)}")
            .AppendLine().Append(CultureInfo.InvariantCulture, $"  Writer current {group?.WriterCurrent switch { true => "yes", false => "no", null => "unknown" }}  Held attempts {Amount(group?.HeldAttempts)}")
            .AppendLine().Append(CultureInfo.InvariantCulture, $"  Uncertain accounts {Amount(group?.UncertainAccounts)}  Quarantined attempts {Amount(group?.QuarantinedAttempts)}");
        if (!receiptFirst && read.Ticket is { } detail) AppendTicket(lines.AppendLine(), detail);
        return lines.ToString();

        static StringBuilder AppendTicket(StringBuilder text, OperatorTicket t) =>
            text.AppendLine(CultureInfo.InvariantCulture, $"Ticket {t.Id}  {t.State} (micro USD)")
                .AppendLine(CultureInfo.InvariantCulture, $"  Estimate {Amount(t.EstimatedMicroUsd)}  {t.EstimateSource} {t.RatesAsOf?.ToString("O", CultureInfo.InvariantCulture)}")
                .AppendLine(CultureInfo.InvariantCulture, $"  Provider report {Amount(t.ProviderReportedMicroUsd)}  {t.ReportedSource}  cost attempt {t.CostAttempt ?? "unknown"}")
                .AppendLine(CultureInfo.InvariantCulture, $"  Verified journal settlement {Amount(t.VerifiedSettlementMicroUsd)}")
                .Append(CultureInfo.InvariantCulture, $"  Liability {t.Disposition ?? "unknown"}  maximum {Amount(t.MaximumMicroUsd)}  journal attempt {t.LiabilityAttempt?.ToString("D") ?? "unknown"}");
    }

    private static bool Unavailable(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
        ArgumentException or HttpRequestException or JsonException or OperationCanceledException or System.Security.Cryptography.CryptographicException;
}
