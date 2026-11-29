import { execFile as approvalExecFile } from "node:child_process";
import { createHash as approvalHash } from "node:crypto";
import { constants as approvalFileFlags } from "node:fs";
import { lstat as approvalStat, open as openApprovalFile, readlink as approvalReadLink } from "node:fs/promises";
import { dirname as approvalParent, resolve as approvalResolve } from "node:path";
import { promisify as approvalPromisify } from "node:util";

const runApprovalProgram = approvalPromisify(approvalExecFile);
const workstationApprovalFile = "/etc/arboreal-air/workstation-pi.json";
const workstationPolicyProgram = "/usr/local/libexec/arboreal-air/air-policy";
const workstationPolicyDirectory = "/run/arboreal-air-policy";
const workstationSudo = "/usr/bin/sudo";
const workstationTmux = "/usr/bin/tmux";
const approvalGuid = /^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/;
const approvalPane = /^%[0-9]+$/;
const approvalTty = /^\/dev\/pts\/[0-9]+$/;
const approvalEnvironment = () => ({TERM: process.env.TERM ?? "dumb"});

async function trustedWorkstationPath(path, kind) {
    if (typeof path !== "string" || !path.startsWith("/") || approvalResolve(path) !== path)
        throw new Error("Unqualified workstation approval path");
    let entry;
    for (let current = path;; current = approvalParent(current)) {
        const info = await approvalStat(current);
        const wantFile = current === path && kind === "file";
        if (info.uid !== 0 || (info.mode & 0o022) || !(wantFile ? info.isFile() : info.isDirectory()))
            throw new Error("Unqualified workstation approval path");
        if (current === path) entry = info;
        if (current === "/") return [entry.dev, entry.ino, entry.mtimeMs, entry.size];
    }
}

async function readWorkstationFile(path, maxBytes) {
    await trustedWorkstationPath(path, "file");
    const handle = await openApprovalFile(path, approvalFileFlags.O_RDONLY | approvalFileFlags.O_NOFOLLOW | approvalFileFlags.O_NONBLOCK);
    try {
        const info = await handle.stat();
        if (!info.isFile() || info.uid !== 0 || (info.mode & 0o022) || info.size === 0 || info.size > maxBytes)
            throw new Error("Unqualified workstation approval file");
        const buffer = Buffer.alloc(info.size + 1);
        const {bytesRead} = await handle.read({buffer});
        if (bytesRead !== info.size) throw new Error("Workstation approval file changed");
        return buffer.subarray(0, bytesRead);
    } finally {
        await handle.close();
    }
}

async function trustedSystemSudo() {
    // The system package may select sudo through root-owned alternatives. Verify
    // every link and run the canonical executable directly. Enrollment assets
    // and the policy program itself never use this resolution.
    let path = workstationSudo;
    for (let depth = 0; depth < 8; depth++) {
        await trustedWorkstationPath(approvalParent(path), "directory");
        const entry = await approvalStat(path);
        if (entry.uid !== 0) break;
        if (entry.isFile() && !(entry.mode & 0o022)) return path;
        if (!entry.isSymbolicLink()) break;
        path = approvalResolve(approvalParent(path), await approvalReadLink(path));
    }
    throw new Error("Unqualified system approval executable");
}

export function workstationApprovalArgv(store, group, revision, operation) {
    if (typeof store !== "string" || !approvalGuid.test(store) || typeof group !== "string" ||
        !/^[a-f0-9]{32}$/.test(group) || !Number.isSafeInteger(revision) || revision <= 0 ||
        typeof operation !== "string" || !approvalGuid.test(operation)) throw new Error("Invalid workstation approval identity");
    return [workstationSudo, "-k", "--", workstationPolicyProgram, "serve", "--workstation-policy-control",
        workstationPolicyDirectory, "approve", store, group, String(revision), operation];
}

