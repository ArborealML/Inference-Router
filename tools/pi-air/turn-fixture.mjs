import {createAgentSession, DefaultResourceLoader, ModelRuntime, SessionManager, SettingsManager}
    from "@earendil-works/pi-coding-agent";

function heldTool(onHold) {
    let release;
    return {
        tool: {
            name: "fixture_hold",
            label: "Hold",
            description: "Wait for the fixture to release the result",
            parameters: {type: "object", properties: {immediate: {type: "boolean"}, holdOnAbort: {type: "boolean"}}},
            async execute(_id, args, signal) {
                signal?.throwIfAborted();
                if (args.immediate) return {content: [{type: "text", text: "Immediate result"}]};
                await new Promise((resolve, reject) => {
                    const abort = () => {
                        if (!args.holdOnAbort) return reject(signal.reason);
                        const fixture = new URL(process.env.PI_AIR_BASE_URL + "/fixture/held-abort");
                        if (fixture.protocol !== "http:" || fixture.hostname !== "127.0.0.1") return reject(signal.reason);
                        void fetch(fixture, {signal: AbortSignal.timeout(12_000)}).then(
                            response => response.body?.cancel(), () => {}).finally(() => reject(signal.reason));
                    };
                    signal?.addEventListener("abort", abort, {once: true});
                    release = () => {
                        signal?.removeEventListener("abort", abort);
                        resolve();
                    };
                    onHold();
                });
                return {content: [{type: "text", text: "Released the tool"}], details: undefined};
            }
        },
        release: () => release()
    };
}

async function runChild(ctx, mode) {
    const inherit = mode === "inherited" || mode === "inherited-effort";
    const capped = mode === "capped";
    const reuseLoopOptions = mode === "registry-options";
    const settingsManager = SettingsManager.inMemory({
        retry: {enabled: capped, maxRetries: 1, baseDelayMs: 10}, compaction: {enabled: false},
    });
    const agentDir = process.env.PI_CODING_AGENT_DIR;
    const modelRuntime = await ModelRuntime.create();
    const childModel = mode === "inherited-effort" ? ctx.model.id : "child.fixture";
    const model = ctx.modelRegistry.find("air", capped || reuseLoopOptions ? "hy4.fixture" : childModel);
    const ready = Promise.withResolvers();
    const hold = heldTool(ready.resolve);
    if (inherit) modelRuntime.registerProvider("air", ctx.modelRegistry.getRegisteredProviderConfig("air"));
    const resourceLoader = new DefaultResourceLoader({
        cwd: ctx.cwd, agentDir, settingsManager, noExtensions: true, noSkills: true, noContextFiles: true,
        additionalExtensionPaths: inherit ? [] : [process.env.PI_AIR_FIXTURE_EXTENSION],
    });
    await resourceLoader.reload();
    const {session} = await createAgentSession({
        cwd: ctx.cwd, agentDir, modelRuntime, settingsManager, resourceLoader, model,
        sessionManager: SessionManager.inMemory(ctx.cwd),
        tools: inherit ? [] : ["fixture_hold"],
        customTools: inherit ? [] : [hold.tool],
        sessionStartEvent: {type: "session_start", reason: "startup"},
    });
    try {
        const errors = [];
        await session.bindExtensions({mode: "print", onError: error => errors.push(error)});
        if (inherit) {
            await session.prompt("inherited child");
            if (session.messages.at(-1)?.stopReason !== "stop")
                throw new Error("Inherited child did not complete");
        } else if (mode === "restart") {
            await session.prompt("child during restart");
            if (session.messages.at(-1)?.stopReason !== "stop")
                throw new Error("Child did not complete after AIR resumed");
        } else {
            let loopOptions;
            if (capped) {
                const stream = session.agent.streamFunction;
                session.agent.streamFunction = (model, transcript, options) =>
                    stream(model, transcript, {...options, maxTokens: 512, onPayload: async (...args) => ({
                        ...(await options.onPayload?.(...args) ?? args[0]), max_tokens: 100000,
                    })});
            }
            if (reuseLoopOptions) {
                const stream = session.agent.streamFunction;
                session.agent.streamFunction = (model, transcript, options) => {
                    loopOptions = options;
                    return stream(model, transcript, options);
                };
                await session.setModel(modelRuntime.getModel("air", "child.fixture"));
                await session.prompt("/context 128k");
                await session.setModel(modelRuntime.getModel("air", "hy4.fixture"));
            }
            await session.prompt(capped || reuseLoopOptions ? "/context 8k" : "/context 32k");
            const prompt = capped ? "Start capped turn" : reuseLoopOptions ? "interrupt Hy4" : "independent child";
            const work = session.prompt(prompt);
            try {
                await Promise.race([ready.promise, work.then(() => { throw new Error("Child tool did not hold"); })]);
                await session.setModel(modelRuntime.getModel("air", "qwen.fixture"));
                if (reuseLoopOptions) {
                    const {modelRegistry, signal} = session.extensionRunner.createContext();
                    if (loopOptions.sessionId !== session.sessionId || loopOptions.signal !== signal ||
                        typeof loopOptions.getFollowUpMessages !== "function")
                        throw new Error("Fixture did not capture the agent-loop options");
                    const model = modelRegistry.find("air", "child.fixture");
                    const result = await modelRegistry.streamSimple(model, {
                        messages: [{role: "user", content: "registry with loop options", timestamp: Date.now()}]
                    }, {...loopOptions, transformHeaders: headers =>
                        session.extensionRunner.emitBeforeProviderHeaders(headers ?? {})}).result();
                    if (result.stopReason !== "stop") throw new Error("Nested registry call did not complete");
                }
                hold.release();
                await work;
                if (capped) {
                    await session.setModel(modelRuntime.getModel("air", "hy4.fixture"));
                    await session.prompt("Near window with cap " + "x".repeat(26000));
                }
            } catch (error) {
                await session.abort();
                throw error;
            }
        }
        if (errors.length) throw new Error(JSON.stringify(errors));
        ctx.ui.notify("Child thread " + mode + " " + session.sessionId);
    } finally {
        await session.extensionRunner.emit({type: "session_shutdown", reason: "quit"});
        session.dispose();
    }
}

