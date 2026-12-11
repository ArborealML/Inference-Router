import { estimateTokens, getPackageDir, SettingsManager, shouldCompact } from "@earendil-works/pi-coding-agent";
import { clampThinkingLevel, collapseSystemMessages, isRetryableAssistantError } from "@earendil-works/pi-ai";
import { createAssistantMessageEventStream, openAICompletionsApi } from "@earendil-works/pi-ai/compat";
import { execFile } from "node:child_process";
import { randomUUID } from "node:crypto";
import { readFile } from "node:fs/promises";
import { homedir } from "node:os";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { pathToFileURL } from "node:url";

import { configuredContextWindows, contextFits, contextWindows, hasFittingWindow, observedWindow, outputBudget, openAIWireBody, parseCatalog, parseWireCapabilities, parseContextTokens, piModel, requestFits, tier } from "./catalog.mjs";
import { attachSessionSensitivity, sensitivityRefreshEvent } from "./sensitivity.mjs";
import { readServiceDrain, RestartDeadlineError, startRestartWait } from "./restart.mjs";

class PermanentTicketError extends Error {}

const contextWarning = "AIR reduced the output limit for this response because the context window is nearly full. Use the context-management tools available in this session to compact if appropriate. If already compacting, finish that work.";
// Pi estimates text at four characters per token. Include the extra message framing.
const systemMessageFramingTokens = 4;
const contextWarningTokens = Math.ceil(contextWarning.length / 4) + systemMessageFramingTokens;

const entryType = "air-context";
const numericHeader = "X-Inference-Context";
const numericCapability = "X-Air-Context-Protocol";
const numericProtocol = "numeric-floor-v1";
const policyGroupHeader = "X-Inference-Policy-Group";
const toolRunHeader = "X-Inference-Tool-Run";
const toolRunEndHeader = "X-Inference-Tool-Run-End";
const toolRunProtocol = "X-Air-Tool-Run-Protocol";
const toolRunVersion = "tool-run-v1";
const costProtocol = "X-Air-Cost-Protocol";
const costVersion = "usd-micro-v1";
const airTicket = /^t[0-9a-f]{8,21}-[0-9a-f]{4}$/;
const commercialAttempt = /^[0-9a-f]{32}$/;
const costInvocationId = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;
const priorityValues = ["normal", "high", "low"];
const priorityType = "air-priority";
const restartWaitingLabel = "Waiting for AIR restart";
const ticketStates = new Set(["Queued", "WaitingForModel", "Executing", "Completed", "Cancelled", "Failed"]);
const clean = value => String(value ?? "").replace(/[\x00-\x1f\x7f-\x9f]/g, " ").slice(0, 450);

const validAirCost = amount => Number.isFinite(amount) && amount >= 0 && amount <= Number.MAX_SAFE_INTEGER;

function recordedAirCosts(entries) {
    const counted = new Set();
    let subtotal = 0n;
    let estimated = 0n;
    let scale = 0;
    let unpriced = 0;
    for (const entry of entries) {
        if (entry.type !== "message" || entry.message.role !== "assistant" || entry.message.provider !== "air") continue;
        const receipt = entry.message.diagnostics?.findLast(diagnostic => diagnostic.type === "air-cost")?.details;
        if (!receipt) continue;
        // The router can reuse a ticket ID after restart. Older receipts can only
        // deduplicate by an independent commercial attempt or the saved entry.
        const identity = typeof receipt.invocation === "string" && costInvocationId.test(receipt.invocation)
            ? "invocation:" + receipt.invocation
            : typeof receipt.attempt === "string" && commercialAttempt.test(receipt.attempt) &&
                receipt.attempt !== "00000000000000000000000000000000"
                ? "attempt:" + receipt.attempt : "entry:" + entry.id;
        if (counted.has(identity)) continue;
        counted.add(identity);
        if (!validAirCost(receipt.amount)) {
            unpriced++;
            continue;
        }
        // Provider evidence can contain a fractional microdollar. Sum the persisted
        // decimal values as scaled integers so large subtotals retain small charges.
        const [coefficient, exponent = "0"] = String(receipt.amount).split("e");
        const [whole, fraction = ""] = coefficient.split(".");
        const places = fraction.length - Number(exponent);
        if (places > scale) {
            const factor = 10n ** BigInt(places - scale);
            subtotal *= factor;
            estimated *= factor;
            scale = places;
        }
        const amount = BigInt(whole + fraction) * 10n ** BigInt(scale - places);
        subtotal += amount;
        if (receipt.kind === "estimate") estimated += amount;
    }
    const usd = amount => {
        const places = scale + 6;
        const digits = amount.toString().padStart(places + 1, "0");
        const fraction = digits.slice(-places).replace(/0+$/, "").padEnd(6, "0");
        return "$" + digits.slice(0, -places) + "." + fraction;
    };
    const estimate = estimated > 0n ? " (includes " + usd(estimated) + " estimated)" : "";
    return "AIR known subtotal " + usd(subtotal) + estimate +
        " · " + unpriced + " unpriced " + (unpriced === 1 ? "request" : "requests") +
        " · all saved branches in this session";
}

// Request-scoped counters only. A receiver-side text estimate is explicitly marked approximate.
function observeSpeed(req, chunk, now) {
    const progress = chunk?.prompt_progress;
    const timings = chunk?.timings;
    let prefill = timings?.prompt_per_second;
    if (!(prefill > 0) && Number.isSafeInteger(progress?.processed) && Number.isSafeInteger(progress.cache) &&
        progress.cache >= 0 && progress.processed <= progress.total && progress.time_ms > 0)
        prefill = (progress.processed - progress.cache) * 1000 / progress.time_ms;
    const previousPrefill = req.prefill, previousDecode = req.decode;
    if (Number.isFinite(prefill) && prefill > 0) req.prefill = prefill.toFixed(1);

    const previousPhase = req.phase;
    const delta = chunk?.choices?.[0]?.delta;
    if (delta?.tool_calls?.length) req.phase = "Preparing Tool";
    else if (delta?.content) req.phase = "Responding";
    else if (delta?.reasoning_content || delta?.reasoning || delta?.reasoning_text) req.phase = "Reasoning";
    else if (!req.outputStarted && Number.isSafeInteger(progress?.processed) && Number.isSafeInteger(progress.total) &&
             progress.total > 0 && progress.processed >= 0 && progress.processed <= progress.total) {
        const percent = Math.floor(1000 * progress.processed / progress.total) / 10;
        req.phase = `Reading Context (${percent.toFixed(1)}%)`;
    }
    const chars = (delta?.reasoning_content?.length ?? 0) + (delta?.content?.length ?? 0) +
        (delta?.tool_calls ?? []).reduce((sum, call) => sum + (call.function?.arguments?.length ?? 0), 0);
    const tokens = chunk?.usage?.completion_tokens;
    if (Number.isSafeInteger(tokens) && tokens > 0 && req.firstCount === undefined) {
        req.firstCount = tokens;
        req.firstCountAt = now;
    }
    if (delta?.tool_calls?.length || delta?.content || delta?.reasoning_content || delta?.reasoning || delta?.reasoning_text)
        req.outputStarted = true;
    if (chars && req.firstOutputAt === undefined) {
        req.firstOutputAt = now;
        req.charsSinceFirst = 0;
    } else if (chars) req.charsSinceFirst += chars;
    const decode = timings?.predicted_per_second;
    if (Number.isFinite(decode) && decode > 0) req.decode = decode.toFixed(1);
    else if (Number.isSafeInteger(tokens) && tokens > req.firstCount && now - req.firstCountAt >= 500)
        req.decode = ((tokens - req.firstCount) * 1000 / (now - req.firstCountAt)).toFixed(1);
    else if (chars && now - req.firstOutputAt >= 500 && req.firstCount === undefined)
        req.decode = "~" + (req.charsSinceFirst * 250 / (now - req.firstOutputAt)).toFixed(1);
    return previousPrefill !== req.prefill || previousDecode !== req.decode ||
        previousPhase !== req.phase;
}

const effortMarkerPrefix = "Reasoning Effort: ";
const nativeEffortBudgets = new Map([
    ["off", "off"], ["none", "off"], ["low", 50], ["medium", 75], ["high", 75],
    ["xhigh", 100], ["max", 100], ["maximum", 100],
]);

function isEffortAssistant(message, model) {
    return message.role === "assistant" && message.provider === model.provider && message.model === model.id &&
        message.api === model.api && message.stopReason !== "error" && message.stopReason !== "aborted";
}

function effortSourceKey(message) {
    if (Number.isSafeInteger(message.timestamp))
        return JSON.stringify([message.timestamp, message.responseId ?? null]);
}

