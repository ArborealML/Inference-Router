using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Server;
using Arboreal.InferenceRouter.Server.Commissioning;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class LocalLifecycleGroupTests
{
    [Fact(Timeout = 35000)]
    public async Task WorkstationProtectedListenerConfirmsRootsAndLeavesOrdinaryDiagnosticsScoped()
    {
        if (!OperatingSystem.IsLinux() || !OperationHeadLinux.Supported || OperationHeadLinux.EffectiveUid() == 0) return;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = lifetime.Token;
        var directory = Directory.CreateTempSubdirectory("air-workstation-http-");
        try
        {
            const string engine = "workstation";
            const string model = "fixture-model";
            const string owner = "fixture-owner";
            var capture = new OwnedPrivatePolicyTests.Capture();
            await using var backend = capture.Build();
            await backend.StartAsync(ct);
            var endpoint = new Uri(backend.Urls.Single() + "/v1");
            var authorityDirectory = Directory.CreateDirectory(Path.Combine(directory.FullName, "policy-state"));
            var runtime = Directory.CreateDirectory(Path.Combine(directory.FullName, "run"));
            const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            File.SetUnixFileMode(authorityDirectory.FullName, privateMode);
            File.SetUnixFileMode(runtime.FullName, privateMode);
            using var ca = DirectChatTransportTests.CreateExternalRoot();
            using var authorityCert = DirectChatTransportTests.CreateExternalLeaf(ca, "fixture-authority");
            using var writerCert = DirectChatTransportTests.CreateExternalLeaf(ca, "fixture-writer");
            using var ingressCert = DirectChatTransportTests.CreateExternalLeaf(ca, "fixture-ingress");
            var domain = Guid.NewGuid();
            var grant = Guid.NewGuid();
            var authorityEnrollment = new WorkstationPolicyEnrollment(1, domain, owner, engine, new('A', 64),
                writerCert.GetCertHashString(HashAlgorithmName.SHA256), grant, runtime.FullName, 1000);
            using var state = await WorkstationPolicyState.OpenAsync(authorityDirectory.FullName, domain, grant, initialize: true, ct);
            var proofs = new[] { new string('a', 43), new string('b', 43), new string('c', 43), new string('d', 43), new string('e', 43) };
            var caller = new WorkstationCaller(Guid.NewGuid(), owner, new(Hash(0), Hash(1), Hash(2), Hash(3), Hash(4)),
                WorkstationConversationKind.Fresh);
            Assert.True(await state.BindCallerAsync(caller, ct));
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var authorityStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var controlService = new WorkstationPolicyService(authorityEnrollment, state).ServeAsync(authorityCert,
                authorityStop.Token, () => ready.SetResult());
            try
            {
                await ready.Task.WaitAsync(ct);
                var peer = new CommercialAuthorityPeer(Path.Combine(runtime.FullName, WorkstationPolicyService.SocketName),
                    authorityCert.GetCertHashString(HashAlgorithmName.SHA256), authorityEnrollment.LeaseMs);
                var authority = await CommercialAuthorityClient.OpenAsync(peer, domain, authorityEnrollment.WriterManifest,
                    new Dictionary<string, DirectChatProvider>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), ct,
                    workstationIdentity: writerCert);
                try
                {
                    await ExerciseAsync(authority, peer);
                }
                finally { await authority.CloseAsync(); }
            }
            finally
            {
                await lifetime.CancelAsync();
                await controlService;
            }

            async Task ExerciseAsync(CommercialAuthorityClient authority, CommercialAuthorityPeer peer)
            {
                var (ordinaryPort, protectedPort) = LocalPorts();
                var configPath = Path.Combine(directory.FullName, "router.toml");
                var configText = FormattableString.Invariant($$"""
                    listen = "http://127.0.0.1:{{ordinaryPort}}"
                    auto_switch = true
                    default_model = "{{model}}"
                    [scheduler]
                    max_inflight_per_engine = 1
                    [engine.{{engine}}]
                    kind = "openai-compatible"
                    endpoint = "{{endpoint.AbsoluteUri}}"
                    lifecycle = "docker"
                    lifecycle_owner = "router"
                    lifecycle_group = "fixture-device"
                    [engine.{{engine}}.docker]
                    image = "fixture"
                    router_id = "fixture"
                    [engine.{{engine}}.catalog."{{model}}"]
                    """);
                await File.WriteAllTextAsync(configPath, configText, ct);
                var config = RouterConfigLoader.LoadForReload(configText, configPath);
                var destination = new PrivateDestinationEnrollment(engine, endpoint, "/models", "/props", PrivateDestinationCapability.Chat);
                var binding = new WorkstationWriterEnrollment(1, domain, owner, configPath, new('B', 64),
                    peer, grant, new("127.0.0.1", protectedPort), destination, model);
                Assert.Throws<RouterConfigException>(() =>
                    OwnedPrivatePolicy.ValidateWorkstationRoute(config.Config, new(engine, "missing-model"), destination));
                using var store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(Path.Combine(directory.FullName, "router-policy"),
                    authority, authority, initialize: true, ct);
                store.BindWriterFence(() => authority.IsCurrent, authority.TryConsumeWriter);
                var composition = WorkstationPolicyWriter.BuildComposition(binding, store, authority);
                var listener = new WorkstationPolicyServing(new(IPAddress.Loopback, ordinaryPort), binding.Protected,
                    ingressCert, new(engine, model), config, DeadlineMs: 10_000);
                await using var routerHost = ServerApp.Build([], configPath, null, TimeProvider.System, lifecycleFactory: _ => new Provider(),
                    ownedComposition: composition, workstation: listener);
                var router = routerHost.Services.GetRequiredService<RouterCore>();
                using var operatorLoop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var controls = WorkstationPolicyWriter.ApplyLoweringAsync(binding, store, router, authority, operatorLoop.Token);
                try
                {
                    await routerHost.StartAsync(ct);
                    using var clearHandler = new HttpClientHandler { UseProxy = false };
                    using var tlsHandler = new HttpClientHandler
                    {
                        UseProxy = false,
                        ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                            cert?.GetCertHashString(HashAlgorithmName.SHA256) == ingressCert.GetCertHashString(HashAlgorithmName.SHA256),
                    };
                    using var ordinary = new HttpClient(clearHandler, disposeHandler: false)
                        { BaseAddress = new UriBuilder("http", "127.0.0.1", ordinaryPort).Uri };
                    using var secure = new HttpClient(tlsHandler, disposeHandler: false)
                        { BaseAddress = new UriBuilder("https", "127.0.0.1", protectedPort).Uri };
                    using (var unauthorized = await SendAsync(secure, HttpMethod.Get, "/admin/status", ct))
                        Assert.Equal(HttpStatusCode.Forbidden, unauthorized.StatusCode);
                    using var bound = await SendAsync(secure, HttpMethod.Post, "/admin/policy/root", ct, proofs[0]);
                    Assert.Equal(HttpStatusCode.OK, bound.StatusCode);
                    var root = Assert.IsType<OwnedRootBinding>(JsonSerializer.Deserialize(await bound.Content.ReadAsByteArrayAsync(ct),
                        AirServerJson.AirServerContext.Default.OwnedRootBinding));
                    Assert.False(root.Sensitive);
                    Assert.Equal(root.Group, Assert.Single(bound.Headers.GetValues("X-Inference-Policy-Group")));
                    using var clearScope = await SendAsync(ordinary, HttpMethod.Get, "/admin/status", ct, proofs[1], root.Group);
                    Assert.Equal(HttpStatusCode.Forbidden, clearScope.StatusCode);
                    using var read = await SendAsync(secure, HttpMethod.Get, "/admin/status", ct, proofs[1], root.Group);
                    Assert.Equal(HttpStatusCode.OK, read.StatusCode);
                    using var stateJson = JsonDocument.Parse(await read.Content.ReadAsByteArrayAsync(ct));
                    Assert.Equal(root.PolicyStore, stateJson.RootElement.GetProperty("Policy").GetProperty("Effective").GetProperty("PolicyStore").GetGuid());

                    using var raise = await SendAsync(secure, HttpMethod.Post, "/admin/policy/sensitivity", ct, proofs[2], root.Group,
                        $$"""{"operation":"user-on","expectedRevision":{{root.Revision}},"sensitive":true}""");
                    Assert.Equal(HttpStatusCode.OK, raise.StatusCode);
                    const string lower = "/admin/policy/sensitivity/lower";
                    var mutation = $$"""{"operation":"user-off","expectedRevision":{{root.Revision + 1}},"sensitive":false}""";
                    foreach (var excluded in proofs[..4])
                    {
                        using var denied = await SendAsync(secure, HttpMethod.Post, lower, ct, excluded, root.Group, mutation);
                        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                    }
                    using var accepted = await SendAsync(secure, HttpMethod.Post, lower, ct, proofs[4], root.Group, mutation);
                    Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
                    while (true)
                    {
                        using var snapshot = await SendAsync(secure, HttpMethod.Get, "/admin/status", ct, proofs[1], root.Group);
                        using var status = JsonDocument.Parse(await snapshot.Content.ReadAsByteArrayAsync(ct));
                        var effective = status.RootElement.GetProperty("Policy").GetProperty("Effective");
                        if (!effective.GetProperty("Sensitive").GetBoolean() && effective.GetProperty("Revision").GetInt64() == root.Revision + 2) break;
                        await Task.Delay(25, ct);
                    }

                    using var privateReply = await SendAsync(secure, HttpMethod.Post, "/v1/chat/completions", ct, proofs[3], root.Group,
                        """{"model":"fixture-model","stream":true,"messages":[{"role":"user","content":"private fixture"}]}""",
                        thread: "private-scope");
                    Assert.Equal(HttpStatusCode.OK, privateReply.StatusCode);
                    var ticket = Assert.Single(privateReply.Headers.GetValues("X-Inference-Ticket"));
                    using var privateLookup = await SendAsync(ordinary, HttpMethod.Get, "/admin/tickets/" + ticket, ct);
                    Assert.Equal(HttpStatusCode.NotFound, privateLookup.StatusCode);
                    using var ordinaryStatus = await ordinary.GetAsync("/admin/status?requests=1", ct);
                    Assert.Equal(HttpStatusCode.OK, ordinaryStatus.StatusCode);
                    Assert.DoesNotContain(root.Group, await ordinaryStatus.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
                    Assert.DoesNotContain(ticket, await ordinaryStatus.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
                    using var ordinaryReply = await SendAsync(ordinary, HttpMethod.Post, "/v1/chat/completions", ct, body:
                        """{"model":"fixture-model","stream":true,"messages":[{"role":"user","content":"ordinary fixture"}]}""",
                        thread: "ordinary-scope");
                    Assert.Equal(HttpStatusCode.OK, ordinaryReply.StatusCode);
                    using var previews = await ordinary.GetAsync("/admin/thread-previews", ct);
                    Assert.Equal(HttpStatusCode.OK, previews.StatusCode);
                    var preview = await previews.Content.ReadAsStringAsync(ct);
                    Assert.Contains("ordinary-scope", preview, StringComparison.Ordinal);
                    Assert.DoesNotContain("private-scope", preview, StringComparison.Ordinal);
                    Assert.DoesNotContain("private fixture", preview, StringComparison.Ordinal);
                    var ordinaryTicket = Assert.Single(ordinaryReply.Headers.GetValues("X-Inference-Ticket"));
                    using var events = await ordinary.GetAsync("/admin/events?kinds=request.completed", HttpCompletionOption.ResponseHeadersRead, ct);
                    Assert.Equal(HttpStatusCode.OK, events.StatusCode);
                    using var stream = new StreamReader(await events.Content.ReadAsStreamAsync(ct));
                    string? frame;
                    do { frame = await stream.ReadLineAsync(ct); } while (frame is not null && !frame.StartsWith("data: ", StringComparison.Ordinal));
                    using var ordinaryEvent = JsonDocument.Parse(Assert.IsType<string>(frame)[6..]);
                    Assert.Equal(ordinaryTicket, ordinaryEvent.RootElement.GetProperty("TicketId").GetString());
                    Assert.Equal(2, capture.Inferences.Count);
                    var altered = RouterConfigLoader.LoadForReload(configText.Replace("image = \"fixture\"", "image = \"changed\"",
                        StringComparison.Ordinal), configPath);
                    Assert.Equal(ConfigReloadStatus.RestartRequired, (await router.ApplyConfigurationAsync(altered, 1, ct)).Status);
                    Assert.Equal(1, router.CurrentGeneration.Number);

                    await authorityStop.CancelAsync();
                    await controlService;
                    await controls.WaitAsync(ct);
                    Assert.False(authority.IsCurrent);
                    using var privateAfterLoss = await SendAsync(secure, HttpMethod.Get, "/admin/status", ct, proofs[1], root.Group);
                    Assert.Equal(HttpStatusCode.Forbidden, privateAfterLoss.StatusCode);
                    using var ordinaryAfterLoss = await ordinary.GetAsync("/admin/status", ct);
                    Assert.Equal(HttpStatusCode.OK, ordinaryAfterLoss.StatusCode);
                }
                finally
                {
                    await operatorLoop.CancelAsync();
                    await controls;
                    await routerHost.StopAsync(ct);
                    await router.DisposeAsync();
                    await store.DisposeAndWaitForWriterAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }

            string Hash(int position) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(proofs[position])));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, CancellationToken ct,
        string? proof = null, string? group = null, string? body = null, string? thread = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (proof is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", proof);
        if (group is not null) request.Headers.Add("X-Inference-Policy-Group", group);
        if (thread is not null) request.Headers.Add("X-Inference-Thread", thread);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(request, ct);
    }

    private static (int Ordinary, int Protected) LocalPorts()
    {
        using var ordinary = new TcpListener(IPAddress.Loopback, 0);
        using var secure = new TcpListener(IPAddress.Loopback, 0);
        ordinary.Start();
        secure.Start();
        return (((IPEndPoint)ordinary.LocalEndpoint).Port, ((IPEndPoint)secure.LocalEndpoint).Port);
    }
}
