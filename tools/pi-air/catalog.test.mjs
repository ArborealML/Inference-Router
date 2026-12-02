import assert from "node:assert/strict";
import test from "node:test";
import {contextFits, contextWindows, hasFittingWindow, observedWindow, openAIWireBody, parseCatalog, parseWireCapabilities, piModel, requestFits, tier} from "./catalog.mjs";

const engine = (name, window, defaultProfile = "short") => ({Name: name, Models: [{
    Id: "example", Aliases: ["ex"], DefaultProfile: defaultProfile, Profiles: [
        {Name: "short", MaxContext: window, MaxSlots: 2}, {Name: "large", MaxContext: 262144, MaxSlots: 1}
    ]
}]});
const model = (...engines) => parseCatalog({Engines: engines}).models.get("example");

test("one Pi model shares only the safe minimum for each named tier", () => {
    const row = model(engine("a", 32768), engine("b", 65536));
    assert.deepEqual(tier(row, null), {name: "short", window: 32768});
    assert.deepEqual(tier(row, "large"), {name: "large", window: 262144});
    assert.equal(row.profiles.get("short").length, 2);
    assert.equal(tier(row, "removed"), undefined);
});

test("different engine defaults can request a common minimum without pinning a different profile", () => {
    const row = model(engine("a", 32768), engine("b", 65536, "large"));
    assert.deepEqual(tier(row, null), {name: null, window: 32768});
});

test("cold configured budgets and healthy observed windows remain distinct", () => {
    const row = model(engine("a", 32768));
    const live = [{Engine: "a", Healthy: true, LoadedModels: ["example"], ActiveContextWindow: 131072}];
    assert.equal(observedWindow(row, []), 0);
    assert.equal(observedWindow(row, live), 131072);
    assert.equal(piModel(row, "large", live).contextWindow, 262144);
    assert.match(piModel(row, null, []).name, /configured/);
    assert.match(piModel(row, null, live).name, /loaded on a/);
});

test("downsizing includes generation reserve and can estimate the post-compaction projection", () => {
    const ctx = {getContextUsage: () => ({tokens: 24577})};
    assert.equal(contextFits(ctx, 32768, 262144), false);
    assert.equal(contextFits(ctx, 32768, 262144, undefined, 4000), true);
    ctx.getContextUsage = () => ({tokens: 24576});
    assert.equal(contextFits(ctx, 32768, 262144), true);
    ctx.getContextUsage = () => ({tokens: null});
    assert.equal(contextFits(ctx, 32768, 262144), false);
    assert.equal(contextFits(ctx, 32768, 262144, () => 10000), true);
});

test("a later prompt must fit even when the selected profile has stayed the same", () => {
    assert.equal(requestFits(32768, 24576), true);
    assert.equal(requestFits(32768, 24577), false);
    assert.equal(requestFits(32768, 32770, 1), false);
});

test("shared wire capability includes offers matching a canonical spelling through an alias", () => {
    const local = engine("maya", 32768);
    const remote = engine("remote", 32768);
    remote.Models[0].Id = "another";
    remote.Models[0].Aliases = ["EXAMPLE"];
    const capabilities = parseWireCapabilities({engines: {maya: {dialect: "llama"}}});
    const row = parseCatalog({Engines: [local, remote]}, capabilities).models.get("example");
    assert.equal(row.wire.template, false);
    assert.equal(row.wire.progress, false);
});

test("DeepSeek effort history requires explicit support on every matching local placement", () => {
    const primary = engine("maya", 32768);
    const backup = engine("strata", 32768);
    backup.Models[0].Id = "other-quant";
    backup.Models[0].Aliases = ["EXAMPLE"];
    const snapshot = {Engines: [primary, backup]};
    const offer = {effortHistory: "deepseek-v1"};
    const dialects = {maya: {dialect: "llama", models: {example: offer}}, strata: {dialect: "llama"}};
    const read = () => parseCatalog(snapshot, parseWireCapabilities({engines: dialects})).models.get("example");
    assert.equal(read().wire.effortHistory, false);
    dialects.strata.models = {"other-quant": offer};
    const optedIn = read();
    assert.equal(optedIn.wire.effortHistory, true);
    assert.deepEqual(piModel(optedIn, null, []).thinkingLevelMap,
        {minimal: null, low: "low", medium: null, high: "high", xhigh: null, max: "max"});
    dialects.strata.models = {"other-quant": {effortHistory: "unknown"}};
    assert.throws(read, /Invalid Pi model wire capabilities/);
    dialects.strata = {dialect: "openai", models: {"other-quant": offer}};
    assert.throws(read, /Invalid Pi model wire capabilities/);
    dialects.strata = {dialect: "openai"};
    assert.equal(read().wire.effortHistory, false);
});

