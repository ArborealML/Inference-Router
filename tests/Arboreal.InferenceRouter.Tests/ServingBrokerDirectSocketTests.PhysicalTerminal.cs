using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class ServingBrokerDirectSocketTests
{
    private static readonly HealthProbeDefinition PhysicalTerminalProps = new()
    {
        Path = "/props",
        ContextPath = "default_generation_settings.n_ctx",
    };

    [Theory]
    [InlineData(8_192, "{\"default_generation_settings\":{\"n_ctx\":8192},\"total_slots\":1}", true)]
    [InlineData(16_384, "{\"default_generation_settings\":{\"n_ctx\":16384},\"total_slots\":1}", true)]
    [InlineData(8_192, "{\"default_generation_settings\":{\"n_ctx\":16384},\"total_slots\":1}", false)]
    [InlineData(8_192, "{\"default_generation_settings\":{\"n_ctx\":8192},\"total_slots\":2}", false)]
    [InlineData(8_192, "{\"n_ctx\":8192,\"total_slots\":1}", false)]
    [InlineData(8_192, "{\"default_generation_settings\":{\"n_ctx\":8192}}", false)]
    public void QualificationStateRequiresExactContextAndOneSlot(long context, string reply, bool matches)
    {
        var engine = new EngineDefinition { Name = "disposable", Endpoint = new("http://127.0.0.1/v1/"), Health = PhysicalTerminalProps };
        var profile = new ServingBackendProfile("model", "disposable", context, 1);
        Assert.Equal(matches, CommissionedServingProbeValidation.Matches(engine, profile, ServingBrokerUseKind.State, Encoding.UTF8.GetBytes(reply)));
    }

    [Theory]
    [InlineData("{}", 120_000)]
    [InlineData("{\"OperationTimeoutMs\":900000}", 900_000)]
    public void QualificationWitnessParsesOptionalOperationBudget(string witness, int operationTimeoutMs)
    {
        var settings = Assert.IsType<PhysicalTerminalSettings>(JsonSerializer.Deserialize(witness, PhysicalTerminalJson.Default.PhysicalTerminalSettings));
        Assert.Equal(operationTimeoutMs, settings.OperationTimeoutMs);
    }

    [PhysicalTerminalFact]
    public async Task PhysicalBrokerAcceptsMeasuredNativeTerminal()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        Assert.Equal(0U, HeadReadV1Tests.EffectiveUid());
        using var lifetime = new CancellationTokenSource();
        var ct = lifetime.Token;
        var settingsPath = Environment.GetEnvironmentVariable("AIR_PHYSICAL_TERMINAL_BOOTSTRAP") ?? throw new InvalidOperationException();
        var settings = Assert.IsType<PhysicalTerminalSettings>(JsonSerializer.Deserialize(await File.ReadAllBytesAsync(settingsPath, ct),
            PhysicalTerminalJson.Default.PhysicalTerminalSettings));
        Assert.True(settings.Mode is "baseline" or "baseline-buffered" or "native-held" or "fd-held" or "cancel" or
            "prefill-cancel" or "retirement-held" or "bad-worker" or "lost-proof");
        Assert.True(Path.IsPathFullyQualified(settings.ControlDirectory) && Path.IsPathFullyQualified(settings.TerminalSocket));
        Assert.True(settings.Backend.Listener.Bound.Address is "127.0.0.1" or "0.0.0.0");
        Assert.True(settings.Context > 0);
        Assert.True(settings.OperationTimeoutMs > 0);
        var operationTimeout = TimeSpan.FromMilliseconds(settings.OperationTimeoutMs);
        Assert.NotEqual(0U, settings.BackendUid);
        Assert.False(File.Exists(settings.TerminalSocket));
        var gate = settings.Mode switch
        {
            "cancel" => "native-held",
            "prefill-cancel" => "prefill-held",
            _ => settings.Mode,
        };
        var hasGate = settings.Mode is "native-held" or "fd-held" or "cancel" or "prefill-cancel";
        var rejectProof = settings.Mode is "bad-worker" or "lost-proof";
        if (hasGate || rejectProof)
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(settings.ControlDirectory));
            await File.WriteAllBytesAsync(Path.Combine(settings.ControlDirectory, gate + ".arm"), [], ct);
        }

        var binding = FixtureBinding(Path.Combine(settings.ControlDirectory, "physical-qualification"));
        var epoch = Guid.NewGuid();
        var initial = new ServingBrokerRecord(ServingBrokerRecord.CurrentFormat, binding.Scope, 0, null, epoch, binding,
            Open: false, Close: null, []);
        var record = JsonSerializer.SerializeToUtf8Bytes(initial, ServingBrokerRecordJsonContext.Default.ServingBrokerRecord);
        var frame = new byte[sizeof(int) + record.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, record.Length);
        record.CopyTo(frame, sizeof(int));
        var stateDirectory = Directory.CreateDirectory(binding.Scope.AuthorityDirectory).FullName;
        await File.WriteAllBytesAsync(Path.Combine(stateDirectory, ServingBrokerFileStore.RecordsName), frame, ct);
        await File.WriteAllBytesAsync(Path.Combine(stateDirectory, ServingBrokerFileStore.FenceName), [], ct);
        var anchor = new Anchor(new(binding.Scope, 0, Convert.ToHexString(SHA256.HashData(record))));
        var store = ServingBrokerFileStore.OpenWriter(binding.Scope, anchor);
        var read = ServingBrokerFileStore.OpenSnapshotReader(binding.Scope, anchor);
        var ledger = new ServingBrokerLedger(binding.Scope, epoch, store);
        var writer = Assert.IsType<Guid>(ledger.BeginInitialProof(binding, observedOpen: false));
        var witness = settings.Backend;
        var backendAddress = new ServingHostAddress("127.0.0.1", witness.Listener.Bound.Port);
        var exclusion = new ServingHostExclusion(ServingBrokerIssuer.ServingIdentity(binding), witness.Namespace, witness.Handler,
            witness.Worker, backendAddress, witness.Listener, 1, new string('A', 64));
        using var pins = CommissionedServingPins.TryOpen(exclusion);
        Assert.NotNull(pins);
        var terminal = new ServingNativeTerminalSource(ledger, () => exclusion, settings.BackendUid);
        Task<ServingHostTerminalProof?>? incumbentReceipt = null;
        Guid heldUse = default;
        var evidence = new LinuxServingHostSocketEvidence(pins.Handler, pins.Worker, exclusion, () => exclusion, async (socket, token) =>
        {
            if (socket.Request.UseId == heldUse && incumbentReceipt is { } receipt)
                return await receipt.WaitAsync(token);
            return await terminal.ReadTerminalAsync(socket, token);
        });
        var endpoint = new ServingBackendEndpoint(backendAddress, pins.NamespaceHandle, witness.Namespace,
            witness.Handler, witness.Worker, new(settings.Model, settings.Profile, settings.Context, 1), evidence);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(settings.TerminalSocket));
        File.SetUnixFileMode(settings.TerminalSocket, UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
        listener.Listen(8);
        var receiving = terminal.RunAsync(listener, ct);
        var logical = new UriBuilder(Uri.UriSchemeHttp, backendAddress.Address, backendAddress.Port).Uri;
        var generation = new ServingBrokerIssuer(ledger, binding, endpoint, new Uri(logical, "v1/"), new Lock(),
            route => route == binding.Route, invocation => invocation.CommissionedWriter == writer, operationTimeout);
        var engine = new EngineDefinition { Name = "physical-fixture", Endpoint = new(logical, "v1/"), Health = PhysicalTerminalProps };
        var credential = VerifiedDispatchCredential.Capture(engine, null, 1);
        try
        {
            var probe = Guid.NewGuid();
            using (var readiness = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readiness.CancelAfter(TimeSpan.FromSeconds(20));
                await ReadProbeAsync(ServingBrokerUseKind.Models, "v1/models", probe, readiness.Token);
                await ReadProbeAsync(ServingBrokerUseKind.State, PhysicalTerminalProps.Path, probe, readiness.Token);
            }
            Assert.True(ledger.TryDelegateOpen(binding, probe));

            var incumbent = NewInvocation(1);
            var successor = NewInvocation(2);
            var streaming = settings.Mode != "baseline-buffered";
            var prefill = settings.Mode == "prefill-cancel";
            var prefillText = prefill ? string.Concat(Enumerable.Repeat(" A separate input token.", 1_200)) : "";
            var incumbentBody = Body("Incumbent" + prefillText, streaming);
            var successorBody = Body("Successor", streaming);
            using var originalDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            originalDeadline.CancelAfter(operationTimeout);
            var originalCt = originalDeadline.Token;
            var first = Assert.IsType<VerifiedInstanceGrant>((await generation.CheckoutVerifiedAsync(incumbent, originalCt)).Grant);
            var firstPermit = generation.TryAuthorizeFirstWrite(first);
            Assert.NotNull(firstPermit);
            var incumbentUse = Assert.Single(Read().Record.Uses, row => row.Invocation == incumbent);
            var accepted = Assert.IsType<ServingHostAcceptedSocket>(incumbentUse.Accepted);
            heldUse = incumbentUse.Id;
            var key = Convert.ToHexStringLower(incumbentUse.Id.ToByteArray());
            var marker = Path.Combine(settings.ControlDirectory, key + "." + gate);
            var checkedStage = Path.Combine(settings.ControlDirectory, key + ".native-checked");
            var prefix = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(originalCt);
            var cancel = settings.Mode is "cancel" or "prefill-cancel";
            var initialResponse = ReadApplicationAsync(first, incumbentBody, prefix, streaming, settings.Mode, caller.Token);
            if (prefill)
            {
                await WaitUntilAsync(() => File.Exists(marker) || initialResponse.IsCompleted, originalCt);
                Assert.False(prefix.Task.IsCompleted);
                Assert.False(initialResponse.IsCompleted);
            }
            else if (await Task.WhenAny(prefix.Task, initialResponse).WaitAsync(originalCt) == initialResponse) await initialResponse;
            incumbentReceipt = terminal.ReadTerminalAsync(accepted, originalCt).AsTask();
            Task? retiring = null;
            if (cancel)
            {
                await caller.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initialResponse);
                retiring = first.CloseAsync().AsTask();
            }
            if (settings.Mode == "fd-held")
            {
                await initialResponse;
                retiring = first.CloseAsync().AsTask();
                Assert.NotNull(await incumbentReceipt.WaitAsync(originalCt));
            }

            var before = Read().Record.Revision;
            if (rejectProof)
            {
                await initialResponse;
                await WaitUntilAsync(() => File.Exists(marker) && File.Exists(checkedStage), originalCt);
                var expectedStart = settings.Mode == "bad-worker" ? witness.Worker.StartTicks + 1 : witness.Worker.StartTicks;
                Assert.Equal(expectedStart.ToString(CultureInfo.InvariantCulture), (await File.ReadAllTextAsync(marker, originalCt)).Trim());
                Assert.Null(await incumbentReceipt.WaitAsync(originalCt));
                await Assert.ThrowsAsync<IOException>(() => first.CloseAsync().AsTask().WaitAsync(originalCt));
                await Assert.ThrowsAsync<IOException>(() => firstPermit.DisposeAsync().AsTask());
                await WaitForImmediateControlAsync(() => !AcceptedFdExists(accepted), originalCt);
                Assert.Equal(before, Read().Record.Revision);
                Assert.Equal(incumbentUse, Assert.Single(Read().Record.Uses, row => row.Invocation == incumbent));
                Assert.Null(ledger.Reserve(binding, ServingBrokerUseKind.Application, successor.Id, successor));
                Assert.Equal(before, Read().Record.Revision);
                Console.WriteLine(FormattableString.Invariant($"mode={settings.Mode} original={incumbent.Id} use={incumbentUse.Id} inode={accepted.AcceptedInode} revision={before} accepted_fd=false proof_rejected=true successor_posts=0"));
                return;
            }
            if (hasGate)
            {
                await WaitUntilAsync(() => File.Exists(marker), originalCt);
                var fdHeld = settings.Mode == "fd-held";
                var markerValue = (await File.ReadAllTextAsync(marker, originalCt)).Trim();
                if (fdHeld)
                    Assert.Equal(accepted.AcceptedInode.ToString(CultureInfo.InvariantCulture), markerValue);
                if (prefill)
                {
                    var cancelled = Path.Combine(settings.ControlDirectory, key + ".prefill-cancelled");
                    await WaitForImmediateControlAsync(() => File.Exists(cancelled), originalCt);
                    Assert.Equal(markerValue, (await File.ReadAllTextAsync(cancelled, originalCt)).Trim());
                }
                if (fdHeld || cancel)
                    await WaitForImmediateControlAsync(() => AcceptedFdExists(accepted) == fdHeld, originalCt);
                Assert.Equal(fdHeld, incumbentReceipt.IsCompleted);
                if (retiring is not null) Assert.False(retiring.IsCompleted);
                Assert.Equal(incumbentUse, Assert.Single(Read().Record.Uses, row => row.Invocation == incumbent));
                Assert.Null(ledger.Reserve(binding, ServingBrokerUseKind.Application, successor.Id, successor));
                Assert.DoesNotContain(Read().Record.Uses, use => use.Invocation == successor);
                Console.WriteLine(FormattableString.Invariant($"mode={settings.Mode} original={incumbent.Id} successor={successor.Id} use={incumbentUse.Id} inode={accepted.AcceptedInode} cookie={accepted.AcceptedCookie} before={before} accepted_fd={AcceptedFdExists(accepted)} proof_received={incumbentReceipt.IsCompletedSuccessfully}"));
                File.Delete(Path.Combine(settings.ControlDirectory, gate + ".arm"));
                await File.WriteAllBytesAsync(marker + ".release", [], originalCt);
                await WaitUntilAsync(() => File.Exists(checkedStage), originalCt);
                var nativeLeg = (await File.ReadAllTextAsync(checkedStage, originalCt)).Trim();
                Assert.NotEmpty(nativeLeg);
                if (!fdHeld) Assert.Equal(markerValue, nativeLeg);
                Console.WriteLine("checked_native_leg=" + nativeLeg);
            }

            if (!cancel) await initialResponse;
            if (settings.Mode == "retirement-held") await ObserveRetirementHoldAsync();
            await (retiring ?? first.CloseAsync().AsTask()).WaitAsync(originalCt);
            await firstPermit.DisposeAsync();
            var after = Read();
            Assert.True(after.Record.Revision > before);
            Assert.False(AcceptedFdExists(accepted));
            var proof = Assert.IsType<ServingHostTerminalProof>(await incumbentReceipt.WaitAsync(originalCt));
            Assert.Equal(accepted, proof.Socket);
            Assert.Equal(ServingHostTerminalKind.WorkTerminal, proof.Kind);
            Assert.DoesNotContain(after.Record.Uses, use => use.Invocation == incumbent);

            using var successorDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            successorDeadline.CancelAfter(operationTimeout);
            var successorCt = successorDeadline.Token;
            var next = Assert.IsType<VerifiedInstanceGrant>((await generation.CheckoutVerifiedAsync(successor, successorCt)).Grant);
            await using var nextPermit = generation.TryAuthorizeFirstWrite(next);
            Assert.NotNull(nextPermit);
            var nextUse = Assert.Single(Read().Record.Uses, row => row.Invocation == successor);
            await ReadApplicationAsync(next, successorBody, new(TaskCreationOptions.RunContinuationsAsynchronously), streaming, "baseline", successorCt);
            await next.CloseAsync().AsTask().WaitAsync(successorCt);
            var final = Read();
            Assert.True(final.Record.Revision > after.Record.Revision);
            Assert.DoesNotContain(final.Record.Uses, use => use.Invocation == successor);
            Assert.Equal(VerifiedCheckoutDisposition.Unknown, (await generation.CheckoutVerifiedAsync(successor, successorCt)).Disposition);
            Assert.Equal(VerifiedCheckoutDisposition.Unknown, (await generation.CheckoutVerifiedAsync(incumbent, successorCt)).Disposition);
            Assert.Equal(final.Digest, Read().Digest);
            Console.WriteLine(FormattableString.Invariant($"controlled_exclusion_and_anchor=true mode={settings.Mode} original={incumbent.Id} original_bytes_sha256={Convert.ToHexString(SHA256.HashData(incumbentBody))} successor={successor.Id} successor_use={nextUse.Id} successor_bytes_sha256={Convert.ToHexString(SHA256.HashData(successorBody))} retired={after.Record.Revision} successor_retired={final.Record.Revision} test_application_sends=2 both_recheckouts_refused=true"));

            async Task ObserveRetirementHoldAsync()
            {
                var pending = new TaskCompletionSource<ServingBrokerHead>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var release = new ManualResetEventSlim();
                anchor.BeforeAdvance = proposed =>
                {
                    pending.SetResult(proposed);
                    if (!release.Wait(TimeSpan.FromSeconds(20), originalCt)) throw new TimeoutException("Retirement authority held too long.");
                };
                retiring = Task.Run(() => first.CloseAsync().AsTask(), originalCt);
                try
                {
                    var proposed = await pending.Task.WaitAsync(originalCt);
                    Assert.Equal(before + 1, proposed.Revision);
                    Assert.NotNull(await incumbentReceipt.WaitAsync(originalCt));
                    Assert.False(AcceptedFdExists(accepted));
                    Assert.False(retiring.IsCompleted);
                    Assert.Equal(before, Read().Record.Revision);
                    Assert.Equal(incumbentUse, Assert.Single(Read().Record.Uses, row => row.Invocation == incumbent));
                    Assert.DoesNotContain(Read().Record.Uses, use => use.Invocation == successor);
                    Console.WriteLine(FormattableString.Invariant($"mode=retirement-held original={incumbent.Id} use={incumbentUse.Id} committed={before} proposed={proposed.Revision} accepted_fd=false proof_received=true"));
                }
                finally
                {
                    anchor.BeforeAdvance = null;
                    release.Set();
                    await retiring.WaitAsync(originalCt);
                }
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            await receiving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        VerifiedInstanceInvocation NewInvocation(long sequence) => new(binding.Route, Guid.NewGuid(), new(logical, "v1/chat/completions"), sequence, writer);

        ServingBrokerSnapshot Read() => Assert.IsType<ServingBrokerSnapshot>(read());

        byte[] Body(string position, bool streaming) => JsonSerializer.SerializeToUtf8Bytes(new PhysicalTerminalBody(
            settings.Model, [new("user", position + ": count from one to ten, one number per word.")], 12, streaming),
            PhysicalTerminalJson.Default.PhysicalTerminalBody);

        async Task ReadProbeAsync(ServingBrokerUseKind kind, string path, Guid exchange, CancellationToken token)
        {
            var reserved = Assert.IsType<ServingBrokerUse>(ledger.Reserve(binding, kind, exchange, invocation: null));
            var issued = Assert.IsType<ServingBrokerUse>(ledger.Issue(reserved));
            await using var connection = await ServingBackendConnection.OpenAsync(endpoint, exclusion.Binding, issued, deadline: null, token);
            var use = Assert.IsType<ServingBrokerUse>(ledger.BindAccepted(issued, connection.Accepted));
            var response = await connection.ReadProbeAsync(new(new(logical, path), ServingBackendConnection.MaxResponse), credential, token);
            if (kind == ServingBrokerUseKind.Models)
            {
                using var doc = JsonDocument.Parse(response);
                Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
                Assert.Contains(doc.RootElement.GetProperty("data").EnumerateArray(), model => model.GetProperty("id").ValueEquals(settings.Model));
            }
            else
            {
                Assert.True(CommissionedServingProbeValidation.Matches(engine, endpoint.Profile, kind, response),
                    FormattableString.Invariant($"Expected /props to report context {endpoint.Profile.Context} and {endpoint.Profile.Slots} slot."));
            }
            var proof = Assert.IsType<ServingHostTerminalProof>(await connection.CloseAndConfirmTerminalAsync(evidence, TimeSpan.FromSeconds(8)));
            Assert.True(ledger.CompleteProbe(use, proof));
            if (kind == ServingBrokerUseKind.State)
                Console.WriteLine(FormattableString.Invariant($"props_use={use.Id} props_context={endpoint.Profile.Context} props_slots={endpoint.Profile.Slots}"));
        }

        static async Task ReadApplicationAsync(VerifiedInstanceGrant grant, byte[] body, TaskCompletionSource firstPayload,
            bool streaming, string mode, CancellationToken token)
        {
            var streamIssued = 0;
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                UseCookies = false,
                ConnectCallback = (_, connectToken) =>
                {
                    connectToken.ThrowIfCancellationRequested();
                    if (Interlocked.Exchange(ref streamIssued, 1) != 0)
                        throw new IOException("The original accepted application socket was already consumed.");
                    return ValueTask.FromResult(grant.ApplicationStream);
                },
            };
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Post, grant.Invocation.LogicalUri)
            {
                Content = new ByteArrayContent(body),
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Content.Headers.ContentType = new("application/json");
            request.Headers.ConnectionClose = true;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            if (!streaming)
            {
                using var buffered = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
                Assert.True(HasSemanticText(buffered.RootElement.GetProperty("choices")[0].GetProperty("message")));
                firstPayload.TrySetResult();
                return;
            }
            using var events = new StreamReader(await response.Content.ReadAsStreamAsync(token));
            var data = new List<string>();
            var sawOutput = false;
            var terminals = 0;
            while (await events.ReadLineAsync(token) is { } line)
            {
                if (line.StartsWith("data:", StringComparison.Ordinal)) data.Add(line[5..].TrimStart());
                if (line.Length != 0 || data.Count == 0) continue;
                var frame = string.Join('\n', data);
                data.Clear();
                Assert.Equal(0, terminals);
                if (frame == "[DONE]")
                {
                    terminals++;
                    if (mode == "fd-held") break;
                    continue;
                }
                using var doc = JsonDocument.Parse(frame);
                Assert.False(doc.RootElement.TryGetProperty("error", out _));
                if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0 ||
                    !choices[0].TryGetProperty("delta", out var delta) || !HasSemanticText(delta)) continue;
                sawOutput = true;
                firstPayload.TrySetResult();
                if (mode == "cancel") await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            Assert.True(sawOutput);
            Assert.Equal(1, terminals);
        }

        static bool HasSemanticText(JsonElement message) => HasText(message, "content") || HasText(message, "reasoning_content");

        static bool HasText(JsonElement message, string name) => message.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(value.GetString());
    }

    private static bool AcceptedFdExists(ServingHostAcceptedSocket socket)
    {
        var link = FormattableString.Invariant($"socket:[{socket.AcceptedInode}]");
        var descriptors = FormattableString.Invariant($"/proc/{socket.Request.Handler.ProcessId}/fd");
        return Directory.EnumerateFileSystemEntries(descriptors).Any(path => new FileInfo(path).LinkTarget == link);
    }

    private static async Task WaitForImmediateControlAsync(Func<bool> check, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        await WaitUntilAsync(check, deadline.Token);
    }

    private static async Task WaitUntilAsync(Func<bool> check, CancellationToken ct)
    {
        while (!check()) await Task.Delay(20, ct);
    }
}

internal sealed record PhysicalTerminalSettings(string Mode, string Model, string Profile, long Context, uint BackendUid,
    string ControlDirectory, string TerminalSocket, HostClosedRouteStagingTests.StockBackendIdentity Backend,
    int OperationTimeoutMs = 120_000);

internal sealed record PhysicalTerminalBody(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("messages")] PhysicalTerminalMessage[] Messages,
    [property: JsonPropertyName("max_tokens")] int MaxTokens,
    [property: JsonPropertyName("stream")] bool Stream);

internal sealed record PhysicalTerminalMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content);

[JsonSerializable(typeof(PhysicalTerminalSettings))]
[JsonSerializable(typeof(PhysicalTerminalBody))]
internal sealed partial class PhysicalTerminalJson : JsonSerializerContext;

public sealed class PhysicalTerminalFactAttribute : FactAttribute
{
    public PhysicalTerminalFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AIR_PHYSICAL_TERMINAL_BOOTSTRAP") is null)
            Skip = "Requires disposable installed native backend and broker socket configuration.";
    }
}
