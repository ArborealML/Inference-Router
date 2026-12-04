using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Serialization;

namespace Arboreal.InferenceRouter;

/// <summary>Config loader. TOML via Tomlyn's source-generated typed context, JSON via STJ's
/// source-generated context over the same DTOs (<see cref="ConfigDto"/>). Schema errors fail
/// fast with path-precise messages; unknown engine kinds are rejected at boot.
/// Deliberately reflection-free: both parsers are Roslyn-generated (Native AOT clean).</summary>
public static class RouterConfigLoader
{
    public static string ResolveFilePath(string? path)
    {
        var configured = path ?? Environment.GetEnvironmentVariable("ARBOREAL_ROUTER_CONFIG")
            ?? Environment.GetEnvironmentVariable("AIR_CONFIG");
        if (configured is not null)
            return configured;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(home))
            throw new RouterConfigException("Could not locate the user home directory. Specify --config FILE.");
        return Path.Combine(home, "arboreal", "inference-router", "router.toml");
    }

    public static RouterConfig LoadFile(string path)
    {
        var text = File.ReadAllText(path);
        return Load(text, source: path, isJson: Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase));
    }

    public static RouterConfig Load(string text, string? source = null, bool isJson = false)
    {
        var config = ParseAndMap(text, source, isJson);
        config.ValidateLifecycleTopology();
        return config;
    }

    internal static CheckedEnrolledPair PrepareEnrolledPair(string text, string commissionedSlot, EnrolledPairClaim claim,
        Func<string, EnrolledPairAuthority?> readCurrent, bool isJson = false, Action<ConfigDto>? beforeFreezeForTests = null)
    {
        var config = ParseAndMap(text, source: null, isJson, beforeFreezeForTests);
        return EnrolledPairTopology.Check(config, commissionedSlot, claim, readCurrent);
    }

    // The closed commission intake takes the approved TOML input. The other loaders retain their format selection.
    internal static EnrolledPairTopology ValidateEnrolledPair(string toml, string commissionedSlot, EnrolledPairClaim claim,
        EnrolledPairAuthority authority) =>
        EnrolledPairTopology.Validate(ParseAndMap(toml, source: null, isJson: false),
            commissionedSlot, claim, authority);

    internal static CheckedEnrolledCatalog PrepareEnrolledCatalog(string toml, string commissionedSlot,
        EnrolledCatalogClaim claim, EnrolledCatalogAuthority current) =>
        PrepareEnrolledConfiguration(toml, commissionedSlot, claim, current).Catalog;

    internal static RouterConfig ReadCommissioningConfiguration(string toml) => ParseAndMap(toml, source: null, isJson: false);

    internal static CheckedEnrolledConfiguration PrepareEnrolledConfiguration(string toml, string commissionedSlot,
        EnrolledCatalogClaim claim, EnrolledCatalogAuthority current)
    {
        var configuration = ParseAndMap(toml, source: null, isJson: false);
        return new(configuration, EnrolledCatalog.Check(configuration, commissionedSlot, claim, current));
    }

    internal static ReloadConfiguration LoadForReload(string text, string path)
    {
        var isJson = Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);
        ConfigDeclaration? declaration = null;
        var config = ParseAndMap(text, path, isJson,
            onJson: json => declaration = ConfigDeclaration.Read(json),
            onToml: toml => declaration = ConfigDeclaration.Read(toml));
        config.ValidateLifecycleTopology();
        return new ReloadConfiguration(config, declaration!, text, isJson);
    }

    private static RouterConfig ParseAndMap(string text, string? source, bool isJson,
        Action<ConfigDto>? beforeFreezeForTests = null, Action<JsonElement>? onJson = null,
        Action<TomlTable>? onToml = null)
    {
        try
        {
            ConfigDto dto;
            if (isJson)
            {
                // JSON permits no comments per spec, but be forgiving (trailing commas, //…)
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
                DockerLaunchResources.CheckJson(doc.RootElement);
                DockerTargetPlans.CheckJson(doc.RootElement);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var root = doc.RootElement;
                    var seenHost = false;
                    foreach (var section in root.EnumerateObject())
                    {
                        if (section.Value.ValueKind != JsonValueKind.Object) continue;
                        if (section.Name.Equals("engine", StringComparison.OrdinalIgnoreCase) &&
                            section.Value.EnumerateObject().Any(static engine => engine.Value.ValueKind == JsonValueKind.Object &&
                                engine.Value.EnumerateObject().Any(static f => f.Name.Equals("metering_host", StringComparison.OrdinalIgnoreCase))))
                            RequireMeteringRoot(root.EnumerateObject().Select(static f => f.Name), "engine");
                        if (!section.Name.Equals("host", StringComparison.OrdinalIgnoreCase)) continue;
                        if (section.Value.EnumerateObject().Any(static f => f.Name.Equals("metering", StringComparison.OrdinalIgnoreCase)))
                            RequireMeteringRoot(root.EnumerateObject().Select(static f => f.Name), "host");
                    }
                    foreach (var host in root.EnumerateObject())
                    {
                        if (!host.NameEquals("host")) continue;
                        if (seenHost) throw new RouterConfigException("duplicate host configuration");
                        try { CheckManagedHost(ConfigDeclaration.Read(host.Value)); }
                        catch (RouterConfigException error) { throw new RouterConfigException($"host: {error.Message}"); }
                        seenHost = true;
                    }
                }
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("commercial_provider", out _))
                    DirectChatProvider.CheckDeclaration(ConfigDeclaration.Read(doc.RootElement).Fields!["commercial_provider"]);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.EnumerateObject().Any(static field => field.Name.Equals("logical_model", StringComparison.OrdinalIgnoreCase)))
                    CheckLogicalDeclarations(ConfigDeclaration.Read(doc.RootElement).Fields!);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.EnumerateObject().Any(static section => section.NameEquals("engine") &&
                        section.Value.ValueKind == JsonValueKind.Object && section.Value.EnumerateObject().Any(static engine =>
                            engine.Value.ValueKind == JsonValueKind.Object && engine.Value.EnumerateObject().Any(static field =>
                                field.Name.Equals("inference_headers", StringComparison.OrdinalIgnoreCase) ||
                                field.Name.Equals("accounting", StringComparison.OrdinalIgnoreCase) ||
                                field.Name.Equals("metering_host", StringComparison.OrdinalIgnoreCase)))))
                    CheckEngineRouteDeclarations(ConfigDeclaration.Read(doc.RootElement).Fields!["engine"]);
                onJson?.Invoke(doc.RootElement);
                dto = JsonSerializer.Deserialize<ConfigDto>(doc, ConfigJsonContext.Default.ConfigDto)
                      ?? throw new RouterConfigException("config: empty document");
            }
            else
            {
                if (TomlSerializer.Deserialize(text, ConfigTomlDocumentContext.Default.TomlTable) is { } document)
                {
                    DockerTargetPlans.CheckTargetDeclarationsToml(document);
                    if (document.TryGetValue("host", out var host)) CheckManagedHost(ConfigDeclaration.Read(host));
                    if (document.Keys.Any(static name => name.Equals("logical_model", StringComparison.OrdinalIgnoreCase)))
                        CheckLogicalDeclarations(ConfigDeclaration.Read(document).Fields!);
                    var seenCommercial = false;
                    foreach (var section in document)
                    {
                        if (section.Key.Equals("host", StringComparison.OrdinalIgnoreCase) && section.Value is TomlTable hostTable &&
                            hostTable.Keys.Any(static key => key.Equals("metering", StringComparison.OrdinalIgnoreCase)))
                            RequireMeteringRoot(document.Keys, "host");
                        if (section.Key.Equals("commercial_provider", StringComparison.OrdinalIgnoreCase))
                        {
                            if (seenCommercial) throw new RouterConfigException("duplicate commercial_provider configuration");
                            DirectChatProvider.CheckDeclaration(ConfigDeclaration.Read(section.Value));
                            seenCommercial = true;
                        }
                        else if (section.Key.Equals("engine", StringComparison.OrdinalIgnoreCase))
                        {
                            var declarations = ConfigDeclaration.Read(section.Value);
                            if (declarations.Fields?.Values.Any(static engine =>
                                engine.Fields?.Keys.Any(static field => field.Equals("metering_host", StringComparison.OrdinalIgnoreCase)) == true) == true)
                                RequireMeteringRoot(document.Keys, "engine");
                            CheckEngineRouteDeclarations(declarations);
                        }
                    }
                    onToml?.Invoke(document);
                }
                dto = TomlSerializer.Deserialize(text, ConfigTomlContext.Default.ConfigDto)
                      ?? throw new RouterConfigException("config: empty document");
            }
            beforeFreezeForTests?.Invoke(dto);
            return Map(dto, source ?? (isJson ? "config.json" : "config.toml"));
        }
        catch (TomlException ex)
        {
            throw new RouterConfigException($"TOML parse error: {ex.Message}");
        }
        catch (JsonException ex)
        {
            throw new RouterConfigException($"JSON parse error: {ex.Message}");
        }
    }

    private static void RequireMeteringRoot(IEnumerable<string> names, string expected)
    {
        if (!names.Where(name => name.Equals(expected, StringComparison.OrdinalIgnoreCase)).SequenceEqual([expected], StringComparer.Ordinal))
            throw new RouterConfigException($"metering requires a single {expected} configuration table");
    }

    private static void CheckLogicalDeclarations(Dictionary<string, ConfigDeclaration> root)
    {
        if (!root.Keys.Where(static name => name.Equals("logical_model", StringComparison.OrdinalIgnoreCase))
                .SequenceEqual(["logical_model"], StringComparer.Ordinal) ||
            root["logical_model"].Fields is not { } selectors)
            throw new RouterConfigException("logical_model requires a single configuration table");
        foreach (var (name, definition) in selectors)
        {
            if (definition.Fields is not { Count: 1 } fields ||
                fields.GetValueOrDefault("placements")?.Items is not { } placements ||
                placements.Any(static placement => placement.Fields is not { Count: 2 } pair ||
                    pair.GetValueOrDefault("engine")?.Scalar is not string ||
                    pair.GetValueOrDefault("model")?.Scalar is not string))
                throw new RouterConfigException($"logical_model.{WireText.Ident(name)} requires exact engine and model pairs");
        }
    }

    private static void CheckEngineRouteDeclarations(ConfigDeclaration engines)
    {
        if (engines.Fields is not { } definitions) return;
        foreach (var (name, definition) in definitions)
        {
            if (definition.Fields is not { } fields) continue;
            foreach (var (field, declaration) in fields)
            {
                var scope = $"engine.{WireText.Ident(name)}";
                if (field.Equals("inference_headers", StringComparison.OrdinalIgnoreCase))
                {
                    if (field != "inference_headers") throw new RouterConfigException($"{scope}: use inference_headers");
                    ForcedInferenceHeaders.CheckDeclaration(declaration, scope);
                }
                else if (field.Equals("inventory", StringComparison.OrdinalIgnoreCase))
                {
                    if (field != "inventory" || declaration.Fields is not { } inventory ||
                        inventory.Keys.Any(static key => key is not ("kind" or "id" or "name" or "locality")))
                        throw new RouterConfigException($"{scope}: use the inventory table with kind, id, name and locality fields");
                }
                else if (field.Equals("metering_host", StringComparison.OrdinalIgnoreCase))
                {
                    if (field != "metering_host" || declaration.Scalar is not string host || !DirectChatProvider.IsField(host))
                        throw new RouterConfigException($"{scope}.metering_host requires a named host");
                }
                else if (field.Equals("accounting", StringComparison.OrdinalIgnoreCase))
                {
                    if (field != "accounting") throw new RouterConfigException($"{scope}: use accounting");
                    ProviderAccountingPlan.CheckDeclaration(declaration, scope);
                }
            }
        }
    }

    private static void CheckManagedHost(ConfigDeclaration host)
    {
        if (host.Fields is not { } fields)
            throw new RouterConfigException("host must be a configuration table");
        foreach (var field in fields)
        {
            if (field.Key == "metering")
            {
                if (field.Value.Fields is not { } hosts) throw new RouterConfigException("host.metering must be a table");
                foreach (var (name, value) in hosts)
                    if (!DirectChatProvider.IsField(name) || value.Scalar is not ("unmetered" or "metered"))
                        throw new RouterConfigException("host.metering requires named hosts with values metered or unmetered");
                continue;
            }
            if (field.Key != "managed_operation_timeout_ms")
                throw new RouterConfigException("unknown host configuration property");
            var valid = field.Value.Scalar switch
            {
                JsonElement { ValueKind: JsonValueKind.Number } number => number.TryGetInt32(out var timeout) && timeout > 0,
                long timeout => timeout is > 0 and <= int.MaxValue,
                int timeout => timeout > 0,
                _ => false,
            };
            if (!valid) throw InvalidManagedOperationTimeout();
        }
    }

    private static RouterConfigException InvalidManagedOperationTimeout() =>
        new("host.managed_operation_timeout_ms must be a positive 32-bit integer");

    // ── DTO → domain mapping (fail-fast, path-precise) ──────────────────────

    public static RouterConfig FromDto(ConfigDto dto, string source)
    {
        var cfg = Map(dto, source);
        cfg.ValidateLifecycleTopology();
        return cfg;
    }

    private static RouterConfig Map(ConfigDto dto, string source)
    {
        var streamBufferLimit = dto.StreamBufferLimitBytes.GetValueOrDefault();
        if (streamBufferLimit < 0)
            throw new RouterConfigException("stream_buffer_limit_bytes must be >= 0 (0 uses the route default)");
        if (dto.Host?.OperationTimeoutMs is <= 0) throw InvalidManagedOperationTimeout();
        var cfg = new RouterConfig
        {
            StreamBufferLimitBytes = streamBufferLimit,
            OwnedPrivatePolicy = dto.OwnedPrivatePolicy == true,
            MeteringHosts = dto.Host?.Metering?.ToFrozenDictionary(static pair => pair.Key, static pair => pair.Value switch
            {
                "metered" => HostMetering.Metered,
                "unmetered" => HostMetering.Unmetered,
                _ => throw new RouterConfigException("host.metering requires metered or unmetered"),
            }, StringComparer.Ordinal) ?? FrozenDictionary<string, HostMetering>.Empty,
            ManagedOperationTimeoutMs = dto.Host?.OperationTimeoutMs ?? ManagedOperationDeadline.DefaultMilliseconds,
        };
        if (dto.Listen is { } listen) cfg.Listen = listen;
        if (dto.DefaultModel is { } dm) cfg.DefaultModel = dm;
        if (dto.AutoSwitch is { } autoSwitch) cfg.AutoSwitch = autoSwitch;
        if (dto.MaxRequestBodyBytes is { } maxBody)
        {
            if (maxBody < 1024) throw new RouterConfigException("max_request_body_bytes must be at least 1024");
            cfg.MaxRequestBodyBytes = maxBody;
        }
        if (dto.MaxEventSubscribers is { } maxSubs)
        {
            if (maxSubs < 1) throw new RouterConfigException("max_event_subscribers must be at least 1");
            cfg.MaxEventSubscribers = maxSubs;
        }
        if (dto.SwitchCooldownMs is { } cooldown) cfg.SwitchCooldownMs = checked((int)cooldown);
        if (dto.DefaultPriority is { } dp)
            cfg.DefaultPriority = ParsePriority(dp, "default_priority");

        if (dto.Scheduler is { } sched)
        {
            var sc = new SchedulerConfig
            {
                GroupScheduling = sched.GroupScheduling switch
                {
                    null or "off" => GroupSchedulingMode.Off,
                    "shadow" => GroupSchedulingMode.Shadow,
                    "measured" => GroupSchedulingMode.Measured,
                    _ => throw new RouterConfigException("scheduler.group_scheduling requires off, shadow, or measured"),
                },
            };
            if (sched.MeasurementHistoryPath is { } historyPath)
            {
                _ = PhysicalTimingHistory.ValidatePath(historyPath);
                sc.MeasurementHistoryPath = historyPath;
                // The experimental scheduling mode can change while using the same measured hardware.
                var mode = sched.GroupScheduling;
                sched.GroupScheduling = null;
                sc.MeasurementCompatibility = Convert.ToHexString(SHA256.HashData(
                    JsonSerializer.SerializeToUtf8Bytes(dto, ConfigJsonContext.Default.ConfigDto)));
                sched.GroupScheduling = mode;
            }
            if (sched.PrefixAffinityThresholdChars is { } v1) sc.PrefixAffinityThresholdChars = v1;
            if (sched.AffinityWeight is { } v2) sc.AffinityWeight = v2;
            if (sched.PrefillCostAlpha is { } v3) sc.PrefillCostAlpha = v3;
            if (sched.MaxQueuePerModel is { } v4) sc.MaxQueuePerModel = v4;
            if (sched.MaxInflightPerEngine is { } v5) sc.MaxInflightPerEngine = v5;
            if (sched.PrefixTrieMaxNodes is { } v6) sc.PrefixTrieMaxNodes = v6;
            if (sched.CharsPerTokenEstimate is { } v7) sc.CharsPerTokenEstimate = v7;
            if (sched.SwitchWaitTimeoutMs is { } v8)
            {
                if (v8 < 0)
                    throw new RouterConfigException(
                        "scheduler.switch_wait_timeout_ms must be >= 0 (0 lets a request wait through the whole model load)");
                sc.SwitchWaitTimeoutMs = v8;
            }
            if (sched.FairnessWaitMs is { } fairnessWait)
            {
                if (fairnessWait < 0) throw new RouterConfigException("scheduler.fairness_wait_ms must be >= 0");
                sc.FairnessWaitMs = fairnessWait;
            }
            cfg.Scheduler = sc;
        }

        if (dto.Threads is { } threads)
        {
            var dict = new Dictionary<string, ThreadDefinition>(StringComparer.Ordinal);
            foreach (var (key, t) in threads)
            {
                if (t.Priority is null)
                    throw new RouterConfigException($"threads.{key}.priority is required");
                var td = new ThreadDefinition
                {
                    Priority = ParsePriority(t.Priority, $"threads.{key}.priority"),
                    ModelAffinity = t.ModelAffinity,
                };
                if (t.Weight is { } w) td = td with { Weight = w };
                dict[key] = td;
            }
            cfg.Threads = dict;
        }

        if (dto.Engines is { } engines)
        {
            var dict = new Dictionary<string, EngineDefinition>(StringComparer.Ordinal);
            foreach (var (name, e) in engines)
                dict[name] = ParseEngine(name, e, ordinary: !cfg.OwnedPrivatePolicy);
            HostInventoryHint.ValidateGroups(dict.Values);
            cfg.Engines = dict;
        }

        cfg.CommercialProviders = DirectChatProvider.Parse(dto.CommercialProviders);
        if (cfg.Engines.Keys.Any(name => cfg.CommercialProviders.Keys.Contains(name, StringComparer.OrdinalIgnoreCase)))
            throw new RouterConfigException("engine and commercial provider names must be distinct ignoring case");
        cfg.LogicalModels = ReadLogicalModels(cfg, dto.LogicalModels);
        if (cfg.Engines.Count == 0 && cfg.CommercialProviders.Count == 0)
            throw new RouterConfigException($"{source}: at least one engine or commercial provider is required");
        return cfg;
    }

    private static FrozenDictionary<string, LogicalModel> ReadLogicalModels(
        RouterConfig config, Dictionary<string, LogicalModelDto>? declarations)
    {
        if (declarations is null) return FrozenDictionary<string, LogicalModel>.Empty;
        if (declarations.Count > 128) throw new RouterConfigException("logical_model permits at most 128 selectors");

        var exact = config.Engines.Values.SelectMany(static engine => engine.Catalog.Keys)
            .Concat(config.CommercialProviders.Values.SelectMany(static provider => provider.Models.Keys))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, LogicalModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var (selector, definition) in declarations)
        {
            if (!OwnedPrivatePolicy.IsIdentifier(selector) || exact.Contains(selector) || result.ContainsKey(selector))
                throw new RouterConfigException($"logical_model.{WireText.Ident(selector)} needs a distinct selector");
            if (definition?.Placements is not { Length: >= 2 and <= 128 } placements)
                throw new RouterConfigException($"logical_model.{WireText.Ident(selector)} requires 2 to 128 placements");
            var unique = new HashSet<ModelPlacement>();
            foreach (var placement in placements)
            {
                if (placement is not { Engine: { } engine, Model: { Length: > 0 and <= WireText.IdentifierChars } model } ||
                    !(config.Engines.TryGetValue(engine, out var local) && local.Catalog.Keys.Contains(model, StringComparer.Ordinal) ||
                      config.CommercialProviders.TryGetValue(engine, out var provider) && provider.Models.Keys.Contains(model, StringComparer.Ordinal)) ||
                    !unique.Add(new(engine, model)))
                    throw new RouterConfigException($"logical_model.{WireText.Ident(selector)} requires distinct exact engine and model pairs");
            }
            result.Add(selector, new(selector, [.. unique.OrderBy(static item => item.Engine, StringComparer.Ordinal)
                .ThenBy(static item => item.Model, StringComparer.Ordinal)]));
        }
        return result.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static EngineDefinition ParseEngine(string name, EngineDto e, bool ordinary)
    {
        var kindStr = e.Kind ?? throw new RouterConfigException($"engine.{name}.kind is required");
        var kind = kindStr switch
        {
            "openai-compatible" => EngineKind.OpenAiCompatible,
            _ => throw new RouterConfigException($"engine.{name}: unknown engine kind '{kindStr}'"),
        };
        var endpointStr = e.Endpoint ?? throw new RouterConfigException($"engine.{name}.endpoint is required");
        if (!Uri.TryCreate(endpointStr, UriKind.Absolute, out var endpoint) ||
            (endpoint.Scheme != "http" && endpoint.Scheme != "https"))
            throw new RouterConfigException($"engine.{name}.endpoint: '{endpointStr}' is not an absolute http(s) URI");

        var capabilities = new EngineCapabilities();
        if (e.Capabilities is { } caps)
        {
            if (caps.Vision is { } vision) capabilities.Vision = vision;
            if (caps.SuffixCache is { } sc) capabilities.SuffixCache = sc;
            if (caps.MaxContext is { } mc) capabilities.MaxContext = mc;
            if (caps.MaxSlots is { } ms) capabilities.MaxSlots = ms;
        }

        var usesVllmArgv = e.HealthProbe?.SlotsSource == "vllm_argv";
        if (e.HealthProbe?.SlotsSource is not (null or "vllm_argv"))
            throw new RouterConfigException($"engine.{name}.health_probe.slots_source must be vllm_argv when supplied");

        HealthProbeDefinition? health = null;
        if (e.HealthProbe is { } hp)
        {
            health = new HealthProbeDefinition
            {
                Path = hp.Path ?? "/props",
                Expect = hp.Expect,
                IntervalMs = hp.IntervalMs ?? 2_000,
                TimeoutMs = hp.TimeoutMs ?? 5_000,
                ContextPath = hp.ContextPath ?? "n_ctx",
                SlotsPath = hp.SlotsPath ?? "total_slots",
            };
        }

        var catalog = new Dictionary<string, EngineModelDefinition>(StringComparer.Ordinal);
        if (e.Catalog is { } cat)
        {
            foreach (var (modelName, m) in cat)
            {
                var def = new EngineModelDefinition { Name = modelName, Trusted = m.Trusted };
                if (m.Aliases is { } aliases)
                    def = def with { Aliases = aliases.ToArray() };
                if (m.Profiles is { } profiles)
                    def = def with { Profiles = profiles.ToArray() };
                if (m.Profile is { } profile) def = def with { Profile = profile };
                if (m.DefaultProfile is { } dp) def = def with { Profile = dp };
                if (m.Serving is { } serving)
                {
                    var ladder = new ServingProfile[serving.Count];
                    for (var i = 0; i < serving.Count; i++)
                    {
                        var s = serving[i] ??
                            throw new RouterConfigException($"engine.{name}.catalog.{modelName}.serving[{i}] must be an object");
                        if (s.Aliases is { } profileAliases)
                            DockerTargetPlans.ValidateProfileAliases(profileAliases, s.Docker,
                                $"engine.{name}.catalog.{modelName}.serving[{i}]");
                        if (s.Name is not { Length: > 0 } sname)
                            throw new RouterConfigException($"engine.{name}.catalog.{modelName}.serving[{i}].name is required");
                        if (s.MaxContext is not { } mc || mc <= 0)
                            throw new RouterConfigException($"engine.{name}.catalog.{modelName}.serving[{i}].max_context must be a positive token count");
                        ladder[i] = new ServingProfile
                        {
                            Name = sname,
                            MaxContext = mc,
                            MaxSlots = s.MaxSlots ?? 1,
                        };
                        if (ladder[i].MaxSlots < 1)
                            throw new RouterConfigException($"engine.{name}.catalog.{modelName}.serving[{i}].max_slots must be >= 1");
                    }
                    def = def with { ServingProfiles = ladder };
                    if (usesVllmArgv && def.Profile is null && ladder is [var only])
                        def = def with { Profile = only.Name };
                    if (def.Profile is { } p && Array.Find(ladder, x => x.Name == p) is null)
                        throw new RouterConfigException(
                            $"engine.{name}.catalog.{modelName}.profile '{p}' is not one of the declared serving profiles");
                }
                if (m.Select is { } sel)
                {
                    def = def with
                    {
                        Select = new LifecycleCommand
                        {
                            Exec = sel.Exec ?? throw new RouterConfigException(
                                $"engine.{name}.catalog.{modelName}.select.exec is required"),
                            WaitHealth = sel.WaitHealth ?? true,
                            WaitTimeoutMs = sel.WaitTimeoutMs ?? 7_200_000,
                            Args = sel.Args is { } args ? args.ToArray() : [],
                        },
                    };
                }
                catalog[modelName] = def;
            }
        }

        var hasTargetDocker = DockerTargetPlans.IsDeclared(e);
        var hasContainerPolicy = e.Docker?.HasContainerPolicy == true;
        var hasLaunchOptions = hasContainerPolicy || e.Docker is { Entrypoint: not null } or { IpcMode: not null };
        if ((hasTargetDocker || hasLaunchOptions) && (e.Docker is null || e.Remote == true ||
            e.LifecycleOwner is not (null or "router") ||
            e.Lifecycle is { } targetLifecycle && !targetLifecycle.Trim().Equals("docker", StringComparison.OrdinalIgnoreCase)))
        {
            var fields = hasTargetDocker ? "serving-tier Docker" : hasContainerPolicy
                ? "docker.init, docker.restart or docker.log_rotation" : "docker.entrypoint or docker.ipc_mode";
            throw new RouterConfigException($"engine.{name}: {fields} requires a native Docker engine");
        }

        var lifecycle = EngineLifecycleKind.Delegated;
        DockerLifecycleConfig? docker = null;
        if (e.Lifecycle is { Length: > 0 } lcText)
        {
            var lc = lcText.Trim();
            if (lc.Equals("docker", StringComparison.OrdinalIgnoreCase)) lifecycle = EngineLifecycleKind.Docker;
            else if (lc.Equals("exec", StringComparison.OrdinalIgnoreCase) ||
                     lc.Equals("delegated", StringComparison.OrdinalIgnoreCase)) lifecycle = EngineLifecycleKind.Delegated;
            else throw new RouterConfigException($"engine.{name}.lifecycle must be \"docker\" or \"exec\" (got '{lc}')");
        }
        if (e.Docker is { } d)
        {
            d.RejectMisplacedHealthcheck($"engine.{name}.docker");
            lifecycle = EngineLifecycleKind.Docker;
            if (d.CallTimeoutMs is { } callMs && callMs < 100)
                throw new RouterConfigException(
                    $"{name}.docker.call_timeout_ms must be at least 100: below that a healthy daemon is treated as wedged");
            if (string.IsNullOrWhiteSpace(d.Image))
                throw new RouterConfigException(
                    $"engine.{name}.docker.image is required: the router starts an image that is already on the host and never pulls one itself");
            if (d.IpcMode is not (null or "host"))
                throw new RouterConfigException($"engine.{name}.docker.ipc_mode must be host when supplied");
            var commonResources = d.Resources is { } resources ? DockerLaunchResources.Parse(resources, name) : null;
            var imageIdentity = ParseDockerImageIdentity(d, name);
            if (usesVllmArgv && (e.LifecycleOwner != "router" || e.LifecycleGroup is null ||
                !endpoint.IsLoopback || !DockerLifecycleProvider.TryParseUnixSocket(d.Socket ?? "/var/run/docker.sock", out var socketPath) ||
                !Path.IsPathFullyQualified(socketPath) || imageIdentity?.Platform.StartsWith("linux/", StringComparison.Ordinal) != true ||
                d.Init != true || d.Entrypoint is not null || d.WaitHealth == false ||
                string.IsNullOrWhiteSpace(e.ModelsContextWindowPath) || catalog.Count == 0))
                throw new RouterConfigException($"engine.{name}.health_probe.slots_source = vllm_argv requires a local router Docker group, pinned Linux image, Docker init, health checks and models_context_window_path");
            docker = new DockerLifecycleConfig
            {
                Image = d.Image!,
                ImageIdentity = imageIdentity,
                Resources = commonResources,
                UsesVllmArgv = usesVllmArgv,
                TargetPlans = hasTargetDocker || usesVllmArgv ? DockerTargetPlans.Parse(name, e.Catalog!, d, commonResources, usesVllmArgv) : null,
                Socket = d.Socket ?? "unix:///var/run/docker.sock",
                ApiVersion = d.ApiVersion ?? "v1.44",
                RouterId = d.RouterId ?? throw new RouterConfigException(
                    $"engine.{name}.docker.router_id is required: it is the label that says which router owns a container, and a shared default would let two routers stop each other's work"),
                Command = d.Command ?? [],
                Entrypoint = ParseDockerEntrypoint(d.Entrypoint, name),
                IpcMode = d.IpcMode,
                ContainerPolicy = hasContainerPolicy ? DockerContainerPolicy.Parse(d, $"engine.{name}.docker") : null,
                Env = d.Env ?? [],
                StopTimeoutMs = d.StopTimeoutMs ?? 30_000,
                HostPort = d.HostPort,
                HostIp = d.HostIp ?? "127.0.0.1",
                RemoveStopped = d.RemoveStopped ?? true,
                ContainerPort = d.ContainerPort ?? 8080,
                NetworkMode = d.NetworkMode,
                WaitHealth = d.WaitHealth ?? true,
                WaitTimeoutMs = d.WaitTimeoutMs ?? 600_000,
                CallTimeoutMs = d.CallTimeoutMs ?? DockerLifecycleConfig.DefaultCallTimeoutMs,
            };
        }
        else if (lifecycle == EngineLifecycleKind.Docker)
        {
            throw new RouterConfigException($"engine.{name}.lifecycle = \"docker\" needs an [engine.{name}.docker] block with image = …");
        }
        else if (usesVllmArgv)
        {
            throw new RouterConfigException($"engine.{name}.health_probe.slots_source = vllm_argv requires native Docker");
        }
        if (docker is not null)
        {
            foreach (var (modelName, model) in catalog)
            {
                if (model.Select is not null)
                    throw new RouterConfigException(
                        $"engine.{name} has native docker lifecycle, and model \"{modelName}\" still carries a select command: " +
                        "pick one owner for this model's lifecycle (a delegated selector or the router) — they cannot both prove ownership");
            }
        }

        var continuationGrace = e.ToolContinuationGraceMs ?? 500;
        var continuationBudget = e.ToolContinuationServiceBudgetMs ?? 15_000;
        if (continuationGrace < 0)
            throw new RouterConfigException($"engine.{name}.tool_continuation_grace_ms must be >= 0");
        if (continuationBudget <= 0)
            throw new RouterConfigException($"engine.{name}.tool_continuation_service_budget_ms must be > 0");

        var responseTimeoutMs = e.ResponseTimeoutMs ?? 600_000;
        if (responseTimeoutMs < 0)
            throw new RouterConfigException(
                $"engine.{name}.response_timeout_ms must be >= 0 (0 disables the cap on waiting for the engine's first byte)");
        var streamIdleTimeout = e.StreamIdleTimeoutMs.GetValueOrDefault();
        if (streamIdleTimeout < 0)
            throw new RouterConfigException($"engine.{name}.stream_idle_timeout_ms must be >= 0 (0 disables upstream idle)");

        if (e.ModelsContextWindowPath is { } modelsContextPath &&
            modelsContextPath.Split('.').Any(segment => segment.Length == 0 || segment != segment.Trim()))
            throw new RouterConfigException(
                $"engine.{name}.models_context_window_path must contain nonempty dotted object field names");

        if (e.Remote.HasValue && e.LifecycleOwner is not null)
            throw new RouterConfigException($"engine.{name}: remove remote when setting lifecycle_owner");
        var owner = e.LifecycleOwner switch
        {
            "external" when e.Lifecycle is not null => throw new RouterConfigException(
                $"engine.{name}.lifecycle_owner = external conflicts with lifecycle"),
            "external" => EngineLifecycleOwner.External,
            "router" when e.Lifecycle is { Length: > 0 } mode && !mode.Trim().Equals("docker", StringComparison.OrdinalIgnoreCase) =>
                throw new RouterConfigException($"engine.{name}.lifecycle_owner = router conflicts with delegated lifecycle"),
            "router" => EngineLifecycleOwner.Router,
            "delegated" => EngineLifecycleOwner.Delegated,
            null when e.Remote == true => EngineLifecycleOwner.External,
            null when docker is not null => EngineLifecycleOwner.Router,
            null when e.Lifecycle is { } controller && !string.IsNullOrWhiteSpace(controller) ||
                catalog.Values.Any(DelegatedExecProvider.HasUsableSelector) => EngineLifecycleOwner.Delegated,
            null => EngineLifecycleOwner.External,
            _ => throw new RouterConfigException($"engine.{name}.lifecycle_owner must be external, router, or delegated"),
        };

        var forwardOnly = ordinary && owner == EngineLifecycleOwner.External && (e.Remote == true || e.LifecycleOwner == "external");
        var inferenceHeaders = ForcedInferenceHeaders.Parse(e.InferenceHeaders, $"engine.{WireText.Ident(name)}");
        if (inferenceHeaders.Enabled && (!forwardOnly || endpoint.UserInfo.Length != 0))
            throw new RouterConfigException($"engine.{WireText.Ident(name)}.inference_headers requires an ordinary forward-only endpoint.");
        var accounting = ProviderAccountingPlan.Parse(e.Accounting);
        if (accounting is not null && (!forwardOnly || endpoint.UserInfo.Length != 0))
            throw new RouterConfigException($"engine.{WireText.Ident(name)}.accounting requires an ordinary forward-only endpoint.");
        var catalogParallelism = forwardOnly && e.Catalog is { Count: > 0 } models &&
            models.Values.All(static model => model.Serving is { Count: > 0 } tiers &&
                tiers.All(static tier => tier?.MaxSlots is > 0))
            ? models.Values.Min(static model => model.Serving!.Min(static tier => tier!.MaxSlots!.Value))
            : (int?)null;
        if (forwardOnly && e.ModelsContextWindowPath is not null && capabilities.DeclaredMaxSlots is <= 0)
        {
            var first = catalog.Keys.FirstOrDefault();
            var scope = first is null ? "" : $" for model {WireText.Ident(first)}";
            throw new RouterConfigException($"engine.{WireText.Ident(name)}{scope}: maximum parallelism (capabilities.max_slots) must be positive when specified for model-row dispatch");
        }

        var definition = new EngineDefinition
        {
            Name = name,
            Kind = kind,
            Trusted = e.Trusted == true,
            Endpoint = endpoint,
            ApiKey = e.ApiKey,
            ApiKeyFile = e.ApiKeyFile,
            InferenceHeaders = inferenceHeaders,
            Accounting = accounting,
            MeteringHost = e.MeteringHost,
            Health = health,
            ModelsEndpoint = e.ModelsEndpoint ?? "/models",
            ModelsContextWindowPath = e.ModelsContextWindowPath,
            LoadedRequiresStatusLoaded = e.LoadedRequiresStatusLoaded ?? false,
            MayaContextFit = ParseMayaContextFit(e.MayaContextFit, name, kind, endpoint, owner, e.LifecycleGroup, docker, catalog, responseTimeoutMs),
            Capabilities = capabilities,
            CatalogHostedParallelism = catalogParallelism,
            Catalog = catalog,
            Remote = e.Remote ?? false,
            Inventory = HostInventoryHint.Parse(e.Inventory),
            LifecycleOwner = owner,
            LifecycleGroup = e.LifecycleGroup,
            LegacyLifecycleConfiguration = e.LifecycleOwner is null,
            ResponseTimeoutMs = responseTimeoutMs,
            ToolContinuationGraceMs = continuationGrace,
            ToolContinuationServiceBudgetMs = continuationBudget,
            StreamIdleTimeoutMs = streamIdleTimeout,
            Lifecycle = lifecycle,
            Docker = docker,
        };
        if (e.LifecycleGroup is { } group && (string.IsNullOrWhiteSpace(group) || group != group.Trim() ||
            owner != EngineLifecycleOwner.Router || lifecycle != EngineLifecycleKind.Docker))
            throw new RouterConfigException($"engine.{name}.lifecycle_group requires an explicit nonempty Docker resource group");
        _ = definition.ResolveLifecycleOwner();
        return definition;
    }

    private static MayaContextFitDefinition? ParseMayaContextFit(MayaContextFitDto? fit, string name, EngineKind kind,
        Uri endpoint, EngineLifecycleOwner owner, string? group, DockerLifecycleConfig? docker,
        IReadOnlyDictionary<string, EngineModelDefinition> catalog, int responseTimeoutMs)
    {
        if (fit is null) return null;
        if (responseTimeoutMs <= 0)
            throw new RouterConfigException($"engine.{name}.maya_context_fit requires a positive response_timeout_ms.");
        if (kind != EngineKind.OpenAiCompatible || !OwnedPrivatePolicy.IsPrivateLiteral(endpoint) ||
            endpoint.AbsolutePath is not ("/v1" or "/v1/") ||
            owner != EngineLifecycleOwner.External && !(owner == EngineLifecycleOwner.Router && group is not null && docker?.ImageIdentity is not null) ||
            fit.Renderer is not (MayaContextFit.Renderer or MayaContextFit.NativeRenderer) ||
            fit.Model is not { Length: > 0 and <= 128 } model || !catalog.ContainsKey(model) ||
            fit.Version is not { Length: > 0 and <= 128 } version || version != version.Trim() ||
            fit.TemplateSha256 is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit) ||
            fit.ContextReserve is not >= 8 || fit.Renderer == MayaContextFit.NativeRenderer && fit.ContextReserve != 8)
            throw new RouterConfigException($"engine.{name}.maya_context_fit requires a loopback Maya /v1 endpoint, a qualified renderer, a catalog model, version, template SHA-256 and a context reserve of at least eight tokens (exactly eight for deepseek-native-v1). Router-managed enrollment requires a local Docker group and pinned image.");
        return new(fit.Renderer, model, version, digest.ToUpperInvariant(), fit.ContextReserve.Value);
    }

    private static string? ParseDockerEntrypoint(string? value, string engine)
    {
        if (value is null) return null;
        if (value.Length <= 1 || value[0] != '/' || value != value.Trim() ||
            value.Contains('\\', StringComparison.Ordinal) || value.Any(char.IsControl) ||
            value[1..].Split('/').Any(segment => segment is "" or "." or ".."))
            throw new RouterConfigException($"engine.{engine}.docker.entrypoint must be a clean absolute Linux executable path inside the image");
        return value;
    }

    private static DockerImageIdentity? ParseDockerImageIdentity(DockerDto docker, string engineName)
    {
        if (!docker.HasImageIdentity) return null;
        try
        {
            return new DockerImageIdentity(docker.ImageId ?? "", docker.ImageRepoDigest ?? "", docker.ImagePlatform ?? "");
        }
        catch (ArgumentException ex)
        {
            var field = ex.ParamName switch
            {
                "id" => "image_id",
                "repoDigest" => "image_repo_digest",
                _ => "image_platform",
            };
            throw new RouterConfigException($"engine.{engineName}.docker.{field} is missing or malformed. {ex.Message}");
        }
    }

    private static ThreadPriority ParsePriority(PriorityDto t, string path)
    {
        var classStr = t.Class ?? throw new RouterConfigException($"{path}.class is required");
        if (!ThreadPriorityClass.TryParseClass(classStr.Trim(), out var cls))
            throw new RouterConfigException($"{path}: unknown priority class '{classStr}' (background|low|normal|high|interactive)");
        var sub = t.Sub ?? 0;
        if (sub is < 0 or > ThreadPriority.MaxSubPriority)
            throw new RouterConfigException($"{path}.sub must be 0..{ThreadPriority.MaxSubPriority}");
        return new ThreadPriority((byte)cls, (byte)sub);
    }
}
