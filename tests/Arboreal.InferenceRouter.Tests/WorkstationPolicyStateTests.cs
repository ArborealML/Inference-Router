using System.Security.Cryptography;
using Arboreal.InferenceRouter.Server;
using Arboreal.InferenceRouter.Server.Commissioning;

namespace Arboreal.InferenceRouter.Tests;

public sealed class WorkstationPolicyStateTests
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
            var caller = new WorkstationCaller(Guid.NewGuid(), "owner", new(new('1', 64), new('2', 64), new('3', 64), new('4', 64)),
                WorkstationConversationKind.Fresh);
            OwnedPolicyGroup group;
            using (var authority = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, initialize: true, ct))
            {
                Assert.True(await authority.BindCallerAsync(caller, ct));
                using var store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(Path.Combine(directory.FullName, "policy"),
                    authority, authority, initialize: true, ct);
                var scope = Assert.IsType<VerifiedInferenceScope>(caller.Scope(caller.Proofs.Bootstrap, PrivateEngine));
                group = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(scope, null, true, ct));
                var evidence = await store.ReadConfirmedRootEvidenceAsync(ct);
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
            await Assert.ThrowsAnyAsync<IOException>(() => WorkstationPolicyState.OpenAsync(directory.FullName, domain, false, ct));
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
            using var state = await WorkstationPolicyState.OpenAsync(durable.FullName, enrollment.Domain, initialize: true, ct);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = new WorkstationPolicyService(enrollment, state).ServeAsync(authorityIdentity, ct, () => ready.SetResult());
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
                    var unbound = Assert.IsType<OwnedPolicyGroup>(await policy.ResolveAsync(new(enrollment.Owner,
                        OwnedInferencePermission.Read, newRootIntent: "other-conversation"), null, true, ct));
                    var group = Assert.IsType<OwnedPolicyGroup>(await policy.ResolveAsync(early, null, true, ct));
                    var evidence = await policy.ReadConfirmedRootEvidenceAsync(ct);
                    Assert.False(await authority.ConfirmWorkstationCallerAsync(caller.Session, policy.Identity, group.Owner, unbound.Group,
                        evidence, ct));
                    Assert.Null(await authority.VerifyWorkstationCallerAsync(caller.Proofs.Read, ct));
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
                    await using var changes = authority.ReadSensitivityAsync(ct).GetAsyncEnumerator(ct);
                    var approved = changes.MoveNextAsync().AsTask();
                    Assert.False(approved.IsCompleted);
                    Assert.True(await state.ApproveLoweringAsync(intent, ct));
                    Assert.True(await approved);
                    var command = changes.Current;
                    Assert.Equal(intent, new CommercialSensitivityIntent(command.PolicyStore, command.Grant, command.Owner, command.Group,
                        command.Operation, command.ExpectedRevision, command.Sensitive));
                    var applied = await policy.LowerAsync(group, new(command.PolicyStore, command.Owner, command.Group, command.Operation,
                        command.ExpectedRevision, command.Sensitive), ct);
                    Assert.True(await authority.AcknowledgeSensitivityAsync(new(command, applied.Revision, applied.PossibleExposures), ct));
                    Assert.Empty(state.ReadLowerings());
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
            var routerPath = Path.Combine(directory.FullName, "router-policy");
            var fresh = Caller('0', WorkstationConversationKind.Fresh);
            var legacy = Caller('4', WorkstationConversationKind.Legacy);
            OwnedPolicyGroup freshGroup;
            OwnedPolicyGroup legacyGroup;
            CommercialSensitivityIntent intent;
            using (var authority = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, initialize: true, ct))
            {
                await Assert.ThrowsAnyAsync<IOException>(() => WorkstationPolicyState.OpenAsync(directory.FullName, domain, false, ct));
                Assert.True(await authority.BindCallerAsync(fresh, ct));
                Assert.True(await authority.BindCallerAsync(legacy, ct));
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
                var evidence = await policy.ReadConfirmedRootEvidenceAsync(ct);
                Assert.False(await authority.ConfirmCallerAsync(legacy.Session, policy.Identity, legacy.Owner, freshGroup.Group, PrivateEngine, evidence, ct));
                Assert.False(await authority.ConfirmCallerAsync(fresh.Session, policy.Identity, fresh.Owner, freshGroup.Group, PrivateEngine, [], ct));
                Assert.True(await authority.ConfirmCallerAsync(fresh.Session, policy.Identity, fresh.Owner, freshGroup.Group, PrivateEngine, evidence, ct));
                Assert.True(await authority.ConfirmCallerAsync(legacy.Session, policy.Identity, legacy.Owner, legacyGroup.Group, PrivateEngine, evidence, ct));
                VerifyRoles(authority, fresh, freshGroup);
                VerifyRoles(authority, legacy, legacyGroup);

                await policy.InitializeConfirmedGroupAsync(legacyGroup, ct);
                var legacyIntent = new CommercialSensitivityIntent(policy.Identity, Guid.NewGuid(), legacy.Owner, legacyGroup.Group,
                    "legacy-intent", legacyGroup.Revision, Sensitive: false);
                Assert.True(await authority.RecordLoweringAsync(legacyIntent, ct));
                var changed = await policy.LowerAsync(legacyGroup, new(policy.Identity, legacy.Owner, legacyGroup.Group,
                    "separate-approval", legacyGroup.Revision, Sensitive: false), ct);
                Assert.False(changed.CurrentSensitive);
                Assert.False(await authority.ApproveLoweringAsync(legacyIntent, ct));

                var raised = await policy.EscalateAsync(freshGroup, "raise", freshGroup.Revision, ct);
                intent = new(policy.Identity, Guid.NewGuid(), fresh.Owner, freshGroup.Group, "lower", raised.Revision, Sensitive: false);
                Assert.False(await authority.ApproveLoweringAsync(intent, ct));
                Assert.True(await authority.RecordLoweringAsync(intent, ct));
                Assert.True(await authority.RecordLoweringAsync(intent, ct));
                Assert.False(await authority.ApproveLoweringAsync(intent with { ExpectedRevision = intent.ExpectedRevision + 1 }, ct));
                Assert.False(await authority.AcknowledgeLoweringAsync(intent, ct));
                Assert.Equal(new WorkstationLowering(intent, Approved: false), Assert.Single(authority.ReadLowerings()));
                var stateUnchanged = await policy.EscalateAsync(freshGroup, "still-sensitive", raised.Revision, ct);
                Assert.Equal(raised.Revision, stateUnchanged.Revision);
                Assert.True(await authority.ApproveLoweringAsync(intent, ct));
            }
            using var recovered = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, initialize: false, ct);
            VerifyRoles(recovered, fresh, freshGroup);
            VerifyRoles(recovered, legacy, legacyGroup);
            Assert.Equal(new WorkstationLowering(intent, Approved: true), Assert.Single(recovered.ReadLowerings()));
            using var reopened = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(routerPath, recovered, recovered, cancellationToken: ct);
            var prior = Assert.IsType<OwnedPolicyGroup>(await reopened.ResolveAsync(
                Assert.IsType<VerifiedInferenceScope>(recovered.FindCaller(fresh.Proofs.Read)?.Scope(fresh.Proofs.Read, PrivateEngine)), freshGroup.Group, false, ct));
            Assert.True(prior.Sensitive);
            Assert.Equal(intent.ExpectedRevision, prior.Revision);
            var applied = await reopened.LowerAsync(prior, new(intent.PolicyStore, intent.Owner, intent.Group,
                intent.Operation, intent.ExpectedRevision, intent.Sensitive), ct);
            Assert.False(applied.CurrentSensitive);
            Assert.True(await recovered.AcknowledgeLoweringAsync(intent, ct));
            Assert.Empty(recovered.ReadLowerings());
        }
        finally { directory.Delete(recursive: true); }

        static WorkstationCaller Caller(char start, WorkstationConversationKind kind) => new(Guid.NewGuid(), "owner",
            new(new(start, 64), new((char)(start + 1), 64), new((char)(start + 2), 64), new((char)(start + 3), 64)), kind);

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
}
