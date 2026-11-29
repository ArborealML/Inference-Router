import { appendFileSync } from "node:fs";

export default function reader(pi) {
    let context, newestRead = 0;
    function read(label, sessionId = context.sessionManager.getSessionId()) {
        const read = ++newestRead;
        pi.events.emit("air:sensitivity:read:v1", {sessionId, reply(result) {
            const presented = read === newestRead;
            appendFileSync(process.env.PI_AIR_SENSITIVITY_FIXTURE_RESULTS,
                JSON.stringify({label, sessionId, result, presented}) + "\n");
        }});
    }
    pi.events.on("air:sensitivity:refresh:v1", value => {
        if (value !== undefined) throw new Error("Refresh must not carry group state");
        if (context) read("refresh");
    });
    pi.on("session_start", (_event, next) => {
        context = next;
        read("load");
    });
    pi.on("session_shutdown", () => { context = undefined; newestRead++; });
    pi.registerCommand("fixture-read-sensitivity", {handler: label => read(label)});
    pi.registerCommand("fixture-read-other-sensitivity", {handler: id => read("other", id)});
}
