using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class DirectChatTransportTests
{
    [Fact(Timeout = 50_000)]
    public async Task ProtectedServeDispatchesAuthorizedHttpsAndRecoversPendingRateIngress()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(38));
        var ct = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("air-paid-");
        try
        {
            await RunProtectedServeAsync(directory.FullName, ct);
        }
        finally { directory.Delete(recursive: true); }
    }

    [SupportedOSPlatform("linux")]
    private static async Task RunProtectedServeAsync(string directory, CancellationToken ct, bool subscription = false)
    {
        const string paidProof = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string paidReadProof = "rrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrr";
        const string paidInferenceProof = "iiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiii";
        const string privateProof = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string overflowProof = "ddddddddddddddddddddddddddddddddddddddddddd";
        const string payingOwner = "paid-owner";
        const string privateOwner = "private-owner";
        const OwnedInferencePermission paidPermissions = OwnedInferencePermission.Inference | OwnedInferencePermission.Read |
            OwnedInferencePermission.EscalateSensitivity | OwnedInferencePermission.CommercialInference;
        using var root = CreateExternalRoot();
        using var providerCert = CreateExternalLeaf(root, "localhost");
        using var authorityCert = CreateExternalLeaf(root, "fixture-authority");
        var handshakes = new ConcurrentQueue<string>();
        var requests = new ConcurrentQueue<Captured>();
        var tlsHold = new ExternalTlsHold();
        var redirected = new Capture(Standard);
        await using var redirectTarget = await redirected.StartAsync(ct);
        await using var external = await StartExternalHttpsAsync(providerCert, handshakes, requests, tlsHold,
            redirectTarget.Urls.Single(), ct);
        var publicOrigin = new UriBuilder(external.Urls.Single()) { Host = "localhost" }.Uri;
        var privateBackend = new Capture(Standard)
        {
            Write = context => context.Request.Method == HttpMethods.Get
                ? context.Response.WriteAsync("{\"data\":[{\"id\":\"private-model\"}]}", context.RequestAborted)
                : context.Response.WriteAsync(Standard, context.RequestAborted),
        };
        await using var local = await privateBackend.StartAsync(ct);
        await using var authority = new ExternalCommercialAuthority(Path.Combine(directory, "authority.sock"), authorityCert);
        var ingress = ReserveLocalUri();
        var toml = FormattableString.Invariant($"""
            owned_private_policy = true
            listen = "{ingress.AbsoluteUri}"
            auto_switch = false
            """) + "\n" + CommercialHeaders(MeteredDeclaration(publicOrigin), RequiredHeaderTable) + """

            [commercial_provider.fixture.limits]
            account_limit = 1
            """ + MeteredDeclaration(publicOrigin, "alias", "copy", root: false)
                .Replace("request_id = \"requested\"", "request_id = \"requested-copy\"", StringComparison.Ordinal) +
            MeteredDeclaration(new(external.Urls.Single()), "wrong-host", "wrong-tls", "wrong-account", root: false) +
            PrivateEngine(new(local.Urls.Single()), "private-model");
        var config = RouterConfigLoader.Load(toml);
        SubscriptionPlan[]? plans = subscription ? [SubscriptionPlanFor(config)] : null;
        var configuration = Path.Combine(directory, "router.toml");
        await WriteProtectedAsync(configuration, Encoding.UTF8.GetBytes(toml), ct);
        var privateEngine = config.Engines["private"];
        var bindingKey = RandomNumberGenerator.GetBytes(32);
        string paidGroup;
        string privateGroup;
        using (var store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(Path.Combine(directory, "policy"), authority.Policy,
            authority.Groups, initialize: true, ct))
        {
            var paid = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(new(payingOwner, paidPermissions, newRootIntent: "paid-root"), null, true, ct));
            var privateOnly = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(new(privateOwner, OwnedInferencePermission.Inference,
                newRootIntent: "private-root", allow: ["private"]), null, true, ct));
            paidGroup = paid.Group;
            privateGroup = privateOnly.Group;
            var tariffs = config.CommercialProviders.Values.Select(static provider => new CommercialTariff(provider,
                "max_completion_tokens", 1024, 2, 12, 16, 2, 3)).ToArray();
            CommercialBudget[] budgets = [
                new("budget", new(CommercialScopeKind.Account, "example"), 100),
                new("wrong-tls-budget", new(CommercialScopeKind.Account, "wrong-account"), 30),
            ];
            authority.Enrollment = new CommercialSpendEnrollment(store, paid, "fixture-period", bindingKey, tariffs, budgets,
                config.CommercialProviders.Values, enrolledHttps: true, subscriptions: plans).Stamp;
            var announced = new CommercialServerEnrollment(1, authority.Domain, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(toml))),
                new(authority.Endpoint, authorityCert.GetCertHashString(HashAlgorithmName.SHA256), 10_000),
                payingOwner, paidGroup, "fixture-period", bindingKey,
                [
                    new(HashProof(paidProof), payingOwner, paidGroup, paidPermissions, null, null),
                    new(HashProof(paidReadProof), payingOwner, paidGroup, OwnedInferencePermission.Read, null, null),
                    new(HashProof(paidInferenceProof), payingOwner, paidGroup, OwnedInferencePermission.Inference, null, null),
                    new(HashProof(privateProof), privateOwner, privateGroup, OwnedInferencePermission.Inference | OwnedInferencePermission.Read, ["private"], null),
                    .. subscription ? new ProtectedCallerEnrollment[]
                    {
                        new(HashProof(overflowProof), payingOwner, paidGroup, paidPermissions | OwnedInferencePermission.CommercialOverflow, null, null),
                    } : [],
                ],
                [new("private", privateEngine.Endpoint.AbsoluteUri, privateEngine.ModelsEndpoint, EngineRuntime.ServingProbePath(privateEngine),
                    PrivateDestinationCapability.Chat | PrivateDestinationCapability.Text)],
                [.. tariffs.Select(tariff => new CommercialRouteEnrollment(tariff.Provider.Name, tariff.Provider.ChatUri.AbsoluteUri,
                    ["127.0.0.1"], tariff.OutputCapField, tariff.MaxProjectedBytes, tariff.InputTokensPerByte, tariff.InputTemplateTokens,
                    tariff.MaxOutputTokens, tariff.MaximumCacheMicroUsd, tariff.MaximumFeesMicroUsd, root.RawData))], budgets, [], plans);
            var manifest = JsonSerializer.SerializeToUtf8Bytes(announced, CommercialServerJson.Default.CommercialServerEnrollment);
            authority.Manifest = Convert.ToHexString(SHA256.HashData(manifest));
            await WriteProtectedAsync(Path.Combine(directory, "commercial.json"), manifest, ct);
        }

        await SetEpochsAsync(1);
        await using (var plain = ServingChild.Start(["serve", "--foreground", "--config", configuration]))
        {
            Assert.NotEqual(0, await plain.ExitAsync(ct));
            Assert.Empty(handshakes);
            Assert.Equal(0, authority.CredentialReads);
        }
        using var paidClient = ScopedClient(ingress, paidProof, paidGroup);
        using var privateClient = ScopedClient(ingress, privateProof, privateGroup);
        if (subscription)
        {
            using var overflow = ScopedClient(ingress, overflowProof, paidGroup);
            await RunProtectedSubscriptionAsync(directory, authority, paidClient, privateClient, overflow, tlsHold, handshakes, requests, ct);
            return;
        }
        CommercialSpendReceipt later;
        await using (var child = ServingChild.Start(["serve", "--commercial-authority", directory]))
        {
            await child.AwaitHealthAsync(paidClient, ct);
            await using (var contender = ServingChild.Start(["serve", "--commercial-authority", directory]))
                Assert.Equal(1, await contender.ExitAsync(ct));
            using var forged = ScopedClient(ingress, new string('c', 43), paidGroup);
            using var forgery = await SendMeteredAsync(forged, "public", ct);
            Assert.Equal(HttpStatusCode.Forbidden, forgery.StatusCode);
            using var privateProbe = await SendMeteredAsync(privateClient, "public", ct);
            Assert.Equal(HttpStatusCode.Forbidden, privateProbe.StatusCode);
            foreach (var payload in new[] { PrivatePiChatSamples.Initial("public"), PrivatePiChatSamples.Summary("public"),
                PrivatePiChatSamples.ContinuousUsageOnly("public") })
            {
                using var deniedPi = await SendMeteredAsync(paidClient, "public", payload, ct);
                Assert.Equal(HttpStatusCode.Forbidden, deniedPi.StatusCode);
                Assert.Contains("\"code\":\"policy_route_denied\"", await deniedPi.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
                Assert.False(deniedPi.Headers.Contains("X-Inference-Ticket"));
            }
            Assert.Equal(0, authority.CredentialReads);
            Assert.Empty(handshakes);
            Assert.Empty(requests);

            paidClient.DefaultRequestHeaders.Add("X-Inference-Thread", "fixture-private-thread");
            paidClient.DefaultRequestHeaders.TryAddWithoutValidation("isoquant-zdr", "caller-value");
            var paidRequest = SendMeteredAsync(paidClient, "public", ct);
            try
            {
                if (await Task.WhenAny(authority.AccountCommitEntered.Task, paidRequest).WaitAsync(ct) == paidRequest)
                {
                    using var unexpected = await paidRequest;
                    Assert.Fail(await unexpected.Content.ReadAsStringAsync(ct));
                }
                Assert.Empty(handshakes);
                using var localRequest = await SendMeteredAsync(privateClient, "private-model", ct);
                Assert.Equal(HttpStatusCode.OK, localRequest.StatusCode);
                var localTicket = await TicketAsync(privateClient, localRequest, ct);
                Assert.Equal("private", localTicket.GetProperty("DestinationTrust").GetString());
                Assert.Equal("local", localTicket.GetProperty("InferenceCost").GetProperty("Kind").GetString());
                Assert.Equal(0m, localTicket.GetProperty("InferenceCost").GetProperty("Amount").GetDecimal());
                using var smallDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                smallDeadline.CancelAfter(TimeSpan.FromMilliseconds(100));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendMeteredAsync(paidClient, "copy", smallDeadline.Token));
                Assert.Equal(1, authority.CredentialReads);
                Assert.Empty(requests);
            }
            finally { authority.ReleaseAccountCommit.TrySetResult(); }
            using var completed = await paidRequest;
            Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
            Assert.Equal(Standard, await completed.Content.ReadAsStringAsync(ct));
            var ticket = await TicketAsync(paidClient, completed, ct);
            Assert.Equal("commercial", ticket.GetProperty("DestinationTrust").GetString());
            Assert.True(ticket.GetProperty("CommercialMayHaveSent").GetBoolean());
            Assert.Equal(MeteredMaximum, ticket.GetProperty("CommercialLiability").GetProperty("MaximumMicroUsd").GetInt64());
            var cost = ticket.GetProperty("InferenceCost");
            Assert.Equal("unknown", cost.GetProperty("Kind").GetString());
            Assert.False(cost.TryGetProperty("Amount", out _));
            Assert.Equal(ticket.GetProperty("CommercialLiability").GetProperty("Attempt").GetGuid().ToString("N"),
                cost.GetProperty("Attempt").GetString());
            using var reader = ScopedClient(ingress, paidReadProof, paidGroup);
            var exact = await TicketAsync(reader, completed, ct);
            Assert.Equal(ticket.GetProperty("Id").GetString(), exact.GetProperty("Id").GetString());
            Assert.Equal("fixture-private-thread", exact.GetProperty("ThreadId").GetString());
            Assert.Equal(cost.GetRawText(), exact.GetProperty("InferenceCost").GetRawText());
            var path = "/admin/tickets/" + ticket.GetProperty("Id").GetString();
            using var crossScope = await privateClient.GetAsync(path, ct);
            Assert.Equal(HttpStatusCode.NotFound, crossScope.StatusCode);
            using var wrongGroup = ScopedClient(ingress, paidReadProof, privateGroup);
            using var rejectedGroup = await wrongGroup.GetAsync(path, ct);
            Assert.Equal(HttpStatusCode.Forbidden, rejectedGroup.StatusCode);
            using var inferenceOnly = ScopedClient(ingress, paidInferenceProof, paidGroup);
            using var rejectedReader = await inferenceOnly.GetAsync(path, ct);
            Assert.Equal(HttpStatusCode.Forbidden, rejectedReader.StatusCode);
            using var secondAlias = await SendMeteredAsync(paidClient, "copy", ct);
            Assert.Equal(HttpStatusCode.OK, secondAlias.StatusCode);
            Assert.Equal(2, handshakes.Count);
            Assert.Equal(2, requests.Count);
            Assert.Equal("required", Assert.Single(requests.First().InferenceHeader!));
            Assert.Empty(requests.Last().InferenceHeader!);
            Assert.All(handshakes, host => Assert.Equal("localhost", host));
            Assert.Equal(["requested", "requested-copy"], requests.Select(static request => ExtractString(request.Body, "model")));
            Assert.Equal(
                [Projection("requested"), Projection("requested-copy")],
                requests.Select(static request => request.Body));
            Assert.All(requests, static incoming =>
            {
                Assert.Equal("/v1/chat/completions", incoming.Path);
                Assert.Equal("application/json", incoming.ContentType);
                Assert.Equal("Bearer external-fixture-token", incoming.Authorization);
                Assert.Empty(incoming.PrivateHeader);
                Assert.Contains("\"max_completion_tokens\":10", incoming.Body, StringComparison.Ordinal);
                Assert.Contains("\"allow_fallback\":false", incoming.Body, StringComparison.Ordinal);
            });
            using var invalidTls = await SendMeteredAsync(paidClient, "wrong-tls", ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, invalidTls.StatusCode);
            Assert.Equal(3, handshakes.Count);
            Assert.Equal(2, requests.Count);

            tlsHold.Next();
            var revoking = SendMeteredAsync(paidClient, "public", ct);
            try
            {
                await tlsHold.Entered.Task.WaitAsync(ct);
                Assert.Equal(4, handshakes.Count);
                Assert.Equal(2, requests.Count);
                await authority.ChangeCredentialsAsync([], ct);
            }
            finally { tlsHold.Release.TrySetResult(); }
            using var revokedAtWrite = await revoking.WaitAsync(ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, revokedAtWrite.StatusCode);
            var declinedTicket = await TicketAsync(paidClient, revokedAtWrite, ct);
            Assert.Equal("commercial", declinedTicket.GetProperty("DestinationTrust").GetString());
            Assert.False(declinedTicket.TryGetProperty("CommercialMayHaveSent", out _));
            Assert.Equal("never_sent", declinedTicket.GetProperty("CommercialAttemptState").GetString());
            Assert.Equal(2, requests.Count);
            var credentials = authority.CredentialReads;
            using var revoked = await SendMeteredAsync(paidClient, "public", ct);
            Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
            Assert.Equal(credentials, authority.CredentialReads);
            Assert.Equal(4, handshakes.Count);
            Assert.Equal(2, requests.Count);
            await SetEpochsAsync(2);
            await WaitForStatusAsync(paidClient, status => status.GetProperty("CommercialLiability").GetProperty("HeldAttempts").GetInt32() == 0, ct);
            var anchored = ReadCommercialJournal(directory, "example").Attempts.First(row => row.UpstreamRetired && row.RateKnown);
            later = Receipt(anchored, amount: 0) with { EvidenceId = "external-rate", RateHoldTicks = TimeSpan.FromMilliseconds(900).Ticks };
            authority.Announce(later);
        }
        await WaitUntilAsync(() => !authority.HasWriter, ct);

        await using var recovered = ServingChild.Start(["serve", "--commercial-authority", directory]);
        await recovered.AwaitHealthAsync(paidClient, ct);
        var waiting = SendMeteredAsync(paidClient, "copy", ct);
        var pending = await WaitForStatusAsync(paidClient, status =>
            status.GetProperty("CommercialCapacity").GetProperty("UncertainRateScopes").GetInt32() == 1, ct);
        Assert.Equal(2 * MeteredMaximum, pending.GetProperty("CommercialLiability").GetProperty("UnresolvedMicroUsd").GetInt64());
        Assert.False(waiting.IsCompleted);
        Assert.Equal(4, handshakes.Count);
        using var privateStatus = await privateClient.GetAsync("/admin/status", ct);
        Assert.DoesNotContain("CommercialLiability", await privateStatus.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        using var independent = await SendMeteredAsync(privateClient, "private-model", ct);
        Assert.Equal(HttpStatusCode.OK, independent.StatusCode);
        authority.Redeliver(later);
        await WaitUntilAsync(() => authority.PendingRates == 0, ct);
        using var authorized = await waiting.WaitAsync(ct);
        Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
        Assert.Equal(3, requests.Count);
        Assert.Equal(5, handshakes.Count);
        var redirectedPrompt = MeteredBody("public").Replace("fixture-only prompt", "controlled redirect", StringComparison.Ordinal);
        using var refusal = await SendMeteredAsync(paidClient, "public", redirectedPrompt, ct);
        Assert.Equal(HttpStatusCode.BadGateway, refusal.StatusCode);
        Assert.Empty(redirected.Requests);
        Assert.Equal(6, handshakes.Count);
        Assert.Equal(4, requests.Count);
        var revision = pending.GetProperty("Policy").GetProperty("Revision").GetInt64();
        using var update = new StringContent(FormattableString.Invariant(
            $$"""{"operation":"private-now","expectedRevision":{{revision}},"sensitive":true}"""), Encoding.UTF8, "application/json");
        using var sensitive = await paidClient.PostAsync("/admin/policy/sensitivity", update, ct);
        Assert.Equal(HttpStatusCode.OK, sensitive.StatusCode);
        var beforeDenied = authority.CredentialReads;
        using var denied = await SendMeteredAsync(paidClient, "public", ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var sensitiveLocal = await SendMeteredAsync(paidClient, "private-model", ct);
        Assert.Equal(HttpStatusCode.OK, sensitiveLocal.StatusCode);
        Assert.Equal(beforeDenied, authority.CredentialReads);
        Assert.Equal(6, handshakes.Count);
        Assert.Equal(4, requests.Count);

        Task SetEpochsAsync(long epoch) => authority.ChangeCredentialsAsync(
            [new("fixture", "example", epoch), new("alias", "example", epoch), new("wrong-host", "wrong-account", epoch)], ct);

        static string Projection(string model) => FormattableString.Invariant(
            $$"""{"model":"{{model}}","stream":false,"allow_fallback":false,"max_completion_tokens":10,"messages":[{"role":"user","content":"fixture-only prompt"}]}""");
    }

    private static string ExtractString(string json, string property)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty(property).GetString()!;
    }

    internal static CommercialSpendSnapshot ReadCommercialJournal(string directory, string account) =>
        JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(directory,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(account))))), CommercialSpendJson.Default.CommercialSpendSnapshot)!;

    private static string HashProof(string proof) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(proof)));

    [SupportedOSPlatform("linux")]
    private static async Task WriteProtectedAsync(string path, byte[] data, CancellationToken ct)
    {
        await File.WriteAllBytesAsync(path, data, ct);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static Uri ReserveLocalUri()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new UriBuilder("http", IPAddress.Loopback.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port).Uri;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "HttpClient takes ownership of the fixture handler and disposes it with the client.")]
    private static HttpClient ScopedClient(Uri ingress, string proof, string group)
    {
        var client = new HttpClient(DirectHandler()) { BaseAddress = ingress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", proof);
        client.DefaultRequestHeaders.Add("X-Inference-Policy-Group", group);
        return client;
    }

    private static async Task<JsonElement> WaitForStatusAsync(HttpClient client, Func<JsonElement, bool> ready, CancellationToken ct)
    {
        while (true)
        {
            using var response = await client.GetAsync("/admin/status", ct);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            if (ready(body.RootElement)) return body.RootElement.Clone();
            await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
        }
    }

    internal static X509Certificate2 CreateExternalRoot()
    {
        using var key = RSA.Create(2048);
        var root = new CertificateRequest("CN=Controlled Commercial Test Root", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        root.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        return root.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(2));
    }

    internal static X509Certificate2 CreateExternalLeaf(X509Certificate2 root, string host)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        using var leaf = request.Create(root, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(16));
        return leaf.CopyWithPrivateKey(key);
    }

    private static async Task<WebApplication> StartExternalHttpsAsync(X509Certificate2 server, ConcurrentQueue<string> handshakes,
        ConcurrentQueue<Captured> requests, ExternalTlsHold hold, string redirectTarget, CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            endpoint => endpoint.UseHttps(new TlsHandshakeCallbackOptions
            {
                OnConnection = async context =>
                {
                    handshakes.Enqueue(context.ClientHelloInfo.ServerName ?? string.Empty);
                    await hold.ObserveAsync(ct);
                    return new SslServerAuthenticationOptions { ServerCertificate = server };
                },
            })));
        var app = builder.Build();
        app.Run(async context =>
        {
            using var body = new StreamReader(context.Request.Body);
            var content = await body.ReadToEndAsync(context.RequestAborted);
            requests.Enqueue(new(context.Request.Path.Value!, context.Request.Headers.Authorization.ToString(), context.Request.ContentType!,
                context.Request.Headers["X-Inference-Thread"].ToString() + context.Request.Headers["X-Inference-Policy-Group"].ToString(),
                content, context.Request.Headers[PolicyHeader].ToArray()));
            if (content.Contains("controlled redirect", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
                context.Response.Headers.Location = redirectTarget;
                return;
            }
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(Standard, context.RequestAborted);
        });
        try { await app.StartAsync(ct); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private sealed class ExternalTlsHold
    {
        private int _next;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Next() => Interlocked.Exchange(ref _next, 1);
        internal async Task ObserveAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _next, 0) == 0) return;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
        }
    }

    private sealed class ServingChild : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly Task<string> _output;
        private readonly Task<string> _error;

        private ServingChild(Process process)
        {
            _process = process;
            _output = process.StandardOutput.ReadToEndAsync();
            _error = process.StandardError.ReadToEndAsync();
        }

        internal static ServingChild Start(string[] arguments)
        {
            var native = Environment.GetEnvironmentVariable("AIR_COMMERCIAL_TEST_NATIVE");
            var info = new ProcessStartInfo(native ?? "dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            if (native is null) info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "air.dll"));
            foreach (var argument in arguments) info.ArgumentList.Add(argument);
            return new(Process.Start(info) ?? throw new InvalidOperationException("The serving executable could not start."));
        }

        internal async Task AwaitHealthAsync(HttpClient client, CancellationToken ct)
        {
            while (!_process.HasExited)
            {
                try
                {
                    using var response = await client.GetAsync("/healthz", ct);
                    if (response.IsSuccessStatusCode) return;
                }
                catch (HttpRequestException) { }
                await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
            }
            Assert.Fail(await _error + await _output);
        }

        internal async Task<int> ExitAsync(CancellationToken ct)
        {
            await _process.WaitForExitAsync(ct);
            return _process.ExitCode;
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
            await Task.WhenAll(_output, _error);
            _process.Dispose();
        }
    }
}