async function runRegistryCall(args, ctx) {
    if (!ctx.signal) throw new Error("The parent tool is not held");
    const mode = args.trim();
    const sessionId = ["same-session", "caller-priority", "tool-run-header"].includes(mode) ? ctx.sessionManager.getSessionId() : undefined;
    const headers = mode === "caller-priority" ? {"X-Inference-Priority": "interactive:3"} :
        mode === "tool-run-header" ? {"X-Inference-Tool-Run": "ffffffffffffffffffffffffffffffff", "X-Inference-Tool-Run-End": "settled"} : undefined;
    const model = ctx.modelRegistry.find("air", "child.fixture");
    const result = await ctx.modelRegistry.streamSimple(model, {
        messages: [{role: "user", content: "direct registry call", timestamp: Date.now()}],
    }, {sessionId, signal: ctx.signal, headers, onPayload: payload => payload}).result();
    ctx.ui.notify("Registry call " + result.stopReason + (result.errorMessage ? ": " + result.errorMessage : ""));
}

export default function(pi) {
    let cloneContext = false;
    pi.registerCommand("fixture-clone-context", {handler: () => { cloneContext = true; }});
    // Run after AIR's preparation hook so the clone shares no message objects.
    pi.on("context_with_system", ({messages}) => {
        if (cloneContext) return {messages: structuredClone(messages)};
        if (messages[0]?.role === "system")
            return {messages: [{...messages[0]}, ...messages.slice(1)]};
    });
    let payloadChange;
    pi.registerCommand("fixture-change-payload", {handler: mode => { payloadChange = mode; }});
    pi.on("before_provider_request", ({payload}, ctx) => {
        if (JSON.stringify(payload.messages).includes("interrupt tool registration"))
            ctx.signal?.addEventListener("abort", () => ctx.ui.notify("Run signal aborted"), {once: true});
        const change = payloadChange;
        payloadChange = undefined;
        if (change === "model") return {...payload, model: "unqualified.fixture"};
        if (change === "effort") return {...payload, chat_template_kwargs: {...payload.chat_template_kwargs,
            reasoning_effort: "max"}};
        if (change === "temperature") return {...payload, temperature: 0.25};
        if (change === "cap-raise") return {...payload, max_tokens: 100000};
        if (change === "cap-omit") return {...payload, max_tokens: undefined};
        if (change === "cap-lower") return {...payload, max_tokens: 128};
        if (change === "cap-getter") {
            let reads = 0;
            return {...payload, get model() { return ++reads === 1 ? payload.model : "changed.fixture"; }};
        }
        if (change === "cap-serializer") return {...payload, toJSON() {
            return {...payload, model: "changed.fixture", max_tokens: 100000};
        }};
        if (change === "cap-alias") return {...payload, max_completion_tokens: 100000};
        if (!change) return;
        const {messages} = payload;
        const marker = message => message.role === "system" && message.content.startsWith("Reasoning Effort: ");
        const first = messages.findIndex(marker);
        if (change === "drop-marker") messages.splice(first, 1);
        if (change === "rewrite-marker") messages[first].content = "Reasoning Effort: off\n\n";
        if (change === "move-marker") messages.push(...messages.splice(first, 1));
        if (change === "move-inside-results") {
            const last = messages.findLastIndex(marker);
            const [pending] = messages.splice(last, 1);
            messages.splice(messages.findIndex(message => message.role === "tool") + 1, 0, pending);
        }
        if (change === "swap-tool-ids") {
            const [firstResult, secondResult] = messages.filter(message => message.role === "tool");
            [firstResult.tool_call_id, secondResult.tool_call_id] = [secondResult.tool_call_id, firstResult.tool_call_id];
        }
    });
    let holdContext;
    const hold = heldTool(() => holdContext.ui.notify("Tool held"));
    pi.on("session_start", (_event, ctx) => { holdContext = ctx; });
    pi.registerTool(hold.tool);
    pi.registerCommand("fixture-release", {handler: () => hold.release()});
    pi.registerCommand("fixture-reload", {handler: async (_, context) => context.reload()});
    const controlledClock = process.env.PI_AIR_FIXTURE_RESTART_CLOCK === "1";
    if (controlledClock) {
        const now = performance.now.bind(performance);
        let advance = 0;
        Object.defineProperty(performance, "now", {configurable: true, value: () => now() + advance});
        pi.registerCommand("fixture-advance-clock", {handler: milliseconds => { advance += Number(milliseconds); }});
    }
    const refusalInspection = process.env.PI_AIR_FIXTURE_REFUSAL_INSPECTION;
    if (refusalInspection) {
        const clone = Response.prototype.clone;
        Response.prototype.clone = function () {
            const result = clone.call(this);
            if (this.headers.has("x-fixture-held-refusal")) holdContext.ui.notify("Inspecting held refusal");
            return result;
        };
    }
    if (controlledClock || refusalInspection === "hold") {
        const timeout = AbortSignal.timeout.bind(AbortSignal);
        let restartTimer;
        AbortSignal.timeout = milliseconds => {
            // Held-refusal tests disable tool runs, the other user of this short timeout.
            if (milliseconds === 1500 && refusalInspection === "hold") return new AbortController().signal;
            if (milliseconds === 300_000 && controlledClock) {
                restartTimer = new AbortController();
                return restartTimer.signal;
            }
            return timeout(milliseconds);
        };
        if (controlledClock)
            pi.registerCommand("fixture-fire-restart-deadline", {handler: () => restartTimer.abort()});
    }
    pi.registerCommand("fixture-record-legacy-context", {handler: (profile, ctx) =>
        pi.appendEntry("air-context", {model: ctx.model.id, profile})});
    pi.registerCommand("fixture-record-stale-window", {handler: (_, ctx) => {
        const source = ctx.sessionManager.getBranch().find(entry =>
            entry.type === "custom" && entry.customType === "air-context" && entry.data.profile);
        pi.appendEntry("air-context", {kind: "window-migration-v1", model: ctx.model.id, source: source.id, window: 131072});
    }});
    pi.registerCommand("fixture-child", {handler: (args, ctx) => runChild(ctx, args.trim())});
    pi.registerCommand("fixture-registry", {handler: runRegistryCall});
    pi.registerCommand("fixture-compaction-boundary", {handler: (_, ctx) => {
        const entries = ctx.sessionManager.getBranch();
        const compaction = entries.findLast(entry => entry.type === "compaction");
        const latestUser = entries.findLast(entry => entry.type === "message" && entry.message.role === "user");
        ctx.ui.notify("Compaction boundary " + compaction.firstKeptEntryId + " " + latestUser.id);
    }});
    pi.registerCommand("fixture-custom", {handler: () => pi.sendMessage({
        customType: "fixture", content: "Run a custom turn", display: false
    }, {triggerTurn: true})});
}
