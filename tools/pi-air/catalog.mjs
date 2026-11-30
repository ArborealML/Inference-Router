const positive = n => Number.isSafeInteger(n) && n > 0;

const qualifiedLocalDialects = new Map([
    ...["hyper_classic", "hyper_swift"].map(name => [name, "hyper"]),
    ...["strata", "strata_swift", "strata_coder", "maya", "maya_xs", "glm", "minimax", "hy4"].map(name => [name, "llama"]),
]);
const effortNames = ["minimal", "low", "medium", "high", "xhigh", "max"];
const optionalWireParameters = ["temperature", "top_p", "stream_options", "response_format", "parallel_tool_calls",
    "functions", "function_call", "stop", "seed", "n", "frequency_penalty", "presence_penalty", "logprobs",
    "top_logprobs", "logit_bias"];
const baselineWireParameters = new Set(["model", "messages", "stream", "max_tokens", "tools", "tool_choice"]);
const optionalTelemetry = new Set(["return_progress", "timings_per_token", "stream_options"]);
const replayReasoning = new Set(["reasoning", "reasoning_content", "reasoning_text", "reasoning_details"]);

export function parseWireCapabilities(data) {
    const object = value => value !== null && typeof value === "object" && !Array.isArray(value);
    const list = (values, valid) => Array.isArray(values) && values.every(value => valid.includes(value));
    if (!object(data) || !object(data.engines)) throw new Error("Invalid Pi wire capabilities file");
    for (const engine of Object.values(data.engines)) {
        if (!object(engine) || !["openai", "llama", "hyper"].includes(engine.dialect) ||
            !object(engine.models ?? {})) throw new Error("Invalid Pi engine wire dialect");
        for (const offer of Object.values(engine.models ?? {})) {
            if (!object(offer) || !list(offer.reasoningEfforts ?? [], ["none", ...effortNames]) ||
                !list(offer.optionalParameters ?? [], optionalWireParameters) ||
                Object.hasOwn(offer, "effortHistory") &&
                    (offer.effortHistory !== "deepseek-v1" || engine.dialect !== "llama"))
                throw new Error("Invalid Pi model wire capabilities");
        }
    }
    return new Map(Object.entries(data.engines));
}

export function parseCatalog(snapshot, capabilities = new Map()) {
    const bySpelling = new Map();
    const models = new Map();
    const logical = new Map();
    for (const engine of snapshot.Engines) {
        for (const row of engine.Models) {
            if (typeof row.Id !== "string" || !row.Id) throw new Error("Invalid AIR catalog model");
            const provider = capabilities.get(engine.Name);
            const dialect = provider?.dialect ?? qualifiedLocalDialects.get(engine.Name) ?? "openai";
            const offer = Object.hasOwn(provider?.models ?? {}, row.Id) ? provider.models[row.Id] : {};
            for (const spelling of new Set([row.Id, ...row.Aliases].map(id => id.toLowerCase()))) {
                const offers = bySpelling.get(spelling) ?? [];
                offers.push({dialect, offer});
                bySpelling.set(spelling, offers);
            }
            addPlacement(models, row.Id, engine.Name, row);
            for (const selector of row.LogicalSelectors ?? []) {
                if (typeof selector !== "string" || !selector || !row.Aliases.includes(selector))
                    throw new Error("Invalid AIR logical selector");
                addPlacement(logical, selector, engine.Name, row);
            }
        }
    }
    const exact = new Set([...models.keys()].map(id => id.toLowerCase()));
    for (const [id, model] of logical) {
        if (exact.has(id.toLowerCase())) throw new Error("AIR selector collides with an exact model");
        model.logical = true;
        models.set(id, model);
    }
    for (const model of models.values()) {
        const offers = bySpelling.get(model.id.toLowerCase());
        const common = (field, allowed) => allowed.filter(value => offers.every(
            row => (row.dialect === "openai" || value === "stream_options" && field === "optionalParameters") &&
                row.offer[field]?.includes(value)));
        model.wire = {
            template: offers.every(row => row.dialect !== "openai"),
            hyper: offers.every(row => row.dialect === "hyper"),
            progress: offers.every(row => row.dialect === "llama"),
            effortHistory: offers.every(row => row.dialect === "llama" && row.offer.effortHistory === "deepseek-v1"),
            efforts: common("reasoningEfforts", ["none", ...effortNames]),
            optional: common("optionalParameters", optionalWireParameters),
        };
    }
    return {models, defaultId: snapshot.DefaultModel};
}

