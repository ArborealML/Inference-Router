using System.Collections.Concurrent;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

// A leaf holds only active accepted operations. The router's original ticket is the
// queue entry. The independently anchored broker holds each acknowledgment and its
// replay fence, even if the transport or this leaf stops before the reply.
internal sealed partial class CommissionedManagerLeaf(ManagerAuthorityBinding authority, ServingBrokerLedger ledger,
    InProcessHostManager manager, IReadOnlyDictionary<string, EngineRuntime> engines, CommissionedNativeProgram native,
    ManagerProofAuthentication? proofSigner, ManagerWriterGate? writerGate, CancellationToken shutdown,
    ManagerTuningEnrollment? tuning = null) : IManagerOperationService, IManagerTuningService, IAsyncDisposable
{
    private readonly ConcurrentDictionary<Guid, Operation> _active = new();

    public async ValueTask<ManagerRouteInventory?> ReadInventoryAsync(CancellationToken token)
    {
        var resident = await native.ReadManagerResidentAsync(expected: null, token).ConfigureAwait(false);
        var view = ledger.ReadManagerInventory(authority, resident?.Route);
        return view is { } current ? new(authority, current.Floor, current.Highest, resident?.Route,
            resident?.Target, current.Slots, resident?.TotalSlots ?? 0, resident?.MeasuredWindow ?? 0,
            resident?.Credential.Epoch ?? 0,
            TuningCapabilitySha256: resident is not null && tuning?.Matches(resident.Target) == true && resident.TotalSlots == 1
                ? tuning.CapabilitySha256 : null, ManagedOperationTimeoutMs: ledger.ManagedOperationTimeoutMs) : null;
    }

    public ManagerOfferReply ReadDisposition(ManagerOffer offer) => ledger.ReconcileManager(offer);

    public ManagerOfferReply Signal(ManagerSignal signal, bool authenticatedProof = false)
    {
        if (!signal.Offer.IsValid() || signal.Offer.Authority != authority) return new(ManagerReplyKind.Refused);
        if (writerGate is not null && (writerGate.Current is not { } writer || writer != signal.CurrentWriter))
            return new(ManagerReplyKind.Fenced);
        if (signal.AdoptedProof is not null) return ledger.SignalManager(signal, DateTimeOffset.UtcNow, authenticatedProof);
        var departure = signal.Delivery is null or ManagerDelivery.Departed;
        var operation = _active.TryGetValue(signal.Offer.Operation, out var current) && current.Offer == signal.Offer
            ? current : null;
        if (departure && writerGate is null) operation?.Revoke();
        var result = ledger.SignalManager(signal, DateTimeOffset.UtcNow);
        if (result is { Outcome: ManagerReplyKind.Known, Disposition.Delivery: not ManagerDelivery.Pending })
        {
            if (departure && writerGate is not null) operation?.Revoke();
            operation?.Delivery.TrySetResult();
        }
        return result;
    }

    public ManagerOfferReply AcceptActivation(ManagerOffer offer)
    {
        if (offer.Kind != ManagerOfferKind.Activate || !Admits(offer)) return new(ManagerReplyKind.Refused);
        var result = ledger.OfferManager(offer, DateTimeOffset.UtcNow);
        if (result.Outcome == ManagerReplyKind.Accepted && NewOperation(offer) is { } operation)
            _ = operation.Start(() => ActivateAsync(operation));
        return result;
    }

    private async Task ActivateAsync(Operation operation)
    {
        var offer = operation.Offer;
        try
        {
            if (!AllowsEffect(offer) || !ledger.TryBeginManagerEffect(offer, DateTimeOffset.UtcNow))
            {
                ledger.FinishManagerBeforeIssue(offer, DateTimeOffset.UtcNow);
                return;
            }
            if (AuthorizeEffect(operation, () => manager.TryAccept(offer.Recipe.Engine, offer.Recipe.Model, offer.Recipe.Tier,
                    ticket: null, operation.Token, offer.Recipe)) is not { } transition)
            {
                ledger.FinishManagerBeforeIssue(offer, DateTimeOffset.UtcNow);
                return;
            }

            if ((await manager.ExecuteAsync(transition).ConfigureAwait(false)).IsReady &&
                await native.ReadManagerResidentAsync(expected: null, operation.Token).ConfigureAwait(false) is { } resident &&
                resident.Target == offer.Recipe)
                ledger.MarkManagerReady(offer, resident.Route, DateTimeOffset.UtcNow);
        }
        catch (Exception error) when (OperationHeadTransport.IsUnavailable(error) || error is HttpRequestException)
        {
            // Lost effect/readback stays possible. A later authenticated read can report it
            // without invoking the transition again.
        }
        finally { Remove(operation); }
    }

    public async Task<ManagerOfferReply> DispatchAsync(ManagerOffer offer, ReadOnlyMemory<byte> body,
        Func<HttpResponseMessage, CancellationToken, Task> copyResponse,
        Func<CancellationToken, Task> endResponse, CancellationToken transportToken)
    {
        if (!Admits(offer) || !offer.BindsDispatchBody(body.Span))
            return new(ManagerReplyKind.Refused);

        var prior = ledger.ReconcileManager(offer);
        if (prior.Outcome != ManagerReplyKind.Unknown) return prior;
        if (await native.ReadManagerResidentAsync(offer.Route, transportToken).ConfigureAwait(false) is not { } resident ||
            resident.Target != offer.Recipe || resident.Credential.Epoch != offer.CredentialEpoch)
            return new(ManagerReplyKind.Refused);

        VerifiedDispatchEnvelope envelope;
        try
        {
            envelope = VerifiedDispatchEnvelope.Freeze(offer.Recipe, resident.Route, offer.Operation, resident.Endpoint,
                offer.Recipe.Model, body, resident.Credential, VerifiedInstanceInvocation.IssueSequence(), native.ApplicationWriter, offer.Tuning);
            if (!envelope.Body.AsSpan().SequenceEqual(body.Span)) return new(ManagerReplyKind.Refused);
        }
        catch (VerifiedDispatchBindingException) { return new(ManagerReplyKind.Refused); }

        if (!AllowsEffect(offer)) return new(ManagerReplyKind.Refused);
        var accepted = ledger.OfferManager(offer, DateTimeOffset.UtcNow);
        if (accepted.Outcome != ManagerReplyKind.Accepted || NewOperation(offer) is not { } operation) return accepted;
        await operation.Start(() => RunDispatchAsync(operation, envelope, resident.Issuer, copyResponse, endResponse,
            transportToken)).ConfigureAwait(false);
        return ledger.ReconcileManager(offer);
    }

    private async Task RunDispatchAsync(Operation operation, VerifiedDispatchEnvelope envelope, IVerifiedDispatchIssuer issuer,
        Func<HttpResponseMessage, CancellationToken, Task> copyResponse, Func<CancellationToken, Task> endResponse,
        CancellationToken transportToken)
    {
        using var transport = CancellationTokenSource.CreateLinkedTokenSource(transportToken, operation.Token);
        VerifiedTransportOperation? exchange = null;
        try
        {
            transport.Token.ThrowIfCancellationRequested();
            if (!AllowsEffect(operation.Offer) || !ledger.TryBeginManagerEffect(operation.Offer, DateTimeOffset.UtcNow)) return;
            var guarded = new OperationIssuer(this, issuer, operation, ledger);
            exchange = new VerifiedInstanceTransport(envelope.Invocation, guarded).SendVerified(envelope, transport.Token);
            var response = await exchange.Primary.ConfigureAwait(false);
            await copyResponse(response, transport.Token).ConfigureAwait(false);
            if (!ledger.MarkManagerResponseEnd(operation.Offer, DateTimeOffset.UtcNow)) throw new IOException();
            await endResponse(transport.Token).ConfigureAwait(false);
            await operation.Delivery.Task.WaitAsync(transport.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (OperationHeadTransport.IsUnavailable(error) || error is HttpRequestException)
        {
            operation.Revoke();
            // Delivery was interrupted. It supplies no physical proof for the original use.
            _ = ledger.SignalManager(new(operation.Offer, ManagerDelivery.Departed,
                CurrentWriter: operation.Offer.Authorization?.Writer), DateTimeOffset.UtcNow);
        }
        finally
        {
            try
            {
                if (exchange is not null)
                {
                    exchange.EndBorrow();
                    var terminal = await exchange.Terminal.ConfigureAwait(false);
                    ledger.SettleManagerUse(operation.Offer, terminal, DateTimeOffset.UtcNow);
                }
                else ledger.FinishManagerBeforeIssue(operation.Offer, DateTimeOffset.UtcNow);
            }
            finally { Remove(operation); }
        }
    }

    private bool Admits(ManagerOffer offer) => !shutdown.IsCancellationRequested && offer.IsValid() &&
        offer.Authority == authority && native.Approves(offer.Recipe) && AllowsEffect(offer);

    private bool AllowsEffect(ManagerOffer offer) =>
        (writerGate is null ? offer.Authorization is null : writerGate.Allows(offer)) &&
        (!offer.RetainProofUntilAdopted || proofSigner?.AllowsNewEffect(DateTimeOffset.UtcNow) == true);

    private T? AuthorizeEffect<T>(Operation operation, Func<T?> authorize) where T : class
    {
        if (operation.Offer.RetainProofUntilAdopted && proofSigner?.AllowsNewEffect(DateTimeOffset.UtcNow) != true) return null;
        return writerGate is null ? operation.TryAuthorize(authorize) :
            writerGate.TryAuthorize(operation.Offer, () => operation.TryAuthorize(authorize));
    }

    internal void WithdrawObsoleteOffers(ManagerWriterIncarnation current)
    {
        foreach (var operation in _active.Values)
            if (operation.Offer.Authorization is { } prior && prior.Writer.RecoveryEpoch < current.RecoveryEpoch)
                operation.Revoke(unclaimedOnly: true);
    }

    private Operation? NewOperation(ManagerOffer offer)
    {
        var operation = new Operation(offer, shutdown);
        if (_active.TryAdd(offer.Operation, operation)) return operation;
#pragma warning disable IDISP017 // A successful insertion transfers ownership to the active-operation table.
        operation.Dispose();
#pragma warning restore IDISP017
        return null;
    }

    private void Remove(Operation operation)
    {
        if (_active.TryRemove(operation.Offer.Operation, out var owned)) owned.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        manager.Admission.Stop();
        var active = _active.Values.ToArray();
        foreach (var operation in active) operation.Revoke();
        await Task.WhenAll(active.Select(operation => operation.Exited.Task)).ConfigureAwait(false);
        foreach (var engine in engines.Values) await engine.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class Operation : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _lifetime;
        private bool _revoked;
        private bool _disposed;
        private bool _claimed;
        internal ManagerOffer Offer { get; }
        internal CancellationToken Token { get; }
        internal TaskCompletionSource Delivery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Operation(ManagerOffer offer, CancellationToken shutdown)
        {
            Offer = offer;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            Token = _lifetime.Token;
            var remaining = offer.Deadline - DateTimeOffset.UtcNow;
            _lifetime.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }

        internal async Task Start(Func<Task> run)
        {
            try { await run().ConfigureAwait(false); }
            finally { Exited.TrySetResult(); }
        }

        internal T? TryAuthorize<T>(Func<T?> issue) where T : class
        {
            lock (_gate)
            {
                if (_revoked || _claimed || Token.IsCancellationRequested || DateTimeOffset.UtcNow >= Offer.Deadline) return null;
                var grant = issue();
                _claimed = grant is not null;
                return grant;
            }
        }

        internal void Revoke(bool unclaimedOnly = false)
        {
            lock (_gate)
            {
                if (_revoked || _disposed || unclaimedOnly && _claimed) return;
                _revoked = true;
                _ = _lifetime.CancelAsync();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _lifetime.Dispose();
            }
        }
    }

    private sealed class OperationIssuer(CommissionedManagerLeaf leaf, IVerifiedDispatchIssuer issuer, Operation operation,
        ServingBrokerLedger ledger) : IVerifiedDispatchIssuer
    {
        private bool IsCurrent() => leaf.AllowsEffect(operation.Offer) && ledger.IsCurrentManagerDispatch(operation.Offer, DateTimeOffset.UtcNow);

        public ValueTask<VerifiedInstanceGrant?> CheckoutAsync(VerifiedInstanceInvocation invocation, CancellationToken ct) =>
            ValueTask.FromException<VerifiedInstanceGrant?>(new InvalidOperationException("A manager dispatch requires exact certified checkout."));

        public ValueTask<VerifiedCheckout> CheckoutVerifiedAsync(VerifiedInstanceInvocation invocation, CancellationToken ct)
        {
            if (!IsCurrent()) return ValueTask.FromResult(new VerifiedCheckout(VerifiedCheckoutDisposition.NoTransfer));
            return operation.Offer.Tuning is not null && issuer is CommissionedNativeProgram commissioned
                ? commissioned.CheckoutTuningAsync(operation.Offer, invocation, StartConnect, ct)
                : issuer.CheckoutVerifiedAsync(invocation, ct);

            ValueTask StartConnect(Func<ValueTask> start) => IsCurrent() ? leaf.StartTuningEffect(operation.Offer.Authorization?.Writer, start)
                : ValueTask.FromException(new ServingEffectFencedException());
        }

        public async ValueTask<bool> CheckBeforeFirstWriteAsync(VerifiedInstanceGrant grant, CancellationToken ct) =>
            IsCurrent() && await issuer.CheckBeforeFirstWriteAsync(grant, ct).ConfigureAwait(false);

        public IAsyncDisposable? TryAuthorizeFirstWrite(VerifiedInstanceGrant grant) =>
            (operation.Offer.Tuning is null || IsCurrent()) ?
                leaf.AuthorizeEffect(operation, () => issuer.TryAuthorizeFirstWrite(grant)) : null;
    }
}
