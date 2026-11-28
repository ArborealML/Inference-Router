using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter.Server;

internal enum CommercialAuthorityOperation
{
    Open = 1, ReadPolicy, AdvancePolicy, ReadGroup, AdvanceGroup, ReadAccount, AdvanceAccount,
    AcquireCredential, VerifyReceipt, ReadPendingRates, AcknowledgeRate,
    ReadPendingSubscriptions, VerifySubscription, AcknowledgeSubscription,
}

internal sealed record CommercialCredentialEpoch(string Provider, string Account, long Epoch);
internal sealed record CommercialCredentialLookup(Guid Attempt, string Ticket, string Provider, string Account, string Reference,
    string KeyScope, string Origin, string RequestModel, string ServedModel, string BodySha256);

internal sealed record CommercialAuthorityRequest(int Version, CommercialAuthorityOperation Operation, Guid Domain,
    string Manifest, Guid Nonce, Guid Writer, Guid Access, string? Account = null, Guid PolicyStore = default,
    string? Owner = null, string? Group = null, OwnedPolicyHead? PreviousPolicy = null, OwnedPolicyHead? ProposedPolicy = null,
    CommercialSpendHead? PreviousAccount = null, CommercialSpendHead? ProposedAccount = null,
    CommercialCredentialLookup? Credential = null, CommercialSpendReceipt? Receipt = null, CommercialRateIngress? RateIngress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SubscriptionUpdate? Subscription = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SubscriptionIngress? SubscriptionIngress = null)
{
    internal const int CurrentVersion = 1;
    internal const int FrameLimit = 2 * 1024 * 1024;
}

internal sealed record CommercialAuthorityReply(int Version, CommercialAuthorityOperation Operation, Guid Domain, string Manifest,
    Guid Nonce, Guid Writer, bool Accepted, Guid Access = default, string? Enrollment = null,
    CommercialCredentialEpoch[]? Credentials = null, OwnedPolicyHead? Policy = null,
    CommercialSpendHead? Account = null, ControlledChatCredential? Credential = null, CommercialRateIngress[]? PendingRates = null,
    bool ProvisionSpend = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SubscriptionIngress[]? PendingSubscriptions = null)
{
    internal bool Matches(CommercialAuthorityRequest request) => Version == CommercialAuthorityRequest.CurrentVersion &&
        Domain == request.Domain && Manifest == request.Manifest && Nonce == request.Nonce && Operation == request.Operation &&
        (request.Operation == CommercialAuthorityOperation.Open ? !Accepted || Writer != Guid.Empty : Writer == request.Writer);
}

internal sealed record CommercialAuthorityUpdate(int Version, Guid Domain, Guid Writer, long Sequence, bool Current,
    CommercialCredentialEpoch[] Credentials, CommercialSpendReceipt[]? Receipts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SubscriptionUpdate[]? Subscriptions = null);

internal sealed record CommercialAuthorityUpdateAck(int Version, Guid Domain, Guid Writer, long Sequence);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CommercialAuthorityRequest))]
[JsonSerializable(typeof(CommercialAuthorityReply))]
[JsonSerializable(typeof(CommercialAuthorityUpdate))]
[JsonSerializable(typeof(CommercialAuthorityUpdateAck))]
internal sealed partial class CommercialAuthorityJson : JsonSerializerContext;
