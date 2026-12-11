const drainBodyLimit = 4096;
const restartWaitMs = 5 * 60 * 1000;

export class RestartDeadlineError extends Error {
    constructor() {
        super("AIR did not resume admission within five minutes.");
    }
}

// Keep the original response available to the adapter unless the whole refusal verifies.
export async function readServiceDrain(response, signal) {
    if (response.status !== 503 || !response.body || response.headers.has("X-Inference-Ticket") ||
        response.headers.has("X-Air-Accepted-Ticket") || response.headers.has("X-Air-Admission-Refused") ||
        response.headers.has("X-Air-Cost-Protocol") || response.headers.has("X-Inference-Policy-Group") ||
        response.headers.get("content-type")?.split(";", 1)[0].trim().toLowerCase() !== "application/json" ||
        Number(response.headers.get("content-length")) > drainBodyLimit) return;

    const inspection = AbortSignal.any([signal, AbortSignal.timeout(1500)]);
    let reader;
    const stop = () => { void reader.cancel().catch(() => {}); };
    try {
        inspection.throwIfAborted();
        reader = response.clone().body.getReader();
        inspection.addEventListener("abort", stop, {once: true});
        const bytes = new Uint8Array(drainBodyLimit);
        let length = 0;
        for (;;) {
            const {value, done} = await reader.read();
            inspection.throwIfAborted();
            if (done) break;
            if (length + value.length > bytes.length) return;
            bytes.set(value, length);
            length += value.length;
        }
        try {
            const refusal = JSON.parse(new TextDecoder("utf-8", {fatal: true}).decode(bytes.subarray(0, length)));
            if (refusal?.error?.code === "service_draining") return "drain";
        } catch { /* An invalid JSON body cannot verify a refusal. */ }
    } catch {
        return "incomplete";
    } finally {
        if (reader) {
            inspection.removeEventListener("abort", stop);
            stop();
            reader.releaseLock();
        }
    }
}

export function startRestartWait(lifetime) {
    const end = performance.now() + restartWaitMs;
    const timer = AbortSignal.timeout(restartWaitMs);
    const signal = AbortSignal.any([lifetime, timer]);
    const check = () => {
        lifetime.throwIfAborted();
        if (timer.aborted || performance.now() >= end) throw new RestartDeadlineError();
    };
    // Some local preparation (such as binding reads) has no abortable API.
    async function prepare(operation) {
        check();
        const halted = Promise.withResolvers();
        const abort = () => halted.reject(signal.reason);
        signal.addEventListener("abort", abort, {once: true});
        try {
            const value = await Promise.race([operation(), halted.promise]);
            check();
            return value;
        } finally {
            signal.removeEventListener("abort", abort);
        }
    }
    return {signal, check, prepare};
}
