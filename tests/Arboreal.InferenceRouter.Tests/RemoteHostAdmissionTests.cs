using System.Net;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;

namespace Arboreal.InferenceRouter.Tests;

public sealed class RemoteHostAdmissionTests
{
    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedQueueAdviceTracksATuneFenceWithoutBlockingAnIndependentRoute(bool sharedThread)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var writer = Guid.NewGuid();
        var held = Recipe("held", "tuned.model", 29121, 'A');
        var other = Recipe("other", "independent.model", 29122, 'B');
        var hidden = Recipe("hidden", held.Model, 29123, 'C');
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new ControlledManager("tune-domain", held, writer, initiallyReady: true);
        var independent = new ControlledManager("other-domain", other, writer, initiallyReady: true)
        {
            ResponseHold = releaseResponse.Task,
        };
        var denied = new ControlledManager("hidden-domain", hidden, writer, initiallyReady: true);
        var host = new InProcessHostManager([], remotes: [manager.Enrollment, independent.Enrollment, denied.Enrollment]);
        var state = Directory.CreateTempSubdirectory("air-tuning-advice-");
        try
        {
            using var store = await OwnedPolicyStore.OpenAsync(Path.Combine(state.FullName, "policy"),
                new OwnedPrivatePolicyTests.Authority(), initialize: true, ct);
            var root = new VerifiedInferenceScope("owner", OwnedInferencePermission.Inference, newRootIntent: "root",
                allow: [held.Engine, other.Engine]);
            var group = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(root, null, mayCreate: true, ct));
            var scope = new VerifiedInferenceScope("owner", OwnedInferencePermission.Inference | OwnedInferencePermission.Tune,
                existingGroup: group.Group);
            var authorization = new OwnedTicketPolicy(group, scope, PrivateDestinationCapability.Chat);
            var definitions = new[] { held, other, hidden }.Select(Engine).ToDictionary(engine => engine.Name, StringComparer.Ordinal);
            var policy = new OwnedPrivatePolicy(store, definitions.Values.Select(engine =>
                new PrivateDestinationEnrollment(engine.Name, engine.Endpoint, engine.ModelsEndpoint, "/props",
                    PrivateDestinationCapability.Chat)).ToArray());
            var config = new RouterConfig { OwnedPrivatePolicy = true, AutoSwitch = false, Engines = definitions };
            await using var router = new RouterCore(config, null, null, TimeProvider.System, hostManager: host,
                ownedPolicy: policy, protectedFixedPlacement: true);
            try
            {
                var resident = await PublishAsync(manager, held);
                await PublishAsync(independent, other);
                await PublishAsync(denied, hidden);
                var acquisition = new TuningAcquire(Guid.CreateVersion7(), new string('A', 64), manager.Enrollment.Authority,
                    held, resident.Route, resident.Credential.Epoch, new string('B', 64));
                Assert.True(router.TryFenceTuning(acquisition, authorization));

                var separate = await router.EnqueueOwnedHttpAsync(sharedThread ? "thread" : "independent",
                    Request(other), authorization, ct);
                await DispatchAsync(independent, separate);
                var original = await router.EnqueueOwnedHttpAsync("thread", Request(held), authorization, ct);
                Assert.False(router.TryDispatchRound());
                var report = Assert.IsType<QueueDispatchObservation>(router.TryGetTicket(original.Id, group.Key)?.QueueDispatch);
                Assert.Equal(sharedThread ? "thread_concurrency_limit" : "tuning_domain_reserved", report.Reason);
                var alternative = Assert.Single(report.Alternatives);
                Assert.Equal(held.Engine, alternative.Engine);
                Assert.Equal(sharedThread ? "not_evaluated" : "blocked", alternative.State);
                Assert.Equal(sharedThread ? null : "tuning_domain_reserved", alternative.Reason);
                var evt = Assert.Single(router.OwnedEventFeed.Replay(0),
                    evt => evt.Kind == "request.waiting" && evt.TicketId == original.Id);
                Assert.Equal(group.Key, evt.OwnerGroup);
                Assert.Equal("thread", evt.ThreadId);
                Assert.Same(report, evt.QueueDispatch);
                Assert.Null(router.TryGetTicket(original.Id, new PolicyGroupKey("another-owner", group.Group)));
                Assert.Equal(0, manager.Sends);
                Assert.Equal(1, independent.Sends);
                Assert.Equal(0, denied.Sends);

                var changed = resident with
                {
                    Credential = VerifiedDispatchCredential.Capture(definitions[held.Engine], resolvedKey: null, epoch: 2),
                };
                Assert.True(host.Admission.PublishRemoteVerified(changed, static () => true, false, null));
                Assert.Equal(TuningRefusalStage.WriterResidentChanged, router.TuningReservationRefusal(acquisition, authorization));
                Assert.Null(router.TryGetTicket(original.Id, group.Key)?.QueueDispatch);
                Assert.False(router.TryDispatchRound());
                Assert.Same(report, router.TryGetTicket(original.Id, group.Key)?.QueueDispatch);

                router.EndTuningFence(acquisition, released: false);
                Assert.Null(router.TryGetTicket(original.Id, group.Key)?.QueueDispatch);
                Assert.False(router.TryDispatchRound());
                Assert.Same(report, router.TryGetTicket(original.Id, group.Key)?.QueueDispatch);
                router.EndTuningFence(acquisition, released: false);
                Assert.Same(report, router.TryGetTicket(original.Id, group.Key)?.QueueDispatch);

                router.EndTuningFence(acquisition, released: true);
                Assert.Null(router.TryGetTicket(original.Id, group.Key)?.QueueDispatch);
                Assert.Same(report, evt.QueueDispatch);
                Assert.Equal(1, manager.InventoryReads);
                Assert.Equal(1, independent.InventoryReads);
                Assert.Equal(1, denied.InventoryReads);
                if (sharedThread)
                {
                    Assert.False(router.TryDispatchRound());
                    Assert.Same(report, router.TryGetTicket(original.Id, group.Key)?.QueueDispatch);
                    Assert.Single(router.OwnedEventFeed.Replay(0),
                        evt => evt.Kind == "request.waiting" && evt.TicketId == original.Id);
                }

                releaseResponse.TrySetResult();
                Assert.Equal("{}"u8.ToArray(), await separate.CompletionTask.WaitAsync(ct));
                await DispatchAsync(manager, original);
                Assert.Equal("{}"u8.ToArray(), await original.CompletionTask.WaitAsync(ct));
                // A delivered response can precede physical retirement and logical slot release.
                // Both change the route evidence checked when queue advice is published or read.
                await ConfigReloadWireTests.WaitUntilAsync(() => host.Admission.Releases == 2 &&
                    router.CurrentGeneration.Engines[held.Engine].Inflight == 0, ct);
                var body = Request(held);
                var stale = await router.EnqueueOwnedHttpAsync("new-thread", new()
                {
                    Model = body.Model,
                    Body = body.Body,
                    Options = body.Options,
                    Tuning = new(new(acquisition.Id, Guid.NewGuid()), held, acquisition.Route, 512),
                }, authorization, ct);
                Assert.False(router.TryDispatchRound());
                var staleAdvice = Assert.IsType<QueueDispatchObservation>(router.TryGetTicket(stale.Id, group.Key)?.QueueDispatch);
                Assert.Equal("tuning_original_ineligible", staleAdvice.Reason);
                Assert.Equal(held.Engine, Assert.Single(staleAdvice.Alternatives).Engine);
                Assert.Equal(1, manager.Sends);
                Assert.Equal(0, denied.Sends);
            }
            finally { releaseResponse.TrySetResult(); }

