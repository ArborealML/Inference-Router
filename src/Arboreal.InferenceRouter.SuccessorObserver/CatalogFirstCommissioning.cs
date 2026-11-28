using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.OperationHead;
using Microsoft.Win32.SafeHandles;

namespace Arboreal.InferenceRouter.SuccessorObserver;

internal sealed record CatalogFirstLocalSettings(int Version, string Reservation, HostEnrollmentScope Enrollment, string CheckpointLock)
{
    internal HostReservationScope Provision()
    {
        if (Version != 1 || Enrollment is not { IsValid: true } || !ObserverBootstrap.IsCanonicalPath(Reservation) ||
            !ObserverBootstrap.IsCanonicalPath(CheckpointLock))
            throw new IOException("First-resident local state is not pristine.");

        var catalogPath = HostReservationScope.CatalogDirectory(Reservation);
        var scopePath = HostReservationScope.CatalogEntry(Reservation);
        string[] files = [Reservation, Reservation + ".lock", Reservation + ".new", CheckpointLock,
            CheckpointLock + ".checkpoint", CheckpointLock + ".checkpoint.new"];
        if (files.Distinct(StringComparer.Ordinal).Count() != files.Length || files.Any(path => path == catalogPath ||
            path.StartsWith(catalogPath + "/", StringComparison.Ordinal) || Exists(path)) || Exists(scopePath))
            throw new IOException("First-resident local paths collide with installed state.");

        var owner = OperationHeadLinux.EffectiveUid();
        var reservationDirectory = Path.GetDirectoryName(Reservation)!;
        var checkpointDirectory = Path.GetDirectoryName(CheckpointLock)!;
        using var reservationParent = OperationHeadLinux.OpenDirectory(reservationDirectory);
        using var checkpointParent = OperationHeadLinux.OpenDirectory(checkpointDirectory);
        var reservationRoot = OperationHeadLinux.CheckCommissioningDirectory(reservationParent, owner);
        var checkpointRoot = OperationHeadLinux.CheckCommissioningDirectory(checkpointParent, owner);
        var catalogName = Path.GetFileName(catalogPath);
        using var catalog = OperationHeadLinux.OpenCommissioningDirectory(reservationParent, catalogName, requireNew: false);
        var protectedCatalog = OperationHeadLinux.CheckCommissioningDirectory(catalog, owner, reservationRoot);
        var scope = new HostReservationScope(Reservation, Guid.NewGuid(), Enrollment);
        var scopeName = scope.Identity.ToString("N");
        using var authority = OperationHeadLinux.OpenCommissioningDirectory(catalog, scopeName, requireNew: true);
        var protectedAuthority = OperationHeadLinux.CheckCommissioningDirectory(authority, owner, protectedCatalog);
        foreach (var name in new[] { EnrolledSuccessorFileJournal.FileName, ServingBrokerFileStore.FenceName, ServingBrokerFileStore.RecordsName })
            WriteFile(authority, name);

        WriteFile(reservationParent, Path.GetFileName(Reservation) + ".lock");
        WriteFile(reservationParent, Path.GetFileName(Reservation), file => HostReservation.WriteEnrolledGenesis(file, scope));
        WriteFile(checkpointParent, Path.GetFileName(CheckpointLock));
        WriteFile(checkpointParent, Path.GetFileName(CheckpointLock) + ".checkpoint", HostEffectCheckpoint.WriteGenesis);
        WriteFile(catalog, Path.GetFileName(scopePath), file =>
            JsonSerializer.Serialize(file, scope, HostReservationJsonContext.Default.HostReservationScope));

        OperationHeadLinux.Sync(authority);
        OperationHeadLinux.Sync(catalog);
        OperationHeadLinux.Sync(reservationParent);
        OperationHeadLinux.Sync(checkpointParent);
        VerifyDirectory(reservationDirectory, reservationRoot);
        VerifyDirectory(checkpointDirectory, checkpointRoot);
        VerifyDirectory(catalogPath, protectedCatalog);
        VerifyDirectory(scope.AuthorityDirectory, protectedAuthority);
        if (HostReservation.ReadEnrolled(scope).Record.Revision != 0 ||
            HostEffectCheckpoint.ReadInstalledState(CheckpointLock) != HostEffectCheckpointState.Genesis)
            throw new IOException("First-resident genesis did not read back under the protected names.");
        return scope;

        void VerifyDirectory(string path, OperationHeadLinux.Entry expected)
        {
            using var opened = OperationHeadLinux.OpenDirectory(path);
            var found = OperationHeadLinux.CheckCommissioningDirectory(opened, owner);
            if (!found.SameMount(expected) || found.Inode != expected.Inode || found.Mode != expected.Mode || found.Gid != expected.Gid)
                throw OperationHeadLinux.InvalidObject();
        }
    }

