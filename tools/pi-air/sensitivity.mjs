import { createHash as sensitivityHash, randomUUID as sensitivityOperation } from "node:crypto";
import { constants as sensitivityFileFlags } from "node:fs";
import { link as linkSensitivityFile, open as openSensitivityFile, unlink as unlinkSensitivityFile } from "node:fs/promises";
import { request as requestSensitivityStatus } from "node:https";
import { homedir as sensitivityHomeDirectory } from "node:os";
import { Readable as SensitivityReadable } from "node:stream";
import { dirname as sensitivityDirectory, isAbsolute as isAbsoluteSensitivityPath, join as joinSensitivityPath } from "node:path";
import { setTimeout as delaySensitivity } from "node:timers/promises";
import { captureWorkstationTerminal, findWorkstationApprovalClient, openWorkstationApprovalPopup, readWorkstationApprovalPin, workstationApprovalArgv } from "./workstation-approval.mjs";

const sensitivityReadEvent = "air:sensitivity:read:v1";
export const sensitivityRefreshEvent = "air:sensitivity:refresh:v1";
const unknownSensitivity = Object.freeze({ sensitivity: "unknown" });
const sensitivityTimeout = 3000;
const sensitivityQueueLimit = 32;
const approvalWatchInterval = 1000;
const approvalWatchDuration = 60_000;
const sensitivityGuardEntry = "air-sensitivity-required-v1";
const privateRouteHeader = "X-Air-Private-Route-Protocol";
const privateRouteVersion = "private-only-v1";
const blockedInference = "Dependent AIR inference is blocked until this session has confirmed sensitivity and an enrolled inference transport.";
class SensitivityDiagnostic extends Error {}
const unknownStatus = "AIR sensitivity: on for this Pi session. AIR has not confirmed the group policy.";
const sensitivityStatusLimit = 1024 * 1024;
const isPolicyStoreId = value => typeof value === "string" && /^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/.test(value);
const isSensitivityGroup = value => typeof value === "string" && /^[a-f0-9]{32}$/.test(value);
const terminalOff = /^\/(?:sensitive|sensitivity) +(off|insensitive)$/;

function isScopedCatalog(snapshot) {
    const name = value => typeof value === "string" && value.length !== 0;
    const arrayOf = (value, test) => Array.isArray(value) && value.every(test);
    const tokens = value => Number.isInteger(value) && value > 0;
    return name(snapshot?.Instance) && Number.isSafeInteger(snapshot.Generation) && snapshot.Generation > 0 &&
        typeof snapshot.DefaultModel === "string" && arrayOf(snapshot.Engines, engine =>
            name(engine?.Name) && arrayOf(engine.Models, row =>
                name(row?.Id) && arrayOf(row.Aliases, alias => typeof alias === "string") &&
                arrayOf(row.Profiles, profile => name(profile?.Name) && tokens(profile.MaxContext) && tokens(profile.MaxSlots)) &&
                (row.LogicalSelectors === undefined || arrayOf(row.LogicalSelectors, name)) &&
                (row.DefaultProfile == null || typeof row.DefaultProfile === "string") &&
                (row.ObservedContextWindow === undefined || tokens(row.ObservedContextWindow)) &&
                (row.ConfiguredContextWindow === undefined || tokens(row.ConfiguredContextWindow)) &&
                (row.ContextProtocol === undefined || name(row.ContextProtocol))));
}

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
    if (!isSensitivityGroup(binding.group)) throw new Error("Invalid sensitivity group");
    return parseSensitivityBinding(binding);
}

function parseSensitivityBinding(binding) {
    const url = new URL(binding.origin);
    if (url.protocol !== "https:" || url.href !== url.origin + "/" || !isAbsoluteSensitivityPath(binding.readProofFile) ||
        (binding.caFile !== undefined && !isAbsoluteSensitivityPath(binding.caFile)) ||
        (binding.lowerProofFile !== undefined && !isAbsoluteSensitivityPath(binding.lowerProofFile)) ||
        (binding.inferenceProofFile !== undefined && !isAbsoluteSensitivityPath(binding.inferenceProofFile)))
        throw new Error("Invalid sensitivity binding");
    return {origin: url.origin, group: binding.group, proofPath: binding.readProofFile, escalationPath: binding.escalateProofFile, loweringPath: binding.lowerProofFile, inferencePath: binding.inferenceProofFile, caPath: binding.caFile};
}

async function readSensitivityRoot(path) {
    const root = JSON.parse(await readSensitivityFile(path, 32 * 1024, true));
    if (root?.version !== 1 || !isPolicyStoreId(root.sessionId) || !isAbsoluteSensitivityPath(root.sessionDirectory) ||
        !isAbsoluteSensitivityPath(root.stateFile) || !isAbsoluteSensitivityPath(root.bootstrapProofFile) || root.group !== undefined)
        throw new Error("Invalid root sensitivity binding");
    return {id: root.sessionId, directory: root.sessionDirectory, statePath: root.stateFile,
        bootstrapPath: root.bootstrapProofFile, binding: parseSensitivityBinding(root)};
}

async function readSensitivityRootState(path) {
    try { return JSON.parse(await readSensitivityFile(path, 4096, true)); }
    catch (error) {
        if (error.code === "ENOENT") return null;
        throw error;
    }
}

async function saveSensitivityRootState(path, state) {
    const staged = path + "." + sensitivityOperation();
    const flags = sensitivityFileFlags.O_WRONLY | sensitivityFileFlags.O_CREAT | sensitivityFileFlags.O_EXCL;
    const handle = await openSensitivityFile(staged, flags, 0o600);
    try {
        try {
            await handle.writeFile(JSON.stringify(state));
            await handle.sync();
        } finally {
            await handle.close();
        }
        try { await linkSensitivityFile(staged, path); }
        catch (error) { if (error.code !== "EEXIST") throw error; }
    } finally {
        await unlinkSensitivityFile(staged);
    }
}

