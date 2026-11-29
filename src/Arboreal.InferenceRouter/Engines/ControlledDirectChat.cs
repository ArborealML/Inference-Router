using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

internal sealed class ControlledDirectChat(
    Func<string, CancellationToken, ValueTask<ControlledChatCredential?>> credential,
    Func<DirectChatBinding, CancellationToken, ValueTask<ControlledChatPermit?>> issue) : DirectChatDispatch
{
    internal Func<ControlledChatPermit, CancellationToken, Task>? BeforeConnectForTests { get; set; }
    internal Action<DirectChatBinding>? BeforeFirstWriteForTests { get; set; }

    internal override bool Allows(DirectChatProvider provider) => DirectChatProvider.IsControlledLoopback(provider.ChatUri);

    protected override ValueTask<ControlledChatCredential?> FetchCredentialAsync(DirectChatCredentialRequest request, CancellationToken ct) =>
        credential(request.Provider.CredentialReference, ct);

    protected override async ValueTask<IDirectChatWritePermit?> IssueAsync(DirectChatBinding binding, CancellationToken ct)
    {
        var permit = await issue(binding, ct).ConfigureAwait(false);
        if (permit is null || !permit.IsPrepared(binding)) return null;
        if (BeforeConnectForTests is { } beforeConnect) await beforeConnect(permit, ct).ConfigureAwait(false);
        return permit;
    }

    protected override void BeforeFirstWrite(DirectChatBinding binding) => BeforeFirstWriteForTests?.Invoke(binding);

    protected override ValueTask<Stream> ConnectAsync(DirectChatProvider provider, CancellationToken ct) =>
        ConnectSocketAsync(IPAddress.Parse(provider.ChatUri.IdnHost.Trim('[', ']')), provider.ChatUri.Port, ct);
}

internal abstract class DirectChatDispatch
{
    internal CommercialRecovery? Recovery { get; init; }
    internal CommercialSpendStore? Spend { get; init; }
    internal TimeProvider? CapacityClockForTests { get; init; }
    internal ControlledCommercialRouting? Routing { get; init; }
    internal virtual IReadOnlyDictionary<string, string>? PrivateEquivalences => Routing?.PrivateEquivalences;

    internal abstract bool Allows(DirectChatProvider provider);
    protected abstract ValueTask<ControlledChatCredential?> FetchCredentialAsync(DirectChatCredentialRequest request, CancellationToken ct);
    protected abstract ValueTask<IDirectChatWritePermit?> IssueAsync(DirectChatBinding binding, CancellationToken ct);
    protected abstract ValueTask<Stream> ConnectAsync(DirectChatProvider provider, CancellationToken ct);
    protected virtual void BeforeFirstWrite(DirectChatBinding binding) { }

