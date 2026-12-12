/**
 * End-to-end tests that run the `vr-input-relay` executable with the
 * fake helper: help, parsing errors, exit codes, guidance on stderr, the
 * interactive forwarding loop, and JSON-only service output.
 *
 * @module vr-input-relay/Test/Cli
 *
 * @file      Cli.test.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { type ChildProcessWithoutNullStreams, spawn } from "node:child_process";
import { FakeHelperPath, temporaryDirectory, waitForExit } from "./Support.ts";
import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import assert from "node:assert/strict";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";
import { once } from "node:events";
import { test } from "node:test";

const mainPath: string = fileURLToPath(new URL("../Source/Main.ts", import.meta.url));

interface _Run
{
    readonly code: number | null;
    readonly stderr: string;
    readonly stdout: string;
}

const launch = (
    args: ReadonlyArray<string>,
    mode: string,
    directory: string
): ChildProcessWithoutNullStreams =>
    spawn(process.execPath, [ mainPath, ...args ], {
        env: {
            ...process.env,
            FAKE_HELPER_MODE: mode,
            LOCALAPPDATA: directory,
            VR_INPUT_RELAY_HELPER: FakeHelperPath
        },
        windowsHide: true
    });

/* Runs the CLI to completion. `onStdout` may write to stdin as output arrives. */
const runCli = async (
    args: ReadonlyArray<string>,
    options: {
        readonly directory?: string;
        readonly mode?: string;
        readonly onStdout?: (stdout: string, child: ChildProcessWithoutNullStreams) => void;
    } = {}
): Promise<_Run> =>
{
    const child: ChildProcessWithoutNullStreams = launch(args, options.mode ?? "normal",
        options.directory ?? temporaryDirectory());
    let stdout: string = "";
    let stderr: string = "";
    child.stdout.setEncoding("utf8").on("data", (chunk: string) =>
    {
        stdout += chunk;
        options.onStdout?.(stdout, child);
    });
    child.stderr.setEncoding("utf8").on("data", (chunk: string) =>
    {
        stderr += chunk;
    });
    if (options.onStdout === undefined)
    {
        child.stdin.end();
    }
    const [ code ] = await once(child, "exit") as [ number | null ];
    return { code, stderr, stdout };
};

test("--help lists every command, and command help lists its flags", async () =>
{
    const root: _Run = await runCli([ "--help" ]);
    assert.equal(root.code, 0);
    for (const command of [ "doctor", "pair", "devices", "forget", "start", "status", "serve" ])
    {
        assert.match(root.stdout, new RegExp(`^  ${ command } `, "mu"), command);
    }

    const start: _Run = await runCli([ "start", "--help" ]);
    assert.equal(start.code, 0);
    assert.match(start.stdout, /--device, -d string/u);
    assert.match(start.stdout, /Ctrl\+Alt\+F12/u);
});

test("parsing errors exit with code 1 and show usage", async () =>
{
    const unknown: _Run = await runCli([ "bogus" ]);
    assert.equal(unknown.code, 1);
    assert.match(unknown.stdout + unknown.stderr, /Unknown subcommand "bogus"/u);

    const badWait: _Run = await runCli([ "start", "--wait", "0" ]);
    assert.equal(badWait.code, 1);
    assert.match(badWait.stdout + badWait.stderr, /--wait must be positive/u);

    const plainServe: _Run = await runCli([ "serve" ]);
    assert.equal(plainServe.code, 1);
    assert.match(plainServe.stderr, /serve --json/u);
});

test("devices prints a numbered list, or JSON with --json", async () =>
{
    const text: _Run = await runCli([ "devices" ]);
    assert.equal(text.code, 0, text.stderr);
    assert.match(text.stdout, /1\. Quest 2 \(ready\)/u);

    const json: _Run = await runCli([ "devices", "--json" ]);
    assert.equal(json.code, 0, json.stderr);
    const parsed = JSON.parse(json.stdout) as { devices: Array<{ id: string }> };
    assert.equal(parsed.devices[0]?.id, "BluetoothLE#quest");
});

test("an unknown --device exits with code 1 and prints steps on stderr", async () =>
{
    const run: _Run = await runCli([ "start", "--device", "Quest 9" ]);
    assert.equal(run.code, 1);
    assert.match(run.stderr, /No paired device matches "Quest 9"\. Paired: 1\. Quest 2\./u);
    assert.match(run.stderr, /- Run `vr-input-relay pair`/u);
    assert.doesNotMatch(run.stdout, /Forwarding/u);
});

test("forget requires a target and clears that headset's saved selection", async () =>
{
    const directory: string = temporaryDirectory();
    const preferences: string = `${ directory }/QuestInputForwarder`;
    const path: string = `${ preferences }/preferences.json`;
    mkdirSync(preferences, { recursive: true });
    writeFileSync(path, JSON.stringify({
        selectedDeviceId: "BluetoothLE#quest",
        selectedDeviceName: "Quest 2",
        version: 1
    }));

    const missing: _Run = await runCli([ "forget" ], { directory });
    assert.equal(missing.code, 1);
    assert.match(missing.stdout + missing.stderr, /--device/u);

    const forgotten: _Run = await runCli([ "forget", "--device", "1" ], { directory });
    assert.equal(forgotten.code, 0, forgotten.stderr);
    assert.match(forgotten.stdout, /Forgot Quest 2 on Windows\./u);
    assert.deepEqual(JSON.parse(readFileSync(path, "utf8")), { version: 1 });
});