function addPlacement(models, id, engine, row) {
    const model = models.get(id) ?? {id, placements: [], profiles: new Map(), defaults: []};
    models.set(id, model);
    const configured = positive(row.ConfiguredContextWindow) ? row.ConfiguredContextWindow : 0;
    const observed = positive(row.ObservedContextWindow) ? row.ObservedContextWindow : 0;
    model.placements.push({engine, id: row.Id, observed, configured});
    for (const profile of row.Profiles) {
        if (!positive(profile.MaxContext) || !profile.Name) throw new Error("Invalid AIR profile");
        const budgets = model.profiles.get(profile.Name) ?? [];
        budgets.push({engine, window: profile.MaxContext, slots: profile.MaxSlots});
        model.profiles.set(profile.Name, budgets);
    }
    const def = row.Profiles.find(p => p.Name === row.DefaultProfile);
    model.defaults.push(def ? {name: def.Name, window: def.MaxContext} :
        configured ? {name: null, window: configured} : null);
}

export function contextWindows(model, engines) {
    const windows = [...model.profiles.values()].flatMap(offers => offers.map(offer => offer.window));
    windows.push(...model.placements.map(offer => offer.configured).filter(positive),
        ...observedModelWindows(model, engines).filter(positive));
    return [...new Set(windows)].sort((a, b) => a - b);
}

export function parseContextTokens(input) {
    const match = /^([1-9][0-9]*)([km]?)$/i.exec(input);
    if (!match) return undefined;
    const scale = {k: 1024, m: 1048576}[match[2].toLowerCase()] ?? 1;
    const tokens = Number(match[1]) * scale;
    return positive(tokens) ? tokens : undefined;
}

export function tier(model, name) {
    if (name) {
        const budgets = model.profiles.get(name);
        if (!budgets) return undefined;
        return {name, window: Math.min(...budgets.map(b => b.window))};
    }
    const defaults = model.defaults;
    const agreed = defaults[0]?.name && defaults.every(d => d?.name === defaults[0].name);
    if (agreed) return tier(model, defaults[0].name);
    // With differing defaults no exact profile can represent the router's choice.
    const minimum = defaults.every(Boolean) ? Math.min(...defaults.map(d => d.window)) : 0;
    return {name: null, window: minimum};
}

export function outputBudget(window, modelId = "") {
    const ceiling = modelId.toLowerCase().startsWith("deepseek-") ? 65536 : 32768;
    return Math.min(ceiling, Math.max(1, Math.floor(window / 4), window - 32768));
}

export function requestFits(window, estimatedInput, reserve = outputBudget(window)) {
    return Number.isFinite(estimatedInput) && estimatedInput + reserve <= window;
}

export function contextFits(ctx, target, current, estimate, modelId) {
    if (target >= current) return true;
    const usage = ctx.getContextUsage()?.tokens ?? estimate?.();
    return requestFits(target, usage, outputBudget(target, modelId));
}

function observedModelWindows(model, engines) {
    const live = new Map(engines.filter(e => e.Healthy && !e.SwitchingToward).map(e => [e.Engine, e]));
    return model.placements.flatMap(offer => {
        if (offer.observed) return [offer.observed];
        const engine = live.get(offer.engine);
        if (!engine?.LoadedModels.includes(offer.id)) return [];
        return [engine.ObservedModelWindows?.[offer.id] ??
            (engine.LoadedModels.length === 1 ? engine.ActiveContextWindow : 0)];
    });
}

export function observedWindow(model, engines) {
    const windows = observedModelWindows(model, engines);
    return windows.length && windows.every(positive) ? Math.min(...windows) : 0;
}

export function hasFittingWindow(model, engines, minimum) {
    for (const offers of model.profiles.values())
        if (offers.some(offer => offer.window >= minimum)) return true;
    return model.placements.some(offer => offer.configured >= minimum) ||
        observedModelWindows(model, engines).some(window => positive(window) && window >= minimum);
}

