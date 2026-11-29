import { constants as sensitivityFileFlags } from "node:fs";
import { open as openSensitivityFile } from "node:fs/promises";
import { request as requestSensitivityStatus } from "node:https";
import { isAbsolute as isAbsoluteSensitivityPath } from "node:path";

const sensitivityReadEvent = "air:sensitivity:read:v1";
const sensitivityRefreshEvent = "air:sensitivity:refresh:v1";
const unknownSensitivity = Object.freeze({ sensitivity: "unknown" });
const sensitivityTimeout = 3000;
const sensitivityQueueLimit = 32;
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
    if (data?.version !== 1 || !Array.isArray(data.bindings) || data.bindings.length > 32) return null;
    const matches = data.bindings.filter(binding => binding?.sessionId === session.id && binding.sessionFile === session.file);
    if (matches.length !== 1) return null;
    const binding = matches[0];
    const url = new URL(binding.origin);
    if (url.protocol !== "https:" || url.href !== url.origin + "/" || typeof binding.group !== "string" ||
        !/^[a-f0-9]{32}$/.test(binding.group) || typeof binding.readProofFile !== "string" ||
        (binding.caFile !== undefined && typeof binding.caFile !== "string")) return null;
    return {origin: url.origin, group: binding.group, proofPath: binding.readProofFile, caPath: binding.caFile};
}

function readScopedSensitivityStatus(binding, proof, ca, signal) {
    return new Promise((resolve, reject) => {
        // A fresh direct TLS connection to the enrolled origin. HTTPS retains normal hostname and CA checks.
        const request = requestSensitivityStatus(new URL("/admin/status", binding.origin), {
            agent: false, ca, rejectUnauthorized: true, signal,
            headers: {Authorization: `Bearer ${proof}`, "X-Inference-Policy-Group": binding.group,
                Accept: "application/json", "Cache-Control": "no-store"}
        }, response => {
            if (response.statusCode !== 200 || response.headers["content-type"]?.split(";")[0].trim() !== "application/json" ||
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
                return JSON.parse(new TextDecoder("utf-8", {fatal: true}).decode(Buffer.concat(chunks, length)));
            }
            void readBody().then(resolve, reject);
        });
        request.on("error", reject);
        request.end();
    });
}

export function attachSessionSensitivity(pi, bindingsPath = process.env.PI_AIR_SENSITIVITY_BINDINGS_FILE) {
    let active;
    function bind(_event, context) {
        clear();
        const file = context.sessionManager.getSessionFile();
        const id = context.sessionManager.getSessionId();
        if (bindingsPath && file && typeof id === "string" && id && isAbsoluteSensitivityPath(file))
            active = {id, file, lifetime: new AbortController(), waiting: [], reading: false};
        pi.events.emit(sensitivityRefreshEvent, undefined);
    }
    function clear() {
        active?.lifetime.abort();
        active = undefined;
    }

    async function observe(session, signal) {
        try {
            const binding = await resolveSensitivityBinding(bindingsPath, session);
            if (!binding) return unknownSensitivity;
            const proof = (await readSensitivityFile(binding.proofPath, 128, true)).trim();
            if (!/^[A-Za-z0-9_-]{43}$/.test(proof)) return unknownSensitivity;
            const ca = binding.caPath === undefined ? undefined : await readSensitivityFile(binding.caPath, 64 * 1024, false);
            signal.throwIfAborted();
            const status = await readScopedSensitivityStatus(binding, proof, ca, signal);
            const confirmed = status?.Policy?.Effective;
            if (confirmed?.AdmissionState !== "confirmed" || typeof confirmed.Sensitive !== "boolean" ||
                !Number.isSafeInteger(confirmed.Revision) || confirmed.Revision <= 0) return unknownSensitivity;
            const key = JSON.stringify(binding);
            if (key !== JSON.stringify(await resolveSensitivityBinding(bindingsPath, session)) || signal.aborted || session !== active)
                return unknownSensitivity;
            const prior = session.confirmation;
            if (prior?.key === key && (confirmed.Revision < prior.revision ||
                confirmed.Revision === prior.revision && confirmed.Sensitive !== prior.sensitive)) return unknownSensitivity;
            session.confirmation = {key, revision: confirmed.Revision, sensitive: confirmed.Sensitive};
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
    pi.registerCommand("sensitivity", {
        description: "Show the AIR-confirmed sensitivity of this session’s policy group",
        handler: async (args, context) => {
            if (args.trim()) {
                context.ui.notify("Use /sensitivity to show this session’s policy. Changes require separate AIR authorization.", "warning");
                return;
            }
            const session = active;
            const result = await new Promise(reply => read({sessionId: context.sessionManager.getSessionId(), reply}));
            if (session !== active) return;
            if (result.sensitivity === "unknown") {
                context.ui.notify("AIR sensitivity: unknown. No verified policy group binding or confirmed status is available for this Pi session.", "warning");
                return;
            }
            context.ui.notify("AIR sensitivity: " + result.sensitivity + " (policy revision " + result.revision +
                "). Applies to the AIR policy group bound to this Pi session.", "info");
        },
    });
    pi.on("session_start", bind);
    pi.on("session_tree", bind);
    pi.on("session_shutdown", clear);
}
