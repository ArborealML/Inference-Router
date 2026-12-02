using System.Security.Cryptography;
using System.Text.Json;
using Arboreal.InferenceRouter.Server;
using Arboreal.InferenceRouter.Server.Commissioning;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class WorkstationPolicyStateTests
{
    private const string PrivateEngine = "fixture-private";

    [Fact(Timeout = 20000)]
    public async Task CallerActivationAndRootAdvancementShareTheSameAuthorityAndRecoverOnlyProvenRows()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("air-workstation-root-cas-");
        try
        {
            var domain = Guid.NewGuid();
            var grant = Guid.NewGuid();
            var caller = new WorkstationCaller(Guid.NewGuid(), "owner", new(new('1', 64), new('2', 64), new('3', 64), new('4', 64)),
                WorkstationConversationKind.Fresh);
            OwnedPolicyGroup group;
            using (var authority = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: true, ct))
            {
                Assert.True(await authority.BindCallerAsync(caller, ct));
                using var store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(Path.Combine(directory.FullName, "policy"),
                    authority, authority, initialize: true, ct);
                var scope = Assert.IsType<VerifiedInferenceScope>(caller.Scope(caller.Proofs.Bootstrap, PrivateEngine));
                group = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(scope, null, true, ct));
                var evidence = await store.ReadConfirmedRootEvidenceAsync(ct);
                Assert.False(await authority.ConfirmCallerAsync(caller.Session, store.Identity, caller.Owner, group.Group,
                    PrivateEngine, evidence, ct));
                await store.InitializeConfirmedGroupAsync(group, ct);
                Assert.False(await authority.ConfirmCallerAsync(caller.Session, store.Identity, caller.Owner, group.Group,
                    "other-engine", evidence, ct));
                var root = Assert.IsType<OwnedPolicyHead>(await authority.ReadAsync(ct));
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                authority.BeforeCallerBindingCommitForTests = () =>
                {
                    entered.SetResult();
                    return release.Task.WaitAsync(ct);
                };
                var confirm = authority.ConfirmCallerAsync(caller.Session, store.Identity, caller.Owner, group.Group,
                    PrivateEngine, evidence, ct).AsTask();
                try
                {
                    await entered.Task.WaitAsync(ct);
                    var advance = authority.CompareAndCommitAsync(root,
                        root with { Revision = root.Revision + 1, Sha256 = new('f', 64) }, ct).AsTask();
                    Assert.False(advance.IsCompleted);
                    Assert.Null(authority.FindCaller(caller.Proofs.Read)?.Scope(caller.Proofs.Read, PrivateEngine));
                    release.TrySetResult();
                    Assert.True(await confirm);
                    Assert.True(await advance);
                    Assert.Equal(root.Revision, authority.FindCaller(caller.Proofs.Read)?.RootProofRevision);
                    Assert.False(await authority.ConfirmCallerAsync(caller.Session, store.Identity, caller.Owner, group.Group,
                        PrivateEngine, evidence, ct));
                }
                finally { release.TrySetResult(); }
            }

            var priorUnproved = new WorkstationCallerState(domain, [caller with { Group = group.Group }]);
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "policy-callers.json"),
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(priorUnproved, WorkstationPolicyStateJson.Default.WorkstationCallerState), ct);
            await Assert.ThrowsAnyAsync<IOException>(() => WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, false, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(Timeout = 20000)]
    public async Task PinnedWorkstationWriterUsesAuthoritySocketForScopesAndApprovedOperations()
    {
        if (!OperatingSystem.IsLinux() || !OperationHeadLinux.Supported || OperationHeadLinux.EffectiveUid() == 0) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("air-workstation-wire-");
        try
        {
            var runtime = Directory.CreateDirectory(Path.Combine(directory.FullName, "run"));
            var durable = Directory.CreateDirectory(Path.Combine(directory.FullName, "state"));
            File.SetUnixFileMode(runtime.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(durable.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var ca = DirectChatTransportTests.CreateExternalRoot();
            using var authorityIdentity = DirectChatTransportTests.CreateExternalLeaf(ca, "fixture-authority");
            using var writerIdentity = DirectChatTransportTests.CreateExternalLeaf(ca, "fixture-writer");
            using var wrongIdentity = DirectChatTransportTests.CreateExternalLeaf(ca, "fixture-other");
            var enrollment = new WorkstationPolicyEnrollment(1, Guid.NewGuid(), "owner", PrivateEngine, new('A', 64),
                writerIdentity.GetCertHashString(HashAlgorithmName.SHA256), Guid.NewGuid(), runtime.FullName, 1000);
            Assert.True(enrollment.IsValid());
            var peer = new CommercialAuthorityPeer(Path.Combine(runtime.FullName, WorkstationPolicyService.SocketName),
                authorityIdentity.GetCertHashString(HashAlgorithmName.SHA256), enrollment.LeaseMs);
            using var state = await WorkstationPolicyState.OpenAsync(durable.FullName, enrollment.Domain,
                enrollment.HumanLoweringGrant, initialize: true, ct);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstAttempt = new TaskCompletionSource<CommercialSensitivityCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
            var refusedAck = new TaskCompletionSource<CommercialSensitivityApplied>(TaskCreationOptions.RunContinuationsAsynchronously);
            var committedWithoutReply = new TaskCompletionSource<CommercialSensitivityApplied>(TaskCreationOptions.RunContinuationsAsynchronously);
            var otherCommitted = new TaskCompletionSource<CommercialSensitivityApplied>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new ReadinessDeadlineTests.ManualClock();
            var service = new WorkstationPolicyService(enrollment, state, clock)
            {
                RefuseAcknowledgmentForTests = applied => applied.Command.Operation == "lower" &&
                    state.ReadLowerings().Any(row => row.Intent.Group == applied.Command.Group && row.AppliedRevision == applied.Revision) &&
                    refusedAck.TrySetResult(applied),
                DropAcknowledgmentReplyForTests = applied =>
                {
                    if (applied.Command.Operation == "lower") return committedWithoutReply.TrySetResult(applied);
                    otherCommitted.TrySetResult(applied);
                    return false;
                },
            };
            var server = service.ServeAsync(authorityIdentity, ct, () => ready.SetResult());
            try
            {
                await ready.Task.WaitAsync(ct);
                await Assert.ThrowsAnyAsync<Exception>(() => OpenAsync(wrongIdentity));
                var caller = new WorkstationCaller(Guid.NewGuid(), enrollment.Owner, new(new('1', 64), new('2', 64), new('3', 64), new('4', 64)),
                    WorkstationConversationKind.Fresh);
                Assert.True(await state.BindCallerAsync(caller, ct));
                var authority = await OpenAsync(writerIdentity);
                try
                {
                    Assert.Null(await authority.VerifyWorkstationCallerAsync(caller.Proofs.Read, ct));
                    var early = Assert.IsType<VerifiedInferenceScope>(await authority.VerifyWorkstationCallerAsync(caller.Proofs.Bootstrap, ct));
                    Assert.True(early.Permits(OwnedInferencePermission.CreateRoot));
                    Assert.Equal(PrivateEngine, Assert.Single(early.Allow ?? []));
                    using var policy = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(Path.Combine(directory.FullName, "policy"),
                        authority, authority, initialize: true, ct);
                    policy.BindWriterFence(() => authority.IsCurrent, authority.TryConsumeWriter);
                    var unbound = Assert.IsType<OwnedPolicyGroup>(await policy.ResolveAsync(new(enrollment.Owner,
                        OwnedInferencePermission.Read, newRootIntent: "other-conversation"), null, true, ct));
                    var group = Assert.IsType<OwnedPolicyGroup>(await policy.ResolveAsync(early, null, true, ct));
                    var evidence = await policy.ReadConfirmedRootEvidenceAsync(ct);
                    Assert.False(await authority.ConfirmWorkstationCallerAsync(caller.Session, policy.Identity, group.Owner, unbound.Group,
                        evidence, ct));
                    Assert.Null(await authority.VerifyWorkstationCallerAsync(caller.Proofs.Read, ct));
                    await policy.InitializeConfirmedGroupAsync(group, ct);
                    Assert.True(await authority.ConfirmWorkstationCallerAsync(caller.Session, policy.Identity, group.Owner, group.Group,
                        evidence, ct));
                    var read = Assert.IsType<VerifiedInferenceScope>(await authority.VerifyWorkstationCallerAsync(caller.Proofs.Read, ct));
                    Assert.Equal(group.Group, read.ExistingGroup);
                    Assert.False(read.Permits(OwnedInferencePermission.EscalateSensitivity));
                    Assert.Equal(PrivateEngine, Assert.Single(read.Allow ?? []));
                    var raised = await policy.EscalateAsync(group, "raise", group.Revision, ct);
                    var intent = new CommercialSensitivityIntent(policy.Identity, enrollment.HumanLoweringGrant, group.Owner, group.Group,
                        "lower", raised.Revision, Sensitive: false);
                    Assert.True(await authority.RequestSensitivityLoweringAsync(intent, ct));
                    var userProof = "Bearer " + new string('u', 43);
                    var other = new WorkstationCaller(Guid.NewGuid(), enrollment.Owner,
                        new(new('5', 64), new('6', 64), new('7', 64), new('8', 64), ProtectedCallerVerifier.ProofDigest(userProof)), WorkstationConversationKind.Legacy);
                    Assert.True(await state.BindCallerAsync(other, ct));
                    var otherBootstrap = Assert.IsType<VerifiedInferenceScope>(
                        await authority.VerifyWorkstationCallerAsync(other.Proofs.Bootstrap, ct));
                    var otherGroup = Assert.IsType<OwnedPolicyGroup>(await policy.ResolveAsync(otherBootstrap, null, true, ct));
                    await policy.InitializeConfirmedGroupAsync(otherGroup, ct);
                    Assert.True(await authority.ConfirmWorkstationCallerAsync(other.Session, policy.Identity, otherGroup.Owner, otherGroup.Group,
                        await policy.ReadConfirmedRootEvidenceAsync(ct), ct));
                    var otherIntent = intent with
                    {
                        Group = otherGroup.Group, Operation = "lower-other", ExpectedRevision = otherGroup.Revision,
                    };


                    var endpoint = new Uri("http://127.0.0.1:1/v1");
                    var destination = new PrivateDestinationEnrollment(PrivateEngine, endpoint, "/models", "/props", PrivateDestinationCapability.Chat);
                    var binding = new WorkstationWriterEnrollment(1, enrollment.Domain, enrollment.Owner, Path.Combine(directory.FullName, "router.toml"),
                        new('B', 64), peer, enrollment.HumanLoweringGrant, new("127.0.0.1", 8322), destination, "fixture-model");
                    var config = new RouterConfig
                    {
                        OwnedPrivatePolicy = true,
                        Engines = new Dictionary<string, EngineDefinition>(StringComparer.Ordinal)
                        {
                            [PrivateEngine] = new() { Name = PrivateEngine, Kind = EngineKind.OpenAiCompatible, Endpoint = endpoint },
                        },
                    };
                    await using var router = new RouterCore(config, null, null, TimeProvider.System,
                        ownedPolicy: new OwnedPrivatePolicy(policy, [destination]));
                    using var writerStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    int attempts = 0, obsoleteAttempts = 0;
                    var controls = WorkstationPolicyWriter.ApplyLoweringAsync(binding, policy, router, authority, writerStop.Token, command =>
                    {
                        if (command.Operation == "lower-obsolete") Interlocked.Increment(ref obsoleteAttempts);
                        if (command.Operation == "lower" && Interlocked.Increment(ref attempts) == 1)
                        {
                            firstAttempt.SetResult(command);
                            throw new RouterRequestException("fixture_precommit_failure", "disposable fixture failed before applying");
                        }
                    });
                    try
                    {
                        Assert.Contains(new WorkstationLowering(intent, Approved: false), state.ReadLowerings());
                        Assert.False(firstAttempt.Task.IsCompleted);
                        Assert.True(await state.ApproveLoweringAsync(intent, ct));
                        var command = await firstAttempt.Task.WaitAsync(ct);
                        Assert.Equal(new CommercialSensitivityCommand(enrollment.Domain, authority.Epoch, enrollment.WriterManifest, intent.PolicyStore,
                            intent.Grant, intent.Owner, intent.Group, intent.Operation, intent.ExpectedRevision, intent.Sensitive), command);
                        Assert.Contains(new WorkstationLowering(intent, Approved: true), state.ReadLowerings());
                        Assert.False(await authority.AcknowledgeSensitivityAsync(new(command, raised.Revision + 1, 0), ct));
                        Assert.False(await authority.AcknowledgeSensitivityAsync(new(command with { Group = otherGroup.Group }, raised.Revision + 1, 0), ct));
                        Assert.False(await authority.AcknowledgeSensitivityAsync(new(command with { Writer = Guid.NewGuid() }, raised.Revision + 1, 0), ct));
                        Assert.False(await state.ApproveLoweringAsync(intent with { ExpectedRevision = raised.Revision + 1 }, ct));
                        var obsolete = intent with { Operation = "lower-obsolete" };
                        Assert.True(await authority.RequestSensitivityLoweringAsync(obsolete, ct));
                        Assert.True(await state.ApproveLoweringAsync(obsolete, ct));
                        var userScope = Assert.IsType<VerifiedInferenceScope>(
                            await authority.VerifyWorkstationCallerAsync(ProtectedCallerVerifier.ProofDigest(userProof), ct));
                        Assert.True(userScope.Permits(OwnedInferencePermission.LowerSensitivity));
                        Assert.False(userScope.Permits(OwnedInferencePermission.Inference));
                        Assert.False(read.Permits(OwnedInferencePermission.LowerSensitivity));
                        Assert.False(await authority.RequestSensitivityLoweringAsync(intent, ct, userProof));
                        Assert.False(await authority.RequestSensitivityLoweringAsync(otherIntent, ct, "Bearer " + new string('x', 43)));
                        Assert.True(await authority.RequestSensitivityLoweringAsync(otherIntent, ct, userProof));
                        var otherApplied = await otherCommitted.Task.WaitAsync(ct);
                        Assert.Equal(otherIntent.Operation, otherApplied.Command.Operation);
                        Assert.Equal(otherIntent.ExpectedRevision + 1, otherApplied.Revision);
                        Assert.IsType<VerifiedInferenceScope>(await authority.VerifyWorkstationCallerAsync(caller.Proofs.Read, ct));
                        Assert.Equal(1, Volatile.Read(ref attempts));

                        var nextRetry = enrollment.LeaseMs;
                        clock.AdvanceTo(nextRetry);
                        var applied = await refusedAck.Task.WaitAsync(ct);
                        Assert.Equal(command, applied.Command);
                        Assert.Equal(raised.Revision + 1, applied.Revision);
                        Assert.Equal(0, applied.PossibleExposures);
                        Assert.Contains(new WorkstationLowering(intent, Approved: true, AppliedRevision: applied.Revision), state.ReadLowerings());
                        // The refused reply and release of the worker slot travel on different paths.
                        // Supply retry opportunities until the service observes the durable completion.
                        using var ticks = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
                        while (!committedWithoutReply.Task.IsCompleted && await ticks.WaitForNextTickAsync(ct))
                            clock.AdvanceTo(nextRetry += enrollment.LeaseMs);
                        var lostReply = await committedWithoutReply.Task.WaitAsync(ct);
                        Assert.Equal(applied, lostReply);
                        Assert.False(await authority.AcknowledgeSensitivityAsync(lostReply, ct));
                        Assert.Empty(state.ReadLowerings());
                        Assert.True(authority.IsCurrent);
                        Assert.Equal(command.Writer, authority.Epoch);
                        var final = Assert.IsType<OwnedPolicyGroup>(await policy.ResolveAsync(read, group.Group, false, ct));
                        Assert.False(final.Sensitive);
                        Assert.Equal(raised.Revision + 1, final.Revision);
                        Assert.Equal(3, Volatile.Read(ref attempts));
                        Assert.Equal(0, Volatile.Read(ref obsoleteAttempts));
                    }
                    finally
                    {
                        await writerStop.CancelAsync();
                        await controls;
                    }
                }
                finally { await authority.CloseAsync(); }
            }
            finally
            {
                await timeout.CancelAsync();
                await server;
            }

            Task<CommercialAuthorityClient> OpenAsync(System.Security.Cryptography.X509Certificates.X509Certificate2 identity) =>
                CommercialAuthorityClient.OpenAsync(peer, enrollment.Domain, enrollment.WriterManifest,
                    new Dictionary<string, DirectChatProvider>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal),
                    ct, workstationIdentity: identity);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(Timeout = 20000)]
    public async Task FreshAndMigratedCallersRecoverTheirExactProtectedRolesAndApprovals()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("air-workstation-policy-");
        File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var domain = Guid.NewGuid();
            var grant = Guid.NewGuid();
            var routerPath = Path.Combine(directory.FullName, "router-policy");
            var fresh = Caller(0, WorkstationConversationKind.Fresh);
            var legacy = Caller(4, WorkstationConversationKind.Legacy);
            var more = new[] { Caller(8, WorkstationConversationKind.Fresh), Caller(12, WorkstationConversationKind.Legacy) };
            OwnedPolicyGroup freshGroup;
            OwnedPolicyGroup legacyGroup;
            CommercialSensitivityIntent intent;
            using (var authority = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: true, ct))
            {
                await Assert.ThrowsAnyAsync<IOException>(() => WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, false, ct));
                Assert.True(await authority.BindCallerAsync(fresh, ct));
                Assert.True(await authority.BindCallerAsync(legacy, ct));
                foreach (var caller in more) Assert.True(await authority.BindCallerAsync(caller, ct));
                Assert.True(await authority.BindCallerAsync(legacy, ct));
                Assert.False(await authority.BindCallerAsync(legacy with { Kind = WorkstationConversationKind.Fresh }, ct));
                Assert.False(await authority.BindCallerAsync(legacy with { Session = Guid.NewGuid() }, ct));
                Assert.Null(authority.FindCaller(fresh.Proofs.Inference)?.Scope(fresh.Proofs.Inference, PrivateEngine));

                using var policy = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(routerPath, authority, authority, initialize: true, ct);
                var freshLauncher = Assert.IsType<VerifiedInferenceScope>(authority.FindCaller(fresh.Proofs.Bootstrap)?.Scope(fresh.Proofs.Bootstrap, PrivateEngine));
                var legacyLauncher = Assert.IsType<VerifiedInferenceScope>(authority.FindCaller(legacy.Proofs.Bootstrap)?.Scope(legacy.Proofs.Bootstrap, PrivateEngine));
                freshGroup = Assert.IsType<OwnedPolicyGroup>(await policy.ResolveAsync(freshLauncher, null, true, ct));
                legacyGroup = Assert.IsType<OwnedPolicyGroup>(await policy.ResolveAsync(legacyLauncher, null, true, ct));
                Assert.False(freshGroup.Sensitive);
                Assert.True(legacyGroup.Sensitive);
                Assert.Equal(PrivateEngine, Assert.Single(freshGroup.Allow ?? []));
                Assert.Equal(PrivateEngine, Assert.Single(legacyGroup.Allow ?? []));
                Assert.NotEqual(freshGroup.Group, legacyGroup.Group);
                Assert.True(freshGroup.Revision > 1);
                Assert.Equal(freshGroup.Revision + 1, legacyGroup.Revision);
                var lastRootRevision = legacyGroup.Revision;
                foreach (var caller in more)
                {
                    var scope = Assert.IsType<VerifiedInferenceScope>(caller.Scope(caller.Proofs.Bootstrap, PrivateEngine));
                    var root = Assert.IsType<OwnedPolicyGroup>(await policy.ResolveAsync(scope, null, true, ct));
                    Assert.Equal(++lastRootRevision, root.Revision);
                    Assert.Equal(caller.Kind == WorkstationConversationKind.Legacy, root.Sensitive);
                    await policy.InitializeConfirmedGroupAsync(root, ct);
                    Assert.True(await authority.ConfirmCallerAsync(caller.Session, policy.Identity, caller.Owner, root.Group, PrivateEngine,
                        await policy.ReadConfirmedRootEvidenceAsync(ct), ct));
                    VerifyRoles(authority, caller, root);
                }
                var evidence = await policy.ReadConfirmedRootEvidenceAsync(ct);
                Assert.False(await authority.ConfirmCallerAsync(legacy.Session, policy.Identity, legacy.Owner, freshGroup.Group, PrivateEngine, evidence, ct));
                Assert.False(await authority.ConfirmCallerAsync(fresh.Session, policy.Identity, fresh.Owner, freshGroup.Group, PrivateEngine, [], ct));
                var legacyInitial = new OwnedPolicyStore.GroupSnapshot(1, policy.Identity, 1, legacyGroup with { Sensitive = false }, [], []);
                Assert.False(await SubmitAsync(authority, legacyInitial, null, ct));
                await policy.InitializeConfirmedGroupAsync(freshGroup, ct);
                await policy.InitializeConfirmedGroupAsync(legacyGroup, ct);
                Assert.True(await authority.ConfirmCallerAsync(fresh.Session, policy.Identity, fresh.Owner, freshGroup.Group, PrivateEngine, evidence, ct));
                Assert.True(await authority.ConfirmCallerAsync(legacy.Session, policy.Identity, legacy.Owner, legacyGroup.Group, PrivateEngine, evidence, ct));
                VerifyRoles(authority, fresh, freshGroup);
                VerifyRoles(authority, legacy, legacyGroup);

                var legacyIntent = new CommercialSensitivityIntent(policy.Identity, grant, legacy.Owner, legacyGroup.Group,
                    "legacy-intent", legacyGroup.Revision, Sensitive: false);
                Assert.True(await authority.RecordLoweringAsync(legacyIntent, ct));
                var legacyHead = Assert.IsType<OwnedPolicyHead>(await authority.ReadAsync(policy.Identity, legacy.Owner, legacyGroup.Group, ct));
                var lowerLegacy = new OwnedPolicyStore.GroupSnapshot(1, policy.Identity, legacyHead.Revision + 1,
                    legacyGroup with { Revision = legacyGroup.Revision + 1, Sensitive = false },
                    [new(legacyIntent.Operation, legacyGroup.Revision, legacyGroup.Revision + 1, 0, Lowered: true, Grant: grant)], []);
                Assert.False(await SubmitAsync(authority, lowerLegacy, legacyHead, ct));
                Assert.Equal(legacyHead, await authority.ReadAsync(policy.Identity, legacy.Owner, legacyGroup.Group, ct));

                var raised = await policy.EscalateAsync(freshGroup, "raise", freshGroup.Revision, ct);
                intent = new(policy.Identity, grant, fresh.Owner, freshGroup.Group, "lower", raised.Revision, Sensitive: false);
                Assert.False(await authority.ApproveLoweringAsync(intent, ct));
                Assert.False(await authority.RecordLoweringAsync(intent with { Grant = Guid.NewGuid() }, ct));
                Assert.True(await authority.RecordLoweringAsync(intent, ct));
                Assert.True(await authority.RecordLoweringAsync(intent, ct));
                Assert.False(await authority.ApproveLoweringAsync(intent with { ExpectedRevision = intent.ExpectedRevision + 1 }, ct));
                Assert.False(await authority.AcknowledgeLoweringAsync(intent, ct));
                Assert.Contains(new WorkstationLowering(intent, Approved: false), authority.ReadLowerings());
                var stateUnchanged = await policy.EscalateAsync(freshGroup, "still-sensitive", raised.Revision, ct);
                Assert.Equal(raised.Revision, stateUnchanged.Revision);
                Assert.True(await authority.ApproveLoweringAsync(intent, ct));
                Assert.False(await authority.AcknowledgeLoweringAsync(intent, ct));
                var freshHead = Assert.IsType<OwnedPolicyHead>(await authority.ReadAsync(policy.Identity, fresh.Owner, freshGroup.Group, ct));
                var saved = await ReadHistorySnapshotAsync(routerPath, freshGroup.Group, ct);
                var lowerFresh = saved with
                {
                    Sequence = freshHead.Revision + 1,
                    Policy = saved.Policy with { Revision = raised.Revision + 1, Sensitive = false },
                };
                var mutation = new OwnedPolicyStore.MutationRecord(intent.Operation, raised.Revision, raised.Revision + 1, 0,
                    Lowered: true, Grant: grant);
                Assert.False(await SubmitAsync(authority, lowerFresh, freshHead, ct));
                Assert.False(await SubmitAsync(authority, lowerFresh with
                    { Operations = [.. saved.Operations, mutation with { Operation = "forged" }] }, freshHead, ct));
                Assert.False(await SubmitAsync(authority, lowerFresh with
                    { Operations = [.. saved.Operations, mutation with { Grant = Guid.NewGuid() }] }, freshHead, ct));
                Assert.False(await SubmitAsync(authority, lowerFresh with
                    { Operations = [.. saved.Operations, mutation with { ExpectedRevision = raised.Revision - 1 }] }, freshHead, ct));
                Assert.Equal(freshHead, await authority.ReadAsync(policy.Identity, fresh.Owner, freshGroup.Group, ct));
            }
            var approval = new VerifiedHumanSensitivityApproval(intent.PolicyStore, intent.Owner, intent.Group,
                intent.Operation, intent.ExpectedRevision, intent.Sensitive, intent.Grant);
            OwnedSensitivityOutcome applied;
            using (var recovered = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: false, ct))
            {
                VerifyRoles(recovered, fresh, freshGroup);
                VerifyRoles(recovered, legacy, legacyGroup);
                Assert.Equal(new WorkstationLowering(intent, Approved: true),
                    Assert.Single(recovered.ReadLowerings(), row => row.Approved));
                using var reopened = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(routerPath, recovered, recovered, cancellationToken: ct);
                var read = Assert.IsType<VerifiedInferenceScope>(recovered.FindCaller(fresh.Proofs.Read)?.Scope(fresh.Proofs.Read, PrivateEngine));
                var prior = Assert.IsType<OwnedPolicyGroup>(await reopened.ResolveAsync(read, freshGroup.Group, false, ct));
                Assert.True(prior.Sensitive);
                Assert.Equal(intent.ExpectedRevision, prior.Revision);
                applied = await reopened.LowerAsync(prior, approval, ct);
                Assert.False(applied.CurrentSensitive);
            }
            OwnedPolicyHead committedHead;
            using (var afterCommit = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: false, ct))
            {
                Assert.Equal(new WorkstationLowering(intent, Approved: true, AppliedRevision: applied.Revision),
                    Assert.Single(afterCommit.ReadLowerings(), row => row.Approved));
                using var replayWriter = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(routerPath, afterCommit, afterCommit, cancellationToken: ct);
                var replayRead = Assert.IsType<VerifiedInferenceScope>(afterCommit.FindCaller(fresh.Proofs.Read)?.Scope(fresh.Proofs.Read, PrivateEngine));
                var confirmed = Assert.IsType<OwnedPolicyGroup>(await replayWriter.ResolveAsync(replayRead, freshGroup.Group, false, ct));
                Assert.False(confirmed.Sensitive);
                Assert.Equal(applied, await replayWriter.LowerAsync(confirmed, approval, ct));
                Assert.True(await afterCommit.AcknowledgeLoweringAsync(intent, ct));
                Assert.DoesNotContain(afterCommit.ReadLowerings(), row => row.Approved);
                committedHead = Assert.IsType<OwnedPolicyHead>(await afterCommit.ReadAsync(intent.PolicyStore, intent.Owner, intent.Group, ct));
            }
            using var afterAcknowledgment = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: false, ct);
            Assert.DoesNotContain(afterAcknowledgment.ReadLowerings(), row => row.Approved);
            Assert.Equal(committedHead, await afterAcknowledgment.ReadAsync(intent.PolicyStore, intent.Owner, intent.Group, ct));
            using var afterAcknowledgmentWriter = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(routerPath,
                afterAcknowledgment, afterAcknowledgment, cancellationToken: ct);
            var reopenedRead = Assert.IsType<VerifiedInferenceScope>(
                afterAcknowledgment.FindCaller(fresh.Proofs.Read)?.Scope(fresh.Proofs.Read, PrivateEngine));
            var reopenedGroup = Assert.IsType<OwnedPolicyGroup>(
                await afterAcknowledgmentWriter.ResolveAsync(reopenedRead, freshGroup.Group, false, ct));
            Assert.False(reopenedGroup.Sensitive);
            Assert.Equal(applied.Revision, reopenedGroup.Revision);
        }
        finally { directory.Delete(recursive: true); }

        static WorkstationCaller Caller(int start, WorkstationConversationKind kind)
        {
            const string digits = "0123456789ABCDEF";
            return new(Guid.NewGuid(), "owner",
                new(new(digits[start], 64), new(digits[start + 1], 64), new(digits[start + 2], 64), new(digits[start + 3], 64)), kind);
        }

        static void VerifyRoles(WorkstationPolicyState authority, WorkstationCaller caller, OwnedPolicyGroup group)
        {
            AssertScope(caller.Proofs.Read, OwnedInferencePermission.Read);
            AssertScope(caller.Proofs.Escalation, OwnedInferencePermission.EscalateSensitivity);
            AssertScope(caller.Proofs.Inference, OwnedInferencePermission.Inference);

            void AssertScope(string proof, OwnedInferencePermission permission)
            {
                var scope = Assert.IsType<VerifiedInferenceScope>(authority.FindCaller(proof)?.Scope(proof, PrivateEngine));
                Assert.Equal(group.Group, scope.ExistingGroup);
                Assert.Equal(permission, scope.Permissions);
                Assert.Equal(PrivateEngine, Assert.Single(scope.Allow ?? []));
            }
        }
    }

    private static ValueTask<bool> SubmitAsync(WorkstationPolicyState authority, OwnedPolicyStore.GroupSnapshot snapshot,
        OwnedPolicyHead? previous, CancellationToken ct)
    {
        var evidence = JsonSerializer.SerializeToUtf8Bytes(snapshot, OwnedPolicyJsonContext.Default.GroupSnapshot);
        var proposed = new OwnedPolicyHead(snapshot.Store, snapshot.Sequence, Convert.ToHexStringLower(SHA256.HashData(evidence)));
        return authority.CompareAndCommitEvidenceAsync(snapshot.Store, snapshot.Policy.Owner, snapshot.Policy.Group, previous,
            proposed, evidence, ct);
    }
}
