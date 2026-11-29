const positive = n => Number.isSafeInteger(n) && n > 0;

export function parseCatalog(snapshot) {
    const models = new Map();
    for (const engine of snapshot.Engines) {
        for (const row of engine.Models) {
            if (typeof row.Id !== "string" || !row.Id) throw new Error("Invalid AIR catalog model");
            const model = models.get(row.Id) ?? {id: row.Id, engines: new Set(), profiles: new Map(), defaults: [], aliases: new Set()};
            models.set(row.Id, model);
            model.engines.add(engine.Name);
            for (const alias of row.Aliases) model.aliases.add(alias);
            for (const profile of row.Profiles) {
                if (!positive(profile.MaxContext) || !profile.Name) throw new Error("Invalid AIR profile");
                const name = profile.Name;
                const budgets = model.profiles.get(name) ?? [];
                budgets.push({engine: engine.Name, window: profile.MaxContext, slots: profile.MaxSlots});
                model.profiles.set(name, budgets);
            }
            const def = row.Profiles.find(p => p.Name === row.DefaultProfile);
            model.defaults.push(def ? {name: def.Name, window: def.MaxContext} : null);
        }
    }
    return {models, defaultId: snapshot.DefaultModel};
}

export function contextWindows(model, engines) {
    const windows = [...model.profiles.values()].flatMap(offers => offers.map(offer => offer.window));
    const live = observedWindow(model, engines);
    if (live) windows.push(live);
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
    const agreed = defaults.every(d => d && d.name === defaults[0]?.name);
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
    return engines.filter(e => model.engines.has(e.Engine) && e.Healthy && e.LoadedModels.includes(model.id))
        .map(e => e.ActiveContextWindow);
}

export function observedWindow(model, engines) {
    const windows = observedModelWindows(model, engines);
    return windows.length && windows.every(positive) ? Math.min(...windows) : 0;
}

export function hasFittingWindow(model, engines, minimum) {
    for (const offers of model.profiles.values())
        if (offers.some(offer => offer.window >= minimum)) return true;
    return observedModelWindows(model, engines).some(window => positive(window) && window >= minimum);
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
    const loaded = engines.filter(e => e.Healthy && e.LoadedModels.includes(model.id)).map(e => e.Engine);
    const efforts = modelEfforts.get(model.id);
    return {
        id: model.id, name: model.id + (loaded.length ? ' (loaded on ' + loaded.join(', ') + ')' : ' (configured)'),
        contextWindow: window || 4096, maxTokens: outputBudget(window || 4096, model.id),
        ...(efforts ? {
            thinkingLevelMap: Object.fromEntries(["minimal", "low", "medium", "high", "xhigh", "max"]
                .map(level => [level, efforts.includes(level) ? level : null]))
        } : {}),
        reasoning: true, input: ["text"], cost: {input: 0, output: 0, cacheRead: 0, cacheWrite: 0},
        compat: {supportsStore: false, supportsDeveloperRole: false, supportsStrictMode: false,
            supportsReasoningEffort: true, maxTokensField: "max_tokens", thinkingFormat: "chat-template",
            chatTemplateKwargs: {enable_thinking: {$var: "thinking.enabled"}, preserve_thinking: true,
                reasoning_effort: {$var: "thinking.effort", omitWhenOff: true}}}
    };
}
