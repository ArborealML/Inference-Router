using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Tomlyn.Model;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    [Fact]
    public async Task StockProcessSeedUsesTheVerifiedSupervisedReceipt()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var seed = await SeedStockProcessAsync(Path.Combine(_directory.FullName, "ingress"), guard.Token);
        Assert.Equal(seed.Initial.Operation, seed.Checkpoint.State.AppliedLaunch?.Operation);
        Assert.Equal(SupervisedLaunchJournal.LastRevision, seed.OperationHead.Revision);
        var successor = Assert.Single(seed.Configuration.Catalog.Targets, target => target.Key.Engine == QwenEngineName);
        Assert.Equal(new ServingBackendProfile(successor.Key.Model, "256k-4", 256000, 4), seed.ProfileFor(successor));
    }

    [Theory]
    [InlineData(DeepSeekPairModel, DeepSeekEngineName, 29195)]
    [InlineData(QwenPairModel, QwenEngineName, 29196)]
    public async Task StockProcessSeedCanCommissionASecondDisjointDomain(string model, string engine, int port)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var seed = await SeedStockProcessAsync(Path.Combine(_directory.FullName, "ingress"), guard.Token, alternate: true, initialModel: model);
        Assert.Equal("fixture-partition-secondary", seed.Scope.Commission.Head.Partition);
        Assert.Equal("secondary-" + engine, seed.Initial.Plan.Engine);
        Assert.Equal(model, seed.Initial.Plan.Model);
        Assert.Equal(port, Assert.Single(seed.Configuration.Catalog.Targets, target => target.Plan == seed.Initial.Plan).Endpoint.Port);
    }

    [Fact]
    public async Task StockProcessLeafRuntimeAcceptsTheCheckedCommissionedEngineWithoutALocalGroup()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var seed = await SeedStockProcessAsync(Path.Combine(_directory.FullName, "ingress"), guard.Token);
        var config = seed.Configuration.Configuration;
        var scope = seed.Scope.Reservation;
        var engine = config.Engines[seed.Initial.Plan.Engine];
        Assert.Null(engine.LifecycleGroup);
        Assert.True(engine.Docker?.HasUnqualifiedTargetDocker);
        Assert.Throws<RouterConfigException>(() => new EngineRuntime(engine, config, new EventRing()));

        var domain = new ExactTicketAdmission.DomainIdentity(scope.Enrollment!.Group, scope.Enrollment.Generation);
        var host = new FakeHost();
        var staging = new HostClosedRouteStaging(host.FindLaunch, static (_, _) => default, enrolledDomain: domain);
        var authority = new OfflineCommissionedAuthority(scope, host, staging);
        var members = config.Engines.Values.ToDictionary(definition => definition.Name, _ => (HostStagedRuntimeFixture?)
            new HostStagedRuntimeFixture(static (_, _) => Task.FromResult<HostStagedReadiness?>(null)), StringComparer.Ordinal);
        var enrollment = new HostManagerEnrollment(domain, new HostLifecycleCoordinator(scope.Slot, host, staging), staging, authority,
            members, static _ => null, static (_, _) => null);
        var manager = new InProcessHostManager([enrollment]);
        await using var runtime = new EngineRuntime(engine, config, new EventRing(), handler: null, lifecycle: null,
            dispatchHint: null, hostEnrollment: manager.Bind(engine));
        Assert.Equal(engine.Name, runtime.Name);
        Assert.Equal(0, host.Creates);
    }

    private async Task<StockSeed> SeedStockProcessAsync(string ingress, CancellationToken ct, bool alternate = false,
        string initialModel = DeepSeekPairModel)
    {
        var (original, pairClaim, grants) = alternate ? SecondaryStockPair(ingress) : EnrolledPairTopologyFixture(ingress);
        var document = ReadDeepSeekQwenDocument(original);
        document["auto_switch"] = true;
        foreach (var member in pairClaim.Members)
        {
            var engine = DeepSeekQwenEngineTable(document, member.Engine);
            Assert.IsType<TomlTable>(engine["docker"])["api_version"] = SupervisedApiVersion;
            var models = Assert.IsType<TomlTable>(engine["catalog"]);
            var model = Assert.IsType<TomlTable>(models[member.Model]);
            var tiers = Assert.IsType<TomlTableArray>(model["serving"]);
            model["serving"] = new TomlTableArray { Assert.Single(tiers, tier => Equals(tier["name"], member.Tier)) };
            model["default_profile"] = member.Tier;
            engine["catalog"] = new TomlTable { [member.Model] = model };
        }

        var toml = WriteDeepSeekQwenDocument(document);
        var pair = RouterConfigLoader.PrepareEnrolledPair(toml, pairClaim.Head.Slot, pairClaim, _ => grants);
        var approvals = alternate ? pair.Members.Select(member => new SupervisedLaunchApproval(
            HostInitialLaunchIntent.Freeze(member.Plan, System.Text.Encoding.UTF8.GetBytes(member.CreateJson)),
            member.Image, SupervisedApiVersion)).ToImmutableArray() : FixtureCommissionApprovals(pair);
        var scope = HostReservation.ProvisionEnrolled(ReservationPath, new(grants.Head.Partition, grants.Head.Generation));
        var commission = new SupervisedLaunchCommission(scope, grants, approvals);
        var first = Assert.Single(pair.Members, member => member.Plan.Model == initialModel);
        var frozen = Assert.IsType<SupervisedLaunchApproval>(commission.Approval(first.Plan.Engine));
        var raw = Convert.FromBase64String(frozen.Intent.CreateBytes);
        var create = Assert.IsType<DockerCreateRequest>(JsonSerializer.Deserialize(raw, DockerJsonContext.Default.DockerCreateRequest));
        var inventory = new SupervisedImageAtSocket(grants.Head.Daemon, ingress, SupervisedApiVersion, first.Image.Id, first.Image);
        var creation = new SupervisedDaemonCreateSeed(ingress, SupervisedApiVersion, ReceiptInstance, raw, first.Image, create,
            first.Plan.BackendRoute, first.Endpoint, grants.Devices);
        var daemon = new SupervisedFixtureDaemon(scope, grants.Head, inventory, creation, ReceiptInstance, SupervisedApiVersion);
        var observer = new SupervisedFixtureObserver(commission, daemon);
        var head = new SupervisedFixtureHead();
        var journal = new SupervisedLaunchJournal(scope, head);
        var port = new SupervisedFixturePort(journal, daemon, raw);
        var launcher = new SupervisedInitialLaunch(scope, grants.Head.Slot, head, observer, port, new ReceiptOnlyProvider(), ReceiptStaging());
        launcher.ProvisionJournal();
        var applied = Assert.IsType<HostAppliedIngressClosed>(await launcher.RunAsync(first.Plan.Engine, toml, pairClaim, ct)).Receipt;
        var operationHead = Assert.IsType<SupervisedLaunchJournalHead>(head.Current);
        var initial = new HostCheckpointLaunchEffect(applied.Operation, applied.Intent.Plan, applied.InstanceId);
        var checkpointLock = Path.Combine(_directory.FullName, "checkpoint.lock");
        HostEffectCheckpoint.ProvisionNew(checkpointLock);
        var resident = new HostEffectCheckpointState(HostEffectCheckpointState.FormatVersion, 1, 1, HostCheckpointPhase.Resident, initial);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(resident, HostEffectCheckpointJsonContext.Default.HostEffectCheckpointState);
        await File.WriteAllBytesAsync(checkpointLock + ".checkpoint", [.. SHA256.HashData(bytes), .. bytes], ct);
        await File.WriteAllBytesAsync(Path.Combine(scope.AuthorityDirectory, "supervised-launch.successors"), [], ct);

        var catalog = new EnrolledCatalogAuthority(grants.Head,
            [.. grants.Members.Select(member => new EnrolledCatalogEngineGrant(member.Member.Engine, grants.Head.Daemon, member.SocketPath))],
            [.. pair.Members.Select(member =>
            {
                var plan = member.Plan;
                return new EnrolledCatalogApproval(
                    new(new(plan.Engine, plan.Model, plan.Tier!), plan.Configuration, plan.BackendRoute, member.Endpoint, plan.Digest()),
                    Assert.IsType<SupervisedLaunchApproval>(commission.Approval(plan.Engine)));
            })], grants.Devices, []);
        var claim = new EnrolledCatalogClaim(catalog.Head, catalog.Engines, [.. catalog.Approvals.Select(approval => approval.Plan)], catalog.Devices);
        var checkedConfiguration = RouterConfigLoader.PrepareEnrolledConfiguration(toml, grants.Head.Slot, claim, catalog);
        Assert.Equal(2, checkedConfiguration.Catalog.Targets.Length);
        var snapshot = new CatalogAuthoritySnapshot(new(scope, catalog.Head.Slot), catalog);
        return new(toml, new(scope, catalog), snapshot, claim, checkedConfiguration, checkpointLock,
            HostEffectCheckpoint.ReadInstalledCommitment(checkpointLock), initial, operationHead);
    }

    private static (string Text, EnrolledPairClaim Claim, EnrolledPairAuthority Authority) SecondaryStockPair(string ingress)
    {
        var (original, claim, authority) = EnrolledPairTopologyFixture(ingress,
            new Uri("http://127.0.0.1:29195/v1"), new Uri("http://127.0.0.1:29196/v1"));
        var document = ReadDeepSeekQwenDocument(original);
        var tables = Assert.IsType<TomlTable>(document["engine"]);
        foreach (var member in claim.Members)
        {
            var table = tables[member.Engine];
            Assert.True(tables.Remove(member.Engine));
            tables.Add("secondary-" + member.Engine, table);
        }
        var text = WriteDeepSeekQwenDocument(document);
        using var stream = OpenPairResource("selector-reference.json");
        using var oracle = JsonDocument.Parse(stream);
        var grants = authority.Members.Select(grant =>
        {
            var originalMember = grant.Member;
            var name = "secondary-" + originalMember.Engine;
            var individual = ReadDeepSeekQwenDocument(text);
            individual["engine"] = new TomlTable { [name] = DeepSeekQwenEngineTable(individual, name) };
            var engine = LoadDeepSeekQwenEngine(WriteDeepSeekQwenDocument(individual), name);
            var model = engine.Catalog[originalMember.Model];
            var profile = Assert.Single(model.ServingProfiles, tier => tier.Name == originalMember.Tier);
            var launch = new LifecycleTarget(engine.Name, originalMember.Model, profile, model);
            var archived = Assert.Single(oracle.RootElement.EnumerateArray(), row =>
                row.GetProperty("engine").ValueEquals(originalMember.Engine) &&
                row.GetProperty("model").ValueEquals(originalMember.Model) &&
                row.GetProperty("tier").ValueEquals(originalMember.Tier));
            var create = ReadPairCreate(archived.GetProperty("create"));
            Assert.IsType<Dictionary<string, string>>(create.Labels)[DockerLifecycleProvider.LabelEngine] = engine.Name;
            var plan = DeepSeekQwenCheckpoint(engine, launch, Assert.IsType<DockerImageIdentity>(engine.Docker?.ImageIdentity), create);
            return new EnrolledPairMemberGrant(new(engine.Name, plan.Model, profile.Name, plan.Configuration, plan.BackendRoute),
                grant.SocketPath, engine.Endpoint, plan.Digest());
        }).ToImmutableArray();
        var head = authority.Head with { Slot = "fixture-slot-secondary", Partition = "fixture-partition-secondary", Daemon = "fixture-daemon-secondary" };
        ImmutableArray<string> devices = ["fixture-device-c", "fixture-device-d"];
        return (text, new(head, [.. grants.Select(grant => grant.Member)], devices), new(head, grants, devices));
    }

    private sealed record StockSeed(string Toml, EnrolledSuccessorScope Scope, CatalogAuthoritySnapshot Catalog,
        EnrolledCatalogClaim Claim, CheckedEnrolledConfiguration Configuration, string CheckpointPath,
        HostEffectCheckpointCommitment Checkpoint, HostCheckpointLaunchEffect Initial, SupervisedLaunchJournalHead OperationHead)
    {
        internal ServingBackendProfile ProfileFor(CheckedEnrolledTarget target)
        {
            var engine = Configuration.Configuration.Engines[target.Key.Engine];
            var picked = Assert.Single(engine.Catalog[target.Key.Model].ServingProfiles, tier => tier.Name == target.Key.Profile);
            return new(target.Key.Model, picked.Name, picked.MaxContext, picked.MaxSlots);
        }
    }

    private static void WriteFrame<T>(string path, T record, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> metadata)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(record, metadata);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(length, payload.Length);
        file.Write(length);
        file.Write(payload);
    }
}
