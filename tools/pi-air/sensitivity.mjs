import { createHash as sensitivityHash, randomUUID as sensitivityOperation } from "node:crypto";
import { constants as sensitivityFileFlags } from "node:fs";
import { open as openSensitivityFile } from "node:fs/promises";
import { request as requestSensitivityStatus } from "node:https";
import { Readable as SensitivityReadable } from "node:stream";
import { isAbsolute as isAbsoluteSensitivityPath } from "node:path";

const sensitivityReadEvent = "air:sensitivity:read:v1";
const sensitivityRefreshEvent = "air:sensitivity:refresh:v1";
const unknownSensitivity = Object.freeze({ sensitivity: "unknown" });
const sensitivityTimeout = 3000;
const sensitivityQueueLimit = 32;
const sensitivityGuardEntry = "air-sensitivity-required-v1";
const blockedInference = "Dependent AIR inference is blocked until this session has confirmed sensitivity and an enrolled inference transport.";
class SensitivityDiagnostic extends Error {}
const unknownStatus = "AIR sensitivity: unknown. No verified policy group binding or confirmed status is available for this Pi session.";
const sensitivityStatusLimit = 1024 * 1024;

async function readSensitivityFile(path, maximum, secret) {
    if (typeof path !== "string" || !isAbsoluteSensitivityPath(path) || typeof process.getuid !== "function")
        throw new Error("Invalid sensitivity file");
    const flags = sensitivityFileFlags.O_RDONLY | sensitivityFileFlags.O_NOFOLLOW | sensitivityFileFlags.O_NONBLOCK;
    const handle = await openSensitivityFile(path, flags);
    try {
        const stat = await handle.stat();
        const forbiddenMode = secret ? 0o077 : 0o022;
        if (!stat.isFile() || (stat.uid !== 0 && stat.uid !== process.getuid()) || (stat.mode & forbiddenMode) ||
            stat.size <= 0 || stat.size > maximum)
            throw new Error("Unprotected sensitivity file");
        const {buffer, bytesRead} = await handle.read({buffer: Buffer.alloc(stat.size + 1)});
        if (bytesRead !== stat.size) throw new Error("Sensitivity file changed during read");
        return new TextDecoder("utf-8", {fatal: true}).decode(buffer.subarray(0, bytesRead));
    } finally {
        await handle.close();
    }
}

async function resolveSensitivityBinding(path, session) {
    const data = JSON.parse(await readSensitivityFile(path, 32 * 1024, true));
    if (data?.version !== 1 || !Array.isArray(data.bindings) || data.bindings.length > 32) throw new Error("Invalid sensitivity binding table");
    const matches = data.bindings.filter(binding => binding?.sessionId === session.id && binding.sessionFile === session.file);
    if (!matches.length) return null;
    if (matches.length !== 1) throw new Error("Ambiguous sensitivity binding");
    const binding = matches[0];
    const url = new URL(binding.origin);
    if (url.protocol !== "https:" || url.href !== url.origin + "/" || typeof binding.group !== "string" ||
        !/^[a-f0-9]{32}$/.test(binding.group) || typeof binding.readProofFile !== "string" ||
        (binding.caFile !== undefined && !isAbsoluteSensitivityPath(binding.caFile)) ||
        (binding.inferenceProofFile !== undefined && !isAbsoluteSensitivityPath(binding.inferenceProofFile)))
        throw new Error("Invalid sensitivity binding");
    return {origin: url.origin, group: binding.group, proofPath: binding.readProofFile, escalationPath: binding.escalateProofFile, inferencePath: binding.inferenceProofFile, caPath: binding.caFile};
}