export async function readWorkstationApprovalPin(binding, store) {
    let bytes;
    try { bytes = await readWorkstationFile(workstationApprovalFile, 4096); }
    catch (error) {
        if (error.code === "ENOENT") return null;
        throw error;
    }
    const config = JSON.parse(new TextDecoder("utf-8", {fatal: true}).decode(bytes));
    if (config?.version !== 1 || config.origin !== binding.origin || config.policyStore !== store ||
        !approvalGuid.test(store) || typeof config.caFile !== "string" || config.caFile !== binding.caPath ||
        typeof config.owner !== "string" || !/^[A-Za-z0-9._-]{1,96}$/.test(config.owner) ||
        Object.keys(config).some(field => !["version", "origin", "policyStore", "caFile", "owner"].includes(field)))
        throw new Error("Workstation approval does not match the scoped AIR binding");
    const [ca, operator, runtime] = await Promise.all([
        readWorkstationFile(config.caFile, 64 * 1024),
        trustedWorkstationPath(workstationPolicyProgram, "file"),
        trustedWorkstationPath(workstationPolicyDirectory, "directory"),
    ]);
    return approvalHash("sha256").update(JSON.stringify([
        approvalHash("sha256").update(bytes).digest("hex"), approvalHash("sha256").update(ca).digest("hex"), operator, runtime,
    ])).digest("hex");
}

export function captureWorkstationTerminal() {
    if (process.platform !== "linux" || !process.stdin.isTTY || !process.stdout.isTTY ||
        process.getuid() === 0 || process.getuid() !== process.geteuid()) return null;
    const pane = process.env.TMUX_PANE;
    const socket = /^(\/[^,\r\n\0]+),[1-9][0-9]*,[0-9]+$/.exec(process.env.TMUX ?? "")?.[1];
    return socket && approvalPane.test(pane) ? {pane, socket, uid: process.getuid()} : null;
}

const approvalPaneFormat = ["pane_id", "pane_tty", "pane_active", "pane_in_mode", "window_active",
    "session_attached", "client_name", "client_tty", "client_control_mode", "client_readonly", "client_termname"]
    .map(field => "#{" + field + "}").join("|");

export async function findWorkstationApprovalClient(terminal, signal) {
    const {pane, socket, uid} = terminal;
    const [input, output, ipc, directory, sudo] = await Promise.all([approvalReadLink("/proc/self/fd/0"),
        approvalReadLink("/proc/self/fd/1"), approvalStat(socket), approvalStat(approvalParent(socket)),
        trustedSystemSudo(), trustedWorkstationPath(workstationTmux, "file")]);
    if (input !== output || !approvalTty.test(input) || ipc.uid !== uid || !ipc.isSocket() ||
        directory.uid !== uid || !directory.isDirectory() || (directory.mode & 0o077)) return null;
    const {stdout} = await runApprovalProgram(workstationTmux,
        ["-S", socket, "display-message", "-p", "-t", pane, approvalPaneFormat],
        {signal, timeout: 1000, maxBuffer: 4096, env: approvalEnvironment()});
    const fields = stdout.trimEnd().split("|");
    const [reportedPane, tty, active, paneMode, currentWindow, attached, client, clientTty, control, readonly, term] = fields;
    if (fields.length !== 11 || reportedPane !== pane || tty !== input || active !== "1" || paneMode !== "0" ||
        currentWindow !== "1" || attached !== "1" || client !== clientTty || !approvalTty.test(clientTty) ||
        control !== "0" || readonly !== "0" || !term || /^(tmux|screen)/i.test(term)) return null;
    const owner = await approvalStat(clientTty);
    return owner.isCharacterDevice() && owner.uid === uid ? {client, sudo} : null;
}

export async function openWorkstationApprovalPopup(terminal, target, argv, signal) {
    await runApprovalProgram(workstationTmux, ["-S", terminal.socket, "display-popup", "-E", "-c", target.client, "-t", terminal.pane,
        "-T", "Approve AIR sensitivity change", "--", target.sudo, ...argv.slice(1)],
        {signal, maxBuffer: 4096, env: approvalEnvironment()});
}