    private static void WriteFile(SafeFileHandle parent, string name, Action<FileStream>? write = null)
    {
        using var handle = OperationHeadLinux.CreateSharedRecord(parent, name);
        using var file = new FileStream(handle, FileAccess.Write);
        write?.Invoke(file);
        file.Flush(flushToDisk: true);
    }

    private static bool Exists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}

internal sealed record CatalogFirstProjectionInput(int Version, CatalogAuthorityScope Scope, string Daemon, string RouterId,
    ImmutableArray<string> Devices, ImmutableArray<string> SequentialRoutes, ImmutableArray<CatalogFirstRoute> Routes,
    EnrolledPlanKey Selected);

internal sealed record CatalogFirstRoute(string Engine, string BackendRoute);

// Creates reviewable offline bytes. Independent authorities still approve the exact first
// resident and install their pristine marker in a separate protection domain.
internal sealed record CatalogFirstProjection(CatalogAuthoritySnapshot Snapshot, EnrolledCatalogClaim Claim,
    EnrolledCatalogApproval ProposedFirst, EnrolledCatalogEngineGrant EngineGrant)
{
    internal static CatalogFirstProjection Create(CatalogFirstProjectionInput input, string toml)
    {
        if (input.Version != 1 || input.Scope is not { } scope || !scope.IsValid() || !HeadReadScope.IsName(input.Daemon) ||
            !HeadReadScope.IsName(input.RouterId) || input.Routes.IsDefaultOrEmpty || input.Routes.Any(static route => route is null))
            throw Refuse();

        var configuration = RouterConfigLoader.ReadCommissioningConfiguration(toml);
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(toml)));
        var managed = configuration.Engines.Values.Where(engine => engine.HasExplicitRouterLifecycle)
            .OrderBy(engine => engine.Name, StringComparer.Ordinal).ToArray();
        if (input.Routes.Length != managed.Length) throw Refuse();

        var grants = ImmutableArray.CreateBuilder<EnrolledCatalogEngineGrant>(managed.Length);
        var approvals = ImmutableArray.CreateBuilder<EnrolledCatalogApproval>();
        foreach (var engine in managed)
        {
            var routes = input.Routes.Where(route => route.Engine == engine.Name).Take(2).ToArray();
            if (routes is not [{ BackendRoute: { } route }] || !HeadReadScope.IsName(route) ||
                engine.Lifecycle != EngineLifecycleKind.Docker || engine.Docker is not { ImageIdentity: { } image, ApiVersion: { } api } docker ||
                docker.RouterId != input.RouterId || !SupervisedLaunchApproval.IsPinnedApiVersion(api) ||
                !DockerLifecycleProvider.TryParseUnixSocket(docker.Socket, out var socket) || !ObserverBootstrap.IsCanonicalPath(socket))
                throw Refuse();

            grants.Add(new(engine.Name, input.Daemon, socket));
            var resolver = new VerifiedDispatchTargetResolver(engine);
            foreach (var (model, entry) in engine.Catalog.OrderBy(item => item.Key, StringComparer.Ordinal))
            foreach (var profile in entry.ServingProfiles)
            {
                var (target, plan, create) = resolver.ResolveProjection(model, profile.Name, resident: null, identity, route);
                var intent = HostInitialLaunchIntent.Freeze(plan,
                    JsonSerializer.SerializeToUtf8Bytes(create, DockerJsonContext.Default.DockerCreateRequest));
                approvals.Add(new(new(new(engine.Name, model, profile.Name), identity, route, target.Endpoint, target.PlanDigest),
                    new(intent, image, api)));
            }
        }

        var enrollment = scope.Reservation.Enrollment!;
        var head = new EnrolledPairHead(scope.Slot, enrollment.Group, input.Daemon, input.RouterId,
            enrollment.Generation, Revision: 0, Digest: new string('0', 64));
        var catalog = new EnrolledCatalogAuthority(head, grants.MoveToImmutable(), approvals.ToImmutable(), input.Devices, input.SequentialRoutes);
        var draft = new CatalogAuthoritySnapshot(scope, catalog);
        head = head with { Digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            draft, ObserverBootstrapJson.Default.CatalogAuthoritySnapshot))) };
        catalog = catalog with { Head = head };
        var snapshot = new CatalogAuthoritySnapshot(scope, catalog);
        if (!snapshot.IsEvidenceFor(scope) || catalog.Approvals.SingleOrDefault(approval => approval.Plan.Key == input.Selected) is not { } selected)
            throw Refuse();

        var claim = new EnrolledCatalogClaim(head, catalog.Engines, [.. catalog.Approvals.Select(approval => approval.Plan)], catalog.Devices);
        _ = EnrolledCatalog.Check(configuration, head.Slot, claim, catalog);
        return new(snapshot, claim, selected, catalog.Engines.Single(grant => grant.Engine == input.Selected.Engine));
    }

    private static IOException Refuse() => new("The exact first-resident catalog projection was refused.");
}
