/**
 * The `vr-input-relay` command tree: `doctor`, `pair`, `devices`, `forget`,
 * `start`, `status`, and `serve --json`.
 *
 * Failures print a message and next steps on stderr and exit with code 1.
 * Every command stops the helper before exiting, which ends capture.
 *
 * @module vr-input-relay/Cli
 *
 * @file      Cli.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { Command, Flag } from "effect/cli";
import { Console, Duration, Effect, Option, Runtime, Schema, Stdio, Terminal } from "effect";
import {
    type Diagnosis,
    type Say,
    chooseTarget,
    diagnose,
    ensureAdvertising,
    forgetDevice,
    forward,
    pairHeadset,
    withProvider
} from "./Forwarding.ts";
import { Problematic, explain, readinessProblem } from "./Guidance.ts";
import { type ServiceMessage, serve } from "./Service.ts";
import type { Device } from "./Protocol.ts";
import { Provider } from "./Provider.ts";
import { hostname } from "node:os";

const say: Say = (line: string) => Console.log(line);

interface _JsonOptions
{
    readonly json: boolean;
}

interface _PairOptions
{
    readonly start: boolean;
    readonly timeout: number;
    readonly wait: number;
}

const json = Flag.Boolean("json").pipe(
    Flag.withDescription("Print machine-readable JSON instead of text"),
    Flag.withDefault(false)
);

const seconds = (name: string, fallback: number, description: string) => Flag.Int(name).pipe(
    Flag.withDescription(description),
    Flag.withDefault(fallback),
    Flag.filter(
        (value: number) => value > 0,
        (value: number) => `--${ name } must be positive, not ${ value }.`
    )
);

const deviceFlag = Flag.String("device").pipe(
    Flag.withAlias("d"),
    Flag.withDescription("The headset: its number from `devices`, its name, part of its name, or its id")
);

/* Waits for Enter on a line of its own. End of input means no. */
const promptResume = (terminal: Terminal.Terminal): Effect.Effect<boolean> => Effect.gen(function* ()
{
    yield* Console.log("Press Enter to forward again, or Ctrl+C to quit.");
    return yield* terminal.readLine.pipe(
        Effect.as(true),
        Effect.catch(() => Effect.succeed(false))
    );
});

/** Doctor found a problem. The checks were already printed, so the error only sets the exit code. */
export class ChecksFailed extends Schema.TaggedError<ChecksFailed>()("ChecksFailed", {})
{
    override readonly [Runtime.errorReported]: boolean = false;
}

const statusMark = { fail: "FAIL", ok: " OK ", warn: "WARN" } as const;

export /**
        * Formats a diagnosis for a terminal.
        *
        * @param diagnosis - The doctor result.
        */
const formatDiagnosis = (diagnosis: Diagnosis): string =>
{
    const lines: Array<string> = [];
    for (const entry of diagnosis.checks)
    {
        lines.push(`[${ statusMark[entry.status] }] ${ entry.message }`);
        lines.push(...entry.guidance.map((step: string) => `       - ${ step }`));
    }
    lines.push(diagnosis.ok
        ? "Ready. Run `vr-input-relay pair` for a new headset, " +
            "or `vr-input-relay start` to forward."
        : "Not ready. Fix the failed checks above, then run `vr-input-relay doctor` again.");
    return lines.join("\n");
};

export /**
        * Formats the device list for a terminal, numbered for `--device`.
        *
        * @param devices - The devices the helper reports.
        */
const formatDevices = (devices: ReadonlyArray<Device>): string =>
{
    if (devices.length === 0)
    {
        return "No paired devices. Run `vr-input-relay pair` to pair a headset.";
    }

    return devices.map((device: Device, index: number) =>
    {
        const marker: string = device.selected ? "*" : " ";
        const problem = readinessProblem(device.readiness);
        const state: string = problem === null ? "ready" : `${ device.readiness }: ${ problem.message }`;
        return `${ marker } ${ index + 1 }. ${ device.name } (${ state })\n      ${ device.id }`;
    }).join("\n");
};

const doctor = Command.make("doctor", { json }, (options: _JsonOptions) => Effect.gen(function* ()
{
    const diagnosis: Diagnosis = yield* diagnose;
    yield* Console.log(options.json ? JSON.stringify(diagnosis, null, 4) : formatDiagnosis(diagnosis));
    if (!diagnosis.ok)
    {
        return yield* new ChecksFailed();
    }
})).pipe(Command.withDescription(
    "Check the helper, Bluetooth adapter, advertising, and paired headsets, with steps to fix each problem"
));