function retainedLegacyEfforts(branch, model, retainedSources, retainedTimestamps) {
    const bySource = new Map();
    const settings = [];
    for (const entry of branch) {
        if (entry.type === "thinking_level_change") {
            const time = Date.parse(entry.timestamp);
            if (!Number.isFinite(time)) continue;
            // A later branch setting with an equal or earlier timestamp supersedes
            // an earlier entry whenever that earlier entry could have applied.
            while (settings.length && settings.at(-1).time >= time) settings.pop();
            settings.push({time, budget: nativeEffortBudgets.get(entry.thinkingLevel)});
        } else if (entry.type === "message" && retainedTimestamps.has(entry.message.timestamp) &&
            isEffortAssistant(entry.message, model)) {
            const source = effortSourceKey(entry.message);
            if (!retainedSources.has(source)) continue;
            if (bySource.has(source)) {
                bySource.set(source, undefined);
                continue;
            }
            // Response timestamps are set at generation start. Skip settings written
            // while this response was streaming, even when present before its entry.
            let start = 0;
            let end = settings.length;
            while (start < end) {
                const middle = Math.floor((start + end) / 2);
                if (settings[middle].time <= entry.message.timestamp) start = middle + 1;
                else end = middle;
            }
            bySource.set(source, settings[start - 1]?.budget);
        }
    }
    return bySource;
}

function effortHistoryTranscript(transcript, model, pendingLevel, readBranch) {
    const {messages} = collapseSystemMessages(transcript);
    const assistantEfforts = new Map();
    const retainedSources = new Set();
    const retainedTimestamps = new Set();
    for (const message of messages) {
        // Pi omits assistants with no tool calls or non-blank text from this wire dialect.
        if (!isEffortAssistant(message, model) || !(message.content ?? []).some(block =>
            block.type === "toolCall" || block.type === "text" && block.text.trim())) continue;
        const budget = nativeEffortBudgets.get(message.providerThinkingLevel) ?? nativeEffortBudgets.get(message.thinkingLevel);
        const source = budget === undefined ? effortSourceKey(message) : undefined;
        if (source) {
            retainedSources.add(source);
            retainedTimestamps.add(message.timestamp);
        }
        assistantEfforts.set(message, {budget, source});
    }
    const legacyEfforts = retainedSources.size ?
        retainedLegacyEfforts(readBranch(), model, retainedSources, retainedTimestamps) : undefined;
    const result = [];
    let activeBudget;
    let markerCount = 0;
    function appendChange(budget) {
        if (budget === undefined || budget === activeBudget) return;
        const detail = budget === "off" ? "off" : `${budget} (range 1-100, the higher the value, the more thorough the reasoning)`;
        const content = effortMarkerPrefix + detail + "\n\n";
        result.push({role: "system", content, timestamp: 0});
        activeBudget = budget;
        markerCount++;
        return content;
    }
    for (const message of messages) {
        const effort = assistantEfforts.get(message);
        if (effort) appendChange(effort.budget ?? legacyEfforts?.get(effort.source));
        result.push(message);
    }
    const pendingMarker = appendChange(nativeEffortBudgets.get(pendingLevel));
    return {transcript: {...transcript, messages: result}, pendingMarker, markerCount};
}

function effortHistoryBoundaries(messages) {
    if (!Array.isArray(messages)) return;
    return JSON.stringify(messages.map(message => {
        switch (message?.role) {
            case "system": {
                const content = Array.isArray(message.content) ? message.content.map(part => part?.text).join("") : message.content;
                return typeof content === "string" && content.startsWith(effortMarkerPrefix)
                    ? [message.role, message.content] : [message.role];
            }
            case "assistant":
                return [message.role, Array.isArray(message.tool_calls) ? message.tool_calls.map(call => call?.id) : message.tool_calls];
            case "tool":
                return [message.role, message.tool_call_id];
            default:
                return [message?.role];
        }
    }));
}

