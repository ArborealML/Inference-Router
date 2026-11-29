using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server.Commissioning;

namespace Arboreal.InferenceRouter.Server;

public static partial class ServerApp
{
    private const string WorkstationAuthorityOption = "--workstation-policy-authority";
    private const string WorkstationWriterOption = "--workstation-policy-writer";
    private const string WorkstationControlOption = "--workstation-policy-control";

    private static async Task AcceptWorkstationPolicyAsync(HttpContext context, RequestDelegate next,
        WorkstationPolicyServing workstation, OwnedPrivateServerComposition composition, TimeProvider clock)
    {
        var request = context.Request;
        if (context.Connection.LocalPort == workstation.Ordinary.Port)
        {
            if (request.Headers.ContainsKey(PolicyGroupHeader) || request.Path.StartsWithSegments("/admin/policy", StringComparison.OrdinalIgnoreCase))
                await OwnedScopeError(context).ConfigureAwait(false);
            else await next(context).ConfigureAwait(false);
            return;
        }
        if (context.Connection.LocalPort != workstation.Protected.Port || !request.IsHttps ||
            request.Headers.ContainsKey(ProtectedIngressProtocol.Forward))
        {
            await IngressRefused(context).ConfigureAwait(false);
            return;
        }
        if ((!HttpMethods.IsGet(request.Method) || request.Path != "/healthz") && !ProtectedIngressProtocol.Allows(request))
        {
            await WriteErrorAsync(context, 404, "not_found", "this path is unavailable on the protected workstation listener")
                .ConfigureAwait(false);
            return;
        }
        var deadline = TimeSpan.FromMilliseconds(workstation.DeadlineMs);
        if (ProtectedIngressProtocol.IsInference(request))
            context.Items[ProtectedInferenceRequest] = new OwnedHttpAdmission(false) { Deadline = clock.GetUtcNow() + deadline };
        await RunWithinIngressDeadlineAsync(context, (current, _) => AuthorizeOwnedRequestAsync(current, next, composition),
            deadline, clock).ConfigureAwait(false);
    }

    public static Task<int?> TryRunWorkstationPolicyAsync(string[] args) =>
        TryRunWorkstationPolicyAsync(args, null, CancellationToken.None);