    internal async Task<VerifiedInstanceExchange> SendAsync(DirectChatProvider provider, DirectChatModel model,
        RouterTicket ticket, CommercialCapacity.Attempt attempt, ReadOnlyMemory<byte> body, PreparedCommercialSend? prepared,
        CancellationToken cancellationToken, WriterRequestJournal? writerJournal = null)
    {
        try
        {
            if (!provider.Enabled || !Allows(provider)) throw Unavailable();
            if (Spend is not null && prepared is null) throw Unavailable();
            var request = prepared is null ? CredentialRequest(provider, model, ticket, attempt, body) : null;
            var secret = prepared?.Credential ?? await ResolveCredentialAsync(request!, cancellationToken).ConfigureAwait(false);
            var binding = prepared?.Binding ?? Bind(request!, secret);
            var permit = await IssueAsync(binding, cancellationToken).ConfigureAwait(false);
            if (permit is null || !permit.IsPrepared(binding)) throw Unavailable();
            var route = new VerifiedInstanceRoute(provider.Account, secret.Epoch, provider.Name, model.Equivalence,
                "configured-chat", model.ServedId, 0, 0);
            var invocation = new VerifiedInstanceInvocation(route, binding.Invocation, provider.ChatUri);
            var issuer = new Issuer(this, invocation, binding, permit, ticket, attempt, prepared?.Reservation, body, writerJournal, cancellationToken);
            return await new VerifiedInstanceTransport(invocation, issuer, binding.Provider.InferenceHeaders)
                .SendAsync(invocation, body, "Bearer " + secret.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
        {
            throw ticket.CommercialMayHaveSent ? new RouterRequestException("commercial_exchange_failed", "the commercial chat exchange failed")
                : Unavailable();
        }
    }

    internal async Task<PreparedCommercialSend> PrepareSpendAsync(QueuedRequest request, DirectChatProvider provider, string concreteModel,
        CommercialSpendStore.Reservation reservation, WriterRequestJournal? writerJournal, CancellationToken cancellationToken)
    {
        var model = provider.Models[concreteModel];
        if (!Allows(provider) || !AllowsSpend(request.Ticket, provider)) throw Unavailable();
        var body = DirectChatProtocol.Project(request.Request, provider, model, out var choices);
        var credentialRequest = CredentialRequest(provider, model, request.Ticket, reservation.Attempt, body);
        var secret = await ResolveCredentialAsync(credentialRequest, cancellationToken).ConfigureAwait(false);
        var binding = Bind(credentialRequest, secret);
        if (request.Ticket.WriterDurable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var use = Spend!.DescribeWriterUse(reservation, binding, request.LogicalIntent is not null ? concreteModel : null);
            reservation.WriterUse = use;
            if (writerJournal?.PrepareCommercialUse(use) != true) throw Unavailable();
        }
        await Spend!.ArmAsync(reservation, binding, body, cancellationToken, concreteModel).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new(body, choices, secret, binding, reservation);
    }

    internal virtual bool AllowsSpend(RouterTicket ticket, DirectChatProvider provider) => true;

    private async ValueTask<ControlledChatCredential> ResolveCredentialAsync(DirectChatCredentialRequest request, CancellationToken cancellationToken)
    {
        var secret = await FetchCredentialAsync(request, cancellationToken).ConfigureAwait(false);
        if (secret is not { Epoch: > 0, Token.Length: > 0 and <= 512 } ||
            secret.Token.Any(static ch => ch is <= ' ' or >= '\x7f')) throw Unavailable();
        return secret;
    }

    private static DirectChatCredentialRequest CredentialRequest(DirectChatProvider provider, DirectChatModel model,
        RouterTicket ticket, CommercialCapacity.Attempt attempt, ReadOnlyMemory<byte> body) =>
        new(attempt.Id, attempt.Writer, ticket.Id, provider, model, Convert.ToHexStringLower(SHA256.HashData(body.Span)));

    private static DirectChatBinding Bind(DirectChatCredentialRequest request, ControlledChatCredential secret) =>
        new(request.Invocation, request.Writer, request.Ticket, request.Provider, request.Model, secret.Epoch, request.BodySha256);

    internal static RouterRequestException Unavailable() =>
        new("commercial_transport_unavailable", "the commercial transport has no authorized send");

    private sealed class Issuer(DirectChatDispatch dispatch, VerifiedInstanceInvocation expected, DirectChatBinding binding,
        IDirectChatWritePermit permit, RouterTicket ticket, CommercialCapacity.Attempt attempt,
        CommercialSpendStore.Reservation? hold, ReadOnlyMemory<byte> body, WriterRequestJournal? writerJournal,
        CancellationToken ct) : IVerifiedInstanceStreamIssuer
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "A successful grant transfers exclusive stream ownership to the verified transport.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
            Justification = "A successful grant transfers exclusive stream ownership to the verified transport.")]
        public async ValueTask<VerifiedInstanceGrant?> CheckoutAsync(VerifiedInstanceInvocation invocation, CancellationToken ct)
        {
            if (expected != invocation || !permit.IsPrepared(binding) || !dispatch.AllowsSpend(ticket, binding.Provider)) return null;
            var stream = await dispatch.ConnectAsync(binding.Provider, ct).ConfigureAwait(false);
            var stop = ct.UnsafeRegister(static value => ((Stream)value!).Dispose(), stream);
            return new(invocation, stream, async () =>
            {
                await stop.DisposeAsync().ConfigureAwait(false);
                await stream.DisposeAsync().ConfigureAwait(false);
            });
        }

