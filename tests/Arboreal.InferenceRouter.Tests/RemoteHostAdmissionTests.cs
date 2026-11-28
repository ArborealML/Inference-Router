using System.Net;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;

namespace Arboreal.InferenceRouter.Tests;

public sealed class RemoteHostAdmissionTests
{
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

    private static EngineDefinition Engine(VerifiedDispatchTarget recipe) => new()
    {
        Name = recipe.Engine, Endpoint = recipe.Endpoint, LifecycleOwner = EngineLifecycleOwner.External,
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
        internal int Sends => Volatile.Read(ref _sends);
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

        public ValueTask<ManagerRouteInventory?> ReadInventoryAsync(CancellationToken ct) => ValueTask.FromResult<ManagerRouteInventory?>(Volatile.Read(ref _inventory));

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

        private static async Task DeliverAsync(VerifiedTransportOperation operation)
        {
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