function requestScopedPolicy(binding, proof, ca, signal, {mutation, ticket} = {}) {
    return new Promise((resolve, reject) => {
        // A fresh direct TLS connection to the enrolled origin. HTTPS retains normal hostname and CA checks.
        const body = mutation && JSON.stringify(mutation);
        const path = mutation ? "/admin/policy/sensitivity" : ticket ? "/admin/tickets/" + ticket : "/admin/status";
        const request = requestSensitivityStatus(new URL(path, binding.origin), {
            method: mutation ? "POST" : "GET",
            agent: false, ca, rejectUnauthorized: true, signal,
            headers: {Authorization: `Bearer ${proof}`, "X-Inference-Policy-Group": binding.group,
                Accept: "application/json", "Cache-Control": "no-store",
                ...(mutation && {"Content-Type": "application/json", "Content-Length": Buffer.byteLength(body)})}
        }, response => {
            if (response.headers["content-type"]?.split(";")[0].trim() !== "application/json" ||
                Number(response.headers["content-length"]) > sensitivityStatusLimit) {
                response.destroy();
                reject(new Error("Scoped AIR status unavailable"));
                return;
            }
            async function readBody() {
                let length = 0;
                const chunks = [];
                for await (const part of response) {
                    length += part.length;
                    if (length > sensitivityStatusLimit) throw new Error("Scoped AIR status exceeds its limit");
                    chunks.push(part);
                }
                const data = JSON.parse(new TextDecoder("utf-8", {fatal: true}).decode(Buffer.concat(chunks, length)));
                if (response.statusCode !== 200) {
                    const failure = new Error("AIR did not acknowledge the policy operation");
                    failure.status = response.statusCode;
                    failure.policyCode = data?.error?.code;
                    throw failure;
                }
                return data;
            }
            void readBody().then(resolve, reject);
        });
        request.on("error", reject);
        request.end(body);
    });
}

async function readScopedProof(path) {
    try {
        const value = (await readSensitivityFile(path, 128, true)).trim();
        if (/^[A-Za-z0-9_-]{43}$/.test(value)) return value;
    } catch { /* Keep paths out of SDK errors. */ }
    throw new SensitivityDiagnostic("An enrolled AIR proof is unavailable. Ask the operator to verify the session binding.");
}

function policyScope(binding) {
    return sensitivityHash("sha256").update(JSON.stringify([binding.origin, binding.group])).digest("hex");
}

function scopedChat(binding, proof, ca, init, signal) {
    const allowed = ["x-inference-thread", "x-inference-priority", "x-inference-required-context"];
    const headers = Object.fromEntries([...init.headers].filter(([name]) => allowed.includes(name)));
    Object.assign(headers, {authorization: "Bearer " + proof, "x-inference-policy-group": binding.group,
        "content-type": "application/json", accept: "text/event-stream, application/json", "accept-encoding": "identity"});
    if (typeof init.body !== "string" || init.headers.has("X-Inference-Context"))
        throw new SensitivityDiagnostic("Protected AIR chat requires a JSON request without an unverified numeric context floor.");
    return new Promise((resolve, reject) => {
        const req = requestSensitivityStatus(new URL("/v1/chat/completions", binding.origin), {
            method: "POST", headers, ca, signal, agent: false, rejectUnauthorized: true,
        }, res => {
            if (res.statusCode >= 300 && res.statusCode < 400) {
                res.destroy();
                reject(new SensitivityDiagnostic("The bound AIR inference origin returned a redirect."));
                return;
            }
            // Keep backpressure and cancellation on the original response stream.
            const empty = res.statusCode === 204 || res.statusCode === 205;
            if (empty) res.resume();
            const response = new Response(empty ? null : SensitivityReadable.toWeb(res), {status: res.statusCode,
                headers: {"content-type": res.headers["content-type"] ?? "application/octet-stream"}});
            const id = res.headers["x-inference-ticket"];
            const ticket = response.ok && res.headers["x-air-cost-protocol"] === "usd-micro-v1" &&
                res.headers["x-inference-policy-group"] === binding.group &&
                typeof id === "string" && /^t[0-9a-f]{8,21}-[0-9a-f]{4}$/.test(id) ? id : undefined;
            resolve({response, ticket});
        });
        req.on("error", reject);
        req.end(init.body);
    });
}

