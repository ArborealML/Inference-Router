using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Server;
using Arboreal.InferenceRouter.Server.Commissioning;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class WorkstationPolicyStateTests
{
    [Fact(Timeout = 20000)]
    public async Task AuthorityRejectsAnyChangeToTheAcceptedHistoryPrefixEvenWithAnApprovedAppend()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("air-ws-history-");
        try
        {
            var domain = Guid.NewGuid();
            var grant = Guid.NewGuid();
            var path = Path.Combine(directory.FullName, "policy");
            using var authority = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: true, ct);
            using var store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(path, authority, authority, initialize: true, ct);
            var (group, _) = await ConfirmHistoryGroupAsync(authority, store, WorkstationConversationKind.Fresh, ct);
            var raised = await store.EscalateAsync(group, "raise", group.Revision, ct);
            var stillSensitive = await store.EscalateAsync(group, "reaffirm", raised.Revision, ct);
            Assert.Equal(raised.Revision, stillSensitive.Revision);
            Assert.Equal(0, stillSensitive.PossibleExposures);

            var approval = new VerifiedHumanSensitivityApproval(store.Identity, group.Owner, group.Group, "lower", raised.Revision, false, grant);
            var intent = new CommercialSensitivityIntent(approval.Store, grant, approval.Owner, approval.Group, approval.Operation,
                approval.ExpectedRevision, Sensitive: false);
            Assert.True(await authority.RecordLoweringAsync(intent, ct));
            Assert.True(await authority.ApproveLoweringAsync(intent, ct));

            var accepted = await ReadHistorySnapshotAsync(path, group.Group, ct);
            var prior = Assert.IsType<OwnedPolicyHead>(await authority.ReadAsync(store.Identity, group.Owner, group.Group, ct));
            var stateFile = Assert.Single(Directory.GetFiles(directory.FullName, "group-*.json"));
            var authorityBefore = await File.ReadAllBytesAsync(stateFile, ct);
            var unchanged = accepted with { Sequence = prior.Revision + 1 };
            var lowering = new OwnedPolicyStore.MutationRecord(intent.Operation, raised.Revision, raised.Revision + 1, 0, Lowered: true, grant);
            var first = accepted.Operations[0];
            var second = accepted.Operations[1];
            Assert.False(await SubmitAsync(authority, unchanged with { Operations = [first] }, prior, ct));
            Assert.False(await SubmitAsync(authority, unchanged with { Operations = [first, second, lowering] }, prior, ct));
            Assert.False(await SubmitAsync(authority, unchanged with { Operations = [first, second, second] }, prior, ct));
            Assert.False(await SubmitAsync(authority, unchanged with { Operations = [first, second,
                second with { Operation = "same-state-exposure", PossibleExposures = 1 }] }, prior, ct));
            Assert.False(await SubmitAsync(authority, unchanged with { Operations = [first, second,
                second with { Operation = "overflow-append" }, second with { Operation = "another-append" }] }, prior, ct));

            var next = unchanged with { Policy = accepted.Policy with { Sensitive = false, Revision = lowering.Revision } };
            foreach (var edited in new[]
            {
                first with { Operation = "another-raise" },
                first with { ExpectedRevision = first.ExpectedRevision + 1 },
                first with { Revision = first.Revision + 1 },
                first with { PossibleExposures = first.PossibleExposures + 1 },
                first with { Lowered = true },
                first with { Grant = grant },
            })
                Assert.False(await SubmitAsync(authority, next with { Operations = [edited, second, lowering] }, prior, ct));
            Assert.False(await SubmitAsync(authority, next with { Operations = [second, first, lowering] }, prior, ct));
            Assert.False(await SubmitAsync(authority, next with { Operations = [second, lowering] }, prior, ct));
            Assert.False(await SubmitAsync(authority, next, prior, ct));
            Assert.Equal(authorityBefore, await File.ReadAllBytesAsync(stateFile, ct));
            Assert.Equal(prior, await authority.ReadAsync(store.Identity, group.Owner, group.Group, ct));
            Assert.Equal(new WorkstationLowering(intent, Approved: true), Assert.Single(authority.ReadLowerings()));

            var applied = await store.LowerAsync(group, approval, ct);
            Assert.Equal(lowering.Revision, applied.Revision);
            Assert.Equal(applied, await store.LowerAsync(group, approval, ct));
            var wrongGrant = await Assert.ThrowsAsync<RouterRequestException>(() => store.LowerAsync(group,
                approval with { Grant = Guid.NewGuid() }, ct).AsTask());
            Assert.Equal("policy_revision_conflict", wrongGrant.Code);
            Assert.True(await authority.AcknowledgeLoweringAsync(intent, ct));
            var insensitive = await ReadHistorySnapshotAsync(path, group.Group, ct);
            var committed = Assert.IsType<OwnedPolicyHead>(await authority.ReadAsync(store.Identity, group.Owner, group.Group, ct));
            Assert.False(await SubmitAsync(authority, insensitive with { Sequence = committed.Revision + 1,
                Operations = [.. insensitive.Operations, lowering with
                {
                    Operation = "same-state-lowering", Revision = applied.Revision, ExpectedRevision = applied.Revision,
                }] }, committed, ct));

            var raisedAgain = await store.EscalateAsync(group, "raise-again", applied.Revision, ct);
            var replayed = await store.LowerAsync(group, approval, ct);
            Assert.Equal(applied with { CurrentSensitive = true, CurrentRevision = raisedAgain.Revision }, replayed);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(Timeout = 30000)]
    public async Task AuthorityBoundsHistoryAndKeepsBookkeepingAndReplayAtCapacity()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("air-ws-capacity-");
        try
        {
            var path = Path.Combine(directory.FullName, "policy");
            using var authority = await WorkstationPolicyState.OpenAsync(directory.FullName, Guid.NewGuid(), Guid.NewGuid(), initialize: true, ct);
            using var store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(path, authority, authority, initialize: true, ct);
            var (group, _) = await ConfirmHistoryGroupAsync(authority, store, WorkstationConversationKind.Legacy, ct);
            for (int index = 1; index <= OwnedPolicyStore.MaxGroupOperations; index++)
            {
                string operation = "raise-" + index.ToString(CultureInfo.InvariantCulture);
                Assert.Equal(group.Revision, (await store.EscalateAsync(group, operation, group.Revision, ct)).Revision);
            }
            var full = await ReadHistorySnapshotAsync(path, group.Group, ct);
            Assert.Equal(OwnedPolicyStore.MaxGroupOperations, full.Operations.Length);
            Assert.Equal(group.Revision, (await store.EscalateAsync(group, "raise-1", group.Revision, ct)).Revision);
            var capped = await Assert.ThrowsAsync<RouterRequestException>(() => store.EscalateAsync(group, "extra", group.Revision, ct).AsTask());
            Assert.Equal("policy_journal_full", capped.Code);
            var head = Assert.IsType<OwnedPolicyHead>(await authority.ReadAsync(store.Identity, group.Owner, group.Group, ct));
            var next = full with { Sequence = head.Revision + 1 };
            Assert.False(await SubmitAsync(authority,
                next with { Operations = [.. full.Operations, new("extra", group.Revision, group.Revision, 0)] }, head, ct));

            var intent = new OwnedPolicyStore.AttemptRecord(Guid.NewGuid().ToString("N"), "ticket", PrivateEngine, group.Revision, new('a', 64));
            var sibling = intent with { Attempt = Guid.NewGuid().ToString("N") };
            var appended = next with { Intents = [intent] };
            var competing = next with { Intents = [sibling] };
            var receipts = await Task.WhenAll(SubmitAsync(authority, appended, head, ct).AsTask(),
                SubmitAsync(authority, competing, head, ct).AsTask());
            Assert.Single(receipts, static accepted => accepted);
            var latest = Assert.IsType<OwnedPolicyHead>(await authority.ReadAsync(store.Identity, group.Owner, group.Group, ct));
            Assert.Equal(head.Revision + 1, latest.Revision);
            var retire = next with { Sequence = latest.Revision + 1 };
            var body = JsonSerializer.Serialize(retire, OwnedPolicyJsonContext.Default.GroupSnapshot);
            // Explicit defaults give the same typed prefix while changing the raw snapshot digest.
            var typedBody = body.Replace("\"PossibleExposures\":0}",
                "\"PossibleExposures\":0,\"Lowered\":false,\"Grant\":\"00000000-0000-0000-0000-000000000000\"}", StringComparison.Ordinal);
            Assert.NotEqual(body, typedBody);
            var typedDefaults = Encoding.UTF8.GetBytes(typedBody);
            var retiredHead = new OwnedPolicyHead(store.Identity, retire.Sequence, Convert.ToHexStringLower(SHA256.HashData(typedDefaults)));
            Assert.True(await authority.CompareAndCommitEvidenceAsync(store.Identity, group.Owner, group.Group, latest,
                retiredHead, typedDefaults, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory(Timeout = 25000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyHistoryRequiresExactAcceptedPreimageAndPreservesReplay(bool proposed)
    {
        if (!OperatingSystem.IsLinux() || !OperationHeadLinux.Supported) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("air-ws-anchor-");
        try
        {
            var staging = Directory.CreateDirectory(Path.Combine(directory.FullName, "preimages"),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var path = Path.Combine(directory.FullName, "policy");
            var domain = Guid.NewGuid();
            var grant = Guid.NewGuid();
            OwnedPolicyGroup group;
            VerifiedInferenceScope scope;
            VerifiedHumanSensitivityApproval approval;
            OwnedSensitivityOutcome applied;
            CommercialSensitivityIntent intent;
            using (var authority = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: true, ct))
            {
                var commits = new DropNextGroupCommitReply(authority);
                using var store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(path, authority, commits, initialize: true, ct);
                (group, scope) = await ConfirmHistoryGroupAsync(authority, store, WorkstationConversationKind.Legacy, ct);
                await store.EscalateAsync(group, "reaffirm", group.Revision, ct);
                approval = new(store.Identity, group.Owner, group.Group, "lower", group.Revision, false, grant);
                intent = new(approval.Store, grant, approval.Owner, approval.Group, approval.Operation, approval.ExpectedRevision, Sensitive: false);
                Assert.True(await authority.RecordLoweringAsync(intent, ct));
                Assert.True(await authority.ApproveLoweringAsync(intent, ct));
                if (proposed)
                {
                    commits.Drop = true;
                    var error = await Assert.ThrowsAsync<RouterRequestException>(() => store.LowerAsync(group, approval, ct).AsTask());
                    Assert.Equal("policy_group_unavailable", error.Code);
                    Assert.Equal("uncertain", store.ReadEffectivePolicy(group.Key)?.AdmissionState);
                    applied = new(approval.Operation, group.Revision + 1, false, group.Revision + 1, false, 0);
                }
                else applied = await store.LowerAsync(group, approval, ct);
            }
            var file = Assert.Single(Directory.GetFiles(directory.FullName, "group-*.json"));
            var json = WorkstationPolicyStateJson.Default.WorkstationGroupState;
            var state = Assert.IsType<WorkstationGroupState>(JsonSerializer.Deserialize(await File.ReadAllBytesAsync(file, ct), json));
            var legacy = JsonSerializer.SerializeToUtf8Bytes(state with { History = null }, json);
            await File.WriteAllBytesAsync(file, legacy, ct);
            string groupPath = path + "." + group.Group;
            string destination = Path.Combine(staging.FullName, "policy." + group.Group);
            var extension = proposed ? ".proposed" : ".confirmed";
            var exact = await File.ReadAllBytesAsync(groupPath + extension, ct);
            if (!proposed)
            {
                var confirmed = destination + ".confirmed";
                File.CreateSymbolicLink(confirmed, groupPath + extension);
                Assert.Null(ReadStaged(group.Group, candidate: false));
                File.Delete(confirmed);
                await WriteStagedAsync(confirmed, exact);
                File.SetUnixFileMode(confirmed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
                Assert.Null(ReadStaged(group.Group, candidate: false));
                File.Delete(confirmed);
            }
            await Assert.ThrowsAsync<OwnedPolicyAuthorityUnavailableException>(() =>
                WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: false, ct));
            await Assert.ThrowsAsync<OwnedPolicyAuthorityUnavailableException>(() =>
                WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: false, ct, ReadStaged));
            await WriteStagedAsync(destination + ".confirmed", [.. exact, (byte)' ']);
            await Assert.ThrowsAsync<OwnedPolicyAuthorityUnavailableException>(() =>
                WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: false, ct, ReadStaged));
            Assert.Equal(legacy, await File.ReadAllBytesAsync(file, ct));

            await WriteStagedAsync(destination + extension, exact);
            using (var maintenance = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: false, ct, ReadStaged))
                Assert.Equal(state.Head, await maintenance.ReadAsync(approval.Store, approval.Owner, approval.Group, ct));
            var anchored = await File.ReadAllBytesAsync(file, ct);
            var updated = Assert.IsType<WorkstationGroupState>(JsonSerializer.Deserialize(anchored, json));
            Assert.Equal(state.History, updated.History);
            Assert.Equal(legacy, JsonSerializer.SerializeToUtf8Bytes(updated with { History = null }, json));

            using (var repeated = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: false, ct,
                static (_, _) => throw new InvalidOperationException("An already anchored group does not read its legacy preimage.")))
                Assert.Equal(state.Head, await repeated.ReadAsync(approval.Store, approval.Owner, approval.Group, ct));
            Assert.Equal(anchored, await File.ReadAllBytesAsync(file, ct));
            using var recovered = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: false, ct);
            using var reopened = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(path, recovered, recovered, cancellationToken: ct);
            var current = Assert.IsType<OwnedPolicyGroup>(await reopened.ResolveAsync(scope, group.Group, false, ct));
            Assert.False(current.Sensitive);
            Assert.Equal(applied, await reopened.LowerAsync(current, approval, ct));
            Assert.True(await recovered.AcknowledgeLoweringAsync(intent, ct));
            Assert.Equal(state.Head, await recovered.ReadAsync(approval.Store, approval.Owner, approval.Group, ct));
            Assert.True(File.Exists(groupPath + ".confirmed"));

            byte[]? ReadStaged(string id, bool candidate) => OperatingSystem.IsLinux()
                ? WorkstationPolicyService.ReadLegacyPreimage(staging.FullName, id, candidate)
                : null;

            async Task WriteStagedAsync(string target, byte[] bytes)
            {
                await File.WriteAllBytesAsync(target, bytes, ct);
                File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(Timeout = 20000)]
    public async Task InterruptedTwoGroupHistoryMaintenanceFailsAndCanResume()
    {
        if (!OperatingSystem.IsLinux() || !OperationHeadLinux.Supported) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("air-ws-interrupt-");
        try
        {
            var staging = Directory.CreateDirectory(Path.Combine(directory.FullName, "preimages"),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var path = Path.Combine(directory.FullName, "policy");
            var domain = Guid.NewGuid();
            var grant = Guid.NewGuid();
            using (var authority = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: true, ct))
            using (var store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(path, authority, authority, initialize: true, ct))
            {
                var (first, _) = await ConfirmHistoryGroupAsync(authority, store, WorkstationConversationKind.Fresh, ct);
                var (second, _) = await ConfirmHistoryGroupAsync(authority, store, WorkstationConversationKind.Legacy, ct, proofStart: 5);
                await store.EscalateAsync(first, "raise", first.Revision, ct);
                await store.EscalateAsync(second, "reaffirm", second.Revision, ct);
            }
            var files = Directory.GetFiles(directory.FullName, "group-*.json");
            Assert.Equal(2, files.Length);
            var json = WorkstationPolicyStateJson.Default.WorkstationGroupState;
            foreach (var file in files)
            {
                var group = Assert.IsType<WorkstationGroupState>(JsonSerializer.Deserialize(await File.ReadAllBytesAsync(file, ct), json));
                await File.WriteAllBytesAsync(file, JsonSerializer.SerializeToUtf8Bytes(group with { History = null }, json), ct);
                var name = "policy." + group.Group + ".confirmed";
                var copy = Path.Combine(staging.FullName, name);
                File.Copy(Path.Combine(directory.FullName, name), copy);
                File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            string[] args = ["--workstation-policy-authority", directory.FullName, "--anchor-history", staging.FullName];
            int reads = 0;
            bool stopHalfway = true;
            Assert.Equal(1, await ServerApp.TryRunWorkstationPolicyAsync(args, AnchorAsync, interrupt.Token));
            Assert.Equal(2, reads);
            var partial = await ReadGroupsAsync();
            var completed = Assert.Single(partial, static group => group.History is not null);
            Assert.Single(partial, static group => group.History is null);
            await Assert.ThrowsAsync<OwnedPolicyAuthorityUnavailableException>(() =>
                WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: false, ct));

            File.Delete(Path.Combine(staging.FullName, "policy." + completed.Group + ".confirmed"));
            stopHalfway = false;
            reads = 0;
            Assert.Equal(0, await ServerApp.TryRunWorkstationPolicyAsync(args, AnchorAsync, ct));
            Assert.Equal(1, reads);
            var final = await ReadGroupsAsync();
            Assert.All(final, static group => Assert.NotNull(group.History));
            Assert.Equal(completed.History, Assert.Single(final, group => group.Group == completed.Group).History);
            using var serving = await WorkstationPolicyState.OpenAsync(directory.FullName, domain, grant, initialize: false, ct);
            foreach (var group in final)
                Assert.Equal(group.Head, await serving.ReadAsync(group.Store, group.Owner, group.Group, ct));

            async Task<int> AnchorAsync(string authorityDirectory, string preimageDirectory, CancellationToken cancellationToken)
            {
                using var anchored = await WorkstationPolicyState.OpenAsync(authorityDirectory, domain, grant, initialize: false,
                    cancellationToken, ReadStaged);
                return 0;

                byte[]? ReadStaged(string group, bool proposed)
                {
                    if (++reads == 2 && stopHalfway) interrupt.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                    return OperatingSystem.IsLinux() ? WorkstationPolicyService.ReadLegacyPreimage(preimageDirectory, group, proposed) : null;
                }
            }

            async Task<WorkstationGroupState[]> ReadGroupsAsync()
            {
                var groups = new WorkstationGroupState[files.Length];
                for (int index = 0; index < files.Length; ++index)
                    groups[index] = Assert.IsType<WorkstationGroupState>(JsonSerializer.Deserialize(
                        await File.ReadAllBytesAsync(files[index], ct), json));
                return groups;
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task WorkstationHistoryMaintenanceParserRequiresAnExactAuthorityInvocation()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Path.Combine(Path.GetTempPath(), "fixture-authority");
        var preimages = Path.Combine(Path.GetTempPath(), "fixture-preimages");
        const string authority = "--workstation-policy-authority";
        const string anchor = "--anchor-history";
        string[][] malformed =
        [
            [authority, directory, anchor],
            [authority, directory, anchor, ""],
            [authority, directory, anchor, "relative"],
            [authority, directory, anchor, preimages, "--initialize"],
            [authority, directory, "--initialize", preimages],
            ["--workstation-policy-writer", directory, anchor, preimages],
        ];
        foreach (var args in malformed)
            Assert.Equal(2, await ServerApp.TryRunWorkstationPolicyAsync(args, AnchorAsync, CancellationToken.None));
        Assert.Equal(0, await ServerApp.TryRunWorkstationPolicyAsync([authority, directory, anchor, preimages],
            AnchorAsync, CancellationToken.None));

        Task<int> AnchorAsync(string parsedAuthority, string parsedPreimages, CancellationToken cancellationToken)
        {
            Assert.Equal(directory, parsedAuthority);
            Assert.Equal(preimages, parsedPreimages);
            Assert.False(cancellationToken.IsCancellationRequested);
            return Task.FromResult(0);
        }
    }

    private static async Task<(OwnedPolicyGroup, VerifiedInferenceScope)> ConfirmHistoryGroupAsync(WorkstationPolicyState authority,
        OwnedPolicyStore store, WorkstationConversationKind kind, CancellationToken ct, int proofStart = 1)
    {
        const string digits = "0123456789ABCDEF";
        var proofs = new WorkstationProofs(new(digits[proofStart], 64), new(digits[proofStart + 1], 64),
            new(digits[proofStart + 2], 64), new(digits[proofStart + 3], 64));
        var caller = new WorkstationCaller(Guid.NewGuid(), "owner", proofs, kind);
        Assert.True(await authority.BindCallerAsync(caller, ct));
        var bootstrap = Assert.IsType<VerifiedInferenceScope>(caller.Scope(caller.Proofs.Bootstrap, PrivateEngine));
        var group = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(bootstrap, null, true, ct));
        await store.InitializeConfirmedGroupAsync(group, ct);
        Assert.True(await authority.ConfirmCallerAsync(caller.Session, store.Identity, caller.Owner, group.Group, PrivateEngine,
            await store.ReadConfirmedRootEvidenceAsync(ct), ct));
        var scope = new VerifiedInferenceScope(group.Owner, OwnedInferencePermission.Read, existingGroup: group.Group, allow: group.Allow);
        return (group, scope);
    }

    private static async Task<OwnedPolicyStore.GroupSnapshot> ReadHistorySnapshotAsync(string path, string group,
        CancellationToken ct) => Assert.IsType<OwnedPolicyStore.GroupSnapshot>(JsonSerializer.Deserialize(
            await File.ReadAllBytesAsync(path + "." + group + ".confirmed", ct), OwnedPolicyJsonContext.Default.GroupSnapshot));

    private sealed class DropNextGroupCommitReply(WorkstationPolicyState authority) : IOwnedPolicyGroupEvidenceAuthority
    {
        internal bool Drop { get; set; }

        public ValueTask<OwnedPolicyHead?> ReadAsync(Guid store, string owner, string group, CancellationToken ct) =>
            authority.ReadAsync(store, owner, group, ct);

        public ValueTask<bool> CompareAndCommitAsync(Guid store, string owner, string group, OwnedPolicyHead? previous,
            OwnedPolicyHead proposed, CancellationToken ct) => ValueTask.FromResult(false);

        public async ValueTask<bool> CompareAndCommitEvidenceAsync(Guid store, string owner, string group, OwnedPolicyHead? previous,
            OwnedPolicyHead proposed, byte[] evidence, CancellationToken ct)
        {
            var accepted = await authority.CompareAndCommitEvidenceAsync(store, owner, group, previous, proposed, evidence, ct);
            if (accepted && Drop)
            {
                Drop = false;
                throw new IOException("The fixture lost the reply after authority publication.");
            }
            return accepted;
        }
    }
}