test("doctor prints failed checks with steps and exits with code 1 when the radio is off", async () =>
{
    const failed: _Run = await runCli([ "doctor" ], { mode: "adapter" });
    assert.equal(failed.code, 1);
    assert.match(failed.stdout, /\[FAIL\] The radio is off\./u);
    assert.match(failed.stdout, /- Turn Bluetooth on/u);
    assert.equal(failed.stderr.trim(), "", "the checks are not repeated as an error");

    const passed: _Run = await runCli([ "doctor", "--json" ], { mode: "normal" });
    assert.equal(passed.code, 0, passed.stderr);
    assert.equal((JSON.parse(passed.stdout) as { ok: boolean }).ok, true);
});

test("start forwards until release, resumes on Enter, ends at end of input, and saves its target", async () =>
{
    const directory: string = temporaryDirectory();
    let prompts: number = 0;
    const run: _Run = await runCli([ "start", "--device", "quest" ], {
        directory,
        mode: "release",
        onStdout: (stdout: string, child: ChildProcessWithoutNullStreams) =>
        {
            const seen: number = stdout.split("Press Enter to forward again").length - 1;
            if (seen > prompts)
            {
                prompts = seen;
                if (seen === 1)
                {
                    child.stdin.write("\n");
                }
                else
                {
                    child.stdin.end();
                }
            }
        }
    });
    assert.equal(run.code, 0, run.stderr);
    assert.equal(run.stdout.split("Forwarding the keyboard to Quest 2").length - 1, 2);
    assert.equal(run.stdout.split("Windows typing is restored").length - 1, 2);
    const saved = JSON.parse(readFileSync(`${ directory }/QuestInputForwarder/preferences.json`, "utf8")) as {
        selectedDeviceId: string;
    };
    assert.equal(saved.selectedDeviceId, "BluetoothLE#quest");
});

test("serve --json writes only JSON lines and starts and stops capture without restarting", async () =>
{
    const child: ChildProcessWithoutNullStreams =
        launch([ "serve", "--json" ], "normal", temporaryDirectory());
    const lines: Array<string> = [];
    const waiters: Array<() => void> = [];
    createInterface({ input: child.stdout }).on("line", (line: string) =>
    {
        lines.push(line);
        waiters.splice(0).forEach((wake: () => void) => wake());
    });
    const parsed = (): Array<Record<string, unknown>> =>
        lines.map((line: string) => JSON.parse(line) as Record<string, unknown>);
    const waitFor = async (
        matches: (message: Record<string, unknown>) => boolean
    ): Promise<Record<string, unknown>> =>
    {
        const deadline: number = Date.now() + 10_000;
        while (Date.now() < deadline)
        {
            const found = parsed().find(matches);
            if (found !== undefined)
            {
                return found;
            }
            await new Promise<void>((wake: () => void) =>
            {
                waiters.push(wake);
                setTimeout(wake, 100);
            });
        }
        throw new Error(`Timed out. Output:\n${ lines.join("\n") }`);
    };
    const send = async (id: number, command: Record<string, unknown>): Promise<Record<string, unknown>> =>
    {
        child.stdin.write(`${ JSON.stringify({ id, ...command }) }\n`);
        const response = await waitFor((message: Record<string, unknown>) =>
            message.type === "response" && message.id === id);
        assert.equal(response.ok, true, JSON.stringify(response));
        return response.result as Record<string, unknown>;
    };

    const started = await waitFor((message: Record<string, unknown>) => message.event === "started");
    assert.equal((await send(1, { command: "session.start", device: "Quest 2" })).session, "active");
    assert.equal((await send(2, { command: "session.stop" })).session, "idle");
    assert.equal((await send(3, { command: "session.start" })).session, "active");
    assert.equal((await send(4, { command: "session.stop" })).session, "idle");
    assert.deepEqual(await send(5, { command: "device.unpair", device: "BluetoothLE#quest" }), {});
    const status = await send(6, { command: "status" });
    assert.deepEqual(status.devices, []);
    assert.equal(status.selectedDeviceId, null);
    child.stdin.end();
    const [ code ] = await once(child, "exit") as [ number | null ];

    assert.equal(code, 0);
    assert.ok(lines.length > 0);
    for (const line of lines)
    {
        assert.doesNotThrow(() => JSON.parse(line), `stdout line is not JSON: ${ line }`);
    }
    const messages = parsed();
    assert.equal(messages[0]?.event, "ready");
    const starts = messages.filter((message: Record<string, unknown>) => message.event === "started");
    assert.equal(starts.length, 1);
    assert.deepEqual(messages.at(-1), { event: "stopped", reason: "requested", type: "event" });
    assert.ok(await waitForExit(started.pid as number), "the helper exited with the service");
});