export function attachSessionSensitivity(pi, bindingsPath = process.env.PI_AIR_SENSITIVITY_BINDINGS_FILE) {
    let active;
    function bind(_event, context) {
        clear();
        const file = context.sessionManager.getSessionFile();
        const id = context.sessionManager.getSessionId();
        const records = context.sessionManager.getEntries().filter(entry =>
            entry.type === "custom" && entry.customType === sensitivityGuardEntry);
        active = {id, file, lifetime: new AbortController(), waiting: [], reading: false, ui: context.ui,
            guarded: records.some(entry => entry.data?.required), pending: records.at(-1)?.data?.pending,
            confirmed: records.at(-1)?.data?.confirmed, transport: records.at(-1)?.data?.transport,
            ordinary: new AbortController()};
        context.ui.setStatus("air-sensitivity", active.guarded ? "AIR group: unknown · inference blocked" : "AIR group: unknown");
        if (bindingsPath && file) read({sessionId: id, reply() {}});
        pi.events.emit(sensitivityRefreshEvent, undefined);
    }
    function clear() {
        active?.lifetime.abort();
        active?.ordinary.abort();
        active?.ui.setStatus("air-sensitivity", undefined);
        active = undefined;
    }

    async function observe(session, signal) {
        try {
            if (!bindingsPath || !session.file) return unknownSensitivity;
            const binding = await resolveSensitivityBinding(bindingsPath, session);
            if (!binding || session !== active || signal.aborted) return unknownSensitivity;
            const scope = policyScope(binding);
            if (session.transport && session.transport !== scope) return unknownSensitivity;
            if (!session.transport) {
                session.transport = scope;
                session.ordinary.abort();
                remember(session);
            }
            const proof = await readScopedProof(binding.proofPath);
            const ca = binding.caPath === undefined ? undefined : await readSensitivityFile(binding.caPath, 64 * 1024, false);
            signal.throwIfAborted();
            const status = await requestScopedPolicy(binding, proof, ca, signal);
            const confirmed = status?.Policy?.Effective;
            if (confirmed?.AdmissionState !== "confirmed" || typeof confirmed.Sensitive !== "boolean" ||
                !Number.isSafeInteger(confirmed.Revision) || confirmed.Revision <= 0) return unknownSensitivity;
            const key = JSON.stringify(binding);
            if (key !== JSON.stringify(await resolveSensitivityBinding(bindingsPath, session)) || signal.aborted || session !== active)
                return unknownSensitivity;
            const prior = session.confirmation;
            if (prior?.key === key && (confirmed.Revision < prior.revision ||
                confirmed.Revision === prior.revision && confirmed.Sensitive !== prior.sensitive)) return unknownSensitivity;
            session.confirmation = {key, revision: confirmed.Revision, sensitive: confirmed.Sensitive,
                inference: Boolean(binding.inferencePath)};
            return Object.freeze({sensitivity: confirmed.Sensitive ? "sensitive" : "insensitive", revision: confirmed.Revision});
        } catch {
            return unknownSensitivity;
        }
    }

    async function readWaiting(session) {
        while (session === active && session.waiting.length) {
            // A later query needs its own observation. Start one fresh read for the callers
            // already waiting, then publish this batch before beginning the next one.
            const replies = session.waiting.splice(0);
            const signal = AbortSignal.any([session.lifetime.signal, AbortSignal.timeout(sensitivityTimeout)]);
            const result = await observe(session, signal);
            if (session === active) session.ui.setStatus("air-sensitivity", "AIR group: " + result.sensitivity +
                (session.guarded && (!session.confirmed || !session.confirmation?.inference || result.sensitivity !== "sensitive")
                    ? " · inference blocked" : session.confirmation?.inference ? " · protected route" : " · control only"));
            for (const reply of replies) reply(result);
        }
        for (const reply of session.waiting.splice(0)) reply(unknownSensitivity);
        session.reading = false;
    }

    function read(query) {
        if (typeof query?.reply !== "function") return;
        const session = active;
        const reply = result => {
            try { query.reply(session === active ? result : unknownSensitivity); }
            catch { /* A second extension owns its callback. */ }
        };
        if (!session || query.sessionId !== session.id || session.waiting.length >= sensitivityQueueLimit) {
            reply(unknownSensitivity);
            return;
        }
        session.waiting.push(reply);
        if (!session.reading) {
            session.reading = true;
            void readWaiting(session);
        }
    }
    pi.events.on(sensitivityReadEvent, read);
    const currentRead = session => new Promise(reply => read({sessionId: session.id, reply}));
    const sameSession = (session, context) => session && session === active &&
        session.id === context.sessionManager.getSessionId() && session.file === context.sessionManager.getSessionFile();
    function remember(session) {
        pi.appendEntry(sensitivityGuardEntry, {required: session.guarded, pending: session.pending,
            confirmed: session.confirmed, transport: session.transport});
    }
    function requireSensitive(session) {
        session.guarded = true;
        session.confirmed = undefined;
        session.ordinary.abort();
        remember(session);
        session.ui.setStatus("air-sensitivity", "AIR group: awaiting confirmation · inference blocked");
    }
    async function escalate(session, context) {
        if (!sameSession(session, context)) throw new SensitivityDiagnostic("The active Pi session changed. Check /sensitivity.");
        if (session.changing) return session.changing;
        requireSensitive(session);
        session.changing = change().finally(() => {
            session.changing = undefined;
            if (session === active) {
                pi.events.emit(sensitivityRefreshEvent, undefined);
                read({sessionId: session.id, reply() {}});
            }
        });
        return session.changing;

        async function change() {
            const signal = AbortSignal.any([session.lifetime.signal, AbortSignal.timeout(sensitivityTimeout * 3)]);
            const status = await currentRead(session);
            if (!sameSession(session, context)) throw new SensitivityDiagnostic("The active Pi session changed.");
            if (status.sensitivity === "unknown") throw new SensitivityDiagnostic(unknownStatus);
            const binding = await resolveSensitivityBinding(bindingsPath, session);
            const key = JSON.stringify(binding);
            if (!binding || session.confirmation?.key !== key) throw new SensitivityDiagnostic("The AIR binding changed. Check /sensitivity.");
            if (!binding.escalationPath || binding.escalationPath === binding.proofPath)
                throw new SensitivityDiagnostic("No separate escalation proof is enrolled for this Pi session. Ask the operator to bind its policy group.");
            const [readProof, proof, inferenceProof] = await Promise.all([readScopedProof(binding.proofPath),
                readScopedProof(binding.escalationPath), binding.inferencePath && readScopedProof(binding.inferencePath)]);
            if (proof === readProof || proof === inferenceProof || proof === process.env.AIR_API_KEY)
                throw new SensitivityDiagnostic("Escalation requires a proof distinct from the read and inference credentials.");
            const scope = policyScope(binding);
            if (session.transport && session.transport !== scope)
                throw new SensitivityDiagnostic("The AIR group changed. Ask the operator to reconcile the session binding.");
            session.transport = scope;
            const prior = session.pending;
            if (prior && prior.scope !== scope) throw new SensitivityDiagnostic("The AIR binding changed during an unresolved escalation. Ask the operator to reconcile the previous group.");
            if (!prior && status.sensitivity === "sensitive") {
                session.confirmed = {scope, revision: status.revision};
                remember(session);
                return "AIR already confirms this policy group is sensitive at revision " + status.revision + ".";
            }
            const ca = binding.caPath === undefined ? undefined : await readSensitivityFile(binding.caPath, 64 * 1024, false);
            if (!sameSession(session, context) || key !== JSON.stringify(await resolveSensitivityBinding(bindingsPath, session)))
                throw new SensitivityDiagnostic("The bound group or Pi session changed before escalation.");
            signal.throwIfAborted();
            const attempt = prior ?? {scope, operation: sensitivityOperation(), expectedRevision: status.revision};
            if (!prior) {
                session.pending = attempt;
                remember(session);
            }
            let outcome;
            try {
                outcome = await requestScopedPolicy(binding, proof, ca, signal,
                    {mutation: {operation: attempt.operation, expectedRevision: attempt.expectedRevision, sensitive: true}});
            } catch (error) {
                if (!sameSession(session, context)) throw new SensitivityDiagnostic("The active Pi session changed.");
                if (error.status === 409 && error.policyCode === "policy_revision_conflict") {
                    session.pending = undefined;
                    remember(session);
                    throw new SensitivityDiagnostic("The AIR policy revision changed. Check /sensitivity and request escalation again.");
                }
                if (error.status === 401 || error.status === 403)
                    throw new SensitivityDiagnostic("AIR refused escalation authority. Ask the operator to verify the group and separate proof.");
                throw new SensitivityDiagnostic("AIR did not confirm escalation. Retry /sensitivity on to reconcile the same operation.");
            }
            if (outcome?.Operation !== attempt.operation || outcome.Sensitive !== true || outcome.CurrentSensitive !== true ||
                outcome.Revision !== attempt.expectedRevision + 1 || !Number.isSafeInteger(outcome.CurrentRevision) ||
                outcome.CurrentRevision < outcome.Revision || !Number.isSafeInteger(outcome.PossibleExposures) || outcome.PossibleExposures < 0)
                throw new SensitivityDiagnostic("AIR returned an unmatched acknowledgment. Retry /sensitivity on to reconcile the same operation.");
            const verified = await currentRead(session);
            if (!sameSession(session, context) || session.confirmation?.key !== key || verified.sensitivity !== "sensitive" ||
                verified.revision < outcome.CurrentRevision) throw new SensitivityDiagnostic("AIR could not confirm current group sensitivity after the acknowledgment.");
            session.pending = undefined;
            session.confirmed = {scope, revision: verified.revision};
            remember(session);
            return "AIR confirmed sensitive at policy revision " + verified.revision + " for this session’s bound group." +
                (outcome.PossibleExposures ? " Earlier requests with possible exposure: " + outcome.PossibleExposures + "." : "");
        }
    }
    async function requestChange(context) {
        const session = active;
        try {
            const status = await escalate(session, context);
            if (!sameSession(session, context)) throw new SensitivityDiagnostic("The active Pi session changed.");
            const binding = await resolveSensitivityBinding(bindingsPath, session);
            if (!sameSession(session, context)) throw new SensitivityDiagnostic("The active Pi session changed.");
            return status + (binding?.inferencePath ? " AIR requests require the bound protected transport." :
                " This binding grants control only. " + blockedInference);
        } catch (error) {
            // File, TLS and OS errors can contain credential paths or deployment details.
            const reason = error instanceof SensitivityDiagnostic
                ? error.message : "AIR escalation is unavailable. Ask the operator to verify the binding and proof files.";
            throw new SensitivityDiagnostic(reason + " " + blockedInference);
        }
    }
    pi.registerTool({
        name: "set_thread_sensitivity", label: "Escalate AIR sensitivity",
        description: "Escalate this session’s AIR policy group before sensitive work. Dependent inference requires confirmed sensitivity and a protected AIR route.",
        parameters: {type: "object", properties: {sensitivity: {type: "string", enum: ["sensitive"]},
            reason: {type: "string"}}, required: ["sensitivity"], additionalProperties: false},
        async execute(_id, args, _signal, _update, context) {
            _signal?.throwIfAborted();
            if (args?.sensitivity !== "sensitive") throw new Error("Only escalation to sensitive is permitted.");
            return {content: [{type: "text", text: await requestChange(context)}], details: {}};
        }
    });
    pi.registerCommand("sensitivity", {
        description: "Show this session’s confirmed AIR group sensitivity or escalate it with on",
        handler: async (args, context) => {
            const session = active;
            const option = args.trim().toLowerCase();
            if (option === "on" || option === "sensitive") {
                try {
                    const message = await requestChange(context);
                    if (sameSession(session, context)) context.ui.notify(message, "info");
                } catch (error) {
                    if (sameSession(session, context)) context.ui.notify(error.message, "warning");
                }
                return;
            }
            if (option) {
                context.ui.notify(["off", "insensitive"].includes(option) ?
                    "Lowering sensitivity is unavailable here. It requires separate, externally verified human authority." :
                    "Use /sensitivity to read the group or /sensitivity on to escalate.", "warning");
                return;
            }
            if (!sameSession(session, context)) return context.ui.notify(unknownStatus, "warning");
            const result = await currentRead(session);
            if (!sameSession(session, context)) return;
            if (result.sensitivity === "unknown") return context.ui.notify(unknownStatus, "warning");
            context.ui.notify("AIR sensitivity: " + result.sensitivity + " (policy revision " + result.revision +
                "). Applies to the AIR policy group bound to this Pi session.", "info");
        },
    });
    pi.on("session_start", bind);
    pi.on("session_tree", bind);
    pi.on("session_shutdown", clear);
    // Pi can use a different provider in the same session. Cancel supported inputs and
    // summaries before they reach it. The payload hook also covers already-prepared turns.
    async function restricted() {
        const session = active;
        if (!session) return false;
        if (session.guarded || session.transport) return true;
        if (!bindingsPath || !session.file) return false;
        try { return Boolean(await resolveSensitivityBinding(bindingsPath, session)) || session !== active || session.guarded; }
        catch { return true; }
    }
    const wrongProvider = async context => context.model?.provider !== "air" && await restricted();
    const selectAir = "This Pi session requires the bound AIR provider. Select an AIR model to continue.";
    pi.on("input", async (_event, context) => {
        if (await wrongProvider(context)) {
            context.ui.notify(selectAir, "warning");
            return {action: "handled"};
        }
    });
    pi.on("session_before_compact", async (_event, context) => {
        if (await wrongProvider(context)) return {cancel: true};
    });
    pi.on("session_before_tree", async (event, context) => {
        if (event.preparation?.userWantsSummary && await wrongProvider(context)) return {cancel: true};
    });
    pi.on("cache_warming_decision", async () => {
        if (await restricted()) return {action: "stop"};
    });
    pi.on("before_provider_request", async (_event, context) => {
        if (await wrongProvider(context)) {
            context.abort();
            return {};
        }
    });
    // Capture the originating lifetime before the adapter yields. Recheck it at the only POST boundary.
    return authorizedInvocation => {
        const session = active;
        return async (input, init, ordinaryFetch) => {
            const current = () => {
                if (!session || session !== active || session.lifetime.signal.aborted)
                    throw new SensitivityDiagnostic("The Pi session changed before AIR inference.");
            };
            current();
            let binding;
            try {
                binding = bindingsPath && session.file ? await resolveSensitivityBinding(bindingsPath, session) : null;
            } catch {
                throw new SensitivityDiagnostic("Could not verify the Pi session binding. AIR inference was blocked.");
            }
            current();
            if (!binding?.inferencePath) {
                if (binding || session.guarded || session.transport || session.confirmation?.sensitive)
                    throw new SensitivityDiagnostic(blockedInference);
                const response = await ordinaryFetch(input, {...init, signal: AbortSignal.any(
                    [session.ordinary.signal, ...(init.signal ? [init.signal] : [])])});
                return {response};
            }
            if (!authorizedInvocation)
                throw new SensitivityDiagnostic("This auxiliary Pi session needs its own protected AIR binding.");
            const scope = policyScope(binding);
            if (session.transport && session.transport !== scope)
                throw new SensitivityDiagnostic("The session’s protected inference group changed. Ask the operator to verify the binding.");
            if (!session.transport) {
                session.transport = scope;
                session.ordinary.abort();
                remember(session);
            }
            const status = await currentRead(session);
            current();
            if (status.sensitivity === "unknown" || session.confirmation?.key !== JSON.stringify(binding) ||
                (session.guarded && (session.pending || session.confirmed?.scope !== scope || status.sensitivity !== "sensitive" ||
                    status.revision < session.confirmed.revision))) throw new SensitivityDiagnostic(blockedInference);
            const proofs = await Promise.all([binding.inferencePath, binding.proofPath, binding.escalationPath].map(
                path => path ? readScopedProof(path) : undefined));
            const [proof, readProof, escalationProof] = proofs;
            if (!/^[A-Za-z0-9_-]{43}$/.test(proof) || proof === readProof || proof === escalationProof || proof === process.env.AIR_API_KEY)
                throw new SensitivityDiagnostic("A distinct enrolled inference proof is required for this session.");
            let ca;
            try {
                ca = binding.caPath && await readSensitivityFile(binding.caPath, 64 * 1024, false);
                if (JSON.stringify(binding) !== JSON.stringify(await resolveSensitivityBinding(bindingsPath, session)))
                    throw new Error("Changed binding");
            } catch { throw new SensitivityDiagnostic("Could not revalidate the AIR binding before inference."); }
            current();
            if (session.guarded && (!session.confirmed || session.pending || status.sensitivity !== "sensitive"))
                throw new SensitivityDiagnostic(blockedInference);
            const signal = AbortSignal.any([session.lifetime.signal, ...(init.signal ? [init.signal] : [])]);
            try {
                const {response, ticket} = await scopedChat(binding, proof, ca, init, signal);
                const receipt = ticket && readProof !== escalationProof && readProof !== process.env.AIR_API_KEY
                    ? {ticket, read: readReceipt} : undefined;
                return {response, protected: true, receipt};

                async function readReceipt(lookup) {
                    const receiptSignal = AbortSignal.any([signal, lookup]);
                    const bindingKey = JSON.stringify(binding);
                    await verifyBinding();
                    const currentProof = await readScopedProof(binding.proofPath);
                    const currentCa = binding.caPath && await readSensitivityFile(binding.caPath, 64 * 1024, false);
                    if (currentProof !== readProof || currentCa !== ca) throw new Error("The protected AIR read credentials changed.");
                    await verifyBinding();
                    const state = await requestScopedPolicy(binding, currentProof, currentCa, receiptSignal, {ticket});
                    await verifyBinding();
                    return state;

                    async function verifyBinding() {
                        const latest = await resolveSensitivityBinding(bindingsPath, session);
                        receiptSignal.throwIfAborted();
                        if (session !== active || session.transport !== scope || JSON.stringify(latest) !== bindingKey)
                            throw new Error("The protected AIR ticket binding changed.");
                    }
                }
            } catch (error) {
                if (signal.aborted || error instanceof SensitivityDiagnostic) throw error;
                throw new SensitivityDiagnostic("The verified AIR inference origin is unavailable.");
            }
        };
    };
}