        public IAsyncDisposable? TryAuthorizeFirstWrite(VerifiedInstanceGrant grant)
        {
            if (grant.Invocation != expected) return null;
            dispatch.BeforeFirstWrite(binding);
            if (!dispatch.AllowsSpend(ticket, binding.Provider)) return null;
            var spend = dispatch.Spend;
            if (spend is not null && binding.BodySha256 != Convert.ToHexStringLower(SHA256.HashData(body.Span))) return null;
            if (!attempt.TryAuthorizeWrite(binding, () => spend is null ? Consume() : hold is not null &&
                spend.TryConsume(hold, binding, Consume), ct)) return null;
            ticket.CommercialMayHaveSent = true;
            return Use.Instance;

            bool Consume() => !ct.IsCancellationRequested &&
                (!ticket.WriterDurable || hold?.WriterUse is { } use && writerJournal?.ConfirmsCommercialUse(use) == true) &&
                permit.TryConsume(binding);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "NetworkStream owns the socket; a failed connection disposes it here.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
        Justification = "NetworkStream owns the socket; a failed connection disposes it here.")]
    protected static async ValueTask<Stream> ConnectSocketAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private sealed class Use : IAsyncDisposable
    {
        internal static readonly Use Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class PreparedCommercialSend(byte[] body, ulong choices, ControlledChatCredential credential,
    DirectChatBinding binding, CommercialSpendStore.Reservation reservation)
{
    internal ReadOnlyMemory<byte> Body => body;
    internal ulong Choices { get; } = choices;
    internal ControlledChatCredential Credential { get; } = credential;
    internal DirectChatBinding Binding { get; } = binding;
    internal CommercialSpendStore.Reservation Reservation { get; } = reservation;
}

internal sealed record ControlledChatCredential(long Epoch, string Token);

internal sealed record DirectChatBinding(Guid Invocation, Guid Writer, string Ticket, DirectChatProvider Provider, DirectChatModel Model,
    long CredentialEpoch, string BodySha256);

internal sealed record DirectChatCredentialRequest(Guid Invocation, Guid Writer, string Ticket, DirectChatProvider Provider,
    DirectChatModel Model, string BodySha256);

internal interface IDirectChatWritePermit
{
    bool IsPrepared(DirectChatBinding binding);
    bool TryConsume(DirectChatBinding binding);
}

internal sealed class ControlledChatPermit(DirectChatBinding approved) : IDirectChatWritePermit
{
    private int _state;
    internal bool Consumed => Volatile.Read(ref _state) == 1;
    public bool IsPrepared(DirectChatBinding binding) => approved == binding && Volatile.Read(ref _state) == 0;
    internal void Revoke() => Interlocked.CompareExchange(ref _state, 2, 0);
    public bool TryConsume(DirectChatBinding binding) => approved == binding && Interlocked.CompareExchange(ref _state, 1, 0) == 0;
}

internal enum CommercialFallback { PrivateOnly, WaitForPrivate, PaidNow }

// In-process fixture authority. There is no caller-selectable or file-enabled mixed/paid mode.
internal sealed class ControlledCommercialRouting(CommercialFallback fallback, TimeSpan privateWait,
    int privatePreference = 0, IReadOnlyDictionary<string, string>? privateEquivalences = null)
{
    internal CommercialFallback Fallback { get; } = fallback;
    internal TimeSpan PrivateWait { get; } = privateWait;
    internal int PrivatePreference { get; } = privatePreference;
    internal IReadOnlyDictionary<string, string> PrivateEquivalences { get; } = privateEquivalences?.ToFrozenDictionary(StringComparer.Ordinal) ??
        FrozenDictionary<string, string>.Empty;
}
