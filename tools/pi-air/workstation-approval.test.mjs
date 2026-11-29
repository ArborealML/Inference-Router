import assert from "node:assert/strict";
import childProcess from "node:child_process";
import fs from "node:fs/promises";
import { syncBuiltinESMExports } from "node:module";
import { test } from "node:test";
import { workstationApprovalArgv } from "./workstation-approval.mjs";

const store = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
const group = "b".repeat(32);
const operation = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
const operator = "/usr/local/libexec/arboreal-air/air-policy";
const runtime = "/run/arboreal-air-policy";

test("the portable approval command contains only the fixed operator and exact request identity", () => {
    assert.deepEqual(workstationApprovalArgv(store, group, 12, operation),
        ["/usr/bin/sudo", "-k", "--", operator, "serve", "--workstation-policy-control", runtime,
            "approve", store, group, "12", operation]);
    for (const fields of [
        [store.toUpperCase(), group, 12, operation], [store, group + " ", 12, operation],
        [store, group, "12", operation], [store, group, 0, operation],
        [store, group, 12, operation + " --extra"],
    ]) assert.throws(() => workstationApprovalArgv(...fields), /Invalid workstation approval identity/);
});

test("root-owned approval assets pin the HTTPS route, CA and policy store", async context => {
    const binding = {origin: "https://air.example.com", caPath: "/etc/arboreal-air/route.pem"};
    const configPath = "/etc/arboreal-air/workstation-pi.json";
    const config = {version: 1, origin: binding.origin, caFile: binding.caPath, policyStore: store, owner: "fixture-owner"};
    const fileBytes = new Map([[configPath, Buffer.from(JSON.stringify(config))], [binding.caPath, Buffer.from("fixture CA")]]);
    let unsafePath;
    let untrustedDirectory;
    function stat(path) {
        const isFile = fileBytes.has(path) || path === operator;
        return {
            isFile: () => isFile, isDirectory: () => !isFile && path !== untrustedDirectory,
            uid: path === unsafePath ? 1000 : 0, mode: 0o644, size: fileBytes.get(path)?.length ?? 1,
            dev: 19, ino: 23, mtimeMs: 0,
        };
    }
    context.mock.method(fs, "lstat", async path => stat(path));
    context.mock.method(fs, "open", async path => ({
        stat: async () => stat(path),
        async read({buffer}) {
            const bytes = fileBytes.get(path);
            bytes.copy(buffer);
            return {bytesRead: bytes.length};
        },
        async close() {},
    }));
    syncBuiltinESMExports();
    context.after(() => {
        context.mock.restoreAll();
        syncBuiltinESMExports();
    });
    const {readWorkstationApprovalPin} = await import("./workstation-approval.mjs?pin-fixture");
    const first = await readWorkstationApprovalPin(binding, store);
    assert.match(first, /^[a-f0-9]{64}$/);
    fileBytes.set(binding.caPath, Buffer.from("replacement CA"));
    assert.notEqual(first, await readWorkstationApprovalPin(binding, store));
    await assert.rejects(readWorkstationApprovalPin(binding, "dddddddd-dddd-dddd-dddd-dddddddddddd"));
    await assert.rejects(readWorkstationApprovalPin({...binding, caPath: "/etc/arboreal-air/other.pem"}, store));
    unsafePath = operator;
    await assert.rejects(readWorkstationApprovalPin(binding, store));
    unsafePath = undefined;
    untrustedDirectory = "/etc/arboreal-air";
    await assert.rejects(readWorkstationApprovalPin(binding, store));
});

test("a popup targets the verified foreground pane and preserves a declined OS result", async context => {
    const terminal = {pane: "%7", socket: "/fixture-private/tmux.sock", uid: 1000};
    const currentTty = "/dev/pts/5";
    const attachedClient = "/dev/pts/6";
    const sudo = "/usr/lib/cargo/bin/sudo";
    const calls = [];
    let pane = terminal.pane;
    let clientUid = terminal.uid;
    let term = "xterm";
    let attached = "1";
    context.mock.method(fs, "readlink", async path => path === "/usr/bin/sudo" ? sudo : currentTty);
    context.mock.method(fs, "lstat", async path => ({
        isFile: () => path === "/usr/bin/tmux" || path === sudo,
        isDirectory: () => path !== terminal.socket && path !== attachedClient,
        isSymbolicLink: () => path === "/usr/bin/sudo",
        isSocket: () => path === terminal.socket,
        isCharacterDevice: () => path === attachedClient,
        uid: path.startsWith("/fixture-private") ? terminal.uid : path === attachedClient ? clientUid : 0,
        mode: 0o700,
    }));
    const originalExec = childProcess.execFile;
    childProcess.execFile = (file, args, options, done) => {
        calls.push({file, args, options});
        queueMicrotask(() => {
            if (args.includes("display-message")) {
                done(null, {stdout: [pane, currentTty, "1", "0", "1", attached, attachedClient, attachedClient, "0", "0", term]
                    .join("|") + "\n"});
            } else {
                done(Object.assign(new Error("operator declined"), {code: 7}));
            }
        });
    };
    syncBuiltinESMExports();
    context.after(() => {
        childProcess.execFile = originalExec;
        context.mock.restoreAll();
        syncBuiltinESMExports();
    });
    const {findWorkstationApprovalClient, openWorkstationApprovalPopup} =
        await import("./workstation-approval.mjs?terminal-fixture");
    const signal = new AbortController().signal;
    const target = await findWorkstationApprovalClient(terminal, signal);
    assert.deepEqual(target, {client: attachedClient, sudo});
    assert.deepEqual(calls[0].args.slice(0, 6),
        ["-S", terminal.socket, "display-message", "-p", "-t", terminal.pane]);
    pane = "%8";
    assert.equal(await findWorkstationApprovalClient(terminal, signal), null);
    pane = terminal.pane;
    clientUid = 1001;
    assert.equal(await findWorkstationApprovalClient(terminal, signal), null);
    clientUid = terminal.uid;
    term = "tmux-256color";
    assert.equal(await findWorkstationApprovalClient(terminal, signal), null);
    term = "xterm";
    attached = "2";
    assert.equal(await findWorkstationApprovalClient(terminal, signal), null);
    const argv = workstationApprovalArgv(store, group, 12, operation);
    await assert.rejects(openWorkstationApprovalPopup(terminal, target, argv, signal), {code: 7});
    const popup = calls.at(-1);
    assert.equal(popup.file, "/usr/bin/tmux");
    assert.deepEqual(popup.args,
        ["-S", terminal.socket, "display-popup", "-E", "-c", attachedClient, "-t", terminal.pane,
            "-T", "Approve AIR sensitivity change", "--", sudo, ...argv.slice(1)]);
    assert.deepEqual(Object.keys(popup.options.env), ["TERM"]);
});