export default async function air(pi) {
    const {captureInference: captureSensitivityGuard, readCatalog: readScopedCatalog} = attachSessionSensitivity(pi);
    const base = process.env.PI_AIR_BASE_URL;
    if (!base) return;
    const url = new URL(base);
    if (url.origin + "/v1" !== base || url.protocol !== "http:" || url.hostname !== "127.0.0.1") {
        throw new Error("Invalid local AIR listener");
    }
    const auth = process.env.AIR_API_KEY;
    const configuredWirePath = process.env.PI_AIR_WIRE_CAPABILITIES_FILE;
    const wirePath = configuredWirePath ?? join(homedir(), "arboreal", "inference-router", "pi-wire-capabilities.json");
    let wireCapabilities;
    try {
        wireCapabilities = parseWireCapabilities(JSON.parse(await readFile(wirePath, "utf8")));
    } catch (error) {
        if (error.code !== "ENOENT" || configuredWirePath !== undefined) throw error;
    }
    const numericPreview = process.env.PI_AIR_NUMERIC_CONTEXT_PREVIEW === "1";
    const adapter = openAICompletionsApi();
    const pane = process.env.TMUX_PANE;
    const tmuxSession = process.env.TMUX && /^%[0-9]+$/.test(pane ?? "") ? new Promise(resolve => {
        execFile("tmux", ["display-message", "-p", "-t", pane, "#{session_name}"],
            {timeout: 500, maxBuffer: 4096}, (error, stdout) => resolve(error ? undefined : stdout.trim()));
    }) : undefined;
    let catalog, etag, scopedCatalog, ctx, lifetime, branch, latest, turnSelection;
    let pendingContextIncrease, toolResultSinceRequest = false;
    let privateCatalog = false;
    let scopedDiscovery = false, catalogRead = 0, catalogFeed, loadingCatalog;
    let routeRead = 0, publishedRouteRead = 0;
    let engines = [];
    let numericAvailable = false, toolRunAvailable = false, toolRun;
    let choices = new Map();
    let restoredChoices = new Map();
    let budgetRefused = false;
    let priority;
    let workingLabel;
    const runningTools = new Set();
    let speedRequest;
    const active = new Set();
    const agentRequestHeaders = new WeakSet();
    // A caller can replace the system message while preserving the rest of Pi's prepared turn.
    let preparedMessages, pendingEffort;
    const summaries = new WeakMap();
    const currentRequests = () => Array.from(active).filter(req => req.branch === branch);
    const requestKey = req => req.ticket || req.clientId;
    const matchesRequest = (req, id) => req && (req.ticket === id || req.clientId === id);
    function updateTicketUI() {
        const current = currentRequests().at(-1);
        const restartWaiting = current?.restartWaiting && !current.signal.aborted;
        const waiting = current?.queued === true && !current.signal.aborted;
        const phase = runningTools.size ? "Executing Tool" : current === speedRequest && current &&
            !current.signal.aborted && !waiting && !["Completed", "Cancelled", "Failed"].includes(current.lastState)
            ? current.phase : undefined;
        const status = restartWaiting ? restartWaitingLabel : phase && !current?.switchLabel ? snapshotText(null, {State: phase, Model: current?.model}) :
            current?.observationWarning ?? current?.text;
        const rates = speedRequest && `prefill ${speedRequest.prefill ?? "—"} · decode ${speedRequest.decode ?? "—"} tok/s`;
        ctx?.ui.setStatus("air-ticket", [rates, status].filter(Boolean).join(" · ") || undefined);
        const label = restartWaiting ? restartWaitingLabel : waiting ? "Waiting" : current?.switchLabel ?? phase;
        if (label !== workingLabel) {
            ctx?.ui.setWorkingMessage(label);
            workingLabel = label;
        }
    }
    const admin = (path, options = {}) => fetch(url.origin + "/admin/" + path, {
        ...options, redirect: "error", headers: {...(auth ? {Authorization: "Bearer " + auth} : {}), ...options.headers}
    });
    const boundedSignal = signal => signal ? AbortSignal.any([signal, AbortSignal.timeout(6000)]) : AbortSignal.timeout(6000);
    const notify = (message, level = "info") => ctx?.ui.notify(clean(message), level);

    async function toolRunControl(method, thread, capability, reason) {
        try {
            const headers = new Headers({"X-Inference-Thread": thread});
            if (auth) headers.set("Authorization", "Bearer " + auth);
            if (capability) headers.set(toolRunHeader, capability);
            if (reason) headers.set(toolRunEndHeader, reason);
            const response = await fetch(base + "/air/tool-run", {
                method, headers, redirect: "error", cache: "no-store", signal: AbortSignal.timeout(1500),
            });
            const issued = response.headers.get(toolRunHeader);
            await response.body?.cancel();
            if (response.status === 204) {
                if (method === "DELETE") return true;
                if (issued && /^[0-9a-f]{32}$/.test(issued)) return issued;
            }
        } catch { /* The local listener can be unavailable during a run. */ }
    }

    function finishToolRun(run, reason) {
        if (!run || run.ended) return run?.ending;
        run.ended = true;
        run.signal.removeEventListener("abort", run.abort);
        run.ending = run.registration?.opening?.then(async capability => {
            if (capability && !await toolRunControl("DELETE", run.thread, capability, reason))
                await toolRunControl("DELETE", run.thread, capability, reason);
        });
        return run.ending;
    }

    async function readRestartRoute(privateOnly, restart, model, required) {
        const observed = ++routeRead;
        const result = await read(privateOnly ? "catalog/private" : "catalog");
        if (!result) return;
        const {snapshot, headers} = result;
        const next = parseCatalog(snapshot, wireCapabilities);
        if (typeof next.instance !== "string" || !next.instance)
            throw new Error("The AIR catalog lacks a serving instance.");
        const row = next.models.get(model);
        if (!row) throw new Error("AIR cannot serve the captured model. Check /model.");
        if (!hasFittingWindow(row, [], required)) {
            const status = await read("status");
            if (!status) return;
            if (!hasFittingWindow(row, status.snapshot.Engines, required))
                throw new Error("AIR cannot serve the captured context. Check /context.");
        }
        return {row, instance: next.instance, observed, numeric: headers.get(numericCapability) === numericProtocol,
            toolRuns: headers.get(toolRunProtocol) === toolRunVersion};

        async function read(path) {
            const signal = boundedSignal(restart.signal);
            let response, body;
            try {
                response = await admin(path, {signal, cache: "no-store"});
                if (response.ok) body = await response.text();
            } catch {
                restart.check();
                return;
            }
            restart.check();
            if (!response.ok) {
                void response.body?.cancel().catch(() => {});
                if (response.status >= 500) return;
                throw new Error("AIR could not verify the captured request's catalog.");
            }
            return {snapshot: JSON.parse(body), headers: response.headers};
        }
    }

    function captureToolRun(thread, signal) {
        if (!toolRun || toolRun.thread !== thread || toolRun.branch !== branch) {
            void finishToolRun(toolRun, "superseded");
            const run = {thread, branch, abort: () => void finishToolRun(run, "user_cancelled")};
            toolRun = run;
        }
        if (!toolRun.ended && toolRun.signal !== signal) {
            toolRun.signal?.removeEventListener("abort", toolRun.abort);
            toolRun.signal = signal;
            if (signal.aborted) toolRun.abort();
            else signal.addEventListener("abort", toolRun.abort, {once: true});
        }
        return toolRun;
    }

    function retireToolRun(reason) {
        const run = toolRun;
        toolRun = undefined;
        return finishToolRun(run, reason);
    }

    function projectedTokens(context) {
        const {messages} = context.sessionManager.buildSessionProjection();
        return messages.reduce((total, message) => total + estimateTokens(message), 0);
    }

    function selected(id, forRequest = false) {
        const choice = choices.get(id) ?? null;
        const row = restoredChoices.get(id) === choice && catalog.models.get(id);
        if (!choice || !row || !tier(row).window) return choice;

        // Only configuration can establish that a restored capacity has been withdrawn.
        const known = configuredContextWindows(row);
        const reset = {};
        if (choice.window != null && !known.has(choice.window)) reset.window = null;
        if (choice.ceiling != null && !known.has(choice.ceiling)) reset.ceiling = null;
        const next = reset.window === null || reset.ceiling === null ? {...choice, ...reset} : choice;
        if (forRequest) {
            if (next !== choice) {
                pi.appendEntry(entryType, {kind: "window-reset-v1", model: id, ...reset});
                choices.set(id, next);
            }
            restoredChoices.delete(id);
        }
        return next;
    }

    function resolveSelection(model, choice) {
        const row = catalog.models.get(model.id);
        const optedIn = numericPreview && choice?.numeric;
        const ceiling = optedIn ? choice.ceiling : choice?.window;
        const unavailable = !row || (choice?.unavailable && !ceiling);
        const configuredWindow = row && ceiling == null ? tier(row).window || undefined : undefined;
        const capacity = unavailable ? undefined : ceiling ?? configuredWindow ?? observedWindow(row, engines);
        const minimum = optedIn || unavailable ? undefined : ceiling ?? (row.logical ? capacity : configuredWindow);
        const floor = choice?.floor;
        const contextMode = floor != null ? (numericPreview ? "floor" : "preview-disabled") : "ordinary";
        return {model, capacity, maxTokens: capacity && outputBudget(capacity, row.wire.maxOutputTokens), minimum, floor, contextMode, priority};
    }

    function setTurnSelection(selection) {
        turnSelection = selection;
        pendingContextIncrease = undefined;
        toolResultSinceRequest = false;
    }

    async function refresh(signal) {
        const owner = branch;
        const read = ++catalogRead;
        const observed = ++routeRead;
        const current = () => owner === branch && read === catalogRead && !signal?.aborted;
        const options = {signal: boundedSignal(signal)};
        let privateOnly = false;
        let readingScoped = true;
        try {
            const scoped = await readScopedCatalog?.(options.signal, () => {
                if (!current() || scopedDiscovery) return;
                scopedDiscovery = true;
                clearCatalog();
            }, () => { privateOnly = true; });
            if (!current()) return;
            if (scoped !== undefined) {
                const snapshot = JSON.stringify(scoped);
                if (scopedCatalog === snapshot) return;
                const next = parseCatalog(scoped, wireCapabilities);
                scopedCatalog = snapshot;
                catalog = next;
                catalogFeed?.abort();
                await publish();
                return;
            }
            readingScoped = false;
            // Keep the last verified catalog for this branch and scope across ordinary failures.
            if (scopedDiscovery || privateOnly !== privateCatalog) clearCatalog();
            scopedDiscovery = false;
            const conditional = privateOnly === privateCatalog ? etag : undefined;
            const result = await admin(privateOnly ? "catalog/private" : "catalog",
                {...options, headers: conditional ? {"If-None-Match": conditional} : {}});
            if (!result.ok && !(result.status === 304 && conditional)) {
                if (current() && (privateOnly || result.status === 401 || result.status === 403)) clearCatalog();
                await result.body?.cancel();
                throw new Error("AIR catalog HTTP " + result.status);
            }
            const next = result.status === 304 ? catalog : parseCatalog(await result.json(), wireCapabilities);
            let live = [];
            try {
                const status = await admin("status", {signal: boundedSignal(signal)});
                if (status.ok) live = (await status.json()).Engines;
            } catch { /* Catalog entries remain usable without observed residency. */ }
            signal?.throwIfAborted();
            if (!current()) return;
            const supportsNumeric = result.headers.get(numericCapability) === numericProtocol;
            toolRunAvailable = result.headers.get(toolRunProtocol) === toolRunVersion;
            const changed = scopedCatalog !== undefined || supportsNumeric !== numericAvailable ||
                next !== catalog || JSON.stringify(live) !== JSON.stringify(engines);
            scopedCatalog = undefined;
            privateCatalog = privateOnly;
            numericAvailable = supportsNumeric;
            catalog = next;
            publishedRouteRead = observed;
            if (result.status !== 304) etag = result.headers.get("etag");
            engines = live;
            if (changed) await publish();
        } catch (error) {
            if (readingScoped && current()) {
                scopedDiscovery = true;
                clearCatalog();
                catalogFeed?.abort();
            }
            throw error;
        }
    }

    function definition(row) {
        const choice = selected(row.id);
        return piModel(row, numericPreview && choice?.numeric ? choice.ceiling : choice?.window, engines);
    }

    function registerCatalog() {
        const models = Array.from(catalog.models.values(), definition);
        pi.registerProvider("air", {baseUrl: base, apiKey: auth ? "$AIR_API_KEY" : "air-local-noauth",
            authHeader: !!auth, api: "openai-completions", models, streamSimple});
    }

    function clearCatalog() {
        catalog = {models: new Map(), defaultId: ""};
        scopedCatalog = etag = undefined;
        engines = [];
        numericAvailable = false;
        toolRunAvailable = false;
        registerCatalog();
    }

    async function publish() {
        registerCatalog();
        const current = ctx?.model;
        if (current?.provider !== "air" || !ctx.isIdle()) return;
        const updated = ctx.modelRegistry.find("air", current.id);
        if (!updated || !catalog.models.has(current.id)) {
            notify("AIR removed " + current.id + ". Choose an available model with /model.", "warning");
        } else if (!resolveSelection(current, selected(current.id)).capacity) {
            notify("AIR removed the saved context choice. Use /context default or choose another window.", "warning");
        } else if (updated.contextWindow !== current.contextWindow || updated.maxTokens !== current.maxTokens ||
            updated.reasoning !== current.reasoning ||
            JSON.stringify(updated.thinkingLevelMap) !== JSON.stringify(current.thinkingLevelMap) ||
            JSON.stringify(updated.compat) !== JSON.stringify(current.compat)) {
            if (!contextFits(ctx, updated.contextWindow, current.contextWindow, () => projectedTokens(ctx),
                catalog.models.get(updated.id).wire.maxOutputTokens)) {
                notify("AIR reduced the window below this transcript’s budget. Select a larger window or compact first.", "warning");
                return;
            }
            await pi.setModel(updated);
        } else {
            // Reload can restore the new model definition while retaining the previous turn's level.
            pi.setThinkingLevel(pi.getThinkingLevel());
        }
    }

    function snapshotText(ticket, state) {
        return ["AIR", ticket, state.State, state.Model, state.Engine, state.ErrorCode, state.Error].filter(Boolean).map(clean).join(" · ");
    }

    async function readTicket(ticket, signal) {
        const response = await admin("tickets/" + encodeURIComponent(ticket), {signal});
        if (!response.ok) {
            const message = "Ticket HTTP " + response.status;
            await response.body?.cancel();
            if (response.status >= 500 || response.status === 429 || response.status === 408) throw new Error(message);
            throw new PermanentTicketError(message);
        }
        return response.json();
    }

    function verifyTicket(state, ticket, thread) {
        if (state?.Id !== ticket || state.ThreadId !== thread) throw new PermanentTicketError("Ticket identity mismatch");
        if (!ticketStates.has(state.State)) throw new PermanentTicketError("Unrecognized ticket state");
        return state;
    }

    async function inspect(req, signal) {
        const state = verifyTicket(await readTicket(req.ticket, boundedSignal(signal)), req.ticket, req.thread);
        if (state.State === "Completed") req.completedSnapshot = state;
        if (req.branch === branch) {
            // A manual status read and the poll may return out of order. A dispatched ticket never requeues.
            if (req.dispatched && state.State === "Queued") return false;
            if (state.State === "WaitingForModel" && (req.outputStarted || req.lastState === "Executing")) return false;
            const steps = state.CompletedSwitchSteps;
            if (state.State === "WaitingForModel" && Number.isInteger(steps) && steps >= 0 && steps <= 3) {
                req.switchSteps = Math.max(req.switchSteps ?? 0, steps);
                const phases = ["Checking engines", "Releasing previous model", "Starting model", "Waiting for readiness"];
                req.switchLabel = `Switching model (${req.switchSteps * 25}% of steps) · ${phases[req.switchSteps]}`;
            } else req.switchLabel = state.State === "WaitingForModel" ? "Switching model" : undefined;
            req.lastState = state.State;
            req.missedPolls = 0;
            req.observationWarning = undefined;
            req.queued = state.State === "Queued";
            req.dispatched = !req.queued;
            req.text = snapshotText(null, req.switchLabel ? {...state, State: req.switchLabel} : state);
            if (currentRequests().at(-1) === req) updateTicketUI();
            if (state.State === "Failed" && state.ErrorCode && !req.reported) {
                req.reported = true;
                notify(req.text, "error");
            }
        }
        return ["Completed", "Failed", "Cancelled"].includes(state.State);
    }

    async function watchTicket(req) {
        const pollIntervalMs = 700;
        let intervalMs = pollIntervalMs;
        while (!req.watch.signal.aborted) {
            try {
                if (await inspect(req, req.watch.signal)) return;
                intervalMs = pollIntervalMs;
            } catch (error) {
                if (req.watch.signal.aborted || req.branch !== branch) return;
                // Failed reads do not change the last confirmed ticket state.
                if (error instanceof PermanentTicketError) {
                    req.observationWarning = req.text + " · status unavailable (" + clean(error.message) + ")";
                    updateTicketUI();
                    return;
                }
                req.missedPolls = (req.missedPolls ?? 0) + 1;
                if (req.missedPolls === 4) {
                    req.observationWarning = snapshotText(null, {
                        State: "status unavailable (last known " + (req.lastState ?? "admitted") + ")", Model: req.model
                    });
                    updateTicketUI();
                }
                intervalMs = Math.min(intervalMs * 2, 4 * pollIntervalMs);
            }
            await delay(intervalMs, undefined, {signal: req.watch.signal}).catch(() => {});
        }
    }

    async function completedCost(ticket, thread, model, signal, read, observed) {
        const deadline = AbortSignal.timeout(1250);
        const wait = signal ? AbortSignal.any([signal, deadline]) : deadline;
        let state = observed;
        // Pi can receive the SSE terminator before the server publishes the ticket's final state.
        do {
            state ??= verifyTicket(await read(wait), ticket, thread);
            if (state.State === "Failed" || state.State === "Cancelled")
                return state.InferenceCost?.Kind === "local" ? ticketCost(state, ticket, model) : undefined;
            if (state.State === "Completed") return ticketCost(state, ticket, model);
            state = undefined;
            await delay(60, undefined, {signal: wait});
        } while (!wait.aborted);
    }

    function ticketCost(state, ticket, model) {
        const raw = state.InferenceCost;
        if (state.Model !== model || !raw || raw.Route !== state.Engine || !state.Engine ||
            raw.Currency !== "USD" || raw.Unit !== "microusd" ||
            raw.Attempt !== ticket && !commercialAttempt.test(raw.Attempt)) return;
        const liability = state.CommercialLiability;
        if (liability != null && raw.Kind !== "local" &&
            (typeof liability.Attempt !== "string" || liability.Attempt.replaceAll("-", "") !== raw.Attempt)) return;
        const amount = raw.Amount;
        const validAmount = validAirCost(amount);
        const details = {kind: raw.Kind, ticket, attempt: raw.Attempt, route: raw.Route, currency: "USD", unit: "microusd"};
        switch (raw.Kind) {
            case "local":
                if (raw.Attempt !== ticket || amount !== 0 || raw.ProviderReported != null || raw.Estimated != null ||
                    state.CommercialMayHaveSent != null && state.CommercialMayHaveSent !== false ||
                    state.CommercialEvidence != null || state.DestinationTrust === "commercial" ||
                    state.CommercialAttemptState != null && state.CommercialAttemptState !== "never_sent") return;
                if (liability != null && (typeof liability.Attempt !== "string" ||
                    !/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/.test(liability.Attempt) ||
                    liability.Attempt === "00000000-0000-0000-0000-000000000000" ||
                    !Number.isSafeInteger(liability.MaximumMicroUsd) || liability.MaximumMicroUsd < 0 ||
                    liability.Disposition !== "never_sent" || liability.SettledMicroUsd != null ||
                    liability.ObservedSubscription != null && liability.ObservedSubscription !== "unknown")) return;
                break;
            case "provider_reported":
                if (!validAmount || amount !== raw.ProviderReported || !["header", "json"].includes(raw.ReportedSource)) return;
                details.source = raw.ReportedSource;
                break;
            case "estimate":
                if (!validAmount || !Number.isSafeInteger(amount) || amount !== raw.Estimated ||
                    raw.EstimateSource !== "configured_provider_rates") return;
                details.source = raw.EstimateSource;
                if (typeof raw.RatesAsOf === "string" && Number.isFinite(Date.parse(raw.RatesAsOf))) details.ratesAsOf = raw.RatesAsOf;
                break;
            case "settled":
                if (!validAmount || !Number.isSafeInteger(amount) || liability?.Disposition !== "settled" ||
                    amount !== liability.SettledMicroUsd) return;
                break;
            case "invalid":
            case "unknown":
                if (amount != null) return;
                return details;
            default:
                return;
        }
        return {...details, amount};
    }

    function streamSimple(model, transcript, options = {}) {
        const sessionId = ctx?.sessionManager.getSessionId();
        const sameSession = !!branch && options.sessionId === sessionId;
        // Pi's SDK passes the header object from its extension hook to the provider.
        // Direct registry calls merge their own headers, even when reusing loop options.
        const sameRun = toolRun && !toolRun.ended && toolRun.thread === options.sessionId && toolRun.branch === branch;
        const fromAgent = sameSession && options.signal && options.signal === ctx.signal &&
            agentRequestHeaders.delete(options.headers);
        const mainRequest = fromAgent &&
            (sameRun || preparedMessages && transcript.messages.some(message => preparedMessages.has(message)));
        if (mainRequest) {
            preparedMessages = undefined;
            // Pi emits tool result messages for new work, while retries reuse the prepared history.
            if (toolResultSinceRequest) {
                toolResultSinceRequest = false;
                if (pendingContextIncrease) {
                    turnSelection = pendingContextIncrease;
                    pendingContextIncrease = undefined;
                }
            }
        }
        const summary = summaries.get(options.signal);
        const requestBranch = mainRequest ? branch : summary?.branch;
        const sendScoped = captureSensitivityGuard(sameSession || Boolean(summary && summary.branch === branch));
        if (requestBranch && requestBranch !== branch) throw new Error("AIR session branch changed before dispatch.");
        const thread = options.sessionId;
        if (!thread) throw new Error("AIR needs a Pi session identity");
        const run = fromAgent && (toolRunAvailable || sameRun) ? captureToolRun(thread, options.signal) : undefined;
        if (run?.bindingChanged) throw new Error("The Pi session binding changed. Submit a fresh prompt.");
        // A child can inherit this callback from its parent without loading the extension.
        const threadTitle = sameSession ? ctx.sessionManager.getSessionName?.() : undefined;
        const captured = mainRequest ? turnSelection : undefined;
        const selection = captured ?? summary?.selection ?? resolveSelection(model, sameSession ? selected(model.id, true) : null);
        const {model: requestModel, capacity, minimum, floor, contextMode} = selection;
        if (contextMode === "preview-disabled")
            throw new Error("A saved AIR context floor is active. Use /context floor off or restart Pi with the numeric context preview enabled.");
        if (!capacity) throw new Error("AIR has no usable context window for " + requestModel.id + ". Use /context default or choose another window.");
        const row = catalog.models.get(requestModel.id);
        if (!row) throw new Error("AIR cannot serve the captured model. Check /model.");
        const wire = row.wire;
        // A refresh can add an eligible route after a turn captured its original budget.
        const maxTokens = Math.min(selection.maxTokens, outputBudget(capacity, wire.maxOutputTokens));
        const wireModel = {...requestModel, ...piModel(row, capacity, engines), contextWindow: capacity, maxTokens};
        let historyRequest, effortHistory;
        if (mainRequest && !scopedDiscovery && floor == null && wire.effortHistory) {
            // Pi can sample a new setting when it repeats a failed assistant request.
            // Keep the original effective level until that boundary completes.
            historyRequest = pendingEffort?.model === requestModel.id ? pendingEffort :
                {model: requestModel.id, level: clampThinkingLevel(wireModel, options.reasoning ?? "off")};
            effortHistory = effortHistoryTranscript(transcript, wireModel, historyRequest.level,
                () => ctx.sessionManager.getBranch());
            wireModel.compat.supportsMidConvoSystemMessages = true;
        }
        // The new prompt and tool definitions can arrive after /context validated the prior turn.
        // Compaction and other auxiliary calls may have their own, shorter transcript.
        const requestTranscript = effortHistory?.transcript ?? transcript;
        const estimatedInput = requestTranscript.messages.reduce((total, message) => total + estimateTokens(message), 0) +
            (effortHistory?.markerCount ?? 0) * systemMessageFramingTokens;
        // A caller may supply a shorter transcript than the prior session usage suggests.
        // Pi's agent loop carries defaults in its model, while maxTokens is a request limit.
        const requested = Math.min(maxTokens, options.maxTokens ?? maxTokens);
        const room = capacity - estimatedInput;
        const warnModel = room < requested && room > contextWarningTokens;
        const reserve = Math.min(requested, warnModel ? room - contextWarningTokens : room);
        if (!Number.isSafeInteger(reserve) || reserve < 1 || !requestFits(capacity, estimatedInput, reserve)) {
            if (mainRequest) budgetRefused = true;
            throw new Error("The estimated AIR prompt and output reserve exceed this window. Select a larger /context or use /compact.");
        }
        if (mainRequest) {
            budgetRefused = false;
            pendingEffort = historyRequest;
        }
        if (!wire.template && options.reasoning && options.reasoning !== "off" && !wire.efforts.includes(options.reasoning))
            throw new Error("The requested reasoning effort is unavailable across this model’s AIR routes.");
        let req;
        if (requestBranch) {
            req = {thread, model: requestModel.id, branch, clientId: "request-" + randomUUID(), watch: new AbortController(), abort: new AbortController()};
            req.signal = options.signal ? AbortSignal.any([options.signal, req.abort.signal]) : req.abort.signal;
            active.add(req);
            latest = req;
            if (mainRequest) speedRequest = req;
            req.text = snapshotText(null, {State: "submitting", Model: requestModel.id});
            updateTicketUI();
        }
        const underlying = options.fetch ?? fetch;
        let sent = false;
        let costTicket;
        let costInvocation;
        let protectedTicket = false;
        let postUnresolved = false, possiblyAdmitted = false, restartStarted = false;
        let restartTerminalError;
        let scopedCost;
        const original = adapter.streamSimple(wireModel, requestTranscript, {
            ...options, ...(historyRequest && {reasoning: historyRequest.level}),
            signal: req?.signal ?? options.signal, maxTokens: reserve, maxRetries: 0,
            onPayload: async (payload, providerModel) => {
                // A hook can mutate the original payload in place. Snapshot the marker
                // text, message roles and tool boundaries before running any middleware.
                const boundaries = historyRequest ? effortHistoryBoundaries(payload.messages) : undefined;
                // Snapshot top-level hook properties once, and keep serialization on the checked fields.
                let body = {...(await options.onPayload?.(payload, providerModel) ?? payload)};
                delete body.toJSON;
                if (historyRequest && boundaries !== effortHistoryBoundaries(body.messages))
                    throw new Error("AIR effort history markers or boundaries changed while preparing the request.");
                if (warnModel) {
                    // The managed Qwen template rejects late system inputs. Its generation
                    // suffix can render the same standalone system turn after the tool results.
                    if (wire.hyper) {
                        body = {...body, chat_template_kwargs: {...body.chat_template_kwargs, air_context_warning: contextWarning}};
                    } else {
                        const warning = {role: "system", content: contextWarning};
                        const last = body.messages.at(-1);
                        const atEffortBoundary = effortHistory?.pendingMarker &&
                            last?.role === "system" && last.content === effortHistory.pendingMarker;
                        const messages = atEffortBoundary ? [...body.messages.slice(0, -1), warning, last] :
                            [...body.messages, warning];
                        body = {...body, messages};
                    }
                }
                const template = body.chat_template_kwargs;
                if (historyRequest) {
                    const effort = historyRequest.level === "off" ? undefined : historyRequest.level;
                    if (body.model !== requestModel.id || template?.enable_thinking !== (effort !== undefined) ||
                        template.reasoning_effort !== effort || body.reasoning_effort !== undefined)
                        throw new Error("AIR model or thinking controls changed while preparing an effort history request.");
                    body = {...body, chat_template_kwargs: {...template, air_effort_history: "v1"}};
                } else if (Object.hasOwn(template ?? {}, "air_effort_history")) {
                    throw new Error("AIR effort history is unavailable for this request.");
                }
                if (body.model !== requestModel.id)
                    throw new Error("AIR model changed while preparing the request.");
                const hookLimit = body.max_tokens;
                if (Object.hasOwn(body, "max_completion_tokens") ||
                    hookLimit !== undefined && (!Number.isSafeInteger(hookLimit) || hookLimit < 1))
                    throw new Error("AIR requires one positive integer output limit in max_tokens.");
                body = {...body, max_tokens: Math.min(reserve, hookLimit ?? reserve)};
                if (!wire.template) {
                    body = openAIWireBody(body, wire);
                } else if (mainRequest && wire.hyper) {
                    body.stream_options = {...body.stream_options, include_usage: true, continuous_usage_stats: true};
                } else if (mainRequest && wire.progress) {
                    body.return_progress = true;
                    body.timings_per_token = true;
                }
                return Object.setPrototypeOf(body, null);
            },
            onProviderStreamEvent: async (chunk, streamModel) => {
                if (mainRequest && req === speedRequest && req.branch === branch && !req.signal.aborted &&
                    observeSpeed(req, chunk, performance.now())) {
                    if (req.phase) {
                        req.queued = false;
                        req.dispatched = true;
                    }
                    updateTicketUI();
                }
                return options.onProviderStreamEvent?.(chunk, streamModel);
            },
            fetch: async (input, init) => {
                if (sent) throw new Error("AIR already received this Pi request");
                if (String(input) !== base + "/chat/completions" || init?.method?.toUpperCase() !== "POST")
                    throw new Error("Unexpected AIR inference destination");
                const liveRow = catalog.models.get(requestModel.id);
                if ((requestBranch && requestBranch !== branch) || !liveRow)
                    throw new Error("AIR cannot serve the captured model. Check /model.");
                if (minimum != null && !hasFittingWindow(liveRow, engines, minimum))
                    throw new Error("AIR cannot serve the captured context minimum. Check /context.");
                sent = true;
                if (contextMode === "floor") {
                    const proof = await admin("catalog", {signal: boundedSignal(init.signal),
                        headers: etag ? {"If-None-Match": etag} : {}});
                    const supported = (proof.ok || proof.status === 304) && proof.headers.get(numericCapability) === numericProtocol;
                    await proof.body?.cancel();
                    if (!supported) throw new Error("This AIR ingress cannot carry a context floor. Use /context floor off or switch AIR endpoints.");
                    init.signal?.throwIfAborted();
                    if (requestBranch && requestBranch !== branch) throw new Error("AIR session branch changed before dispatch.");
                }
                const headers = new Headers(init.headers);
                headers.set("X-Inference-Thread", thread);
                headers.delete(toolRunHeader);
                headers.delete(toolRunEndHeader);
                for (const [key, value] of [["X-Inference-Thread-Title", threadTitle], ["X-Inference-Tmux-Session", await tmuxSession]]) {
                    const label = String(value ?? "").toWellFormed().replace(/[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/gu, " ").trim().slice(0, 128).toWellFormed();
                    if (label) headers.set(key, encodeURIComponent(label));
                    else headers.delete(key);
                }
                headers.delete(numericHeader);
                headers.delete("X-Inference-Profile");
                headers.delete("X-Inference-Preferred-Profile");
                headers.delete("X-Inference-Required-Context");
                if (contextMode === "floor") headers.set(numericHeader, String(floor));
                if (contextMode === "ordinary" && minimum != null)
                    headers.set("X-Inference-Required-Context", String(minimum));
                if (selection.priority && (requestBranch || sameSession && !headers.has("X-Inference-Priority")))
                    headers.set("X-Inference-Priority", selection.priority);
                if (!auth) headers.delete("authorization");
                init.signal?.throwIfAborted();
                if (JSON.stringify(wire) !== JSON.stringify(catalog.models.get(requestModel.id)?.wire))
                    throw new Error("AIR model routing capabilities changed. Retry with the current model.");
                const body = init.body;
                let restart;
                let result = await submit();
                try {
                    let backoff = 1000;
                    // Protected responses and custom transports cannot attest to a local refusal.
                    while (result.local && (result.local.privateOnly || !options.fetch) && typeof body === "string") {
                        const refusal = await readServiceDrain(result.response, restart?.signal ?? result.local.signal);
                        if (refusal === "incomplete") {
                            postUnresolved = true;
                            void result.response.body?.cancel().catch(() => {});
                            restartTerminalError = new Error("AIR returned an incomplete refusal. Check whether AIR accepted the request before submitting again.");
                            throw restartTerminalError;
                        }
                        if (refusal !== "drain") break;
                        restart ??= startRestartWait(result.local.signal);
                        restartStarted = true;
                        void result.response.body.cancel().catch(() => {});
                        setRestartWaiting(true);
                        let route;
                        do {
                            await restart.prepare(() => delay(backoff, undefined, {signal: restart.signal}));
                            backoff = Math.min(4000, backoff * 2);
                            route = await readRestartRoute(result.local.privateOnly, restart, requestModel.id,
                                Math.max(minimum ?? 0, floor ?? 0, estimatedInput + reserve + (warnModel ? contextWarningTokens : 0)));
                        } while (!route);
                        if (JSON.stringify(wire) !== JSON.stringify(route.row.wire))
                            throw new Error("AIR model routing capabilities changed. Submit a fresh prompt.");
                        if (contextMode === "floor" && !route.numeric)
                            throw new Error("This AIR ingress cannot carry the captured context floor.");
                        result = await submit(route);
                    }
                } catch (error) {
                    if (postUnresolved) throw error;
                    try { restart?.check(); }
                    catch (ended) {
                        if (ended instanceof RestartDeadlineError) restartTerminalError = ended;
                        throw ended;
                    }
                    if (error instanceof TypeError)
                        throw new Error("AIR could not verify the captured request's route after the restart refusal.");
                    throw error;
                } finally {
                    if (restart) setRestartWaiting(false);
                }
                const {response, receipt} = result;
                const ticket = response.headers.get("X-Inference-Ticket");
                possiblyAdmitted = response.ok || response.status === 502 || response.headers.has("X-Inference-Ticket") ||
                    response.headers.has("X-Air-Accepted-Ticket") || response.headers.has(costProtocol) ||
                    response.headers.get("content-type")?.toLowerCase().startsWith("text/event-stream");
                if ((response.ok || ticket) && run?.registration) run.registration.admitted = true;
                scopedCost = receipt;
                protectedTicket ||= headers.has(policyGroupHeader) || response.headers.has(policyGroupHeader) ||
                    response.headers.has("X-Air-Accepted-Ticket");
                if (receipt) costTicket = receipt.ticket;
                else if (response.ok && response.headers.get(costProtocol) === costVersion && airTicket.test(ticket)) costTicket = ticket;
                // The ordinary loopback client holds no read proof for a protected ticket.
                if (!req || protectedTicket) return response;
                req.ticket = ticket;
                if (req.ticket && req.branch === branch) {
                    req.text = snapshotText(null, {State: "admitted"});
                    updateTicketUI();
                    void watchTicket(req);
                }
                return response;

                async function submit(route) {
                    const attemptHeaders = new Headers(headers);
                    const result = await sendScoped(input, {...init, body, headers: attemptHeaders, redirect: "error"}, underlying, () => {
                        if (historyRequest) throw new Error("AIR session routing changed before dispatch. Submit a fresh prompt.");
                        protectedTicket = true;
                        postUnresolved = true;
                    }, {
                        restart,
                        prepare: (run || restart) && (async signal => {
                            checkDispatch();
                            if (!run) return;
                            const opening = prepareRun(route);
                            const capability = restart ? await restart.prepare(() => opening) : await opening;
                            signal.throwIfAborted();
                            if (capability) attemptHeaders.set(toolRunHeader, capability);
                        }),
                        invalidate: () => { if (run) run.bindingChanged = true; },
                        beforePost() {
                            checkDispatch();
                            postUnresolved = true;
                        },
                    });
                    postUnresolved = false;
                    return result;
                }

                function prepareRun(route) {
                    const observed = route ?? {instance: catalog.instance, observed: publishedRouteRead, toolRuns: toolRunAvailable};
                    const existing = run.registration;
                    if (existing && existing.observed > observed.observed) return existing.opening;
                    if (existing && existing.instance === observed.instance &&
                        Boolean(existing.opening) === observed.toolRuns &&
                        (!route || existing.admitted || performance.now() - existing.opened < 30_000)) {
                        existing.observed = observed.observed;
                        return existing.opening;
                    }
                    run.registration = {instance: observed.instance, observed: observed.observed, opened: performance.now(),
                        opening: observed.toolRuns ? toolRunControl("POST", run.thread) : undefined};
                    return run.registration.opening;
                }

                function checkDispatch() {
                    restart?.check();
                    if (requestBranch && requestBranch !== branch)
                        throw new Error("AIR session branch changed before dispatch.");
                    if (run && (run.ended || run.branch !== branch)) throw new Error("The Pi run ended before AIR inference.");
                }

                function setRestartWaiting(waiting) {
                    if (!req) return;
                    req.restartWaiting = waiting;
                    if (req.branch === branch) updateTicketUI();
                }
            }
        });
        const attributed = createAssistantMessageEventStream();
        void (async () => {
            for await (const event of original) {
                // Pi can apply its own error-text retry policy above the adapter.
                if (event.type === "error" && event.error.stopReason === "error") {
                    if (restartTerminalError) {
                        // The adapter can wrap fetch exceptions as connection errors.
                        event.error.errorMessage = restartTerminalError.message;
                    } else if (isRetryableAssistantError(event.error)) {
                        if (possiblyAdmitted || postUnresolved || protectedTicket)
                            event.error.errorMessage = "AIR may have accepted this request. Check its status before submitting again.";
                        else if (restartStarted)
                            event.error.errorMessage = "AIR rejected the request after the restart wait. Check the route before submitting again.";
                    }
                }
                if (event.type === "done" && historyRequest) {
                    event.message.providerThinkingLevel = historyRequest.level;
                    if (pendingEffort === historyRequest) pendingEffort = undefined;
                }
                if ((costTicket || protectedTicket) && (event.type === "done" || event.type === "error")) {
                    const message = event.type === "done" ? event.message : event.error;
                    const signal = req?.signal ?? options.signal;
                    const lookup = requestBranch && signal ? AbortSignal.any([signal, requestBranch.signal]) : signal;
                    const readCost = protectedTicket ? scopedCost?.read : signal => readTicket(costTicket, signal);
                    const cost = event.type === "done" && readCost && !lookup?.aborted
                        ? await completedCost(costTicket, thread, requestModel.id, lookup, readCost, req?.completedSnapshot).catch(() => undefined)
                        : undefined;
                    costInvocation ??= randomUUID();
                    const details = {...(cost ?? {kind: "unknown", ticket: costTicket}), invocation: costInvocation};
                    (message.diagnostics ??= []).push({type: "air-cost", timestamp: Date.now(), details});
                    if (cost?.amount != null) message.usage.cost.total = cost.amount / 1_000_000;
                    else if (event.type === "done" && mainRequest && requestBranch === branch && !lookup?.aborted)
                        notify("AIR could not attribute a cost to this response. Pi session totals omit it.", "warning");
                }
                attributed.push(event);
            }
            attributed.end(await original.result());
        })();
        if (!req) return attributed;
        const onAbort = () => { if (req.branch === branch) updateTicketUI(); };
        req.signal.addEventListener("abort", onAbort, {once: true});
        void attributed.result().finally(() => req.signal.removeEventListener("abort", onAbort)).then(async message => {
            req.watch.abort();
            active.delete(req);
            if (req.branch !== branch) return;
            updateTicketUI();
            if (req.ticket) await inspect(req, req.branch.signal).catch(() => {});
            if (message.stopReason === "error" && !req.signal.aborted && req.lastState !== "Cancelled" && req.branch === branch && !req.reported)
                notify(snapshotText(req.ticket, {State: "Failed", Error: message.errorMessage}), "error");
        }).catch(() => {
            req.watch.abort();
            active.delete(req);
            if (req.branch === branch) updateTicketUI();
        });
        return attributed;
    }

    async function follow(signal) {
        const kinds = ["catalog.changed", "engine.switch_started", "engine.switch_completed",
            "engine.switch_failed", "engine.health", "engine.profile", "engine.registered"];
        while (!signal.aborted) {
            if (scopedDiscovery) {
                try { await refresh(signal); } catch { /* Recheck the bound catalog on the next pass. */ }
                await delay(3000, undefined, {signal}).catch(() => {});
                continue;
            }
            const connection = new AbortController();
            catalogFeed = connection;
            const observing = AbortSignal.any([connection.signal, signal]);
            let dirty = false, running, timer;
            const reconcile = async () => {
                while (dirty && !observing.aborted) {
                    dirty = false;
                    await refresh(observing);
                }
            };
            function schedule() {
                if (observing.aborted) return;
                dirty = true;
                if (timer || running) return;
                timer = setTimeout(() => {
                    timer = undefined;
                    running = reconcile().catch(() => connection.abort()).finally(() => {
                        running = undefined;
                        if (dirty) schedule();
                    });
                }, 100);
            }
            try {
                // AIR clamps a future cursor to the ring head at subscribe time.
                const feed = await admin("events?kinds=" + kinds.join(",") + "&since=9223372036854775807", {signal: observing});
                if (!feed.ok || !feed.body) throw new Error("AIR catalog events unavailable");
                await refresh(observing);
                let buffer = "";
                for await (const chunk of feed.body.pipeThrough(new TextDecoderStream())) {
                    buffer += chunk;
                    let newline;
                    while ((newline = buffer.indexOf("\n")) >= 0) {
                        const line = buffer.slice(0, newline).trimEnd();
                        buffer = buffer.slice(newline + 1);
                        if (line.startsWith("data:") && kinds.includes(JSON.parse(line.slice(5)).Kind)) schedule();
                    }
                    if (buffer.length > 128 * 1024) throw new Error("Invalid AIR catalog event");
                }
            } catch { /* Reconcile the current snapshot on reconnect, including after router restarts. */ }
            finally {
                connection.abort();
                if (catalogFeed === connection) catalogFeed = undefined;
                clearTimeout(timer);
                await running;
            }
            await delay(1500, undefined, {signal}).catch(() => {});
        }
    }

    async function bind(context) {
        void retireToolRun("superseded");
        branch?.abort();
        for (const req of currentRequests()) { req.abort.abort(); req.watch.abort(); }
        branch = new AbortController();
        runningTools.clear();
        latest = speedRequest = undefined;
        ctx = context;
        updateTicketUI();
        budgetRefused = false;
        setTurnSelection(undefined);
        pendingEffort = undefined;
        choices = new Map();
        restoredChoices = new Map();
        priority = undefined;
        const origin = branch;
        catalogFeed?.abort();
        scopedDiscovery = false;
        clearCatalog();
        loadingCatalog = origin;
        try { await refresh(origin.signal); }
        catch { /* An unavailable catalog stays empty until a fresh read succeeds. */ }
        finally { if (loadingCatalog === origin) loadingCatalog = undefined; }
        if (origin !== branch) return;
        const count = value => Number.isSafeInteger(value) && value > 0 ? value : null;
        const entries = ctx.sessionManager.getBranch();
        const sources = new Map();
        const migrated = new Map();
        for (const entry of entries) {
            if (entry.type !== "custom" || entry.customType !== entryType || typeof entry.data?.model !== "string") continue;
            const {kind, model, profile, source, window} = entry.data;
            if (kind === "window-migration-v1") {
                if (sources.get(source) === model && count(window) && !migrated.has(source)) migrated.set(source, window);
            } else if (typeof profile === "string") {
                sources.set(entry.id, model);
            }
        }
        const pending = new Map();
        for (const entry of entries) {
            if (entry.type !== "custom") continue;
            if (entry.customType === entryType && typeof entry.data?.model === "string") {
                const {kind, model, profile, window, ceiling, floor} = entry.data;
                if (kind === "window-reset-v1") {
                    const choice = choices.get(model);
                    if (choice) choices.set(model, {...choice, ...(window === null && {window}), ...(ceiling === null && {ceiling})});
                } else if (kind === "numeric-v1") {
                    choices.set(model, {...choices.get(model), numeric: true, ceiling: count(ceiling), floor: count(floor)});
                } else if (kind === "window-v1") {
                    pending.delete(model);
                    choices.set(model, {window: count(window)});
                } else if (typeof profile === "string" || profile === null) {
                    pending.delete(model);
                    const saved = migrated.get(entry.id);
                    const legacy = profile && catalog.models.get(model);
                    const restored = profile && (saved ?? (legacy && tier(legacy, profile)?.window));
                    choices.set(model, {window: restored || null, unavailable: profile !== null && !restored});
                    if (restored && saved === undefined)
                        pending.set(model, {model, source: entry.id, window: restored});
                }
            }
            // The last appended priority wins so a mid-session change survives a branch rebuild.
            else if (entry.customType === priorityType &&
                     (entry.data?.priority === null || priorityValues.includes(entry.data?.priority)))
                priority = entry.data.priority ?? undefined;
        }
        // Persist before yielding. Each record refers to the exact legacy entry on this branch,
        // so its presence does not replace a later numeric preview, priority, or context choice.
        for (const details of pending.values())
            pi.appendEntry(entryType, {kind: "window-migration-v1", ...details});
        restoredChoices = new Map(choices);
        await publish();
    }
    pi.on("session_start", async (_event, context) => {
        lifetime?.abort();
        lifetime = new AbortController();
        await bind(context);
        void follow(lifetime.signal);
    });
    pi.on("session_tree", async (_event, context) => bind(context));
    pi.events.on(sensitivityRefreshEvent, () => {
        if (branch && loadingCatalog !== branch) void refresh(branch.signal).catch(() => {});
    });
    pi.on("session_shutdown", async () => {
        const ended = retireToolRun("superseded");
        lifetime?.abort();
        for (const req of active) { req.abort.abort(); req.watch.abort(); }
        branch?.abort();
        ctx?.ui.setStatus("air-ticket", undefined);
        if (workingLabel) ctx?.ui.setWorkingMessage(undefined);
        runningTools.clear();
        workingLabel = undefined;
        ctx = lifetime = branch = latest = speedRequest = pendingEffort = undefined;
        setTurnSelection(undefined);
        await ended;
    });
    pi.on("message_start", async (event, context) => {
        if (event.message.role === "toolResult" && turnSelection) toolResultSinceRequest = true;
        if (event.message.role === "user" || event.message.role === "custom") pendingEffort = undefined;
        if (event.message.role !== "user") return;
        const ended = retireToolRun("superseded");
        const model = context.model;
        setTurnSelection(model?.provider === "air" ? resolveSelection(model, selected(model.id, true)) : undefined);
        await ended;
    });
    pi.on("tool_execution_start", event => {
        if (turnSelection && branch && !branch.signal.aborted) {
            runningTools.add(event.toolCallId);
            updateTicketUI();
        }
    });
    pi.on("tool_execution_end", event => {
        if (runningTools.delete(event.toolCallId)) updateTicketUI();
    });
    pi.on("agent_settled", async event => {
        const ended = retireToolRun(event.aborted ? "user_cancelled" : "settled");
        if (runningTools.size) {
            runningTools.clear();
            updateTicketUI();
        }
        setTurnSelection(undefined);
        pendingEffort = undefined;
        await ended;
        if (ctx) await publish();
    });
    pi.on("context_with_system", event => { preparedMessages = new WeakSet(event.messages); });
    pi.on("before_provider_headers", event => { agentRequestHeaders.add(event.headers); });
    pi.on("cache_warming_decision", (_event, context) => {
        if (context.model?.provider === "air") return {action: "stop"};
    });
    pi.on("session_before_compact", async (event, context) => {
        const originBranch = branch;
        const pending = context.model;
        if (pending?.provider === "air" && event.reason !== "manual" && (event.willRetry || budgetRefused)) {
            notify("AIR request ended. Use /compact or select a larger window before submitting again.", "warning");
            return {cancel: true};
        }
        const selection = event.reason === "manual" ? undefined : turnSelection;
        if (selection) {
            if (pending?.provider !== "air" || !selection.capacity) return {cancel: true};
            const {preparation} = event;
            const settings = selection.model.id === pending.id ? preparation.settings :
                SettingsManager.inMemory(pi.getSettings()).getCompactionSettings(selection.model);
            // Pi checked the pending window before dispatching any queued user message.
            if (event.reason === "threshold" &&
                (selection.model.id !== pending.id || selection.capacity !== pending.contextWindow) &&
                !shouldCompact(preparation.tokensBefore, selection.capacity, settings)) return {cancel: true};
            if (preparation.settings.keepRecentTokens !== settings.keepRecentTokens) {
                try {
                    // Pi 1.3 ships the projected preparation helper outside its public barrel.
                    const helperUrl = pathToFileURL(join(getPackageDir(), "dist", "core", "compaction", "compaction.js"));
                    const {prepareCompaction} = await import(helperUrl.href);
                    if (event.signal.aborted || originBranch !== branch) return {cancel: true};
                    const replacement = prepareCompaction(event.branchEntries, settings);
                    if (!replacement) return {cancel: true};
                    // Pi uses this same preparation for its built-in summary and retry path.
                    Object.assign(preparation, replacement);
                } catch {
                    if (!event.signal.aborted && originBranch === branch)
                        notify("AIR could not apply the active model's compaction retention with this Pi installation.", "warning");
                    return {cancel: true};
                }
            }
            preparation.settings = settings;
        }
        if (pending?.provider === "air" && originBranch) summaries.set(event.signal,
            {branch: originBranch, selection: selection ?? resolveSelection(pending, selected(pending.id))});
    });
    pi.on("session_before_tree", (event, context) => {
        if (context.model?.provider === "air" && branch)
            summaries.set(event.signal, {branch, selection: resolveSelection(context.model, selected(context.model.id))});
    });
    function describeOrdinaryContext(model, {capacity, minimum}) {
        const ceiling = capacity || "unknown";
        const active = turnSelection;
        if (!active || active.model.id === model.id && active.capacity === capacity && active.minimum === minimum && active.floor == null)
            return model.id + " · Pi ceiling " + ceiling + " · AIR minimum " + (minimum ?? "none");
        const applies = pendingContextIncrease?.model.id === model.id ? "next tool continuation or user turn" : "next user turn";
        const activeRequirement = active.floor == null ? "minimum " + (active.minimum ?? "none") : "floor " + active.floor;
        return model.id + " · selected Pi ceiling " + ceiling + " · selected AIR minimum " + (minimum ?? "none") +
            " · active Pi ceiling " + (active.capacity || "unknown") + " (" + active.model.id + ") · active AIR " + activeRequirement +
            " · applies at the " + applies;
    }

    async function ordinaryContext(input, context, model, row, originBranch) {
        const known = contextWindows(row, engines);
        const status = describeOrdinaryContext(model, resolveSelection(model, selected(row.id))) +
            " · observed window " + (observedWindow(row, engines) || "unknown");
        if (!input) {
            if (context.mode !== "tui") return notify(status + " · configured windows " + known.join(", "));
            input = await context.ui.select(status, ["default", ...known.map(String)]);
            if (!input) return;
        }
        if (originBranch !== branch || ctx?.model?.provider !== "air" ||
            ctx.model.id !== model.id || catalog.models.get(row.id) !== row)
            return notify("AIR selection or catalog changed while the picker was open. Open /context again.", "warning");
        const window = input === "default" ? null : parseContextTokens(input);
        if (window === undefined || window !== null && !known.includes(window))
            return notify("Choose a configured window in tokens or use /context default.", "warning");
        const choice = {window};
        const selection = resolveSelection(model, choice);
        const {capacity, minimum, maxTokens} = selection;
        if (!capacity || (context.isIdle() && !contextFits(context, capacity, ctx.model.contextWindow, () => projectedTokens(context), row.wire.maxOutputTokens)))
            return notify("The transcript and output reserve do not fit this context. Use /compact first.", "warning");
        choices.set(row.id, choice);
        pi.appendEntry(entryType, {model: row.id, kind: "window-v1", window});
        if (turnSelection?.model.id === row.id && turnSelection.contextMode === "ordinary")
            pendingContextIncrease = window !== null && capacity > turnSelection.capacity
                ? {...turnSelection, capacity, minimum, maxTokens} : undefined;
        await publish();
        notify(describeOrdinaryContext(model, selection));
    }
    pi.registerCommand("context", {description: numericPreview
        ? "Preview a numeric context ceiling and explicit AIR floor" : "Show or select the AIR model’s context window",
        handler: async (args, context) => {
            const originBranch = branch;
            const model = context.model;
            const row = model?.provider === "air" && catalog.models.get(model.id);
            if (!row) return notify("Select an available AIR model first.", "warning");
            const command = args.trim();
            const current = selected(row.id);
            const requestsFloor = /^floor(?: |$)/.test(command);
            if (!numericPreview && current?.floor != null) {
                if (command !== "floor off")
                    return notify("A saved AIR context floor is active. Use /context floor off or re-enable the preview.", "warning");
                const window = current.window ?? null;
                choices.set(row.id, {window});
                pi.appendEntry(entryType, {model: row.id, kind: "window-v1", window});
                await publish();
                return notify("Saved AIR floor cleared. This model uses its ordinary context selection.");
            }
            if (!numericPreview && requestsFloor)
                return notify("The numeric floor preview requires PI_AIR_NUMERIC_CONTEXT_PREVIEW=1.", "warning");
            if (!numericPreview || !numericAvailable && !current?.numeric && !requestsFloor)
                return ordinaryContext(command, context, model, row, originBranch);

            const known = contextWindows(row, engines);
            const capacity = resolveSelection(model, current).capacity;
            const live = observedWindow(row, engines);
            let ceiling = current?.ceiling ?? current?.window;
            let floor = current?.floor ?? null;
            let input = command;
            if (!input) {
                const status = row.id + " · Pi ceiling " + (capacity || "unknown") + " · AIR floor " +
                    (floor ?? "off (ordinary routing)") + " · observed window " + (live || "unknown");
                if (context.mode !== "tui") return notify(status + " · configured windows " + known.join(", "));
                input = await context.ui.select(status, ["default", ...known.map(String)]);
                if (!input) return;
            }
            if (originBranch !== branch || ctx?.model?.provider !== "air" ||
                ctx.model.id !== model.id || catalog.models.get(row.id) !== row)
                return notify("AIR selection changed while the picker was open. Open /context again.", "warning");

            if (input.startsWith("floor ")) {
                const value = input.slice(6);
                if (value === "auto") return notify("Automatic exact fit is unavailable. Use an explicit floor or /context floor off for ordinary routing.", "warning");
                floor = value === "off" ? null : parseContextTokens(value);
                if (floor === undefined) return notify("Use /context floor <tokens> or /context floor off.", "warning");
            } else {
                const value = input === "default" ? null : parseContextTokens(input);
                if (value === undefined || value !== null && !known.includes(value))
                    return notify("Choose a configured window in tokens or use /context default.", "warning");
                const next = value ?? resolveSelection(model, null).capacity;
                if (!next || (context.isIdle() && !contextFits(context, next, model.contextWindow, () => projectedTokens(context), row.wire.maxOutputTokens)))
                    return notify("The transcript and output reserve do not fit this context. Use /compact before lowering it.", "warning");
                ceiling = value;
            }
            const choice = {ceiling: ceiling ?? null, floor};
            choices.set(row.id, {...current, numeric: true, ...choice});
            pi.appendEntry(entryType, {model: row.id, kind: "numeric-v1", ...choice});
            await publish();
            notify(row.id + " · Pi ceiling " + (resolveSelection(model, choice).capacity || "unknown") + " · AIR floor " + (floor ?? "off"));
        }});
    pi.registerCommand("priority", {description: "Show or set this session’s AIR request priority",
        handler: async args => {
            const name = args.trim().toLowerCase();
            const options = ["default", ...priorityValues];
            if (!name)
                return notify("AIR priority · " + (priority ?? "router default") + " · available " + options.join(", "));
            if (!options.includes(name))
                return notify("Unknown AIR priority. Available " + options.join(", "), "warning");
            priority = name === "default" ? undefined : name;
            pi.appendEntry(priorityType, {priority: priority ?? null});
            notify("AIR priority · " + (priority ?? "router default"));
        }});
    pi.registerCommand("air-cost", {description: "Show this session’s recorded AIR costs and unpriced requests",
        handler: async (_args, context) => context.ui.notify(recordedAirCosts(context.sessionManager.getEntries()), "info")});
    pi.registerCommand("air-status", {description: "Show this session’s latest AIR ticket",
        handler: async args => {
            const requests = currentRequests();
            const key = args.trim();
            const req = key ? [...requests, latest].find(r => matchesRequest(r, key)) : requests.at(-1) ?? latest;
            if (!req) return notify("No matching AIR request on this branch.");
            if (!req.ticket) {
                const status = req.restartWaiting && !req.signal.aborted ? restartWaitingLabel : req.text;
                return notify(requestKey(req) + " · " + status);
            }
            try {
                await inspect(req, req.branch.signal);
                if (req.branch === branch) notify(req.ticket + " · " + req.text);
            } catch (error) {
                if (req.branch === branch) notify(error.message, "warning");
            }
        }});
    pi.registerCommand("air-cancel", {description: "Cancel this branch’s active AIR request by ticket",
        handler: async args => {
            const requests = currentRequests();
            const key = args.trim();
            if (!key && requests.length > 1)
                return notify("Choose an active request with /air-cancel ID: " + requests.map(requestKey).join(", "));
            const req = key ? requests.find(r => matchesRequest(r, key)) : requests[0];
            if (!req) return notify("No matching active AIR request to cancel.");
            req.abort.abort();
            notify(snapshotText(requestKey(req), {State: "cancellation requested"}));
        }});
    await refresh();
}