// Null hides a level in Pi's picker. Keep only distinct named efforts the serving template honors.
const qwenLevels = ["low", "medium", "xhigh"];
const deepseekLevels = ["low", "high", "max"];
const modelEfforts = new Map([
    ["qwen-3.8-27b", qwenLevels],
    ["swift", qwenLevels],
    ["swift-1.5-iq3_s", qwenLevels],
    ["qwen3.8-flash-next-iq3_s", qwenLevels],
    ["qwen3.8-flash-next-coder-iq1_m", qwenLevels],
    ["deepseek-v4.1-flash-1017-iq2-xxs", deepseekLevels],
    ["deepseek-v4.1-flash-1017-maya-xs-v2", deepseekLevels],
    ["glm-5.3-flash", ["low", "high", "max"]],
    ["minimax-m3.1-flash", ["low", "medium", "high", "xhigh", "max"]],
    ["hy4-flash", ["high"]],
]);

export function piModel(model, selected, engines) {
    const window = (positive(selected) ? selected : tier(model, selected)?.window) || observedWindow(model, engines);
    const loaded = [...new Set(model.placements.filter(offer => offer.observed || engines.some(engine =>
        engine.Engine === offer.engine && engine.Healthy && engine.LoadedModels.includes(offer.id))).map(offer => offer.engine))];
    const wire = model.wire;
    const efforts = wire.effortHistory ? deepseekLevels : wire.template ? modelEfforts.get(model.id) : wire.efforts;
    return {
        id: model.id, name: model.id + (loaded.length ? ' (loaded on ' + loaded.join(', ') + ')' : ' (configured)'),
        contextWindow: window || 4096, maxTokens: outputBudget(window || 4096, model.id),
        ...(efforts ? {
            thinkingLevelMap: {...Object.fromEntries(effortNames
                .map(level => [level, efforts.includes(level) ? level : null])),
                ...(!wire.template && {off: efforts.includes("none") ? "none" : null})}
        } : {}),
        reasoning: wire.template || wire.efforts.length > 0, input: ["text"], cost: {input: 0, output: 0, cacheRead: 0, cacheWrite: 0},
        compat: {supportsStore: false, supportsDeveloperRole: false, supportsStrictMode: false,
            supportsReasoningEffort: wire.template || wire.efforts.length > 0, maxTokensField: "max_tokens",
            ...(wire.template ? {thinkingFormat: "chat-template",
            chatTemplateKwargs: {enable_thinking: {$var: "thinking.enabled"}, preserve_thinking: true,
                reasoning_effort: {$var: "thinking.effort", omitWhenOff: true}}} :
                {thinkingFormat: "openai", supportsUsageInStreaming: wire.optional.includes("stream_options")})}
    };
}

// A caller hook and replayed assistant thinking can introduce fields after SDK compatibility mapping.
export function openAIWireBody(body, wire) {
    const standard = {};
    for (const [name, value] of Object.entries(body)) {
        if (value === undefined) continue;
        if (name === "messages") {
            standard.messages = value.map(message => {
                const fields = Object.entries(message).filter(([key]) => !replayReasoning.has(key));
                if (fields.some(([key]) => !["role", "content", "name", "tool_calls", "tool_call_id"].includes(key) &&
                    !(key === "function_call" && wire.optional.includes(key))))
                    throw new Error("The AIR routes do not support a required message field.");
                return Object.fromEntries(fields);
            });
        } else if (name === "stream_options") {
            if (Object.keys(value ?? {}).some(key => !["include_usage", "continuous_usage_stats"].includes(key)))
                throw new Error("The AIR routes do not support the requested stream options.");
            if (wire.optional.includes(name) && value?.include_usage !== undefined)
                standard.stream_options = {include_usage: value.include_usage};
        } else if (name === "reasoning_effort" && wire.efforts.includes(value) ||
            baselineWireParameters.has(name) || wire.optional.includes(name)) {
            standard[name] = value;
        } else if (!optionalTelemetry.has(name) && !["temperature", "top_p"].includes(name)) {
            throw new Error("The AIR routes do not support the requested parameter: " + name);
        }
    }
    return standard;
}