const devices = Command.make("devices", { json }, (
    options: _JsonOptions
) => withProvider(Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    const list: ReadonlyArray<Device> = yield* explain(provider.devices);
    yield* Console.log(options.json ? JSON.stringify({ devices: list }, null, 4) : formatDevices(list));
}))).pipe(Command.withDescription(
    "List paired headsets and whether each is ready; * marks the selected one"
));

const forget = Command.make("forget", { device: deviceFlag }, (
    options: { readonly device: string }
) => withProvider(Effect.gen(function* ()
{
    const device: Device = yield* forgetDevice(options.device);
    yield* say(`Forgot ${ device.name } on Windows.`);
    yield* say("To pair again, remove this PC's keyboard entry on the headset, " +
        "then run `vr-input-relay pair`.");
}))).pipe(Command.withDescription(
    "Remove the named headset's Windows Bluetooth pairing"
));

const status = Command.make("status", {}, () => withProvider(Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    yield* Console.log(JSON.stringify(yield* explain(provider.status), null, 4));
}))).pipe(Command.withDescription(
    "Print adapter, advertising, and device state as JSON, then exit"
));

const wait = seconds("wait", 60, "Seconds to wait for the headset to connect before each session");

const forwardTo = (device: Device, waitSeconds: number) => Effect.gen(function* ()
{
    const terminal: Terminal.Terminal = yield* Terminal.Terminal;
    yield* Effect.scoped(forward({
        deviceId: device.id,
        resume: promptResume(terminal),
        say,
        wait: Duration.seconds(waitSeconds)
    }));
});

const pair = Command.make("pair", {
    start: Flag.Boolean("start").pipe(
        Flag.withDescription("Start forwarding to the new headset right away, without restarting the helper"),
        Flag.withDefault(false)
    ),
    timeout: seconds("timeout", 180, "Seconds to wait for the headset to pair"),
    wait
}, (options: _PairOptions) => withProvider(Effect.gen(function* ()
{
    const device: Device = yield* pairHeadset({
        pcName: hostname(),
        say,
        timeout: Duration.seconds(options.timeout)
    });
    if (options.start)
    {
        yield* forwardTo(device, options.wait);
    }
    else
    {
        yield* say("Run `vr-input-relay start` to forward the keyboard.");
    }
}))).pipe(Command.withDescription(
    "Make this PC discoverable as a Bluetooth keyboard and wait for a headset to pair"
));

const start = Command.make("start", { device: deviceFlag.pipe(Flag.optional), wait }, (
    options: { readonly device: Option.Option<string>; readonly wait: number }
) => withProvider(Effect.gen(function* ()
{
    yield* ensureAdvertising;
    const device: Device = yield* chooseTarget(Option.getOrUndefined(options.device));
    yield* forwardTo(device, options.wait);
}))).pipe(
    Command.withDescription(
        "Forward the keyboard to a paired headset. Ctrl+Alt+F12 stops forwarding and restores Windows typing"
    ),
    Command.withExamples([
        {
            command: "vr-input-relay start",
            description: "Forward to the selected or only ready headset"
        },
        {
            command: "vr-input-relay start --device 2",
            description: "Forward to the second listed device"
        }
    ])
);

/* Writes one JSON line and waits until Node has handed it to the pipe. */
const writeJsonLine = (message: ServiceMessage): Effect.Effect<void> => Effect.callback<void>((
    resume: (effect: Effect.Effect<void>) => void
) =>
{
    globalThis.process.stdout.write(`${ JSON.stringify(message) }\n`, () => resume(Effect.void));
});

const serveCommand = (version: string) => Command.make("serve", { json }, (
    options: _JsonOptions
) => Effect.gen(function* ()
{
    if (!options.json)
    {
        return yield* Problematic.of({
            code: "JsonRequired",
            guidance: [ "Run `vr-input-relay serve --json`." ],
            message: "Service mode speaks only JSON lines."
        });
    }
    const stdio: Stdio.Stdio = yield* Stdio.Stdio;
    yield* Effect.scoped(serve({ emit: writeJsonLine, input: stdio.stdin, version }));
})).pipe(Command.withDescription(
    "Run as a service for the desktop app: JSON commands on stdin, JSON responses and events on stdout"
));

export /**
        * Builds the root command.
        *
        * @param version - The package version, reported by `--version` and the service.
        */
const makeCli = (version: string) => Command.make("vr-input-relay").pipe(
    Command.withDescription("Forward the Windows keyboard to a Quest headset over Bluetooth LE"),
    Command.withSubcommands([ doctor, pair, devices, forget, start, status, serveCommand(version) ])
);