test("explicit selectors expose only their visible variant windows", () => {
    const privatePlacement = {Name: "maya", Models: [{Id: "quant", LogicalSelectors: ["shared"], Aliases: ["shared"],
        Profiles: [], ObservedContextWindow: 8192}]};
    const commercialPlacement = {Name: "paid", Models: [{Id: "hosted", LogicalSelectors: ["shared"], Aliases: ["shared"],
        Profiles: [], ConfiguredContextWindow: 1048576}]};
    const scoped = parseCatalog({DefaultModel: "shared", Engines: [privatePlacement, commercialPlacement]});
    const shared = scoped.models.get("shared");
    assert.deepEqual([...scoped.models.keys()], ["quant", "hosted", "shared"]);
    assert.deepEqual(contextWindows(shared, []), [8192, 1048576]);
    assert.equal(piModel(shared, null, []).contextWindow, 8192);
    assert.equal(piModel(scoped.models.get("hosted"), null, []).contextWindow, 1048576);
    assert.equal(hasFittingWindow(shared, [], 1048576), true);
    assert.equal(hasFittingWindow(scoped.models.get("quant"), [], 1048576), false);
    assert.equal(shared.wire.template, false);
    const capabilities = parseWireCapabilities({engines: {maya: {dialect: "llama"}}});
    const restricted = parseCatalog({Engines: [privatePlacement]}, capabilities).models.get("shared");
    assert.deepEqual(contextWindows(restricted, []), [8192]);
    assert.equal(restricted.wire.template, true);
    assert.throws(() => parseCatalog({Engines: [privatePlacement, {Name: "collision", Models: [
        {Id: "shared", Aliases: [], Profiles: []}]}]}), /collides/);
});

test("OpenAI wire preserves qualified structured and tool fields and rejects unmet requirements", () => {
    const wire = {efforts: ["high"], optional: ["response_format", "parallel_tool_calls"]};
    const messages = [{role: "assistant", content: null, reasoning_content: "private carryover",
        tool_calls: [{id: "call", type: "function", function: {name: "work", arguments: "{}"}}]}];
    const body = {messages, tools: [], tool_choice: "required", response_format: {type: "json_object"}, parallel_tool_calls: false};
    const qualified = openAIWireBody(body, wire);
    assert.deepEqual(qualified, {...body, messages: [{role: "assistant", content: null, tool_calls: messages[0].tool_calls}]});
    assert.throws(() => openAIWireBody(body, {...wire, optional: []}), /response_format/);
    assert.throws(() => openAIWireBody({...body, reasoning_effort: "max"}, wire), /reasoning_effort/);
});


test("configured limits and local effort controls follow renamed placements", () => {
    const resolve = (host, id) => {
        const placement = engine(host, 262144);
        placement.Models[0].Id = id;
        const offer = {maxOutputTokens: 52000, templateReasoningEfforts: ["low", "xhigh"]};
        const caps = parseWireCapabilities({engines: {[host]: {dialect: "hyper", models: {[id]: offer}}}});
        const model = parseCatalog({Engines: [placement]}, caps).models.get(id);
        const {id: _id, name: _name, ...metadata} = piModel(model, null, []);
        return {wire: model.wire, metadata};
    };
    const original = resolve("first-host", "original");
    assert.deepEqual(resolve("renamed-engine", "arbitrary-new-model"), original);
    assert.equal(original.metadata.maxTokens, 52000);
    assert.equal(original.metadata.thinkingLevelMap.xhigh, "xhigh");
    assert.equal(original.metadata.thinkingLevelMap.high, null);
    assert.equal(original.wire.hyper, true);
    const unclassified = engine("maya", 262144);
    unclassified.Models[0].Id = "deepseek-lookalike";
    const row = parseCatalog({Engines: [unclassified]}).models.get("deepseek-lookalike");
    assert.equal(row.wire.template, false);
    assert.equal(piModel(row, null, []).maxTokens, 32768);
});

test("aliases take the lowest output ceiling and intersect local effort controls", () => {
    const first = engine("first", 262144);
    first.Models[0].LogicalSelectors = ["ex"];
    const second = engine("second", 262144);
    second.Models[0].Id = "another";
    second.Models[0].LogicalSelectors = ["ex"];
    second.Models[0].Aliases.push("EXAMPLE");
    const catalog = {Engines: [first, second]};
    const capabilities = {engines: {
        first: {dialect: "llama", models: {example: {maxOutputTokens: 60000, templateReasoningEfforts: ["low", "high"]}}},
        second: {dialect: "llama", models: {another: {maxOutputTokens: 45000, templateReasoningEfforts: ["high", "max"]}}},
    }};
    const read = id => parseCatalog(catalog, parseWireCapabilities(capabilities)).models.get(id);
    for (const id of ["ex", "example"]) {
        assert.deepEqual(read(id).wire.templateEfforts, ["high"]);
        assert.equal(piModel(read(id), null, []).maxTokens, 45000);
    }
    delete capabilities.engines.second.models.another.maxOutputTokens;
    assert.equal(read("ex").wire.maxOutputTokens, 32768);
    assert.equal(read("example").wire.maxOutputTokens, 32768);
});

test("wire capability limits and local effort declarations are validated", () => {
    for (const maxOutputTokens of [0, -1, 1.5, null, "123", true, Infinity, 2 ** 53])
        assert.throws(() => parseWireCapabilities({engines: {local: {dialect: "llama", models: {
            example: {maxOutputTokens},
        }}}}), /Invalid Pi model wire capabilities/);
    for (const templateReasoningEfforts of [null, "high", ["none"], ["invented"]])
        assert.throws(() => parseWireCapabilities({engines: {local: {dialect: "llama", models: {
            example: {templateReasoningEfforts},
        }}}}), /Invalid Pi model wire capabilities/);
    assert.throws(() => parseWireCapabilities({engines: {hosted: {dialect: "openai", models: {
        example: {templateReasoningEfforts: ["high"]},
    }}}}), /Invalid Pi model wire capabilities/);
});
