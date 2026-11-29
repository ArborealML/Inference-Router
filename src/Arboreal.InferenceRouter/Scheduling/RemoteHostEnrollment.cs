using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

internal sealed record RemoteHostEnrollment(ManagerAuthorityBinding Authority, IReadOnlyList<VerifiedDispatchTarget> Recipes,
    IRemoteHostClient Client, IReadOnlyDictionary<string, ExecutionHostEnrollment>? ExecutionHosts = null)
{
    internal ExactTicketAdmission.DomainIdentity Domain => new(Authority.Domain, Authority.Generation);
}

internal sealed record HostManagerLink(Guid Manager, HostLinkObservation Observation, bool AcceptingOperations);

internal interface IRemoteHostClient : IVerifiedDispatchIssuer
{
    ValueTask<ManagerRouteInventory?> ReadInventoryAsync(CancellationToken ct);
    ValueTask<ManagerRouteInventory?> ActivateAsync(VerifiedDispatchTarget recipe, RouterTicket? ticket,
        InferenceRequest? request, CancellationToken ct);
    VerifiedTransportOperation Dispatch(VerifiedDispatchTarget recipe, VerifiedDispatchEnvelope envelope,
        RouterTicket ticket, CancellationToken ct);
}