function requestScopedPolicy(binding, proof, ca, signal, {mutation, ticket, catalog, userLowering} = {}) {
    return new Promise((resolve, reject) => {
        // A fresh direct TLS connection to the enrolled origin. HTTPS retains normal hostname and CA checks.
        const body = mutation && JSON.stringify(mutation);
        const createRoot = binding.group === undefined;
        const approvalIntent = mutation?.sensitive === false;
        const path = createRoot ? "/admin/policy/root" :
            mutation ? "/admin/policy/sensitivity" + (userLowering ? "/lower" : approvalIntent ? "/intent" : "") :
            ticket ? "/admin/tickets/" + ticket : catalog ? "/admin/catalog" : "/admin/status";
        const expectedStatus = approvalIntent ? 202 : 200;
        const request = requestSensitivityStatus(new URL(path, binding.origin), {
            method: mutation || createRoot ? "POST" : "GET",
            agent: false, ca, rejectUnauthorized: true, signal,
            headers: {Authorization: `Bearer ${proof}`, ...(!createRoot && {"X-Inference-Policy-Group": binding.group}),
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
                if (response.statusCode !== expectedStatus) {
                    const failure = new Error("AIR did not acknowledge the policy operation");
                    failure.status = response.statusCode;
                    failure.policyCode = data?.error?.code;
                    throw failure;
                }
                if (createRoot && response.headers["x-inference-policy-group"] !== data?.Group)
                    throw new Error("Unmatched root sensitivity group");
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

async function readUserLoweringProof(binding) {
    const lower = await readScopedProof(binding.loweringPath);
    const other = await Promise.all([binding.proofPath, binding.escalationPath, binding.inferencePath]
        .filter(Boolean).map(readScopedProof));
    if (other.includes(lower) || lower === process.env.AIR_API_KEY)
        throw new SensitivityDiagnostic("The user command requires a distinct enrolled lowering proof.");
    return lower;
}

async function readPolicyChangeProof(binding) {
    if (!binding.escalationPath || binding.escalationPath === binding.proofPath)
        throw new SensitivityDiagnostic("No separate escalation proof is enrolled for this Pi session. Ask the operator to bind its policy group.");
    const [readProof, proof, inferenceProof] = await Promise.all([readScopedProof(binding.proofPath),
        readScopedProof(binding.escalationPath), binding.inferencePath && readScopedProof(binding.inferencePath)]);
    if (proof === readProof || proof === inferenceProof || proof === process.env.AIR_API_KEY)
        throw new SensitivityDiagnostic("Policy change requests require a proof distinct from the read and inference credentials.");
    return proof;
}

function policyScope(binding) {
    return sensitivityHash("sha256").update(JSON.stringify([binding.origin, binding.group])).digest("hex");
}

function conflictsWithPolicyObservation(previous, current) {
    return previous && (previous.scope !== current.scope || (previous.store && previous.store !== current.store) ||
        previous.revision > current.revision ||
        (previous.revision === current.revision && previous.sensitive !== current.sensitive));
}

function scopedChat(binding, proof, ca, init, signal, markProtectedDispatch) {
    const allowed = ["x-inference-thread", "x-inference-priority", "x-inference-required-context"];
    const headers = Object.fromEntries([...init.headers].filter(([name]) => allowed.includes(name)));
    Object.assign(headers, {authorization: "Bearer " + proof, "x-inference-policy-group": binding.group,
        "content-type": "application/json", accept: "text/event-stream, application/json", "accept-encoding": "identity"});
    if (typeof init.body !== "string" || init.headers.has("X-Inference-Context"))
        throw new SensitivityDiagnostic("Protected AIR chat requires a JSON request without an unverified numeric context floor.");
    const destination = new URL("/v1/chat/completions", binding.origin);
    signal.throwIfAborted();
    return new Promise((resolve, reject) => {
        // A transport failure after this point cannot establish whether AIR accepted the POST.
        markProtectedDispatch();
        const req = requestSensitivityStatus(destination, {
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
    const explicitBindings = bindingsPath !== undefined;
    const configHome = process.env.XDG_CONFIG_HOME;
    bindingsPath ??= joinSensitivityPath(configHome && isAbsoluteSensitivityPath(configHome) ? configHome :
        joinSensitivityPath(sensitivityHomeDirectory(), ".config"), "arboreal", "pi-sensitivity-bindings.json");
    const rootPath = process.env.PI_AIR_SENSITIVITY_ROOT_FILE;
    const rootRequired = rootPath !== undefined;
    let active;
    function bind(event, context) {
        clear();
        const file = context.sessionManager.getSessionFile();
        const id = context.sessionManager.getSessionId();
        const isGuard = entry => entry.type === "custom" && entry.customType === sensitivityGuardEntry;
        const allGuards = context.sessionManager.getEntries().filter(isGuard);
        // Protected store observations and bindings belong to the whole enrolled session.
        // Ordinary command records belong to the branch that supplied the transcript.
        const protectedHistory = allGuards.some(entry =>
            entry.data?.transport || entry.data?.observation || entry.data?.confirmed || entry.data?.pending);
        const records = protectedHistory ? allGuards : context.sessionManager.getBranch().filter(isGuard);
        const saved = records.at(-1)?.data;
        const local = saved?.sessionSetting;
        const validLocal = typeof local?.sensitive === "boolean" && Number.isSafeInteger(local.revision) && local.revision >= 1;
        const guarded = validLocal && !protectedHistory ? saved.required !== false || local.sensitive && !local.conservative :
            records.some(entry => entry.data?.required);
        active = {id, file, lifetime: new AbortController(), waiting: [], reading: false, ui: context.ui,
            guarded, protectedHistory, sessionSetting: validLocal ? local : {revision: 1, sensitive: guarded}, pending: saved?.pending,
            confirmed: saved?.confirmed, releasedAt: saved?.releasedAt, escalationEpoch: 0, transport: saved?.transport, loweringIntent: saved?.loweringIntent,
            observation: saved?.observation ?? (saved?.confirmed && {...saved.confirmed, sensitive: true}),
            ordinary: new AbortController()};
        const session = active;
        if (context.mode === "tui" && typeof context.ui.onTerminalInput === "function") {
            session.removeTerminalListener = context.ui.onTerminalInput(data => {
                session.terminalOff = undefined;
                if (data !== "\r" && data !== "\n" && data !== "\x1b[13u") return;
                const option = terminalOff.exec(context.ui.getEditorText().trim())?.[1];
                const terminal = option && captureWorkstationTerminal();
                if (!terminal) return;
                const entry = {option, terminal};
                session.terminalOff = entry;
                // Pi dispatches an editor submission in this event-loop turn. A later
                // programmatic command cannot reuse its terminal observation.
                setImmediate(() => { if (session.terminalOff === entry) session.terminalOff = undefined; });
            });
        }
        if (rootRequired && file) {
            const header = context.sessionManager.getHeader();
            const pristine = event.type === "session_start" && event.reason === "startup" && header && !header.parentSession &&
                context.sessionManager.getEntries().every(entry => entry.type === "model_change" ||
                    entry.type === "thinking_level_change" || entry.type === "session_info");
            active.root = prepareRoot(active, pristine).catch(() => ({failed: true}));
        }
        if (active.guarded || protectedHistory || rootRequired) context.ui.setStatus("air-sensitivity", "s: y");
        read({sessionId: id, reply() {}});
        pi.events.emit(sensitivityRefreshEvent, undefined);
        watchLowering(active);
    }
    function clear() {
        active?.removeTerminalListener?.();
        active?.lifetime.abort();
        active?.ordinary.abort();
        active?.ui.setStatus("air-sensitivity", undefined);
        active = undefined;
    }

    async function configuredBinding(session) {
        if (!session.file) return null;
        try { return await resolveSensitivityBinding(bindingsPath, session); }
        catch (error) {
            if (!explicitBindings && error.code === "ENOENT") return null;
            throw error;
        }
    }

    async function resolveBinding(session) {
        const existing = await configuredBinding(session);
        if (existing) return existing;
        if (!rootRequired) return null;
        const root = await session.root;
        if (!root || root.failed || root.key !== JSON.stringify(await readSensitivityRoot(rootPath)) ||
            root.state !== JSON.stringify(await readSensitivityRootState(root.statePath)))
            throw new Error("Could not verify the Pi root binding");
        return root.binding;
    }

    async function prepareRoot(session, pristine) {
        const root = await readSensitivityRoot(rootPath);
        if (root.id !== session.id || await configuredBinding(session)) return null;
        if (root.directory !== sensitivityDirectory(session.file)) throw new Error("Unmatched root session directory");
        const key = JSON.stringify(root);
        const manifest = sensitivityHash("sha256").update(key).digest("hex");
        let state = await readSensitivityRootState(root.statePath);
        if (!state) {
            if (!pristine) throw new Error("Root enrollment requires a fresh session");
            const {binding} = root;
            const paths = [root.bootstrapPath, binding.proofPath, binding.escalationPath, binding.inferencePath];
            const [proof, ...otherProofs] = await Promise.all(paths.map(path => path && readScopedProof(path)));
            if (otherProofs.includes(proof) || proof === process.env.AIR_API_KEY)
                throw new Error("Root enrollment requires a separate proof");
            const ca = binding.caPath === undefined ? undefined : await readSensitivityFile(binding.caPath, 64 * 1024, false);
            const signal = AbortSignal.any([session.lifetime.signal, AbortSignal.timeout(sensitivityTimeout)]);
            if (key !== JSON.stringify(await readSensitivityRoot(rootPath))) throw new Error("Root binding changed");
            signal.throwIfAborted();
            const result = await requestScopedPolicy(binding, proof, ca, signal);
            if (!isSensitivityGroup(result?.Group) || !isPolicyStoreId(result.PolicyStore) ||
                !Number.isSafeInteger(result.Revision) || result.Revision <= 0 || typeof result.Sensitive !== "boolean" ||
                result.AdmissionState !== "confirmed") throw new Error("Unconfirmed root policy");
            signal.throwIfAborted();
            await saveSensitivityRootState(root.statePath,
                {manifest, id: session.id, file: session.file, group: result.Group, store: result.PolicyStore,
                    revision: result.Revision, sensitive: result.Sensitive});
            state = await readSensitivityRootState(root.statePath);
        }
        if (state?.manifest !== manifest || state.id !== session.id || state.file !== session.file ||
            !isSensitivityGroup(state.group) || !isPolicyStoreId(state.store)) throw new Error("Unmatched root session binding");
        const binding = {...root.binding, group: state.group, store: state.store};
        if (state.revision !== undefined || state.sensitive !== undefined) {
            if (!Number.isSafeInteger(state.revision) || state.revision <= 0 || typeof state.sensitive !== "boolean")
                throw new Error("Invalid saved root observation");
            binding.initialObservation = {scope: policyScope(binding), store: state.store,
                revision: state.revision, sensitive: state.sensitive};
        }
        return {key, statePath: root.statePath, state: JSON.stringify(state),
            binding};
    }

    function isOrdinary(session, binding) {
        return !binding && !rootRequired && !session.protectedHistory && !session.transport && !session.confirmed && !session.pending &&
            !session.observation && !session.loweringIntent;
    }
    function sessionSensitivity(session, sensitive = session.guarded) {
        if (session.sessionSetting.sensitive !== sensitive) {
            const revision = session.sessionSetting.revision + 1;
            if (!Number.isSafeInteger(revision)) throw new Error("Pi session sensitivity revision exhausted");
            session.sessionSetting = {revision, sensitive, ...(sensitive && !session.guarded && {conservative: true})};
            remember(session);
        }
        return Object.freeze({sensitivity: sensitive ? "sensitive" : "insensitive", scope: "session",
            revision: session.sessionSetting.revision});
    }
    function ordinaryStatus(session) {
        return "AIR sensitivity: " + (session.guarded ? "on" : "off") + " for this Pi session." +
            (session.guarded ? " AIR can use trusted routes only." : "");
    }
    async function observe(session, signal) {
        try {
            const binding = await resolveBinding(session);
            if (session !== active || signal.aborted) return unknownSensitivity;
            if (isOrdinary(session, binding)) return sessionSensitivity(session);
            if (!binding) return unknownSensitivity;
            const scope = policyScope(binding);
            if (session.transport && session.transport !== scope) return unknownSensitivity;
            if (!session.transport) {
                session.ui.setStatus("air-sensitivity", "s: y");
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
            const store = confirmed.PolicyStore;
            const pinned = session.confirmed;
            const previous = session.observation;
            const observation = {scope, store, revision: confirmed.Revision, sensitive: confirmed.Sensitive};
            if ((store === undefined ? (binding.inferencePath || binding.escalationPath) : !isPolicyStoreId(store)) ||
                (binding.store && binding.store !== store) || (session.pending?.store && session.pending.store !== store) ||
                conflictsWithPolicyObservation(binding.initialObservation, observation) ||
                conflictsWithPolicyObservation(previous, observation)) return unknownSensitivity;
            const key = JSON.stringify(binding);
            if (key !== JSON.stringify(await resolveBinding(session)) || signal.aborted || session !== active)
                return unknownSensitivity;
            if (!previous || previous.revision !== observation.revision || previous.store !== observation.store) {
                remember(session, observation);
                session.observation = observation;
            }
            session.confirmation = {key, store, revision: confirmed.Revision, sensitive: confirmed.Sensitive,
                inference: Boolean(binding.inferencePath)};
            const intent = session.loweringIntent;
            const release = session.releasedAt;
            if (session.guarded && !session.pending && !session.changing && !confirmed.Sensitive && store &&
                ((release?.scope === scope && release.store === store && confirmed.Revision >= release.revision) ||
                (!intent?.supersededByOn && intent?.scope === scope && store === intent.store && confirmed.Revision > intent.expectedRevision &&
                (!pinned || (pinned.scope === scope && confirmed.Revision > pinned.revision))))) {
                session.guarded = false;
            }
            if (!session.lowering && intent?.direct && intent.awaitingReceipt && !confirmed.Sensitive && intent.scope === scope &&
                intent.store === store && confirmed.Revision > intent.expectedRevision) {
                session.loweringIntent = {...intent, awaitingReceipt: false};
                remember(session);
            }
            return Object.freeze({sensitivity: confirmed.Sensitive ? "sensitive" : "insensitive", revision: confirmed.Revision});
        } catch {
            return unknownSensitivity;
        }
    }

    function effectiveSensitivity(session, result) {
        const scoped = result.scope !== "session" || session.transport || session.protectedHistory || rootRequired;
        if (!scoped) return sessionSensitivity(session);
        if (result.sensitivity === "unknown" || session.guarded && (session.changing || session.pending ||
            result.sensitivity === "insensitive" || session.loweringIntent?.supersededByOn))
            return sessionSensitivity(session, true);
        return result;
    }

    async function readWaiting(session) {
        while (session === active && session.waiting.length) {
            // A later query needs its own observation. Start one fresh read for the callers
            // already waiting, then publish this batch before beginning the next one.
            const replies = session.waiting.splice(0);
            const signal = AbortSignal.any([session.lifetime.signal, AbortSignal.timeout(sensitivityTimeout)]);
            const result = await observe(session, signal);
            if (session === active) session.ui.setStatus("air-sensitivity",
                effectiveSensitivity(session, result).sensitivity === "sensitive" ? "s: y" : "s: n");
            for (const reply of replies) reply(result);
        }
        for (const reply of session.waiting.splice(0)) reply(unknownSensitivity);
        session.reading = false;
        if (session.approvalRefresh) announceApprovalAfterReads(session);
    }

    function read(query, peer = false) {
        if (typeof query?.reply !== "function") return;
        const session = active;
        const reply = result => {
            try {
                if (!session || session !== active || query.sessionId !== session.id) query.reply(unknownSensitivity);
                else query.reply(peer ? effectiveSensitivity(session, result) : result);
            }
            catch { /* A second extension owns its callback. */ }
        };
        if (!session || query.sessionId !== session.id || session.waiting.length >= sensitivityQueueLimit) {
            reply(unknownSensitivity);
            return;
        }
        if (peer && session.guarded && (session.pending || session.changing) &&
            (session.transport || session.protectedHistory || rootRequired)) {
            reply(unknownSensitivity);
            return;
        }
        session.waiting.push(reply);
        if (!session.reading) {
            session.reading = true;
            void readWaiting(session);
        }
    }
    pi.events.on(sensitivityReadEvent, query => read(query, true));
    const currentRead = session => new Promise(reply => read({sessionId: session.id, reply}));
    const sameSession = (session, context) => session && session === active &&
        session.id === context.sessionManager.getSessionId() && session.file === context.sessionManager.getSessionFile();
    function remember(session, observation = session.observation) {
        pi.appendEntry(sensitivityGuardEntry, {required: session.guarded, sessionSetting: session.sessionSetting, pending: session.pending,
            confirmed: session.confirmed, releasedAt: session.releasedAt, transport: session.transport, loweringIntent: session.loweringIntent, observation});
    }
    function requireSensitive(session) {
        session.guarded = true;
        session.confirmed = undefined;
        session.releasedAt = undefined;
        session.escalationEpoch++;
        if (session.loweringIntent) session.loweringIntent = {...session.loweringIntent, supersededByOn: true};
        session.ordinary.abort();
        session.ordinary = new AbortController();
        remember(session);
        session.ui.setStatus("air-sensitivity", "s: y");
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
        pi.events.emit(sensitivityRefreshEvent, undefined);
        return session.changing;

        async function change() {
            const signal = AbortSignal.any([session.lifetime.signal, AbortSignal.timeout(sensitivityTimeout * 3)]);
            const status = await currentRead(session);
            if (!sameSession(session, context)) throw new SensitivityDiagnostic("The active Pi session changed.");
            if (status.sensitivity === "unknown") throw new SensitivityDiagnostic(unknownStatus);
            const binding = await resolveBinding(session);
            if (isOrdinary(session, binding)) return ordinaryStatus(session);
            const key = JSON.stringify(binding);
            if (!binding || session.confirmation?.key !== key) throw new SensitivityDiagnostic("The AIR binding changed. Check /sensitivity.");
            const store = session.confirmation.store;
            const prior = session.pending;
            if (prior && !prior.store)
                throw new SensitivityDiagnostic("The unresolved escalation predates policy store identification. Ask the operator to reconcile it.");
            if (!isPolicyStoreId(store))
                throw new SensitivityDiagnostic("AIR did not identify the confirmed policy store. Ask the operator to update the bound listener.");
            const proof = await readPolicyChangeProof(binding);
            const scope = policyScope(binding);
            if (prior && (prior.scope !== scope || prior.store !== store))
                throw new SensitivityDiagnostic("The AIR group or policy store changed during an unresolved escalation. Ask the operator to reconcile it.");
            const ca = binding.caPath === undefined ? undefined : await readSensitivityFile(binding.caPath, 64 * 1024, false);
            if (key !== JSON.stringify(await resolveBinding(session)) || !sameSession(session, context) ||
                session.confirmation?.key !== key || session.confirmation?.revision !== status.revision ||
                session.confirmation?.store !== store)
                throw new SensitivityDiagnostic("The bound policy or Pi session changed before escalation.");
            signal.throwIfAborted();
            const lowering = session.loweringIntent;
            if (session.lowering || lowering && (lowering.scope !== scope || lowering.store !== store ||
                status.revision <= lowering.expectedRevision))
                throw new SensitivityDiagnostic("An earlier off command could still commit. Inference is blocked. Retry on after its revision changes. If receipt was lost, use /sensitive off to reconcile that command first.");
            session.loweringIntent = undefined;
            if (!prior && status.sensitivity === "sensitive") {
                session.confirmed = {scope, store, revision: status.revision};
                remember(session);
                return "AIR already confirms this policy group is sensitive at revision " + status.revision + ".";
            }
            const attempt = prior ?? {scope, store, operation: sensitivityOperation(), expectedRevision: status.revision};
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
            if (!sameSession(session, context) || session.confirmation?.key !== key || session.confirmation?.store !== store ||
                verified.sensitivity !== "sensitive" ||
                verified.revision < outcome.CurrentRevision) throw new SensitivityDiagnostic("AIR could not confirm current group sensitivity after the acknowledgment.");
            session.pending = undefined;
            session.confirmed = {scope, store, revision: verified.revision};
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
            const binding = await resolveBinding(session);
            if (!sameSession(session, context)) throw new SensitivityDiagnostic("The active Pi session changed.");
            if (isOrdinary(session, binding)) return ordinaryStatus(session);
            return status + (binding?.inferencePath ? " AIR requests require the bound protected transport." :
                " This binding grants control only. " + blockedInference);
        } catch (error) {
            // File, TLS and OS errors can contain credential paths or deployment details.
            const reason = error instanceof SensitivityDiagnostic
                ? error.message : "AIR escalation is unavailable. Ask the operator to verify the binding and proof files.";
            throw new SensitivityDiagnostic(reason + " " + blockedInference);
        }
    }
    async function requestLowering(session, context, status) {
        if (session.lowering) return session.lowering;
        session.lowering = propose().finally(() => { session.lowering = undefined; });
        return session.lowering;

        async function propose() {
            const epoch = session.escalationEpoch;
            const signal = AbortSignal.any([session.lifetime.signal, AbortSignal.timeout(sensitivityTimeout)]);
            const binding = await resolveBinding(session);
            const key = JSON.stringify(binding);
            if (!binding || session.confirmation?.key !== key)
                throw new SensitivityDiagnostic("The AIR binding changed. Check /sensitive.");
            const store = session.confirmation.store;
            if (!isPolicyStoreId(store))
                throw new SensitivityDiagnostic("AIR did not identify the confirmed policy store. Ask the operator to verify the bound listener supports human approval.");
            const direct = Boolean(binding.loweringPath);
            const proof = direct ? await readUserLoweringProof(binding) : await readPolicyChangeProof(binding);
            const ca = binding.caPath === undefined ? undefined : await readSensitivityFile(binding.caPath, 64 * 1024, false);
            if (key !== JSON.stringify(await resolveBinding(session)) ||
                !sameSession(session, context) || session.changing || session.pending || session.escalationEpoch !== epoch ||
                session.confirmation?.key !== key || session.confirmation?.revision !== status.revision ||
                session.confirmation?.store !== store || session.confirmation?.sensitive !== true)
                throw new SensitivityDiagnostic("The AIR policy or Pi session changed before submission. Check /sensitive.");
            signal.throwIfAborted();
            const scope = policyScope(binding);
            let intent = session.loweringIntent;
            if (direct && intent?.direct && intent.awaitingReceipt &&
                (intent.scope !== scope || intent.store !== store || intent.expectedRevision !== status.revision)) {
                session.loweringIntent = undefined;
                remember(session);
                throw new SensitivityDiagnostic("The group or revision changed after an unconfirmed command. Check /sensitive before requesting off at the new revision.");
            }
            if (intent?.scope !== scope || intent.store !== store || intent.expectedRevision !== status.revision || Boolean(intent.direct) !== direct) {
                intent = {scope, store, operation: sensitivityOperation(), expectedRevision: status.revision,
                    ...(direct && {direct: true, awaitingReceipt: true})};
                session.loweringIntent = intent;
                remember(session);
            }
            if (intent.supersededByOn) {
                intent = {...intent, supersededByOn: false};
                session.loweringIntent = intent;
                remember(session);
            }
            let receipt;
            try {
                receipt = await requestScopedPolicy(binding, proof, ca, signal,
                    {userLowering: direct, mutation: {operation: intent.operation, expectedRevision: intent.expectedRevision, sensitive: false}});
            } catch (error) {
                if (error.status === 401 || error.status === 403)
                    throw new SensitivityDiagnostic(direct ? "AIR refused user lowering authority. Check the enrolled user proof." :
                        "AIR refused the request for human approval. Ask the operator to verify the approval enrollment.");
                if (error.status === 409)
                    throw new SensitivityDiagnostic("AIR refused the request at this revision. Check /sensitive and try again.");
                throw new SensitivityDiagnostic("AIR did not confirm receipt of the request. Retry /sensitive off to reconcile it.");
            }
            if (receipt?.Operation !== intent.operation || receipt.Group !== binding.group ||
                receipt.ExpectedRevision !== intent.expectedRevision || receipt.Sensitive !== false ||
                receipt.PolicyStore !== store)
                throw new SensitivityDiagnostic("AIR returned an unmatched approval receipt. Retry /sensitive off to reconcile it.");
            if (!sameSession(session, context) || session.loweringIntent !== intent)
                throw new SensitivityDiagnostic("The active Pi session or policy request changed.");
            if (!(intent.watchUntil > Date.now())) {
                session.loweringIntent = {...intent, ...(direct && {awaitingReceipt: false}), watchUntil: Date.now() + approvalWatchDuration};
                remember(session);
            }
            watchLowering(session);
            return {binding, key, intent: session.loweringIntent, direct};
        }
    }

    async function offerWorkstationApproval(session, context, accepted, terminal) {
        const {binding, key, intent} = accepted;
        if (!sameSession(session, context) || session.approvalCheck === intent.operation) return;
        session.approvalCheck = intent.operation;
        const current = () => sameSession(session, context) && session.loweringIntent === intent &&
            !session.changing && !session.pending && session.confirmation?.key === key &&
            session.confirmation.store === intent.store && session.confirmation.revision === intent.expectedRevision &&
            session.confirmation.sensitive === true;
        try {
            const argv = workstationApprovalArgv(intent.store, binding.group, intent.expectedRevision, intent.operation);
            const manual = () => context.ui.notify("Run this command in a terminal to approve the exact AIR request.\n" + argv.join(" "), "info");
            const checked = await currentRead(session);
            if (!current() || checked.sensitivity !== "sensitive" || checked.revision !== intent.expectedRevision) return;
            const pin = await readWorkstationApprovalPin(binding, intent.store);
            if (!current()) return;
            if (!terminal || !pin || intent.popupOffered) return manual();
            const signal = session.lifetime.signal;
            let target;
            try { target = await findWorkstationApprovalClient(terminal, signal); }
            catch { /* A detached, unavailable or ambiguous terminal uses the manual command. */ }
            if (!current()) return;
            if (!target) return manual();

            const latest = await currentRead(session);
            if (!current() || latest.sensitivity !== "sensitive" || latest.revision !== intent.expectedRevision) return;
            if (key !== JSON.stringify(await resolveBinding(session)) || !current()) return;
            if (pin !== await readWorkstationApprovalPin(binding, intent.store) || !current()) return;
            if (JSON.stringify(terminal) !== JSON.stringify(captureWorkstationTerminal())) return manual();
            let sameClient;
            try { sameClient = JSON.stringify(target) === JSON.stringify(await findWorkstationApprovalClient(terminal, signal)); }
            catch { /* The terminal could have detached since the first lookup. */ }
            if (!current()) return;
            if (!sameClient || intent.popupOffered) return manual();
            intent.popupOffered = true;
            remember(session);
            context.ui.notify("Opening OS approval for AIR store " + intent.store + ", group " + binding.group +
                ", revision " + intent.expectedRevision + ", operation " + intent.operation + ".", "info");
            try { await openWorkstationApprovalPopup(terminal, target, argv, signal); }
            catch { if (current()) manual(); }
            // AIR's authenticated status watch owns the result even if the OS command succeeded.
        } catch {
            if (current()) context.ui.notify("The workstation approval configuration could not be verified for this AIR request.", "warning");
        } finally {
            if (session.approvalCheck === intent.operation) session.approvalCheck = undefined;
        }
    }

    function announceApprovalAfterReads(session) {
        session.approvalRefresh = true;
        // Let callbacks from the current read finish before changing the peer's generation.
        setImmediate(() => {
            if (session !== active || session.reading || !session.approvalRefresh) return;
            session.approvalRefresh = false;
            pi.events.emit(sensitivityRefreshEvent, undefined);
        });
    }

    function watchLowering(session) {
        const intent = session.loweringIntent;
        const remaining = intent?.watchUntil - Date.now();
        if (session.watchingLowering || !(remaining > 0)) return;
        const signal = AbortSignal.any([session.lifetime.signal,
            AbortSignal.timeout(Math.min(remaining, approvalWatchDuration))]);
        session.watchingLowering = true;
        void watch().catch(() => {}).finally(() => {
            session.watchingLowering = false;
            if (session === active && session.loweringIntent !== intent) watchLowering(session);
        });

        async function watch() {
            while (session === active && session.loweringIntent === intent) {
                await delaySensitivity(approvalWatchInterval, undefined, {signal, ref: false});
                if (session !== active || session.loweringIntent !== intent) return;
                const result = await currentRead(session);
                if (signal.aborted || session !== active || session.loweringIntent !== intent) return;
                const observed = session.observation;
                if (observed?.scope === intent.scope && observed.store === intent.store && result.revision > intent.expectedRevision) {
                    if (result.sensitivity === "insensitive") announceApprovalAfterReads(session);
                    return;
                }
            }
        }
    }
    pi.registerTool({
        name: "set_thread_sensitivity", label: "Escalate AIR sensitivity",
        description: "Require trusted AIR inference before sensitive work. Protected sessions require confirmed group sensitivity.",
        parameters: {type: "object", properties: {sensitivity: {type: "string", enum: ["sensitive"]},
            reason: {type: "string"}}, required: ["sensitivity"], additionalProperties: false},
        async execute(_id, args, _signal, _update, context) {
            _signal?.throwIfAborted();
            if (args?.sensitivity !== "sensitive") throw new Error("Only escalation to sensitive is permitted.");
            return {content: [{type: "text", text: await requestChange(context)}], details: {}};
        }
    });
    const sensitivityCommand = {
        description: "Read this session’s AIR group sensitivity or request on or off",
        handler: async (args, context) => {
            const session = active;
            const option = args.trim().toLowerCase();
            const terminalEntry = session?.terminalOff;
            if (session) session.terminalOff = undefined;
            const terminal = context.mode === "tui" && terminalEntry?.option === option ? terminalEntry.terminal : null;
            if (option === "on" || option === "sensitive") {
                try {
                    const message = await requestChange(context);
                    if (sameSession(session, context)) context.ui.notify(message, "info");
                } catch (error) {
                    if (sameSession(session, context)) context.ui.notify(error.message, "warning");
                }
                return;
            }
            const escalationEpoch = session?.escalationEpoch;
            const off = option === "off" || option === "insensitive";
            if (option && !off)
                return context.ui.notify("Use /sensitive to read the group, or /sensitive on or /sensitive off.", "warning");
            if (!sameSession(session, context)) return context.ui.notify(unknownStatus, "warning");
            const result = await currentRead(session);
            if (!sameSession(session, context)) return;
            if (result.sensitivity === "unknown") return context.ui.notify(unknownStatus, "warning");
            if (!off && result.scope !== "session" && effectiveSensitivity(session, result).scope === "session")
                return context.ui.notify("AIR sensitivity: on for this Pi session. A protected sensitivity requirement is unresolved.", "warning");
            if (result.scope === "session") {
                if (off) {
                    let binding;
                    try { binding = await resolveBinding(session); }
                    catch { return context.ui.notify(unknownStatus, "warning"); }
                    if (!sameSession(session, context) || !isOrdinary(session, binding) || session.changing)
                        return context.ui.notify("The AIR session or its binding changed. Check /sensitive.", "warning");
                    if (session.guarded) {
                        session.guarded = false;
                        session.ordinary.abort();
                        session.ordinary = new AbortController();
                        sessionSensitivity(session);
                    }
                    session.ui.setStatus("air-sensitivity", session.guarded ? "s: y" : "s: n");
                    pi.events.emit(sensitivityRefreshEvent, undefined);
                }
                return context.ui.notify(ordinaryStatus(session), "info");
            }
            const status = "AIR sensitivity: " + (result.sensitivity === "sensitive" ? "on" : "off") + " (policy revision " + result.revision +
                "). Applies to the AIR policy group bound to this Pi session.";
            if (!off) {
                context.ui.notify(status, "info");
                if (result.sensitivity === "insensitive" && session.loweringIntent && !session.guarded)
                    pi.events.emit(sensitivityRefreshEvent, undefined);
                return;
            }
            if (session.changing || session.pending || escalationEpoch !== session.escalationEpoch)
                return context.ui.notify("AIR sensitivity: on for this Pi session. An escalation is unresolved. Retry /sensitive on. " + blockedInference, "warning");
            if (result.sensitivity === "sensitive") {
                try {
                    const accepted = await requestLowering(session, context, result);
                    if (accepted.direct && sameSession(session, context)) {
                        const until = Date.now() + sensitivityTimeout * 2;
                        let updated;
                        do {
                            updated = await currentRead(session);
                            if (!sameSession(session, context)) return;
                            if (session.confirmation?.key !== accepted.key || session.confirmation.store !== accepted.intent.store ||
                                updated.sensitivity !== "sensitive" || updated.revision !== accepted.intent.expectedRevision) break;
                            await delaySensitivity(150, undefined, {signal: session.lifetime.signal});
                        } while (Date.now() < until);
                        if (session.confirmation?.key === accepted.key && session.confirmation.store === accepted.intent.store &&
                            updated.sensitivity === "insensitive" && updated.revision > accepted.intent.expectedRevision) {
                            context.ui.notify("AIR confirmed off at policy revision " + updated.revision + ".", "info");
                            pi.events.emit(sensitivityRefreshEvent, undefined);
                        } else {
                            context.ui.notify("AIR accepted the user command. Waiting for the confirmed policy revision.", "info");
                        }
                    } else if (sameSession(session, context)) {
                        context.ui.notify(status + " AIR accepted the request for separate human approval. Use /sensitive to check the confirmed policy.", "info");
                        void offerWorkstationApproval(session, context, accepted, terminal);
                    }
                } catch (error) {
                    const message = error instanceof SensitivityDiagnostic ? error.message : "AIR could not submit the request for human approval.";
                    if (sameSession(session, context)) context.ui.notify(status + " " + message, "warning");
                }
                return;
            }
            const previouslyGuarded = session.guarded;
            if (previouslyGuarded) {
                const confirmation = session.confirmation;
                let binding;
                try { binding = await resolveBinding(session); } catch { /* A missing binding keeps the guard. */ }
                if (!sameSession(session, context) || !binding || confirmation !== session.confirmation ||
                    confirmation?.key !== JSON.stringify(binding) || !isPolicyStoreId(confirmation.store) ||
                    confirmation.sensitive !== false || confirmation.revision !== result.revision ||
                    session.changing || session.pending || escalationEpoch !== session.escalationEpoch)
                    return context.ui.notify(unknownStatus, "warning");
                session.releasedAt = {scope: policyScope(binding), store: confirmation.store, revision: result.revision};
                session.guarded = false;
                remember(session);
                session.ui.setStatus("air-sensitivity", "s: n");
            }
            const controlOnly = previouslyGuarded && !session.confirmation?.inference;
            context.ui.notify(status + " Already off." + (controlOnly ? " " + blockedInference : ""),
                controlOnly ? "warning" : "info");
            pi.events.emit(sensitivityRefreshEvent, undefined);
        },
    };
    pi.registerCommand("sensitive", sensitivityCommand);
    pi.registerCommand("sensitivity", sensitivityCommand);
    pi.on("session_start", bind);
    pi.on("session_tree", bind);
    pi.on("session_shutdown", clear);
    // Pi can use a different provider in the same session. Cancel supported inputs and
    // summaries before they reach it. The payload hook also covers already-prepared turns.
    async function restricted() {
        const session = active;
        if (!session) return false;
        if (session.guarded || session.transport || session.protectedHistory) return true;
        if (!session.file) return rootRequired;
        try { return Boolean(await resolveBinding(session)) || session !== active || session.guarded; }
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
    async function readCatalog(requestSignal, onScoped, onPrivate) {
        const session = active;
        if (!session) return undefined;
        const binding = await resolveBinding(session);
        const signal = AbortSignal.any([requestSignal, session.lifetime.signal]);
        signal.throwIfAborted();
        if (!binding) {
            if (!isOrdinary(session, binding)) throw new Error("AIR catalog scope is unavailable");
            if (session.guarded) onPrivate();
            return undefined;
        }
        const scope = policyScope(binding);
        onScoped();
        if (session.transport && session.transport !== scope) throw new Error("AIR catalog scope is unavailable");
        if (!session.transport) {
            session.transport = scope;
            session.ordinary.abort();
            remember(session);
        }
        const key = JSON.stringify(binding);
        const ca = binding.caPath && await readSensitivityFile(binding.caPath, 64 * 1024, false);
        const [proof, inference, escalation] = await Promise.all([
            readScopedProof(binding.proofPath), binding.inferencePath && readScopedProof(binding.inferencePath),
            binding.escalationPath && readScopedProof(binding.escalationPath),
        ]);
        if (proof === inference || proof === escalation || proof === process.env.AIR_API_KEY ||
            key !== JSON.stringify(await resolveBinding(session)))
            throw new Error("AIR catalog scope is unavailable");
        signal.throwIfAborted();
        const reply = await requestScopedPolicy(binding, proof, ca, signal, {catalog: true});
        if (!isScopedCatalog(reply)) throw new Error("Invalid scoped AIR catalog");
        if (key !== JSON.stringify(await resolveBinding(session)) || proof !== await readScopedProof(binding.proofPath) ||
            ca !== (binding.caPath && await readSensitivityFile(binding.caPath, 64 * 1024, false)))
            throw new Error("AIR catalog scope changed");
        signal.throwIfAborted();
        return reply;
    }
    // Capture the originating lifetime before the adapter yields. Recheck it at dispatch.
    function captureInference(authorizedInvocation) {
        const session = active;
        const ordinary = session?.ordinary;
        const privateOnly = session?.guarded;
        return async (input, init, ordinaryFetch, markProtectedDispatch, ordinaryDispatch) => {
            const restart = ordinaryDispatch?.restart;
            const current = () => {
                if (!session || session !== active || session.lifetime.signal.aborted)
                    throw new SensitivityDiagnostic("The Pi session changed before AIR inference.");
            };
            current();
            let binding;
            try {
                binding = await readBinding();
            } catch {
                restart?.check();
                throw new SensitivityDiagnostic("Could not verify the Pi session binding. AIR inference was blocked.");
            }
            current();
            if (!binding?.inferencePath) {
                if (!isOrdinary(session, binding) || session.confirmation?.sensitive)
                    throw new SensitivityDiagnostic(blockedInference);
                const signal = AbortSignal.any([session.lifetime.signal, ordinary.signal, ...(init.signal ? [init.signal] : [])]);
                signal.throwIfAborted();
                const prepareSignal = restart?.signal ?? signal;
                const local = {privateOnly, signal};
                if (privateOnly) {
                    const privateUrl = String(input) + "/private";
                    const headers = new Headers();
                    const auth = init.headers.get("authorization");
                    if (auth) headers.set("authorization", auth);
                    const preflight = await fetch(privateUrl, {method: "OPTIONS", headers, redirect: "error", cache: "no-store",
                        signal: AbortSignal.any([prepareSignal, AbortSignal.timeout(sensitivityTimeout)])});
                    const supported = preflight.status === 204 && preflight.headers.get(privateRouteHeader) === privateRouteVersion;
                    await preflight.body?.cancel();
                    if (!supported) throw new SensitivityDiagnostic("This AIR listener does not confirm trusted-only routing.");
                    signal.throwIfAborted();
                    if (ordinaryDispatch?.prepare) await prepareLocalDispatch();
                    beforePost();
                    return {local, response: await fetch(privateUrl, {...init, signal, redirect: "error"})};
                }
                if (ordinaryDispatch?.prepare) await prepareLocalDispatch();
                beforePost();
                return {local, response: await ordinaryFetch(input, {...init, signal})};

                function beforePost() {
                    signal.throwIfAborted();
                    restart?.check();
                    ordinaryDispatch?.beforePost();
                }

                async function prepareLocalDispatch() {
                    await ordinaryDispatch.prepare(prepareSignal);
                    let currentBinding;
                    try { currentBinding = await readBinding(); }
                    catch {
                        restart?.check();
                        ordinaryDispatch.invalidate?.();
                        throw new SensitivityDiagnostic("Could not verify the Pi session binding. AIR inference was blocked.");
                    }
                    current();
                    if (!isOrdinary(session, currentBinding) || session.confirmation?.sensitive || session.guarded !== privateOnly) {
                        ordinaryDispatch.invalidate?.();
                        throw new SensitivityDiagnostic(blockedInference);
                    }
                    signal.throwIfAborted();
                }
            }
            if (restart) throw new SensitivityDiagnostic("The Pi session binding changed while AIR was restarting.");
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
            const bindingKey = JSON.stringify(binding);
            const status = await currentRead(session);
            current();
            if (status.sensitivity === "unknown" || session.confirmation?.key !== bindingKey ||
                (session.guarded && (session.pending || session.confirmed?.scope !== scope || status.sensitivity !== "sensitive" ||
                    status.revision < session.confirmed.revision))) throw new SensitivityDiagnostic(blockedInference);
            const store = session.confirmation.store;
            const proofPaths = [binding.inferencePath, binding.proofPath, binding.escalationPath];
            const readProofs = () => Promise.all(proofPaths.map(path => path ? readScopedProof(path) : undefined));
            const [proof, readProof, escalationProof] = await readProofs();
            if (!/^[A-Za-z0-9_-]{43}$/.test(proof) || proof === readProof || proof === escalationProof || proof === process.env.AIR_API_KEY)
                throw new SensitivityDiagnostic("A distinct enrolled inference proof is required for this session.");
            let ca;
            try {
                ca = binding.caPath && await readSensitivityFile(binding.caPath, 64 * 1024, false);
                if (bindingKey !== JSON.stringify(await resolveBinding(session)))
                    throw new Error("Changed binding");
            } catch { throw new SensitivityDiagnostic("Could not revalidate the AIR binding before inference."); }
            current();
            if (session.guarded && (!session.confirmed || session.pending || status.sensitivity !== "sensitive"))
                throw new SensitivityDiagnostic(blockedInference);
            const signal = AbortSignal.any([session.lifetime.signal, ...(init.signal ? [init.signal] : [])]);
            try {
                const {response, ticket} = await scopedChat(binding, proof, ca, init, signal, markProtectedDispatch);
                const receipt = ticket && readProof !== escalationProof && readProof !== process.env.AIR_API_KEY
                    ? {ticket, read: readReceipt} : undefined;
                return {response, receipt};

                async function readReceipt(lookup) {
                    const receiptSignal = AbortSignal.any([signal, lookup]);
                    await verifyReceiptBinding();
                    const state = await requestScopedPolicy(binding, readProof, ca, receiptSignal, {ticket});
                    await verifyReceiptBinding();
                    return state;

                    async function verifyReceiptBinding() {
                        const latest = await resolveBinding(session);
                        const [[currentInference, currentRead, currentEscalation], currentCa] = await Promise.all([
                            readProofs(),
                            binding.caPath && readSensitivityFile(binding.caPath, 64 * 1024, false),
                        ]);
                        receiptSignal.throwIfAborted();
                        const ordinaryProof = process.env.AIR_API_KEY;
                        if (session !== active || session.transport !== scope || session.observation?.store !== store ||
                            JSON.stringify(latest) !== bindingKey || currentCa !== ca ||
                            currentInference !== proof || currentRead !== readProof ||
                            currentInference === currentEscalation || currentRead === currentEscalation ||
                            currentInference === ordinaryProof || currentRead === ordinaryProof)
                            throw new Error("The protected AIR ticket binding changed.");
                    }
                }
            } catch (error) {
                if (signal.aborted || error instanceof SensitivityDiagnostic) throw error;
                throw new SensitivityDiagnostic("The verified AIR inference origin is unavailable.");
            }

            function readBinding() {
                return restart ? restart.prepare(() => resolveBinding(session)) : resolveBinding(session);
            }
        };
    }
    return {captureInference, readCatalog};
}
