using System.Text.Json;

namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    private static TicketCostEvidence? ReadInferenceCost(RouterTicket ticket, CommercialAttemptLiability? liability)
    {
        if (ticket.Engine is not { } route) return null;
        if (ticket.IsPrivateCostRoute) return new(ticket.Id, route, "local") { Amount = 0 };

        var estimate = ticket.InferenceCost;
        if (liability is { Disposition: "settled", SettledMicroUsd: >= 0 and <= ProviderCostObservation.MaximumAmount } settlement)
        {
            var attempt = settlement.Attempt.ToString("N");
            if (estimate is null || estimate.Attempt == attempt)
                return (estimate ?? new(attempt, route, "unknown")) with { Kind = "settled", Amount = settlement.SettledMicroUsd };
        }
        return estimate ?? new(liability?.Attempt.ToString("N") ?? ticket.Id, route, "unknown");
    }

    private static void ObserveBufferedCost(RouterTicket ticket, string engine, string model, ProviderCostObservation cost, byte[] bytes)
    {
        try
        {
            using var document = DirectChatProtocol.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null ||
                root.TryGetProperty("model", out var served) && (served.ValueKind != JsonValueKind.String || !served.ValueEquals(model)) ||
                !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return;

            cost.Observe(root, buffered: true);
            ticket.InferenceCost = cost.Complete(ticket.Id, engine, root.TryGetProperty("model", out _) ? model : null);
        }
        catch (JsonException)
        {
            // An unreadable provider report must not change the byte-for-byte relay.
        }
    }
}
