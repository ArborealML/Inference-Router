import { appendFileSync } from "node:fs";

export default function reader(pi) {
    if (process.env.PI_AIR_OTHER_FIXTURE_URL) {
        pi.registerProvider("fixture-commercial", {baseUrl: process.env.PI_AIR_OTHER_FIXTURE_URL,
            apiKey: "test", api: "openai-completions", models: [{id: "outside", name: "Outside",
                input: ["text"], reasoning: false, contextWindow: 65536, maxTokens: 2048,
                cost: {input: 0, output: 0, cacheRead: 0, cacheWrite: 0}}]});
    }
    let context, newestRead = 0;
    function read(label, sessionId = context.sessionManager.getSessionId()) {
        const read = ++newestRead;
        pi.events.emit("air:sensitivity:read:v1", {sessionId, reply(result) {
            const presented = read === newestRead;
            if (result.sensitivity !== "unknown" && !(Number.isSafeInteger(result.revision) && result.revision >= 1))
                throw new Error("The peer requires a positive sensitivity revision");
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
    pi.registerCommand("fixture-sensitivity-auxiliary", {handler: async (args, ctx) => {
        const output = await ctx.modelRegistry.streamSimple(ctx.model,
            {messages: [{role: "user", content: "scoped auxiliary query", timestamp: Date.now()}]},
            {sessionId: args.trim() === "foreign" ? "fixture-auxiliary" : ctx.sessionManager.getSessionId()}).result();
        ctx.ui.notify("Auxiliary: " + output.stopReason);
    }});
    pi.registerCommand("fixture-read-other-sensitivity", {handler: id => read("other", id)});
}