    internal static async Task<int?> TryRunWorkstationPolicyAsync(string[] args,
        Func<string, string, CancellationToken, Task<int>>? anchorHistoryForTests, CancellationToken cancellationToken)
    {
        if (!Array.Exists(args, IsWorkstationPolicyOption)) return null;
        var preimageDirectory = args is [WorkstationAuthorityOption, _, "--anchor-history", var preimages] ? preimages : null;
        if (!OperatingSystem.IsLinux() || args is not [_, { Length: > 0 } directory, ..] ||
            !ProtectedIngressStartup.IsCanonicalPath(directory) || args is not
            ([WorkstationAuthorityOption or WorkstationWriterOption, _] or
             [WorkstationAuthorityOption or WorkstationWriterOption, _, "--initialize"] or
             [WorkstationAuthorityOption, _, "--anchor-history", { Length: > 0 }] or [WorkstationControlOption, _, ..]) ||
            preimageDirectory is not null && !ProtectedIngressStartup.IsCanonicalPath(preimageDirectory))
        {
            Console.Error.WriteLine("Usage on Linux x64: serve --workstation-policy-authority DIRECTORY [--initialize | --anchor-history PREIMAGE_DIRECTORY], serve --workstation-policy-writer DIRECTORY [--initialize], or serve --workstation-policy-control RUNTIME_DIRECTORY ACTION.");
            return 2;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        try
        {
            return args[0] switch
            {
                WorkstationControlOption => await RunWorkstationControlAsync(directory, args[2..], stop.Token).ConfigureAwait(false),
                WorkstationWriterOption => await WorkstationPolicyWriter.RunAsync(directory, args.Length == 3, stop.Token).ConfigureAwait(false),
                WorkstationAuthorityOption when preimageDirectory is not null && anchorHistoryForTests is not null =>
                    await anchorHistoryForTests(directory, preimageDirectory, stop.Token).ConfigureAwait(false),
                _ => await WorkstationPolicyService.RunAsync(directory, args.Length == 3, stop.Token, preimageDirectory).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            if (preimageDirectory is null) return 0;
            Console.Error.WriteLine("Workstation history maintenance was interrupted. Run it again before starting the services.");
            return 1;
        }
        catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
        {
            Console.Error.WriteLine("The workstation policy authority could not complete the protected operation.");
            return 1;
        }

        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.Cancel();
        }
    }

    private static bool IsWorkstationPolicyOption(string argument) =>
        argument is WorkstationAuthorityOption or WorkstationWriterOption or WorkstationControlOption ||
        argument.StartsWith(WorkstationAuthorityOption + "=", StringComparison.Ordinal) ||
        argument.StartsWith(WorkstationWriterOption + "=", StringComparison.Ordinal) ||
        argument.StartsWith(WorkstationControlOption + "=", StringComparison.Ordinal);

    [SupportedOSPlatform("linux")]
    private static async Task<int> RunWorkstationControlAsync(string runtime, string[] args, CancellationToken ct)
    {
        if (!OperationHeadLinux.Supported || OperationHeadLinux.EffectiveUid() != 0) return 1;
        WorkstationPolicyAdminRequest request;
        switch (args)
        {
            case [("fresh" or "migrate") and var isolation, var owner, var uuid]
                when OwnedPrivatePolicy.IsIdentifier(owner) && Guid.TryParseExact(uuid, "D", out var conversation) &&
                     conversation != Guid.Empty:
            {
                using var input = Console.OpenStandardInput();
                var limit = new byte[1025];
                var length = await input.ReadAtLeastAsync(limit, limit.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
                if (length is <= 0 or > 1024 || JsonSerializer.Deserialize(limit.AsSpan(0, length),
                        WorkstationPolicyServiceJson.Default.WorkstationProofs) is not { } proofs || !proofs.IsValid()) return 2;
                request = new(WorkstationPolicyAdminOperation.Enroll, Guid.NewGuid(), new(conversation, owner, proofs,
                    isolation == "fresh" ? WorkstationConversationKind.Fresh : WorkstationConversationKind.Legacy));
                break;
            }
            case ["pending"]:
                request = new(WorkstationPolicyAdminOperation.ReadLowerings, Guid.NewGuid());
                break;
            case ["approve", var storeText, var group, var revisionText, var op]
                when Guid.TryParseExact(storeText, "D", out var store) && store != Guid.Empty &&
                     Guid.TryParseExact(group, "N", out var groupId) && groupId.ToString("N") == group &&
                     long.TryParse(revisionText, NumberStyles.None, CultureInfo.InvariantCulture, out var revision) && revision > 0 &&
                     OwnedPrivatePolicy.IsIdentifier(op):
            {
                if (Console.IsInputRedirected || Console.IsOutputRedirected) return 2;
                var lookup = new WorkstationApprovalLookup(store, group, revision, op);
                var pending = await SendWorkstationControlAsync(runtime,
                    new(WorkstationPolicyAdminOperation.ReadLowerings, Guid.NewGuid(), Lookup: lookup), ct).ConfigureAwait(false);
                if (!pending.Accepted || pending.Lowerings is not [{ Intent: { } intent }] || !lookup.Matches(intent)) return 1;
                Console.WriteLine(FormattableString.Invariant(
                    $"Lower sensitivity for owner {intent.Owner}, group {intent.Group}, store {intent.PolicyStore}, revision {intent.ExpectedRevision}."));
                Console.WriteLine("Type the exact operation identifier to approve " + intent.Operation + ".");
                if (await Console.In.ReadLineAsync(ct).ConfigureAwait(false) != intent.Operation) return 1;
                request = new(WorkstationPolicyAdminOperation.ApproveLowering, Guid.NewGuid(), Intent: intent);
                break;
            }
            default:
                Console.Error.WriteLine("Policy control actions are fresh OWNER SESSION, migrate OWNER SESSION, pending, or approve STORE GROUP REVISION OPERATION.");
                return 2;
        }
        var reply = await SendWorkstationControlAsync(runtime, request, ct).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(reply, WorkstationPolicyServiceJson.Default.WorkstationPolicyAdminReply));
        return reply.Accepted ? 0 : 1;
    }

    [SupportedOSPlatform("linux")]
    private static async Task<WorkstationPolicyAdminReply> SendWorkstationControlAsync(string runtime,
        WorkstationPolicyAdminRequest request, CancellationToken ct)
    {
        using var directory = OperationHeadLinux.OpenDirectory(runtime);
        _ = OperationHeadLinux.DirectoryEntry(directory, 0, runtime: true);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(ct);
        exchange.CancelAfter(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path.Combine(runtime, WorkstationPolicyService.SocketName)),
            exchange.Token).ConfigureAwait(false);
        if (!HeadReadV1Endpoint.IsAuthorizedRequester(socket, 0)) throw new OwnedPolicyAuthorityUnavailableException();
        using var stream = new NetworkStream(socket, ownsSocket: false);
        var json = WorkstationPolicyServiceJson.Default;
        await BoundedJsonFrame.WriteAsync(stream, request, json.WorkstationPolicyAdminRequest, WorkstationPolicyService.FrameLimit,
            exchange.Token).ConfigureAwait(false);
        var reply = await BoundedJsonFrame.ReadAsync(stream, json.WorkstationPolicyAdminReply, WorkstationPolicyService.FrameLimit,
            exchange.Token).ConfigureAwait(false);
        if (reply.Operation != request.Operation || reply.Nonce != request.Nonce) throw new OwnedPolicyAuthorityUnavailableException();
        return reply;
    }
}
