using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

// This composition exists for loopback qualifications. A production issuer has to integrate
// durable maximum liability, policy, credential and capacity ownership at this boundary.
internal sealed class ControlledDirectChat(
    Func<string, CancellationToken, ValueTask<ControlledChatCredential?>> credential,
    Func<DirectChatBinding, CancellationToken, ValueTask<ControlledChatPermit?>> issue)
{
    internal CommercialRecovery? Recovery { get; init; }
    internal CommercialSpendStore? Spend { get; init; }
    internal TimeProvider? CapacityClockForTests { get; init; }
    internal ControlledCommercialRouting? Routing { get; init; }
    internal Func<ControlledChatPermit, CancellationToken, Task>? BeforeConnectForTests { get; set; }
    internal Action<DirectChatBinding>? BeforeFirstWriteForTests { get; set; }

    internal async Task<VerifiedInstanceExchange> SendAsync(DirectChatProvider provider, DirectChatModel model,
        RouterTicket ticket, CommercialCapacity.Attempt attempt, ReadOnlyMemory<byte> body, PreparedCommercialSend? prepared,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!provider.Enabled || !DirectChatProvider.IsControlledLoopback(provider.ChatUri)) throw Unavailable();
            if (Spend is not null && prepared is null) throw Unavailable();
            var secret = prepared?.Credential ?? await ResolveCredentialAsync(provider, cancellationToken).ConfigureAwait(false);
            var binding = prepared?.Binding ?? Bind(provider, model, ticket, attempt, secret, body);
            var permit = await issue(binding, cancellationToken).ConfigureAwait(false);
            if (permit is null || !permit.IsPrepared(binding)) throw Unavailable();
            if (BeforeConnectForTests is { } beforeConnect) await beforeConnect(permit, cancellationToken).ConfigureAwait(false);
            if (!permit.IsPrepared(binding)) throw Unavailable();
            var route = new VerifiedInstanceRoute(provider.Account, secret.Epoch, provider.Name, model.Equivalence,
                "loopback", model.ServedId, 0, 0);
            var invocation = new VerifiedInstanceInvocation(route, binding.Invocation, provider.ChatUri);
            var issuer = new LoopbackIssuer(invocation, binding, permit, ticket, attempt, Spend, prepared?.Reservation, body, BeforeFirstWriteForTests, cancellationToken);
            return await new VerifiedInstanceTransport(invocation, issuer)
                .SendAsync(invocation, body, "Bearer " + secret.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
        {
            throw ticket.CommercialMayHaveSent ? new RouterRequestException("commercial_exchange_failed", "the controlled chat exchange failed")
                : Unavailable();
        }
    }

    internal async Task<PreparedCommercialSend> PrepareSpendAsync(QueuedRequest request, DirectChatProvider provider,
        CommercialSpendStore.Reservation reservation, CancellationToken cancellationToken)
    {
        var model = provider.Models[request.Ticket.Model];
        var body = DirectChatProtocol.Project(request.Request, provider, model, out var choices);
        var secret = await ResolveCredentialAsync(provider, cancellationToken).ConfigureAwait(false);
        var binding = Bind(provider, model, request.Ticket, reservation.Attempt, secret, body);
        await Spend!.ArmAsync(reservation, binding, body, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new(body, choices, secret, binding, reservation);
    }

    private async ValueTask<ControlledChatCredential> ResolveCredentialAsync(DirectChatProvider provider, CancellationToken cancellationToken)
    {
        var secret = await credential(provider.CredentialReference, cancellationToken).ConfigureAwait(false);
        if (secret is not { Epoch: > 0, Token.Length: > 0 and <= 512 } ||
            secret.Token.Any(static ch => ch is <= ' ' or >= '\x7f')) throw Unavailable();
        return secret;
    }

    private static DirectChatBinding Bind(DirectChatProvider provider, DirectChatModel model, RouterTicket ticket,
        CommercialCapacity.Attempt attempt, ControlledChatCredential secret, ReadOnlyMemory<byte> body) =>
        new(attempt.Id, attempt.Writer, ticket.Id, provider, model, secret.Epoch, Convert.ToHexStringLower(SHA256.HashData(body.Span)));

    internal static RouterRequestException Unavailable() =>
        new("commercial_transport_unavailable", "the commercial transport has no authorized send");

    private sealed class LoopbackIssuer(VerifiedInstanceInvocation expected, DirectChatBinding binding,
        ControlledChatPermit permit, RouterTicket ticket, CommercialCapacity.Attempt attempt, CommercialSpendStore? spend,
        CommercialSpendStore.Reservation? hold, ReadOnlyMemory<byte> body, Action<DirectChatBinding>? beforeWrite,
        CancellationToken ct) : IVerifiedInstanceStreamIssuer
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "A successful grant owns the NetworkStream and its socket. The catch disposes a failed connection.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
            Justification = "A successful grant owns the NetworkStream and its socket. The catch disposes a failed connection.")]
        public async ValueTask<VerifiedInstanceGrant?> CheckoutAsync(VerifiedInstanceInvocation invocation, CancellationToken ct)
        {
            if (expected != invocation || !permit.IsPrepared(binding)) return null;
            var address = IPAddress.Parse(invocation.LogicalUri.IdnHost.Trim('[', ']'));
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, invocation.LogicalUri.Port), ct).ConfigureAwait(false);
                var stream = new NetworkStream(socket, ownsSocket: true);
                var stop = ct.UnsafeRegister(static value => ((Socket)value!).Dispose(), socket);
                return new(invocation, stream, async () =>
                {
                    await stop.DisposeAsync().ConfigureAwait(false);
                    await stream.DisposeAsync().ConfigureAwait(false);
                });
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public IAsyncDisposable? TryAuthorizeFirstWrite(VerifiedInstanceGrant grant)
        {
            if (grant.Invocation != expected) return null;
            beforeWrite?.Invoke(binding);
            if (spend is not null && binding.BodySha256 != Convert.ToHexStringLower(SHA256.HashData(body.Span))) return null;
            if (spend is null ? !attempt.TryAuthorize(binding, permit, ct) : hold is null ||
                !attempt.TryAuthorize(binding, permit, consume => spend.TryConsume(hold, binding, consume), ct)) return null;
            ticket.CommercialMayHaveSent = true;
            return Use.Instance;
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

internal sealed class ControlledChatPermit(DirectChatBinding approved)
{
    private int _state;
    internal bool Consumed => Volatile.Read(ref _state) == 1;
    internal bool IsPrepared(DirectChatBinding binding) => approved == binding && Volatile.Read(ref _state) == 0;
    internal void Revoke() => Interlocked.CompareExchange(ref _state, 2, 0);
    internal bool TryConsume(DirectChatBinding binding) => approved == binding && Interlocked.CompareExchange(ref _state, 1, 0) == 0;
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
