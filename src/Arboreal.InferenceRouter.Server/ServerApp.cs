using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Arboreal.InferenceRouter;
using Microsoft.AspNetCore.Http;

namespace Arboreal.InferenceRouter.Server;

/// <summary>HTTP composition root: builds the minimal-API server around a RouterCore.
/// AOT strategy: CreateSlimBuilder + statically declared handlers; JSON bodies are read as raw
/// bytes and forwarded verbatim to engines (full OpenAI surface incl. tools/multimodal without
/// DTO binding); responses are raw passthrough bytes; admin DTOs use AirServerJson.</summary>
public static partial class ServerApp
{
    private const string PrivateChatPath = "/v1/chat/completions/private";
    private const string PrivateRouteProtocol = "X-Air-Private-Route-Protocol";
    private const string PrivateRouteVersion = "private-only-v1";
    public static bool TryReadConfigOption(ReadOnlySpan<string> args, out string? path, List<string>? remaining = null)
    {
        path = null;
        foreach (var arg in args)
        {
            if (ReadRole(arg) is null && !IsWorkstationPolicyOption(arg) && arg != "--commercial-authority" &&
                !arg.StartsWith("--commercial-authority=", StringComparison.Ordinal)) continue;
            Console.Error.WriteLine("error: protected serving roles require protected startup");
            return false;
        }
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is not ("--config" or "-c"))
            {
                remaining?.Add(args[i]);
                continue;
            }
            if (++i >= args.Length || args[i].Length == 0 || args[i][0] == '-')
            {
                Console.Error.WriteLine("error: --config requires a file path");
                return false;
            }
            path ??= args[i];
        }
        return true;
    }

    public static WebApplication Build(string[] args, string? configPath = null, RouterConfig? configOverride = null)
        => Build(args, configPath, configOverride, TimeProvider.System);

    // A protected bootstrap supplies the enrolled physical providers and certified issuers.
    // Both modes use the same server, endpoints, scheduler and queues.
    internal static WebApplication BuildCommissioned(string[] args,
        IReadOnlyList<HostManagerEnrollment> enrollments, string? configPath = null, RouterConfig? configOverride = null,
        TimeProvider? clock = null, TimeSpan? drainBudget = null)
    {
        if (enrollments.Count == 0 || enrollments.Any(static enrollment => enrollment.Issuer is not Lifecycle.ICommissionedServingAuthority))
            throw new RouterConfigException("Commissioned startup requires a certified physical serving authority for every enrollment.");
        return Build(args, configPath, configOverride, clock ?? TimeProvider.System,
            hostManager: new InProcessHostManager(enrollments, drainBudget));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "Owned by the DI container: disposed (async) when the WebApplication is disposed in RunAsync.")]
    internal static WebApplication Build(string[] args, string? configPath, RouterConfig? configOverride,
        TimeProvider streamClock, Func<EngineDefinition, Lifecycle.IEngineLifecycleProvider>? lifecycleFactory = null,
        Func<EngineDefinition, HttpMessageHandler>? httpHandlerFactoryForTests = null, string? reloadTokenForTests = null,
        Func<string?>? readTargetResetOptInForTests = null, TimeProvider? adminSwitchClockForTests = null,
        OwnedPrivateServerComposition? ownedComposition = null, InProcessHostManager? hostManager = null,
        bool startDispatcher = true,
        DirectChatDispatch? directChat = null, IPEndPoint? protectedListen = null,
        ProtectedIngressWriter? protectedIngress = null, TimeProvider? routerClock = null, ProtectedWriterTuning? tuning = null,
        WorkstationPolicyServing? workstation = null, BackgroundConfiguration? background = null)
    {
        configPath = RouterConfigLoader.ResolveFilePath(configPath);
        var credential = background is not null ? background.ReloadToken : configOverride is null && hostManager is null
            ? reloadTokenForTests ?? Environment.GetEnvironmentVariable("ARBOREAL_ROUTER_RELOAD_TOKEN")
            : null;
        FileReloadEndpoint? reload = null;
        ReloadConfiguration? loaded = background?.Reload ?? workstation?.Configuration;
        string? targetResetInstance = null;
        var instance = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(credential))
        {
            var path = Path.GetFullPath(configPath);
            loaded ??= RouterConfigLoader.LoadForReload(File.ReadAllText(path), path);
            reload = new FileReloadEndpoint(path, credential, instance);
            var resetOptIn = readTargetResetOptInForTests is { } readOptIn
                ? readOptIn() : Environment.GetEnvironmentVariable("ARBOREAL_ROUTER_TARGET_RESET_ENABLED");
            if (string.Equals(resetOptIn, "true", StringComparison.OrdinalIgnoreCase))
                targetResetInstance = instance;
        }
        var config = background?.Config ?? configOverride ?? loaded?.Config ?? RouterConfigLoader.LoadFile(configPath);
        var concurrency = background?.Concurrency ?? (configOverride is null && hostManager is null && (ownedComposition is null || workstation is not null)
            ? AdmissionConcurrency.Open(Environment.GetEnvironmentVariable("ARBOREAL_ROUTER_CONCURRENCY_FILE") ??
                Path.GetFullPath(configPath) + ".concurrency.json")
            : null);
        if (httpHandlerFactoryForTests is not null) config.HttpHandlerFactory = httpHandlerFactoryForTests;
        if (workstation is null
            ? config.OwnedPrivatePolicy != (ownedComposition is not null) || protectedIngress is not null && ownedComposition is null
            : config.OwnedPrivatePolicy || ownedComposition is null || hostManager is not null || protectedIngress is not null ||
                protectedListen is not null || directChat is not null)
            throw new RouterConfigException("Owned private policy requires a verified external composition.");
        var fixedRemote = protectedIngress is not null && hostManager?.IsRemoteOnly == true;
        var combinedCommercial = protectedIngress?.CombinedCommercial == true;
        if (workstation is null)
            ownedComposition?.Policy.ValidateTopology(config, lifecycleFactory is not null || targetResetInstance is not null ||
                hostManager is not null && !fixedRemote, fixedRemote ? hostManager : null, combinedCommercial);

        var builder = WebApplication.CreateSlimBuilder(args);
        if (workstation is not null)
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Configure(new ConfigurationBuilder().Build());
                options.Listen(workstation.Ordinary.Address, workstation.Ordinary.Port);
                ProtectedIngressStartup.Listen(options, workstation.Protected, workstation.Identity,
                    ProtectedIngressStartup.PreRequestTimeout(workstation.DeadlineMs));
            });
        if (protectedListen is not null && protectedIngress is not null)
            throw new RouterConfigException("Protected listeners require one serving authority.");
        if (protectedListen is not null)
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Configure(new ConfigurationBuilder().Build());
                options.Listen(protectedListen.Address, protectedListen.Port);
            });
        protectedIngress?.Configure(builder);
        builder.Services.AddSingleton(_ => new RouterCore(config, null, null, routerClock ?? TimeProvider.System,
            lifecycleFactory, reload: loaded, nativeResetStartupInstance: targetResetInstance,
            hostManager: hostManager, ownedPolicy: ownedComposition?.Policy, directChat: directChat,
            protectedFixedPlacement: fixedRemote, openWriterJournal: protectedIngress is null ? null : protectedIngress.OpenJournal,
            combinedCommercial: combinedCommercial, workstationRoute: workstation?.Route, concurrency: concurrency));
        builder.Services.AddSingleton(streamClock);
        builder.Services.AddSingleton(new AdminSwitchOperations(adminSwitchClockForTests ?? TimeProvider.System));

        var app = builder.Build();
        if (protectedIngress is not null)
            app.Use((ctx, next) => AcceptProtectedIngressAsync(ctx, next, protectedIngress, streamClock,
                tuning is not null));
        if (tuning is not null && protectedIngress is not null && ownedComposition is not null)
            app.Use((ctx, next) => AcceptTuningAsync(ctx, next, tuning, protectedIngress, ownedComposition, streamClock));
        if (workstation is not null)
            app.Use((ctx, next) => AcceptWorkstationPolicyAsync(ctx, next, workstation, ownedComposition!, streamClock));
        else if (ownedComposition is not null)
            app.Use((ctx, next) => AuthorizeOwnedRequestAsync(ctx, next, ownedComposition));
        // Explicit --urls / ASPNETCORE_URLS win over the config's listen address; setting
        // app.Urls at all replaces the host's address list, so only do it when needed.
        if (workstation is null && protectedListen is null && protectedIngress is null && string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
            app.Urls.Add(config.Listen);

        // Request-delegate lambdas: under PublishAot the RDG source generator rewrites every
        // Map* call into generated reflection-free invocation code, so the compile-time
        // IL2026/IL3050 signal is expected noise in non-publish IsAotCompatible builds only.
        // The AOT publish (the shipping artifact) is verified free of these warnings.
#pragma warning disable IL2026 // CA2026-like: RDG-rewritten Map* request delegates
#pragma warning disable IL3050 // Dynamic code (ReflectionMetadata) in Map* — RDG replaces it
        // OpenAI-compatible surface (passthrough).
        app.MapPost("/v1/chat/completions", (HttpContext ctx, RouterCore r, TimeProvider clock) => HandleInference(ctx, r, clock, trackServiceResponse: background is not null));
        app.MapPost("/v1/completions", (HttpContext ctx, RouterCore r, TimeProvider clock) => HandleInference(ctx, r, clock, trackServiceResponse: background is not null));
        app.MapMethods(PrivateChatPath, [HttpMethods.Options], (HttpContext ctx, RouterCore r) => HandlePrivateRouteCapability(ctx, r));
        app.MapPost(PrivateChatPath, (HttpContext ctx, RouterCore r, TimeProvider clock) => HandleInference(ctx, r, clock,
            trackServiceResponse: background is not null, privateOnly: true));
        app.MapPost(PiToolRunPath, (HttpContext ctx, RouterCore r) => HandlePiToolRun(ctx, r));
        app.MapDelete(PiToolRunPath, (HttpContext ctx, RouterCore r) => HandlePiToolRun(ctx, r));
        app.MapGet("/v1/models", (HttpContext ctx, RouterCore r) => HandleModels(ctx, r));

        // Admin / control surface.
        app.MapGet("/admin/catalog", (HttpContext ctx, RouterCore r) => HandleCatalog(ctx, r, instance));
        app.MapGet("/admin/catalog/private", (HttpContext ctx, RouterCore r) => HandleCatalog(ctx, r, instance, privateOnly: true));
        if (ownedComposition is not null)
        {
            app.MapPost(SensitivityPath, (HttpContext ctx, RouterCore r) => HandleOwnedSensitivityAsync(ctx, r));
            app.MapPost(UserLoweringPath, (HttpContext ctx, RouterCore r) => HandleOwnedSensitivityAsync(ctx, r, ownedComposition));
            app.MapPost(LoweringIntentPath, (HttpContext ctx, RouterCore r) => HandleOwnedSensitivityAsync(ctx, r, ownedComposition));
            app.MapPost(RootBindingPath, (HttpContext ctx) => HandleOwnedRootAsync(ctx, ownedComposition));
        }
        app.MapGet("/admin/status", (HttpContext ctx, RouterCore r) => HandleStatus(ctx, r));
        app.MapGet("/admin/thread-previews", (HttpContext ctx, RouterCore r) => HandleThreadPreviews(ctx, r));
        var stopObservers = background is null ? CancellationToken.None : app.Lifetime.ApplicationStopping;
        app.MapGet("/admin/events", (HttpContext ctx, RouterCore r) => HandleEvents(ctx, r, stopObservers));
        app.MapPost("/admin/threads", (HttpContext ctx, RouterCore r) => HandleThreads(ctx, r));
        app.MapPost("/admin/switch", (HttpContext ctx, RouterCore r, AdminSwitchOperations operations) =>
            HandleSwitch(ctx, r, operations));
        app.MapGet("/admin/switch/{operationId}", (string operationId, HttpContext ctx, AdminSwitchOperations operations) =>
            HandleSwitchLookup(ctx, operations, operationId));
        if (reload is not null)
        {
            app.MapGet("/admin/config/reload", (HttpContext ctx, RouterCore r) => reload.GetAsync(ctx, r));
            app.MapPost("/admin/config/reload", (HttpContext ctx, RouterCore r) => reload.ApplyAsync(ctx, r));
            if (concurrency is not null)
            {
                app.MapGet("/admin/concurrency", (HttpContext ctx, RouterCore r) => reload.ConcurrencyAsync(ctx, r));
                app.MapPut("/admin/concurrency", (HttpContext ctx, RouterCore r) => reload.ConcurrencyAsync(ctx, r));
                app.MapDelete("/admin/concurrency", (HttpContext ctx, RouterCore r) => reload.ConcurrencyAsync(ctx, r));
            }
            if (targetResetInstance is not null)
                app.MapPost("/admin/config/target-reset", (HttpContext ctx, RouterCore r) => reload.ResetTargetAsync(ctx, r));
        }
        app.MapGet("/admin/tickets/{id}", (string id, HttpContext ctx, RouterCore r) => HandleTicket(ctx, r, id));
        app.MapGet("/admin/tickets/{id}/events", (string id, HttpContext ctx, RouterCore r) => HandleEvents(ctx, r, stopObservers, id));
        app.MapDelete("/admin/tickets/{id}", (string id, HttpContext ctx, RouterCore r) => HandleCancel(ctx, r, id));

        app.MapGet("/healthz", () => Results.Text("ok"));
#pragma warning restore IL3050
#pragma warning restore IL2026

        if (startDispatcher) app.Services.GetRequiredService<RouterCore>().Start();
        return app;
    }

    public static async Task<int> RunAsync(string[] args, string? configPath = null, RouterConfig? configOverride = null)
    {
        var app = Build(args, configPath, configOverride);
        try
        {
            await app.RunAsync().ConfigureAwait(false);
            return 0;
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);   // disposes RouterCore (IAsyncDisposable)
        }
    }

    // ── inference endpoints ─────────────────────────────────────────────────

    private static Task HandlePrivateRouteCapability(HttpContext ctx, RouterCore router)
    {
        if (router.RequiresOwnedPolicy || ReadOwnedRequest(ctx) is not null) return OwnedScopeError(ctx);
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers[PrivateRouteProtocol] = PrivateRouteVersion;
        ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }

    private static async Task HandleInference(HttpContext ctx, RouterCore router, TimeProvider streamClock,
        byte[]? tuningBody = null, Lifecycle.TuningAuthorizedSample? tuning = null, Action? checkCutoff = null,
        bool trackServiceResponse = false, bool privateOnly = false)
    {
        if (router.ServiceDraining)
        {
            await WriteServiceDrainingAsync(ctx).ConfigureAwait(false);
            return;
        }
        var ct = ctx.RequestAborted;
        var owned = ReadOwnedRequest(ctx);
        if ((router.RequiresOwnedPolicy && owned is null) || (privateOnly && owned is not null))
        {
            await WriteErrorAsync(ctx, 403, "verified_scope_required", "a verified owned inference scope is required").ConfigureAwait(false);
            return;
        }

        // Priority and identity defects are decided before consuming the body (§6).
        ThreadPriority? declaredPriority;
        string? threadId;
        long? numericContext;
        bool automaticContext;
        try
        {
            declaredPriority = PriorityFromHeader(ctx);
            threadId = InferenceThreadFromHeader(ctx);
            (numericContext, automaticContext) = NumericContextFromHeader(ctx);
            if (owned is not null && threadId is { Length: > 96 })
                throw new RouterRequestException("invalid_request", "the owned thread name exceeds its limit");
        }
        catch (RouterRequestException ex)
        {
            await WriteErrorAsync(ctx, 400, ex.Code, ex.Message).ConfigureAwait(false);
            return;
        }

        var protectedRequest = ctx.Items.TryGetValue(ProtectedInferenceRequest, out var proof);
        var privateAdmission = proof as OwnedHttpAdmission;
        if (protectedRequest) UseCountedIngressBody(ctx);
        var read = tuningBody ?? await ReadBodyAsync(ctx, router, ct).ConfigureAwait(false);
        if (read is null) return;              // the refusal is already on the wire
        var payload = read;

        // Minimal probe of the raw body (model, stream) — full passthrough otherwise.
        string? requestedModel = null;
        bool stream = false;
        PrivateDestinationCapability? requiredCapability = null;
        try
        {
            using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                AllowDuplicateProperties = !privateOnly && owned is null && numericContext is null,
            });
            if (privateOnly) ValidatePrivateChatModel(doc.RootElement);
            if (owned is not null)
                requiredCapability = RouterCore.CheckOwnedWorkload(doc.RootElement,
                    !ctx.Request.Path.Value!.TrimEnd('/').Equals("/v1/completions", StringComparison.OrdinalIgnoreCase));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                    requestedModel = m.GetString() is { Length: > 0 } name ? name : null;
                if (doc.RootElement.TryGetProperty("stream", out var s) && s.ValueKind == JsonValueKind.True)
                    stream = true;
            }
        }
        catch (JsonException)
        {
            await WriteErrorAsync(ctx, 400, "invalid_request", "body is not valid JSON").ConfigureAwait(false);
            return;
        }
        catch (RouterRequestException ex)
        {
            await WriteErrorAsync(ctx, privateOnly && ex.Code == "invalid_request" ? 400 : MapStatus(ex.Code), ex.Code, ex.Message)
                .ConfigureAwait(false);
            return;
        }

        var affinity = ctx.Request.Headers["X-Inference-Affinity"].ToString() is { Length: > 0 } a ? a : null;

        if (trackServiceResponse)
        {
            if (!router.TryTrackServiceResponse())
            {
                await WriteServiceDrainingAsync(ctx).ConfigureAwait(false);
                return;
            }
            ctx.Response.OnCompleted(static state =>
            {
                ((RouterCore)state).ReleaseServiceResponse();
                return Task.CompletedTask;
            }, router);
        }

        checkCutoff?.Invoke();
        RouterTicket ticket;
        try
        {
            var request = new InferenceRequest
            {
                Model = requestedModel,
                IsLegacyCompletionHttp = ctx.Request.Path.Value!.TrimEnd('/').Equals("/v1/completions", StringComparison.OrdinalIgnoreCase),
                Stream = stream,
                Body = payload,
                Tuning = tuning,
                Options = new RouterRequestOptions
                {
                    Priority = declaredPriority,
                    PrivateOnly = privateOnly,
                    CacheAffinityHash = owned is null ? affinity : null,
                    ThreadTitle = owned is null ? ReadThreadLabel(ctx, "X-Inference-Thread-Title") : null,
                    TmuxSession = owned is null ? ReadThreadLabel(ctx, "X-Inference-Tmux-Session") : null,
                    Profile = tuning?.Target.Tier ?? ProfileFromHeader(ctx, "X-Inference-Profile"),
                    PreferredProfile = owned is null && tuning is null && numericContext is null && !automaticContext
                        ? ProfileFromHeader(ctx, "X-Inference-Preferred-Profile") : null,
                    RequiredContext = tuning?.RequiredContext ?? RequiredContextFromHeader(ctx),
                    NumericContextMinimum = numericContext,
                    AutomaticContextFit = automaticContext,
                },
            };
            if (owned is null) ticket = await router.EnqueueHttpAsync(threadId, request, ct,
                tuning is null && !request.IsLegacyCompletionHttp ? ReadPiToolRunHeader(ctx) : null).ConfigureAwait(false);
            else
            {
                var group = owned.Group ?? await router.ResolveOwnedPolicyAsync(owned.Scope, owned.RequestedGroup,
                    OwnedInferencePermission.Inference, mayCreate: true, ct).ConfigureAwait(false);
                ctx.Response.Headers[PolicyGroupHeader] = group.Group;
                ticket = await router.EnqueueOwnedHttpAsync(threadId, request, new OwnedTicketPolicy(group, owned.Scope,
                    requiredCapability!.Value), ct, privateAdmission).ConfigureAwait(false);
            }
        }
        catch (RouterRequestException ex) when (ex.Code == RouterCore.ServiceDrainingCode)
        {
            await WriteServiceDrainingAsync(ctx).ConfigureAwait(false);
            return;
        }
        catch (RouterRequestException ex)
        {
            checkCutoff?.Invoke();
            await WriteErrorAsync(ctx, MapStatus(ex.Code), ex.Code, ex.Message).ConfigureAwait(false);
            return;
        }

        // The ticket id is how a client (or an agent harness) reaches /admin/tickets/{id} to watch
        // or cancel this request; without it the id only exists in the event stream.
        ctx.Response.Headers["X-Inference-Ticket"] = ticket.Id;
        if (stream && ticket.AcceptedByQueue)
            ctx.Response.Headers[ProtectedIngressProtocol.CostProtocol] = ProtectedIngressProtocol.CostVersion;
        if (ticket.AcceptedByQueue && privateAdmission?.Forwarded == true)
            ctx.Response.Headers[ProtectedIngressProtocol.Accepted] = ticket.Id;

        // A caller that goes away must stop costing an engine slot and an output buffer. Before this,
        // disconnecting from a stream left the router serving the rest of the response into a closed
        // socket and recording the request as completed: a truncated request looked like a served one,
        // in the stats and in the event feed.
        using var callerAbort = ctx.RequestAborted.Register(static state =>
        {
            var (core, admitted) = ((RouterCore, RouterTicket))state!;
            core.CancelTicket(admitted);
        }, (router, ticket));

        // A prequeue hosted configuration refusal and a prequeue protected refusal use JSON.
        // Entering the streaming relay would immediately commit its first SSE heartbeat.
        var hostedConfigRefusal = !ticket.AcceptedByQueue && ticket.ErrorCode == "hosted_capacity_unconfigured";
        if (stream && !hostedConfigRefusal && (!protectedRequest || ticket.AcceptedByQueue))
        {
            await StreamTicketAsync(ctx, ticket, streamClock, router, checkCutoff).ConfigureAwait(false);
        }
        else
        {
            var delivered = false;
            try
            {
                checkCutoff?.Invoke();
                var result = await ticket.CompletionTask.WaitAsync(ct).ConfigureAwait(false);
                checkCutoff?.Invoke();
                ctx.Response.Headers.ContentType = "application/json";
                await ctx.Response.Body.WriteAsync(result.AsMemory(), ct).ConfigureAwait(false);
                if (ticket.RemoteBufferedDelivery is not null)
                {
                    await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                    checkCutoff?.Invoke();
                    delivered = !ct.IsCancellationRequested;
                }
            }
            catch (RouterRequestException ex)
            {
                checkCutoff?.Invoke();
                await WriteErrorAsync(ctx, MapStatus(ex.Code), ex.Code, ex.Message).ConfigureAwait(false);
            }
            finally { ticket.RemoteBufferedDelivery?.TrySetResult(delivered); }
        }
    }

    private static void ValidatePrivateChatModel(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new RouterRequestException("invalid_request", "trusted chat requires a JSON object");

        foreach (var field in body.EnumerateObject())
        {
            if (field.Name.Equals("model", StringComparison.OrdinalIgnoreCase) &&
                (!field.NameEquals("model") || field.Value.ValueKind != JsonValueKind.String || field.Value.GetString() is not { Length: > 0 }))
                throw new RouterRequestException("invalid_request", "trusted chat requires a nonempty string named model when supplied");
        }
    }

    /// <summary>X-Inference-Required-Context: context tokens the client must be served under.
    /// Absent → the router estimates from prompt chars. Exceeds the active window → profile switch.</summary>
    private static long? RequiredContextFromHeader(HttpContext ctx)
    {
        var raw = ctx.Request.Headers["X-Inference-Required-Context"].ToString();
        if (raw.Length == 0) return null;
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
    }

    private static (long? Minimum, bool Automatic) NumericContextFromHeader(HttpContext ctx)
    {
        var headers = ctx.Request.Headers;
        if (!headers.TryGetValue(ProtectedIngressProtocol.NumericContext, out var values)) return default;
        if (headers.ContainsKey("X-Inference-Profile") || headers.ContainsKey("X-Inference-Required-Context") ||
            values.Count != 1 || values[0] is not { } raw)
            throw InvalidContextHeader();
        var automatic = raw.StartsWith(ProtectedIngressProtocol.AutomaticContextPrefix, StringComparison.Ordinal);
        var value = raw.AsSpan(automatic ? ProtectedIngressProtocol.AutomaticContextPrefix.Length : 0);
        if (automatic && value.SequenceEqual("auto")) return (null, true);
        if (value.Length is < 1 or > 19 || value[0] == '0' || value.IndexOfAnyExceptInRange('0', '9') >= 0 ||
            !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var minimum))
            throw InvalidContextHeader();
        return (minimum, automatic);

        static RouterRequestException InvalidContextHeader() => new("invalid_context",
            "X-Inference-Context requires one positive decimal floor, v2:auto or v2:<floor>, without legacy context or profile headers.");
    }

    private static string? InferenceThreadFromHeader(HttpContext ctx)
    {
        if (!ctx.Request.Headers.TryGetValue("X-Inference-Thread", out var header)) return null;
        if (header.Count != 1 || header[0] is not { } name || string.IsNullOrWhiteSpace(name) ||
            name.Contains(',', StringComparison.Ordinal) || name.Any(char.IsControl))
            throw new RouterRequestException("invalid_request", "X-Inference-Thread requires one non-blank thread name without commas or control characters.");
        return name;
    }

    /// <summary>X-Inference-Priority: the request's own priority as `class[:sub]` (§6). Absent → the
    /// configured default, which is the only way a caller asks for nothing. A value that is present but
    /// outside the grammar is refused with 400 `invalid_priority` rather than dropped: a caller that asked
    /// for `interactive` and was served at the default has no way to notice, and the queue would already
    /// have been mutated for a priority nobody asked for. A repeated header arrives as one joined string and
    /// fails the same way, because two values for one request is not a choice the router gets to make.
    /// The refusal happens while the headers are still being read, before the body is read and before the
    /// ticket exists (§6.1).</summary>
    private static ThreadPriority? PriorityFromHeader(HttpContext ctx)
    {
        if (!ctx.Request.Headers.TryGetValue("X-Inference-Priority", out var values)) return null;
        var declared = values.ToString();
        if (ThreadPriority.TryParse(declared, out var priority)) return priority;
        throw new RouterRequestException("invalid_priority", FormattableString.Invariant(
            $"X-Inference-Priority '{WireText.Ident(declared)}' is not one of background, low, normal, high, interactive with an optional :sub of 0-{ThreadPriority.MaxSubPriority}."));
    }

    private static string? ReadThreadLabel(HttpContext ctx, string name)
    {
        if (!ctx.Request.Headers.TryGetValue(name, out var values) || values.Count != 1 ||
            values[0] is not { Length: > 0 and <= 1536 } raw) return null;
        var label = Uri.UnescapeDataString(raw).Trim();
        if (label.Length is 0 or > 128) return null;
        foreach (var rune in label.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return null;
        return label;
    }

    private static string? ProfileFromHeader(HttpContext ctx, string header)
    {
        if (!ctx.Request.Headers.TryGetValue(header, out var values)) return null;
        if (values.Count != 1 || values[0] is not { } name || string.IsNullOrWhiteSpace(name) || name.Contains(',', StringComparison.Ordinal))
            throw new RouterRequestException("invalid_profile", "Send a single named serving profile.");
        return name;
    }

    private static readonly TimeSpan StreamKeepaliveInterval = TimeSpan.FromSeconds(4);

    /// <summary>SSE passthrough with keepalive comments until a complete upstream block or terminal result.</summary>
    internal static async Task StreamTicketAsync(HttpContext ctx, RouterTicket ticket, TimeProvider clock,
        RouterCore? router = null, Action? checkCutoff = null)
    {
        var ct = ctx.RequestAborted;
        var writerFlushed = false;
        try
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            if (HttpProtocol.IsHttp11(ctx.Request.Protocol))
                ctx.Response.Headers.Connection = "keep-alive";

            var writer = ctx.Response.BodyWriter;
            var output = ticket.HttpDelivery is null && ticket.IsHttpStream ? new DefaultStreamOutput() : null;
            var sink = new InferenceStreamSink(writer, ticket, router, clock, output);
            ct.ThrowIfCancellationRequested();
            var (reader, first) = await ReadFirstChunkAsync(sink, ticket, clock, checkCutoff, ct).ConfigureAwait(false);
            // Commissioned selection installs delivery before publishing its stream reader.
            var delivery = ticket.HttpDelivery;
            if (reader is not null)
            {
                await sink.WritePayloadAsync(first, checkCutoff, ct).ConfigureAwait(false);
                while (await WaitForStreamDataAsync(reader, delivery, ct).ConfigureAwait(false))
                {
                    while (reader.TryRead(out var chunk))
                        await sink.WritePayloadAsync(chunk, checkCutoff, ct).ConfigureAwait(false);
                    if (delivery is null)
                    {
                        var result = await writer.FlushAsync(ct).ConfigureAwait(false);
                        output?.Observe(result);
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            checkCutoff?.Invoke();
            if (delivery is not null && ticket.HttpOutputEnded) throw new OperationCanceledException(ct);
            if (delivery is not null && delivery.Sealed.IsCompletedSuccessfully)
            {
                delivery.AcknowledgeFlush(ticket.ExecCts, ct);
                // Publish the outcome before the endpoint returns HTTP EOF.
                try { await ticket.CompletionTask.WaitAsync(ct).ConfigureAwait(false); }
                catch (RouterRequestException) { }
            }
            checkCutoff?.Invoke();
            var defaultShutdown = delivery is null && ticket.State is TicketState.Cancelled && ticket.DefaultStreamReadShutdown &&
                ctx.Response.HasStarted && ctx.Response.StatusCode == 200 && output?.CanAppendTerminal == true;
            if (ticket.WriterTerminalUnavailable)
            {
                ctx.Abort();
                return;
            }
            if ((ticket.State is TicketState.Failed && !ticket.SuppressTerminalFrame) || defaultShutdown)
            {
                var json = JsonSerializer.Serialize(
                    new ErrorBody { Error = new ErrorDetail { Message = ticket.Error ?? "engine error", Code = ticket.ErrorCode ?? "engine_error" } },
                    AirServerJson.AirServerContext.Default.ErrorBody);
                await sink.WriteFrameAsync(AirJson.Frame(json, "[DONE]"), ct).ConfigureAwait(false);
            }
            if (ticket.WriterDurable && ticket.State == TicketState.Completed)
            {
                var terminal = ticket.WriterStreamTail ?? (ticket.WriterStreamDone ? WriterStreamDoneFrame : null);
                if (terminal is not null) await sink.WriteFrameAsync(terminal, ct).ConfigureAwait(false);
                checkCutoff?.Invoke();
                writerFlushed = !ct.IsCancellationRequested;
            }
        }
        catch (OperationCanceledException) when (checkCutoff is not null && ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (ticket.HttpDelivery is { } delivery)
        {
            // A failed writer can leave RequestAborted unset. Always end the sink's side of the
            // exchange, keeping any cause or acknowledgment that already won.
            // Capture and cancel the admitted execution before a fallback outcome can publish
            // logical completion and make an indexed cancellation ineligible.
            router?.CancelTicket(ticket);
            delivery.Decide(HttpStreamOutcome.Cancelled);
            ctx.Abort();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller went away. HandleInference links the abort to the producer.
        }
        finally
        {
            ticket.WriterStreamFlush?.TrySetResult(writerFlushed);
            ticket.HttpDelivery?.StopAndDiscard(ticket);
        }
    }

    private static readonly byte[] WriterStreamDoneFrame = "data: [DONE]\n\n"u8.ToArray();

    private static ValueTask<bool> WaitForStreamDataAsync(ChannelReader<ReadOnlyMemory<byte>> reader,
        HttpStreamDelivery? delivery, CancellationToken ct)
    {
        if (delivery is null) return reader.WaitToReadAsync(ct);
        if (reader.TryPeek(out _)) return ValueTask.FromResult(true);
        if (delivery.Sealed.IsCompletedSuccessfully) return ValueTask.FromResult(false);
        return WaitForDataOrSealAsync(reader, delivery.Sealed, ct);
    }

    private static async ValueTask<bool> WaitForDataOrSealAsync(ChannelReader<ReadOnlyMemory<byte>> reader,
        Task seal, CancellationToken ct)
    {
        var data = reader.WaitToReadAsync(ct).AsTask();
        await Task.WhenAny(data, seal).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return data.IsCompleted ? await data.ConfigureAwait(false) : reader.TryPeek(out _);
    }

    private static async Task<(ChannelReader<ReadOnlyMemory<byte>>? Reader, ReadOnlyMemory<byte> First)> ReadFirstChunkAsync(
        InferenceStreamSink sink, RouterTicket ticket, TimeProvider clock, Action? checkCutoff, CancellationToken ct)
    {
        checkCutoff?.Invoke();
        var lastStatus = await WriteKeepaliveAsync(sink, ticket, 0, "", ct).ConfigureAwait(false);
        var sequence = 1;
        using var stopHeartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? heartbeat = null;
        try
        {
            var ready = ticket.StreamReady;
            await WaitWithKeepalivesAsync(ready).ConfigureAwait(false);
            var reader = (await ready.WaitAsync(ct).ConfigureAwait(false))?.Reader;
            if (ticket.HttpOutputEnded && ticket.HttpDelivery is not null) throw new OperationCanceledException(ct);
            if (reader is null) return default;

            while (true)
            {
                // Keep this wait in flight across ticks. Its producer publishes the terminal
                // outcome before completing the channel, so buffered data still drains first.
                var readable = WaitForStreamDataAsync(reader, ticket.HttpDelivery, ct).AsTask();
                await WaitWithKeepalivesAsync(readable, reader).ConfigureAwait(false);
                if (!await readable.ConfigureAwait(false)) return default;

                while (reader.TryRead(out var chunk))
                {
                    if (!chunk.IsEmpty) return (reader, chunk);
                }
            }
        }
        finally
        {
            // The relay owns the timer. Disarm it before returning the first upstream bytes or
            // letting the caller write the terminal frame.
            if (heartbeat is { IsCompleted: false }) await stopHeartbeat.CancelAsync().ConfigureAwait(false);
        }

        async Task WaitWithKeepalivesAsync(Task progress, ChannelReader<ReadOnlyMemory<byte>>? reader = null)
        {
            while (!progress.IsCompleted && !ticket.IsTerminal)
            {
                // Retain the same deadline when StreamReady hands off to the first read.
                heartbeat ??= Task.Delay(StreamKeepaliveInterval, clock, stopHeartbeat.Token);
                await Task.WhenAny(progress, heartbeat).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (progress.IsCompleted || ticket.IsTerminal || reader?.TryPeek(out _) == true) return;

                checkCutoff?.Invoke();
                lastStatus = await WriteKeepaliveAsync(sink, ticket, sequence++, lastStatus, ct).ConfigureAwait(false);
                heartbeat = null;
            }
        }
    }

    private static async Task<string> WriteKeepaliveAsync(InferenceStreamSink sink, RouterTicket ticket, int seq,
        string lastStatus, CancellationToken ct)
    {
        var status = ticket.State switch
        {
            TicketState.Queued => $"queued model={WireText.Ident(ticket.Model)}",
            TicketState.WaitingForModel => $"switching model={WireText.Ident(ticket.Model)} engine={WireText.Ident(ticket.Engine ?? "")}",
            _ => $"engine={WireText.Ident(ticket.Engine ?? "")}",
        };
        // Encode as a JSON string so a model name cannot introduce another SSE line.
        var statusField = string.Equals(status, lastStatus, StringComparison.Ordinal)
            ? ""
            : $" status={JsonSerializer.Serialize(status, AirServerJson.AirServerContext.Default.String)}";
        var frame = string.Create(CultureInfo.InvariantCulture, $": [router keepalive seq={seq}{statusField}]\n\n");
        await sink.WriteKeepaliveAsync(Encoding.UTF8.GetBytes(frame), ct).ConfigureAwait(false);
        return status;
    }

    /// <summary>Read a request body under the configured cap. Content-Length is a fast path, not the
    /// check: a caller that understates it is still cut off, because the copy counts bytes. Refusing with
    /// the error contract matters more than it looks — the alternative is Kestrel's own opaque failure,
    /// which is not a shape a caller can branch on.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpContext ctx, RouterCore router, CancellationToken ct)
    {
        var limit = router.MaxRequestBodyBytes;
        if (ctx.Request.ContentLength is { } declared && declared > limit)
        {
            await WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "request_body_too_large",
                $"the request body is {declared} bytes and this router reads at most {limit}; raise max_request_body_bytes if that is really intended")
                .ConfigureAwait(false);
            return null;
        }

        using var body = new MemoryStream(4096);
        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = await ctx.Request.Body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - total + 1)), ct)
                   .ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > limit)
            {
                await WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "request_body_too_large",
                    $"the request body exceeded {limit} bytes; raise max_request_body_bytes if that is really intended")
                    .ConfigureAwait(false);
                return null;
            }
            body.Write(buffer, 0, read);
        }
        return body.ToArray();
    }

    private static async Task WriteErrorAsync(HttpContext ctx, int status, string code, string message)
    {
        // The terminal paths in the router cap the sentences they build, and the identifiers inside a sentence
        // this assembly writes are cut before interpolation. This is the ceiling for the rest: text a caller put
        // into a URL segment or a header, and anything a future producer hands the writer unbounded. The body's
        // shape is the contract (§6.1); its size is the router's, never the caller's (§10).
        message = WireText.Bound(message, WireText.ReasonChars);
        ctx.Response.StatusCode = status;
        ctx.Response.Headers.ContentType = "application/json";
        var json = JsonSerializer.Serialize(
            new ErrorBody { Error = new ErrorDetail { Message = message, Code = code } },
            AirServerJson.AirServerContext.Default.ErrorBody);
        await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(json), ctx.RequestAborted).ConfigureAwait(false);
    }

    private static int MapStatus(string code) => code switch
    {
        "invalid_profile" or "invalid_priority" or "invalid_context" or "context_does_not_fit" or "commercial_request_unsupported" or "commercial_provider_bad_request" or "commercial_charge_unbounded" => 400,
        "policy_revision_conflict" or "policy_transition_pending" or "hosted_capacity_unconfigured" => 409,
        "commercial_provider_billing" or "commercial_budget_exhausted" => 402,
        "commercial_provider_model_unavailable" => 404,
        "policy_journal_full" or "policy_journal_quarantined" or "commercial_rate_limited" => 429,
        "verified_scope_required" or "policy_group_unavailable" or "policy_route_denied" or
            "policy_capability_unavailable" or "policy_restriction_invalid" or RouterCore.PrivateRouteUnavailableCode => 403,
        "owned_thread_limit" => 429,
        "queue_overflow" => 429,
        "deadline_exceeded" => 408,
        "cancelled" => 499,
        RouterCore.WriterAuthorityUnavailable or "policy_authority_unavailable" => 503,
        "switch_failed" or "model_unavailable" or "scheduler_invalid_selection" or "context_fit_unavailable" or "hosted_context_unavailable" or "commercial_transport_unavailable" or "commercial_provider_unavailable" or "commercial_spend_authority_unavailable" or "commercial_spend_reconciliation_required" => 503,
        "commercial_identity_timeout" or "commercial_stream_idle_timeout" or "commercial_stream_deadline" => 504,
        "commercial_identity_invalid" or "commercial_exchange_failed" or "commercial_provider_authorization" => 502,
        "engine_error" or "engine_unreachable" => 502,
        "engine_timeout" => 504,
        _ => 500,
    };

    // ── admin endpoints ─────────────────────────────────────────────────────

    private static async Task HandleModels(HttpContext ctx, RouterCore router)
    {
        var owned = ReadOwnedRequest(ctx);
        if (router.RequiresOwnedPolicy && owned?.Group is null)
        {
            await OwnedScopeError(ctx).ConfigureAwait(false);
            return;
        }
        using var ms = new MemoryStream(1024);
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("object", "list");
            w.WriteStartArray("data");
            var generation = router.CurrentGeneration;
            foreach (var e in VisibleModelEngines(router, generation, owned))
            {
                var capability = e.Capability;
                if (owned?.Group is not null)
                {
                    foreach (var model in e.Definition.Catalog.Values.Where(model => router.CanSeeOwnedModel(e.Name, model.Name))
                        .OrderBy(static model => model.Name, StringComparer.Ordinal).Take(128))
                        WriteModel(WireText.Ident(model.Name), e.Name, created: 0,
                            RouterCore.ReadScopedModelWindow(e, capability, model.Name),
                            e.DirectChat?.Models.GetValueOrDefault(model.Name)?.MaxContext);
                    continue;
                }
                var roster = capability.ModelRoster;
                var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach (var model in roster)
                    WriteModel(model, e.Name, created, RouterCore.ReadOrdinaryModelWindow(generation, e, capability, model),
                        e.DirectChat?.Models.GetValueOrDefault(model)?.MaxContext);
                foreach (var model in e.Definition.Catalog.Keys.Except(roster, StringComparer.OrdinalIgnoreCase))
                    WriteModel(model, e.Name, created, window: null, e.DirectChat?.Models.GetValueOrDefault(model)?.MaxContext);
            }
            w.WriteEndArray();
            w.WriteEndObject();

            void WriteModel(string name, string engine, long created, long? window, long? configured)
            {
                w.WriteStartObject();
                w.WriteString("id", name);
                w.WriteString("object", "model");
                w.WriteNumber("created", created);
                w.WriteString("owned_by", engine);
                if (window is { } context) w.WriteNumber("context_window", context);
                if (configured is { } limit) w.WriteNumber("configured_context_window", limit);
                w.WriteEndObject();
            }
        }
        ctx.Response.Headers.ContentType = "application/json";
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.Body.WriteAsync(ms.ToArray().AsMemory(), ctx.RequestAborted).ConfigureAwait(false);
    }

    private static Task HandleCatalog(HttpContext ctx, RouterCore router, string instance, bool privateOnly = false)
    {
        var owned = ReadOwnedRequest(ctx);
        if ((router.RequiresOwnedPolicy && owned?.Group is null) || (privateOnly && owned is not null))
            return OwnedScopeError(ctx);
        var generation = router.CurrentGeneration;
        var suffix = privateOnly ? "-private" : "";
        var tag = FormattableString.Invariant($"\"catalog-{instance}-{generation.Number}{suffix}\"");
        if (owned is null || !router.HasWorkstationPolicy)
            ctx.Response.Headers[ProtectedIngressProtocol.ContextProtocol] = ProtectedIngressProtocol.ContextVersion;
        if (owned is null)
        {
            if (IsLocalOrdinaryPiToolRun(ctx, router)) ctx.Response.Headers[PiToolRunProtocol] = PiToolRunVersion;
            ctx.Response.Headers.ETag = tag;
            ctx.Response.Headers.CacheControl = "no-cache";
            if (ctx.Request.GetTypedHeaders().IfNoneMatch?.Any(item => item.Tag.Value == tag || item.Tag.Value == "*") == true)
            {
                ctx.Response.StatusCode = StatusCodes.Status304NotModified;
                return Task.CompletedTask;
            }
        }
        var settings = generation.Settings;
        var engines = VisibleModelEngines(router, generation, owned)
            .Where(engine => !privateOnly || engine.HasPrivateInference)
            .OrderBy(static engine => engine.Name, StringComparer.Ordinal)
            .Select(runtime =>
            {
                var engine = runtime.Definition;
                var observation = runtime.Capability;
                IEnumerable<EngineModelDefinition> models = engine.Catalog.Values
                    .Where(model => (!privateOnly || runtime.AllowsPrivateInference(model.Name)) &&
                        (owned is null || router.CanSeeOwnedModel(engine.Name, model.Name)))
                    .OrderBy(static model => model.Name, StringComparer.Ordinal);
                if (owned?.Group is not null) models = models.Take(128);
                return new CatalogEngine(engine.Name, models.Select(model =>
                {
                    var selectors = router.ReadModelSelectors(generation, runtime, model.Name);
                    return new CatalogModel(model.Name, RouterCore.ReadModelAliases(generation, model, selectors, privateOnly),
                        model.Profile ?? (engine.Lifecycle == EngineLifecycleKind.Docker && model.ServingProfiles.Count == 1
                            ? model.ServingProfiles[0].Name : null), model.ServingProfiles,
                        router.HasAutomaticContextFit(generation, engine.Name, model.Name, owned?.Group, owned?.Scope)
                            ? ProtectedIngressProtocol.AutomaticContextVersion : null,
                        owned?.Group is not null ? RouterCore.ReadScopedModelWindow(runtime, observation, model.Name) : null,
                        runtime.DirectChat?.Models.GetValueOrDefault(model.Name)?.MaxContext, selectors);
                }).ToArray());
            }).ToArray();
        var defaultModel = (owned is null && !privateOnly) || engines.Any(engine => engine.Models.Any(model =>
            model.Id == settings.DefaultModel || model.Aliases.Contains(settings.DefaultModel, StringComparer.OrdinalIgnoreCase)))
            ? settings.DefaultModel : string.Empty;
        var catalog = new CatalogSnapshot(instance, generation.Number, defaultModel, engines);
        return AirJson.WriteAsync(ctx.Response, catalog, AirServerJson.AirServerContext.Default.CatalogSnapshot, ctx.RequestAborted);
    }

    private static IEnumerable<EngineRuntime> VisibleModelEngines(RouterCore router,
        RouterCore.ConfigurationGeneration generation, OwnedHttpRequest? owned) =>
        generation.Engines.Values.Where(engine => owned?.Group is not { } group ||
            router.CanSeeOwnedEngine(group, owned.Scope, engine));

    private static async Task HandleStatus(HttpContext ctx, RouterCore router)
    {
        var owned = ReadOwnedRequest(ctx);
        if (router.RequiresOwnedPolicy && owned?.Group is null)
        {
            await OwnedScopeError(ctx).ConfigureAwait(false);
            return;
        }
        if (owned?.Group is { } group)
            await AirJson.WriteAsync(ctx.Response, router.GetOwnedStats(group, owned.Scope),
                AirServerJson.AirServerContext.Default.ScopedRouterStats, ctx.RequestAborted).ConfigureAwait(false);
        else
            await AirJson.WriteAsync(ctx.Response, router.GetStats(includeRequests: ctx.Request.Query["requests"] == "1"),
                AirServerJson.AirServerContext.Default.RouterStats, ctx.RequestAborted).ConfigureAwait(false);
    }

    private static Task HandleThreadPreviews(HttpContext ctx, RouterCore router)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (router.Previews is not { } previews) return OwnedScopeError(ctx);
        var selected = ctx.Request.Query["ticket"].FirstOrDefault();
        return AirJson.WriteAsync(ctx.Response, previews.Snapshot(selected),
            AirServerJson.AirServerContext.Default.ThreadPreviewSnapshot, ctx.RequestAborted);
    }

    private static Task HandleEvents(HttpContext ctx, RouterCore router, CancellationToken stopping, string? ticketOverride = null)
    {
        var owned = ReadOwnedRequest(ctx);
        if (router.RequiresOwnedPolicy && owned?.Group is null) return OwnedScopeError(ctx);
        var filter = BuildEventFilter(ctx, ticketOverride);
        var key = owned?.Group?.Key;
        if (key is { } scope && filter.TicketId is { } ticket && router.TryGetTicket(ticket, scope) is null &&
            !router.HasOwnedEvent(scope, ticket)) return WriteErrorAsync(ctx, 404, "not_found", "ticket not found");
        return WriteEventStreamAsync(ctx, router, filter, key, stopping);
    }

    /// <summary>Filters come from the query string so one route serves the global feed, a thread's
    /// feed and one ticket's feed. Unknown parameters are ignored, not errors: an agent that sends
    /// `ticket=` to the global route gets what it asked for.</summary>
    private static RouterEventFilter BuildEventFilter(HttpContext ctx, string? ticketOverride)
    {
        var q = ctx.Request.Query;
        long since = 0;
        if (q.TryGetValue("since", out var s)
            && long.TryParse(s.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
            since = v;
        string[]? kinds = null;
        if (q.TryGetValue("kinds", out var k) && !string.IsNullOrWhiteSpace(k.ToString()))
            kinds = k.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? Thread() => q.TryGetValue("thread", out var th) ? th.ToString() : null;
        string? Engine() => q.TryGetValue("engine", out var en) ? en.ToString() : null;
        string? Ticket() => ticketOverride ?? (q.TryGetValue("ticket", out var ti) ? ti.ToString() : null);
        return new RouterEventFilter
        {
            SinceSeq = since,
            Kinds = kinds,
            ThreadId = Thread(),
            Engine = Engine(),
            TicketId = Ticket(),
        };
    }

    private static async Task WriteEventStreamAsync(HttpContext ctx, RouterCore router, RouterEventFilter filter, PolicyGroupKey? ownedGroup, CancellationToken stopping)
    {
        // A feed is a subscription the client keeps open, so a full ring is refused with a plain 503
        // before any SSE headers go out. A 200 that ends at once is indistinguishable from a filter
        // that matches nothing, and an exception after the headers are flushed looks to the client
        // like a truncated success. The ring's own refusal is the backstop for a race past this check.
        var eventsFeed = ownedGroup is not null ? router.OwnedEventFeed : router.EventFeed;
        if (eventsFeed.LiveSubscribers >= eventsFeed.MaxLiveSubscribers)
        {
            await WriteErrorAsync(ctx, 503, "too_many_subscribers",
                "the event feed is at its subscriber limit; close a feed and reconnect with the last Seq you saw")
                .ConfigureAwait(false);
            return;
        }

        ctx.Response.StatusCode = 200;
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = ownedGroup is null ? "no-cache" : "no-store";
        var writer = ctx.Response.BodyWriter;
        using var lifetime = stopping.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, stopping) : null;
        var ct = lifetime?.Token ?? ctx.RequestAborted;
        // Headers out before the first event: a filtered stream that matches nothing (an unknown
        // ticket, a quiet engine) must still answer 200 and hold the stream open, not appear to hang.
        try
        {
            await writer.FlushAsync(ct).ConfigureAwait(false);
            var events = ownedGroup is { } key ? router.SubscribeOwnedEvents(filter, key, ct)
                : router.SubscribeEvents(filter, ct);
            await foreach (var e in events.ConfigureAwait(false))
            {
                await AirJson.WriteSseFrameAsync(writer, e, AirServerJson.AirServerContext.Default.RouterEvent, ct)
                    .ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnect or local service shutdown.
        }
    }

    private static async Task HandleThreads(HttpContext ctx, RouterCore router)
    {
        var owned = ReadOwnedRequest(ctx);
        if (router.RequiresOwnedPolicy && owned?.Group is null)
        {
            await OwnedScopeError(ctx).ConfigureAwait(false);
            return;
        }
        var body = await ReadBodyAsync(ctx, router, ctx.RequestAborted).ConfigureAwait(false);
        if (body is null) return;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteErrorAsync(ctx, 400, "invalid_request", "body must be a JSON object").ConfigureAwait(false);
                return;
            }
            if (!TryReadAdminString(root, "threadId", out var threadId) || string.IsNullOrEmpty(threadId))
            {
                await WriteErrorAsync(ctx, 400, "invalid_request", "threadId is required").ConfigureAwait(false);
                return;
            }
            var priority = router.DefaultPriority;
            if (root.TryGetProperty("priority", out var prio))
            {
                // A supplied priority is read exactly or refused: this surface admits what the
                // `X-Inference-Priority` header admits, and nothing else (§6). An absent `sub` is the whole
                // class at 0; a present one that this cannot read is the caller's defect, not something to
                // cast and clamp into a value the caller could not have written on the request path.
                if (prio.ValueKind != JsonValueKind.Object)
                {
                    await WriteErrorAsync(ctx, 400, "invalid_request",
                        "priority must be an object or absent").ConfigureAwait(false);
                    return;
                }
                // A `class` that is not a JSON string is unreadable rather than something to call GetString on:
                // JsonElement.GetString throws for any other kind, and an exception here answers 500 to a caller
                // whose body the route can read well enough to refuse (§6.1).
                var classStr = prio.TryGetProperty("class", out var c) && c.ValueKind == JsonValueKind.String
                    ? c.GetString() : null;
                if (classStr is null || !ThreadPriorityClass.TryParseClass(classStr, out var cls))
                {
                    await WriteErrorAsync(ctx, 400, "invalid_request", $"priority.class '{WireText.Ident(classStr ?? string.Empty)}' unknown")
                        .ConfigureAwait(false);
                    return;
                }
                byte sub = 0;
                if (prio.TryGetProperty("sub", out var subElement) && !TryReadSubPriority(subElement, out sub))
                {
                    await WriteErrorAsync(ctx, 400, "invalid_request",
                        $"priority.sub '{WireText.Ident(subElement.GetRawText())}' is not an integer from 0 to {ThreadPriority.MaxSubPriority}")
                        .ConfigureAwait(false);
                    return;
                }
                priority = new ThreadPriority(cls, sub);
            }
            if (!TryReadAdminString(root, "modelAffinity", out var modelAffinity))
            {
                await WriteErrorAsync(ctx, 400, "invalid_request", "modelAffinity must be a string or null")
                    .ConfigureAwait(false);
                return;
            }
            var options = new RouterThreadOptions { ModelAffinity = modelAffinity };
            if (root.TryGetProperty("weight", out var wt) && wt.ValueKind == JsonValueKind.Number)
                options = options with { Weight = wt.GetDouble() };

            if (owned?.Group is { } group)
            {
                if (threadId is not { Length: <= 96 } || string.IsNullOrWhiteSpace(threadId) || threadId.Any(char.IsControl))
                    throw new RouterRequestException("invalid_request", "the owned thread name is invalid");
                router.RegisterOwnedThread(group, threadId, priority, options);
            }
            else router.RegisterThread(threadId!, priority, options);
            ctx.Response.StatusCode = 204;
        }
        catch (JsonException)
        {
            await WriteErrorAsync(ctx, 400, "invalid_request", "body is not valid JSON").ConfigureAwait(false);
        }
        catch (RouterRequestException error)
        {
            await WriteErrorAsync(ctx, error.Code == "invalid_request" ? 400 : MapStatus(error.Code), error.Code, error.Message)
                .ConfigureAwait(false);
        }
    }

    /// <summary>The sub-priority as the admin JSON has to write it: a JSON number whose own text is plain
    /// decimal digits within <see cref="ThreadPriority.MaxSubPriority"/>. The text is the check rather than the
    /// parsed double, so a fractional (<c>255.7</c>), signed (<c>-5</c>) or exponent (<c>1e10</c>) form is
    /// refused instead of arriving at a byte through a cast and a clamp — spellings the header grammar does
    /// not admit and <c>ThreadPriority.ToString</c> can never echo back (§6).</summary>
    private static bool TryReadSubPriority(JsonElement element, out byte sub)
    {
        sub = 0;
        return element.ValueKind == JsonValueKind.Number
            && byte.TryParse(element.GetRawText(), NumberStyles.None, CultureInfo.InvariantCulture, out sub);
    }

    // The callers have validated the object root. Preserve explicit null as an omitted string.
    private static bool TryReadAdminString(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null) return true;
        if (property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString();
        return true;
    }

    private static async Task HandleSwitch(HttpContext ctx, RouterCore router, AdminSwitchOperations operations)
    {
        if (router.ServiceDraining)
        {
            await WriteServiceDrainingAsync(ctx).ConfigureAwait(false);
            return;
        }
        if (router.RequiresOwnedPolicy)
        {
            await WriteErrorAsync(ctx, 403, "policy_capability_unavailable", "the owned private composition provides forward-only engines")
                .ConfigureAwait(false);
            return;
        }
        var body = await ReadBodyAsync(ctx, router, ctx.RequestAborted).ConfigureAwait(false);
        if (body is null) return;
        EngineRuntime? reservedEngine = null;
        AdminSwitchOperations.Operation? accepted = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteErrorAsync(ctx, 400, "invalid_request", "body must be a JSON object").ConfigureAwait(false);
                return;
            }
            if (!TryReadAdminString(root, "profile", out var profileName))
            {
                await WriteErrorAsync(ctx, 400, "invalid_request", "profile must be a string or null")
                    .ConfigureAwait(false);
                return;
            }
            if (!TryReadAdminString(root, "engine", out var engineName) ||
                !TryReadAdminString(root, "model", out var model) || engineName is null || model is null ||
                router.AcceptEngineAdmin(engineName) is not { } engine)
            {
                if (router.ServiceDraining) await WriteServiceDrainingAsync(ctx).ConfigureAwait(false);
                else await WriteErrorAsync(ctx, 400, "invalid_request", "engine and model are required (engine must exist)")
                    .ConfigureAwait(false);
                return;
            }
            reservedEngine = engine;
            if (engine.Switching && engine.SwitchingToward != model)
            {
                await WriteErrorAsync(ctx, 409, "switch_in_progress",
                    $"engine {engineName} is switching to {engine.SwitchingToward}").ConfigureAwait(false);
                return;
            }
            var profile = engine.GetProfile(model!, profileName);
            if (profileName is { Length: > 0 } && profile is null)
            {
                await WriteErrorAsync(ctx, 400, "unknown_profile",
                    $"engine {engineName} has no serving profile '{profileName}' for {model}").ConfigureAwait(false);
                return;
            }
            if (!operations.TryReserve(out accepted))
            {
                await WriteErrorAsync(ctx, 503, "too_many_switch_operations",
                    "The explicit switch operation limit is full. Retry later.").ConfigureAwait(false);
                return;
            }

            // The accepted record owns the admin use before the worker is submitted.
            operations.Schedule(accepted, router, engine, model, profile);
            ctx.Response.StatusCode = 202;
            var ack = new SwitchAck
            {
                OperationId = accepted.Id.ToString("N"),
                Engine = engineName,
                Model = model,
                Profile = profile?.Name,
                Switching = true,
            };
            await SendSwitchAckAsync(ctx, ack, operations.Clock).ConfigureAwait(false);
        }
        catch (JsonException) when (accepted is null)
        {
            await WriteErrorAsync(ctx, 400, "invalid_request", "body is not valid JSON").ConfigureAwait(false);
        }
        finally
        {
            if (accepted is not null) operations.CloseAck(accepted);
            else if (reservedEngine is not null) router.ReleaseEngineAdmin(reservedEngine);
        }
    }

    private static async Task SendSwitchAckAsync(HttpContext ctx, SwitchAck ack, TimeProvider clock)
    {
        var started = clock.GetTimestamp();
        var send = WriteSwitchAckAsync(ctx, ack);
        try
        {
            var remaining = TimeSpan.FromSeconds(30) - clock.GetElapsedTime(started);
            await send.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, clock, ctx.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Successful completion can win the race with the watchdog. Otherwise Abort owns
            // transport termination, including a suffix that suppresses RequestAborted.
            try
            {
                if (!send.IsCompletedSuccessfully) ctx.Abort();
            }
            finally
            {
                // The deadline initiates abort. The ACK half stays open until this same send retires.
                await send.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private static async Task WriteSwitchAckAsync(HttpContext ctx, SwitchAck ack)
    {
        ctx.RequestAborted.ThrowIfCancellationRequested();
        await AirJson.WriteAsync(ctx.Response, ack,
            AirServerJson.AirServerContext.Default.SwitchAck, ctx.RequestAborted).ConfigureAwait(false);
        await ctx.Response.CompleteAsync().ConfigureAwait(false);
    }

    private static async Task HandleSwitchLookup(HttpContext ctx, AdminSwitchOperations operations, string operationId)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (operationId.Length != 32 || !Guid.TryParseExact(operationId, "N", out var id) ||
            operations.Lookup(id) is not { } snapshot)
        {
            await WriteErrorAsync(ctx, 404, "not_found", "Switch operation not found.").ConfigureAwait(false);
            return;
        }
        await AirJson.WriteAsync(ctx.Response, snapshot,
            AirServerJson.AirServerContext.Default.SwitchOperationSnapshot, ctx.RequestAborted).ConfigureAwait(false);
    }

    private static async Task HandleTicket(HttpContext ctx, RouterCore router, string id)
    {
        var key = ReadOwnedRequest(ctx)?.Group?.Key;
        if (router.RequiresOwnedPolicy && key is null)
        {
            await OwnedScopeError(ctx).ConfigureAwait(false);
            return;
        }
        var snapshot = router.TryGetTicket(id, key);
        if (snapshot is null)
        {
            await WriteErrorAsync(ctx, 404, "not_found", $"ticket {WireText.Ident(id)} not found").ConfigureAwait(false);
            return;
        }
        await AirJson.WriteAsync(ctx.Response, snapshot, AirServerJson.AirServerContext.Default.TicketSnapshot,
            ctx.RequestAborted).ConfigureAwait(false);
    }

    private static Task HandleCancel(HttpContext ctx, RouterCore router, string id)
    {
        var key = ReadOwnedRequest(ctx)?.Group?.Key;
        if (router.RequiresOwnedPolicy && key is null) return OwnedScopeError(ctx);
        var ok = router.TryCancel(id, key);
        ctx.Response.StatusCode = ok ? 204 : 404;
        return Task.CompletedTask;
    }
}
