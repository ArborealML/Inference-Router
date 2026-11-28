using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal sealed partial class CommissionedNativeProgram
{
    internal async ValueTask<CommissionedManagerLeaf> ConnectManagerAsync(CommissionedServerAuthority authority,
        ManagerServingSettings settings, ManagerProofAuthentication? proofSigner, ManagerWriterGate? writerGate,
        Func<CancellationToken, Task<bool>> checkCatalog,
        CancellationToken token)
    {
        var connection = await PrepareManagerAsync(authority, checkCatalog, token).ConfigureAwait(false);
        var manager = connection.Manager;
        var config = authority.Configured.Configuration;
        var domains = manager.Validate(config);
        var engines = new Dictionary<string, EngineRuntime>(StringComparer.Ordinal);
        var events = new EventRing();
        var connected = false;
        try
        {
            foreach (var name in domains.Keys)
            {
                var definition = config.Engines[name];
                engines.Add(name, new(definition, config, events, handler: null, lifecycle: null, dispatchHint: null,
                    hostEnrollment: manager.Bind(definition), localManaged: definition.LifecycleGroup is not null));
            }
            manager.Admission.Attach(domains, TimeProvider.System, static () => { },
                static (_, _) => { }, static (_, _) => { });
            manager.Attach(engines);
            await connection.AttachAsync(token).ConfigureAwait(false);
            var leaf = new CommissionedManagerLeaf(settings.Authority, authority.Ledger, manager, engines, this, proofSigner, writerGate, StopToken, tuning: settings.Tuning);
            connected = true;
            return leaf;
        }
        finally
        {
            if (!connected)
            {
                manager.Admission.Stop();
                foreach (var engine in engines.Values) await engine.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal async ValueTask<VerifiedDispatchResident?> ReadManagerResidentAsync(VerifiedInstanceRoute? expected, CancellationToken token)
    {
        if (Volatile.Read(ref _current) is not { } generation || expected is not null && generation.Stamp.Route != expected ||
            !Staging.CanMint(generation.Stamp.Route) || !await CheckServingAsync(generation, token).ConfigureAwait(false) ||
            Broker.Issuer.ReadResident(generation.Stamp.Route) is not { } resident) return null;
        return resident with { Issuer = this };
    }
    internal async ValueTask<CommissionedServingIssuer.PreparedGeneration?> ReadTuningGenerationAsync(
        TuningAcquire acquire, CancellationToken token)
    {
        if (bootstrap.Manager?.Tuning is not { } enrollment || !enrollment.Matches(acquire.Target) ||
            enrollment.CapabilitySha256 != acquire.CapabilitySha256 || Volatile.Read(ref _current) is not { } current ||
            current.Stamp.Route != acquire.Route || !Staging.CanMint(acquire.Route) ||
            !await CheckServingAsync(current, token).ConfigureAwait(false) ||
            Broker.Issuer.ReadTuningGeneration(acquire.Route) is not { } prepared ||
            prepared.Binding != current.Binding || prepared.Resident.Target != acquire.Target ||
            prepared.Resident.Credential.Epoch != acquire.CredentialEpoch || prepared.Resident.TotalSlots != 1)
            return null;
        return prepared;
    }

    internal async ValueTask<VerifiedCheckout> CheckoutTuningAsync(ManagerOffer offer, VerifiedInstanceInvocation invocation,
        Func<Func<ValueTask>, ValueTask> startConnect, CancellationToken token)
    {
        if (offer.Route != invocation.Route || offer.Recipe.Engine != invocation.Route.Engine || offer.Tuning != invocation.Tuning ||
            Volatile.Read(ref _current) is not { } current || current.Stamp.Route != invocation.Route ||
            !await CheckServingAsync(current, token).ConfigureAwait(false) ||
            Broker.Issuer.ReadTuningGeneration(invocation.Route) is not { } prepared)
            return new(VerifiedCheckoutDisposition.NoTransfer);
        return await prepared.Issuer.CheckoutVerifiedAsync(invocation, startConnect, token).ConfigureAwait(false);
    }

    internal TimeSpan TuneTerminalTimeout => TimeSpan.FromMilliseconds(bootstrap.TerminalTimeoutMs);

}