            async ValueTask<VerifiedDispatchResident> PublishAsync(ControlledManager target, VerifiedDispatchTarget recipe)
            {
                var inventory = Assert.IsType<ManagerRouteInventory>(await target.ReadInventoryAsync(ct));
                var engine = router.CurrentGeneration.Engines[recipe.Engine];
                var credential = VerifiedDispatchCredential.Capture(engine.Definition, resolvedKey: null, inventory.CredentialEpoch);
                var route = Assert.IsType<VerifiedInstanceRoute>(inventory.Route);
                var resident = new VerifiedDispatchResident(recipe, route, inventory.Context, inventory.Context,
                    inventory.TotalSlots, recipe.Endpoint, credential, target);
                Assert.True(host.Admission.PublishRemoteVerified(resident, () => engine.TryPublishRemoteResident(resident, ct), false, null));
                return resident;
            }

            async Task DispatchAsync(ControlledManager target, RouterTicket exact)
            {
                while (!target.Dispatched.Task.IsCompleted)
                {
                    ct.ThrowIfCancellationRequested();
                    router.TryDispatchRound();
                    await Task.Yield();
                }
                Assert.Same(exact, await target.Dispatched.Task.WaitAsync(ct));
            }
        }
        finally { state.Delete(recursive: true); }
    }

    [Fact]
    public async Task RemoteHostAdmissionRechecksTheOriginalColdTicketWhileAnotherManagerProgresses()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var writer = Guid.NewGuid();
        var cold = Recipe("first", "cold.model", 29121, 'A');
        var warm = Recipe("second", "warm.model", 29122, 'B');
        var first = new ControlledManager("first-domain", cold, writer, initiallyReady: false);
        var second = new ControlledManager("second-domain", warm, writer, initiallyReady: true);
        var host = new InProcessHostManager([], remotes: [first.Enrollment, second.Enrollment]);
        var config = new RouterConfig
        {
            AutoSwitch = true,
            Engines = new Dictionary<string, EngineDefinition>(StringComparer.Ordinal)
            {
                [cold.Engine] = Engine(cold),
                [warm.Engine] = Engine(warm),
            },
            HttpHandlerFactory = _ => new ProhibitedDirectTransport(),
        };
        await using var router = new RouterCore(config, null, null, TimeProvider.System, hostManager: host);
        router.Start();
        var original = await router.EnqueueAsync("held", Request(cold), deadline.Token);
        Assert.Same(original, await first.Activated.Task.WaitAsync(deadline.Token));
        Assert.False(original.CompletionTask.IsCompleted);
        Assert.False(first.Dispatched.Task.IsCompleted);

        var independent = await router.EnqueueAsync("independent", Request(warm), deadline.Token);
        Assert.Equal("{}"u8.ToArray(), await independent.CompletionTask.WaitAsync(deadline.Token));
        Assert.Same(independent, await second.Dispatched.Task.WaitAsync(deadline.Token));
        Assert.False(second.Activated.Task.IsCompleted);
        Assert.False(first.Dispatched.Task.IsCompleted);

        first.AllowReadiness.TrySetResult();
        Assert.Equal("{}"u8.ToArray(), await original.CompletionTask.WaitAsync(deadline.Token));
        Assert.Same(original, await first.Dispatched.Task.WaitAsync(deadline.Token));
        Assert.Equal(cold.Engine, original.Engine);
        Assert.Equal(1, first.Sends);
        Assert.Equal(1, second.Sends);
    }

    [Fact]
    public async Task RemoteHostAdmissionRefusesAnUncommissionedRouterDirectory()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing");
        Assert.Equal(1, await ServerApp.TryRunCommissionedAsync(["--manager-router", missing]));
        Assert.Equal(2, await ServerApp.TryRunCommissionedAsync(["--manager-router", missing, "--commissioned", missing]));
    }

    [Fact]
    public async Task HostInventorySeparatesExecutionIdentityFromManagerLinksAndFallbackHints()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var writer = Guid.NewGuid();
        var left = Recipe("left", "left.model", 29121, 'A');
        var spanning = Recipe("spanning", "spanning.model", 29122, 'B');
        var redundant = Recipe("redundant", "redundant.model", 29123, 'C');
        var unknown = Recipe("unmapped", "unmapped.model", 29124, 'D');
        var legacy = Recipe("legacy", "legacy.model", 29125, 'E');
        var first = new ControlledManager("first-domain", left, writer, initiallyReady: true);
        var second = new ControlledManager("second-domain", redundant, writer, initiallyReady: true);
        var third = new ControlledManager("third-domain", unknown, writer, initiallyReady: false);
        var one = new ExecutionHostEnrollment("machine-a", "Shared label", "remote");
        var two = new ExecutionHostEnrollment("machine-b", "Shared label", "remote");
        var host = new InProcessHostManager([], remotes:
        [
            first.Enrollment with
            {
                Recipes = [left, spanning],
                ExecutionHosts = new Dictionary<string, ExecutionHostEnrollment>(StringComparer.Ordinal)
                    { [left.Engine] = one, [spanning.Engine] = two },
            },
            second.Enrollment with
            {
                ExecutionHosts = new Dictionary<string, ExecutionHostEnrollment>(StringComparer.Ordinal) { [redundant.Engine] = one },
            },
            third.Enrollment,
        ]);
        var config = new RouterConfig
        {
            Engines = new[] { left, spanning, redundant, unknown, legacy }.ToDictionary(recipe => recipe.Engine,
                recipe => InventoryEngine(recipe, recipe == left || recipe == legacy
                    ? new("machine", one.Id, "Fallback label", "local") : null), StringComparer.Ordinal),
            HttpHandlerFactory = _ => new ProhibitedDirectTransport(),
        };
        await using var router = new RouterCore(config, null, null, TimeProvider.System, hostManager: host);
        router.Start();
        await ConfigReloadWireTests.WaitUntilAsync(() => host.ReadHostLink(left.Engine) is not null &&
            host.ReadHostLink(redundant.Engine) is not null && host.ReadHostLink(unknown.Engine) is not null, ct);
        var all = Assert.IsType<HostInventoryRow[]>(router.GetStats().Hosts);
        var firstHost = Assert.Single(all, row => row.Provenance == "enrollment" && row.Id == one.Id);
        Assert.Equal(new[] { left.Engine, redundant.Engine }, firstHost.Engines);
        Assert.Equal(2, Assert.IsType<HostLinkObservation[]>(firstHost.ManagerLinks).Length);
        var secondHost = Assert.Single(all, row => row.Provenance == "enrollment" && row.Id == two.Id);
        Assert.Equal(spanning.Engine, Assert.Single(secondHost.Engines));
        Assert.Equal("reachable", Assert.Single(secondHost.ManagerLinks ?? []).State);
        Assert.False(Assert.Single(router.GetStats().Engines, engine => engine.Engine == spanning.Engine).Healthy);
        Assert.Equal(legacy.Engine, Assert.Single(Assert.Single(all, row => row.Provenance == "configured-hint").Engines));
        Assert.Equal(unknown.Engine, Assert.Single(all, row => row.Kind == "unassigned").Id);

        first.SetReachable(false);
        await ConfigReloadWireTests.WaitUntilAsync(() => host.ReadHostLink(left.Engine)?.Observation.State == "unavailable", ct);
        all = Assert.IsType<HostInventoryRow[]>(router.GetStats().Hosts);
        firstHost = Assert.Single(all, row => row.Provenance == "enrollment" && row.Id == one.Id);
        Assert.Equal(["reachable", "unavailable"], (firstHost.ManagerLinks ?? []).Select(link => link.State).Order(StringComparer.Ordinal));
        Assert.Equal("unavailable", Assert.Single(Assert.Single(all, row => row.Id == two.Id).ManagerLinks ?? []).State);

        first.SetReachable(true);
        await ConfigReloadWireTests.WaitUntilAsync(() => host.ReadHostLink(left.Engine)?.Observation.State == "reachable", ct);
        Assert.Equal(firstHost.Engines, Assert.Single(Assert.IsType<HostInventoryRow[]>(router.GetStats().Hosts),
            row => row.Provenance == "enrollment" && row.Id == one.Id).Engines);
    }

    [Fact]
    public void RemoteHostAdmissionRejectsDuplicateDomainAndInconsistentWriterBeforeNetwork()
    {
        var writer = Guid.NewGuid();
        var fence = new HostReservationScope(Path.Combine(Path.GetTempPath(), "writer-fence"), writer, new("router-writer", 1));
        var first = new ControlledManager("physical-domain", Recipe("first", "first.model", 29121, 'A'), writer, initiallyReady: false);
        var second = new ControlledManager("second-domain", Recipe("second", "second.model", 29122, 'B'), writer, initiallyReady: false);
        var one = new RemoteManagerEndpoint(first.Enrollment.Authority, new("https://127.0.0.1:29901/"), new string('A', 64),
            [.. first.Enrollment.Recipes]);
        var two = new RemoteManagerEndpoint(second.Enrollment.Authority, new("https://127.0.0.1:29902/"), new string('B', 64),
            [.. second.Enrollment.Recipes]);
        Assert.True(new RemoteRouterBootstrap(1, fence, [one, two]).IsValid());
        var conflicting = two.Authority with { Domain = "PHYSICAL-DOMAIN", Generation = one.Authority.Generation + 1 };
        Assert.False(new RemoteRouterBootstrap(1, fence, [one, two with { Authority = conflicting }]).IsValid());
        Assert.Throws<RouterConfigException>(() => new InProcessHostManager([], remotes:
            [first.Enrollment, second.Enrollment with { Authority = conflicting }]));
        var inconsistent = two.Authority with { Writer = Guid.NewGuid() };
        Assert.False(new RemoteRouterBootstrap(1, fence, [one, two with { Authority = inconsistent }]).IsValid());
        Assert.Throws<RouterConfigException>(() => new InProcessHostManager([], remotes:
            [first.Enrollment, second.Enrollment with { Authority = inconsistent }]));
    }

    private static VerifiedDispatchTarget Recipe(string engine, string model, int port, char digest) =>
        new(engine, model, "exact", new string(digest, 64), new UriBuilder("http", "127.0.0.1", port, "/v1").Uri);

    private static EngineDefinition Engine(VerifiedDispatchTarget recipe) => InventoryEngine(recipe, null);

    internal static (EngineDefinition Definition, RemoteHostEnrollment Enrollment) DormantEnrollmentForTests()
    {
        var recipe = Recipe("exact", "exact.model", 29129, 'A');
        var manager = new ControlledManager("exact-domain", recipe, Guid.NewGuid(), initiallyReady: false);
        return (Engine(recipe), manager.Enrollment);
    }

    private static EngineDefinition InventoryEngine(VerifiedDispatchTarget recipe, HostInventoryHint? hint) => new()
    {
        Name = recipe.Engine, Endpoint = recipe.Endpoint, LifecycleOwner = EngineLifecycleOwner.External,
        Inventory = hint,
        Catalog = new Dictionary<string, EngineModelDefinition>(StringComparer.Ordinal)
        {
            [recipe.Model] = new() { Name = recipe.Model, Profile = recipe.Tier,
                ServingProfiles = [new() { Name = recipe.Tier, MaxContext = 8192, MaxSlots = 1 }] },
        },
    };

    private static InferenceRequest Request(VerifiedDispatchTarget recipe) => new()
    {
        Model = recipe.Model,
        Body = System.Text.Encoding.UTF8.GetBytes($$"""{"model":"{{recipe.Model}}","messages":[{"role":"user","content":"fixture"}]}"""),
        Options = new() { Profile = recipe.Tier },
    };

    private sealed class ControlledManager : IRemoteHostClient
    {
        private ManagerRouteInventory _inventory;
        private int _sends;
        private int _inventoryReads;
        private int _disconnected;
        internal int Sends => Volatile.Read(ref _sends);
        internal int InventoryReads => Volatile.Read(ref _inventoryReads);
        internal Task? ResponseHold { get; init; }
        internal TaskCompletionSource<RouterTicket> Activated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<RouterTicket> Dispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AllowReadiness { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal RemoteHostEnrollment Enrollment { get; }

        internal ControlledManager(string domain, VerifiedDispatchTarget recipe, Guid writer, bool initiallyReady)
        {
            var identity = new ManagerAuthorityBinding(Guid.NewGuid(), domain, 1, writer);
            Enrollment = new(identity, [recipe], this);
            _inventory = initiallyReady ? Ready(identity, recipe) : new(identity, 0, 0, null, null, 0, 0, 0, 0);
        }

        public ValueTask<ManagerRouteInventory?> ReadInventoryAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _inventoryReads);
            return ValueTask.FromResult(Volatile.Read(ref _disconnected) == 0 ? Volatile.Read(ref _inventory) : null);
        }

        internal void SetReachable(bool reachable) => Volatile.Write(ref _disconnected, reachable ? 0 : 1);

        public async ValueTask<ManagerRouteInventory?> ActivateAsync(VerifiedDispatchTarget recipe, RouterTicket? ticket,
            InferenceRequest? request, CancellationToken ct)
        {
            Assert.Equal(Enrollment.Recipes[0], recipe);
            Activated.TrySetResult(Assert.IsType<RouterTicket>(ticket));
            Assert.NotNull(request);
            await AllowReadiness.Task.WaitAsync(ct);
            var observed = Ready(Enrollment.Authority, recipe);
            Volatile.Write(ref _inventory, observed);
            return observed;
        }

        public VerifiedTransportOperation Dispatch(VerifiedDispatchTarget recipe, VerifiedDispatchEnvelope envelope,
            RouterTicket ticket, CancellationToken ct)
        {
            Assert.Equal(Volatile.Read(ref _inventory).Route, envelope.Invocation.Route);
            Assert.Equal(Enrollment.Recipes[0], recipe);
            Interlocked.Increment(ref _sends);
            Dispatched.TrySetResult(ticket);
            var operation = new VerifiedTransportOperation();
            _ = DeliverAsync(operation);
            return operation;
        }

        private async Task DeliverAsync(VerifiedTransportOperation operation)
        {
            if (ResponseHold is { } hold) await hold;
            using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            operation.PublishResponse(response);
            await operation.EndOfUse;
            operation.Complete(new(VerifiedRetirement.Confirmed));
        }

        private static ManagerRouteInventory Ready(ManagerAuthorityBinding authority, VerifiedDispatchTarget recipe) =>
            new(authority, 0, 0, new(authority.Domain, 1, recipe.Engine, recipe.PlanDigest, "incumbent", "worker", 1, 1),
                recipe, 1, 1, 8192, 1);

        public ValueTask<VerifiedInstanceGrant?> CheckoutAsync(VerifiedInstanceInvocation invocation, CancellationToken ct) =>
            throw new InvalidOperationException("Router must not borrow a remote socket.");
        public ValueTask<VerifiedCheckout> CheckoutVerifiedAsync(VerifiedInstanceInvocation invocation, CancellationToken ct) =>
            throw new InvalidOperationException("Router must not borrow a remote socket.");
        public ValueTask<bool> CheckBeforeFirstWriteAsync(VerifiedInstanceGrant grant, CancellationToken ct) =>
            throw new InvalidOperationException("Router must not authorize a remote first write.");
        public IAsyncDisposable? TryAuthorizeFirstWrite(VerifiedInstanceGrant grant) =>
            throw new InvalidOperationException("Router must not authorize a remote first write.");
    }

    private sealed class ProhibitedDirectTransport : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Managed inference must use the exact remote peer.");
    }
}
