/**
 * The flows behind the CLI commands: diagnostics, pairing, choosing a target,
 * waiting for it to be ready, and forwarding until the user stops.
 *
 * Each flow takes a {@link Say} function for its progress lines, so the same
 * flow can print to a terminal or be observed by a test.
 *
 * @module vr-input-relay/Forwarding
 *
 * @file      Forwarding.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import type { Adapter, CommandResult, Device, HelloEvent, Readiness } from "./Protocol.ts";
import { Duration, Effect, PubSub, type Scope } from "effect";
import {
    type Problem,
    Problematic,
    adapterProblems,
    defaultDevice,
    describeProblem,
    formatProblem,
    matchDevice,
    readinessProblem
} from "./Guidance.ts";
import { Provider, type ProviderEvent } from "./Provider.ts";
import type { ConnectionClosed } from "./Errors.ts";

/** Writes one progress line. */
export type Say = (line: string) => Effect.Effect<void>;

/*
 * Advertising used to let a bonded headset reconnect. On Windows 11 with an
 * ASUS USB-BT500, connectable advertising that is not discoverable never
 * reaches Started, so the keyboard stays discoverable while it is available.
 */
const reconnectAdvertising = { discoverable: true } as const;

/** How often device readiness is checked while waiting. */
const pollInterval: Duration.Duration = Duration.millis(500);

const sameId = (left: string, right: string): boolean => left.toLowerCase() === right.toLowerCase();

const toProblematic = (error: unknown): Problematic => Problematic.of(describeProblem(error));

/** A provider-backed flow whose failures are already explained. */
type _Flow<A, R = never> = Effect.Effect<A, Problematic, Provider | R>;

const stopProvider: Effect.Effect<void, never, Provider> = Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    yield* provider.stop;
});

export /** Runs a flow with a started provider, stopping the helper afterward however the flow ends. */
const withProvider = <A, R>(flow: _Flow<A, R>): _Flow<A, R> => Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    yield* provider.start.pipe(Effect.mapError(toProblematic));
    return yield* flow;
}).pipe(Effect.ensuring(stopProvider));

/** The outcome of one doctor check. */
export interface Check
{
    readonly guidance: ReadonlyArray<string>;
    readonly message: string;
    readonly name: string;
    readonly status: "fail" | "ok" | "warn";
}

/** Everything `doctor` found. */
export interface Diagnosis
{
    readonly adapter: Adapter | null;
    readonly checks: ReadonlyArray<Check>;
    readonly devices: ReadonlyArray<Device>;

    /** False when a check failed, so forwarding cannot work yet. */
    readonly ok: boolean;
}

const check = (name: string, status: Check["status"], problem: Problem | string): Check =>
    typeof problem === "string"
        ? { guidance: [], message: problem, name, status }
        : { guidance: problem.guidance, message: problem.message, name, status };

export /**
        * Builds the device checks for a device list.
        *
        * @param devices - The devices the helper reports.
        */
const deviceChecks = (devices: ReadonlyArray<Device>): ReadonlyArray<Check> =>
{
    if (devices.length === 0)
    {
        return [ check("devices", "warn", {
            code: "NoDevices",
            guidance: [ "Run `vr-input-relay pair` and pair from the headset's Bluetooth settings." ],
            message: "No headset is paired with this PC's keyboard."
        }) ];
    }

    return devices.map((device: Device): Check =>
    {
        const problem: Problem | null = readinessProblem(device.readiness);
        const label: string = `${ device.name }${ device.selected ? " (selected)" : "" }`;
        return problem === null
            ? check("device", "ok", `${ label } is connected and ready for input.`)
            : check("device", "warn", { ...problem, message: `${ label }: ${ problem.message }` });
    });
};

export /**
        * Starts the helper, then checks the adapter, advertising, and devices. A
        * failure to start is reported as a failed check rather than an error.
        */
const diagnose: Effect.Effect<Diagnosis, never, Provider> = Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    const checks: Array<Check> = [];
    const started = yield* Effect.result(provider.start);
    if (started._tag === "Failure")
    {
        checks.push(check("helper", "fail", describeProblem(started.failure)));
        return { adapter: null, checks, devices: [], ok: false };
    }

    const hello: HelloEvent = started.success;
    checks.push(check("helper", "ok", `The native helper is running (process ${ hello.pid }).`));
    const problems: ReadonlyArray<Problem> = adapterProblems(hello.adapter);
    checks.push(...problems.map((problem: Problem) => check("adapter", "fail", problem)));
    if (problems.length === 0)
    {
        checks.push(check("adapter", "ok",
            `${ hello.adapter.name } is on and supports the Bluetooth LE peripheral role.`));
        const advertising = yield* Effect.result(provider.startAdvertising(reconnectAdvertising));
        checks.push(advertising._tag === "Success"
            ? check("advertising", "ok", "The keyboard service can advertise.")
            : check("advertising", "fail", describeProblem(advertising.failure)));
    }

    const listed = yield* Effect.result(provider.devices);
    const devices: ReadonlyArray<Device> = listed._tag === "Success" ? listed.success : [];
    checks.push(...listed._tag === "Success"
        ? deviceChecks(devices)
        : [ check("devices", "fail", describeProblem(listed.failure)) ]);
    return {
        adapter: hello.adapter,
        checks,
        devices,
        ok: checks.every((entry: Check) => entry.status !== "fail")
    };
}).pipe(Effect.ensuring(stopProvider));

const listDevices: _Flow<ReadonlyArray<Device>> = Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    return yield* provider.devices.pipe(Effect.mapError(toProblematic));
});

const deviceList = (devices: ReadonlyArray<Device>): string =>
    devices.length === 0
        ? "No headset is paired."
        : `Paired: ${ devices.map((device: Device, index: number) =>
            `${ index + 1 }. ${ device.name }`).join(", ") }.`;

export /**
        * Resolves an explicit query without changing the selected headset.
        *
        * @param query - A number, name, or id from the device list.
        */
const findDevice = (query: string): _Flow<Device> => Effect.gen(function* ()
{
    const match = matchDevice(yield* listDevices, query);
    if (match._tag === "Found")
    {
        return match.device;
    }
    return yield* Problematic.of(match._tag === "Ambiguous"
        ? {
            code: "AmbiguousDevice",
            guidance: [ "Use the device id from the devices command." ],
            message: "More than one device matches."
        }
        : {
            code: "UnknownDevice",
            guidance: [ "Run `vr-input-relay devices` to see paired headsets." ],
            message: "No paired device matches."
        });
});

export /**
        * Removes the matching headset's Windows Bluetooth bond.
        *
        * @param query - The headset to forget.
        */
const forgetDevice = (query: string): _Flow<Device> => Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    const device: Device = yield* findDevice(query);
    yield* provider.unpairDevice(device.id).pipe(Effect.mapError(toProblematic));
    return device;
});

export /**
        * Chooses and selects the target device. With a query, the matching device;
        * otherwise the {@link defaultDevice}. The selection is saved.
        *
        * @param query - The `--device` text, if any.
        */
const chooseTarget = (query: string | undefined): _Flow<Device> => Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    const devices: ReadonlyArray<Device> = yield* listDevices;
    let device: Device | null;
    if (query === undefined)
    {
        device = defaultDevice(devices);
        if (device === null)
        {
            return yield* Problematic.of({
                code: "NoSelection",
                guidance: [
                    "Pass `--device <number, name, or id>` to choose one.",
                    "Run `vr-input-relay pair` if the headset is not paired yet."
                ],
                message: `No headset is selected. ${ deviceList(devices) }`
            });
        }
    }
    else
    {
        const match = matchDevice(devices, query);
        switch (match._tag)
        {
            case "Found":
                device = match.device;
                break;
            case "Ambiguous":
                return yield* Problematic.of({
                    code: "AmbiguousDevice",
                    guidance: [ "Use the number or id that `vr-input-relay devices` shows." ],
                    message: `"${ query }" matches ` +
                        `${ match.candidates.map((entry: Device) => entry.name).join(", ") }.`
                });
            case "NotFound":
                return yield* Problematic.of({
                    code: "UnknownDevice",
                    guidance: [
                        "Run `vr-input-relay devices` to see paired headsets.",
                        "Run `vr-input-relay pair` to pair a new headset."
                    ],
                    message: `No paired device matches "${ query }". ${ deviceList(devices) }`
                });
        }
    }

    return device.selected
        ? device
        : yield* provider.selectDevice(device.id).pipe(Effect.mapError(toProblematic));
});

export /**
        * Waits until a device is ready for input, describing each readiness change.
        *
        * @param deviceId - The device to wait for.
        * @param timeout - How long to wait.
        * @param say - Receives progress lines.
        */
const awaitReady = (
    deviceId: string,
    timeout: Duration.Input,
    say: Say
): _Flow<Device> => Effect.suspend(() =>
{
    let last: Readiness | null = null;
    const poll: _Flow<Device> = Effect.gen(function* ()
    {
        while (true)
        {
            const device: Device | undefined = (yield* listDevices).find((entry: Device) =>
                sameId(entry.id, deviceId));
            if (device === undefined)
            {
                return yield* Problematic.of({
                    code: "UnknownDevice",
                    guidance: [ "Run `vr-input-relay pair` to pair the headset again." ],
                    message: "The selected headset is no longer paired with this PC."
                });
            }
            if (device.readiness === "ready")
            {
                return device;
            }
            if (device.readiness !== last)
            {
                last = device.readiness;
                const problem: Problem | null = readinessProblem(device.readiness);
                if (problem !== null)
                {
                    yield* say(`Waiting for ${ device.name }. ${ formatProblem(problem) }`);
                }
            }
            yield* Effect.sleep(pollInterval);
        }
    });

    return poll.pipe(Effect.timeoutOrElse({
        duration: timeout,
        orElse: () =>
        {
            const problem: Problem | null = last === null ? null : readinessProblem(last);
            return Effect.fail(Problematic.of({
                code: "NotReady",
                guidance: problem?.guidance ?? [],
                message: "The headset did not become ready within " +
                    `${ Duration.format(Duration.fromInputUnsafe(timeout)) }.` +
                    (problem === null ? "" : ` ${ problem.message }`)
            }));
        }
    }));
});

export /**
        * Pairing instructions shown while the PC is discoverable.
        *
        * @param pcName - The name the headset lists for this PC.
        */
const pairingSteps = (pcName: string): ReadonlyArray<string> => [
    `This PC is discoverable as a Bluetooth keyboard named ${ pcName }.`,
    "On the headset, open Settings > Devices > Bluetooth and choose Pair new device.",
    "Compare the code in the VR Input Relay dialog with the headset's code and select Pair on both devices.",
    `If the keyboard does not connect after pairing, select the saved ${ pcName } entry on the headset.`,
    "If pairing stalls after you confirm the code, turn Bluetooth off and on in Windows, then pair again."
];

export /**
        * Makes the PC discoverable and waits for a new headset to pair and
        * subscribe. Selects and saves the new device. Advertising stays on, so a
        * caller can forward to it without restarting the helper.
        *
        * @param options - The PC name to show, how long to wait, and the progress sink.
        */
const pairHeadset = (options: {
    readonly pcName: string;
    readonly say: Say;
    readonly timeout: Duration.Input;
}): _Flow<Device> => Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    return yield* Effect.gen(function* ()
    {
        const before: ReadonlyArray<Device> = yield* listDevices;
        const readyBefore: Set<string> = new Set(before
            .filter((device: Device) => device.readiness === "ready")
            .map((device: Device) => device.id.toLowerCase()));
        yield* provider.request("pairing.start", {}).pipe(Effect.mapError(toProblematic));
        for (const step of pairingSteps(options.pcName))
        {
            yield* options.say(step);
        }
        for (const device of before.filter((entry: Device) => readyBefore.has(entry.id.toLowerCase())))
        {
            yield* options.say(`${ device.name } is already paired and ready. Waiting for another headset.`);
        }

        const seen: Map<string, Readiness> = new Map(before.map((device: Device) =>
            [ device.id.toLowerCase(), device.readiness ]));
        const wait: _Flow<Device> = Effect.gen(function* ()
        {
            while (true)
            {
                yield* Effect.sleep(pollInterval);
                for (const device of yield* listDevices)
                {
                    const key: string = device.id.toLowerCase();
                    if (device.readiness === "ready" && !readyBefore.has(key))
                    {
                        return device;
                    }
                    if (seen.get(key) !== device.readiness)
                    {
                        seen.set(key, device.readiness);
                        const problem: Problem | null = readinessProblem(device.readiness);
                        if (problem !== null && device.readiness !== "noSubscription")
                        {
                            yield* options.say(`${ device.name }: ${ formatProblem(problem) }`);
                        }
                    }
                }
            }
        });

        const paired: Device = yield* wait.pipe(Effect.timeoutOrElse({
            duration: options.timeout,
            orElse: () => Effect.fail(Problematic.of({
                code: "PairingTimeout",
                guidance: pairingSteps(options.pcName).slice(1),
                message: "No new headset paired and connected in time."
            }))
        }));
        const selected: Device = yield* provider.selectDevice(paired.id).pipe(Effect.mapError(toProblematic));
        yield* options.say(`Paired with ${ selected.name }. It is selected for forwarding.`);
        return selected;
    }).pipe(Effect.ensuring(provider.request("pairing.stop", {}).pipe(Effect.ignore)));
});

/** How one forwarding session ended. */
type _SessionEnd =
    | { readonly _tag: "Released" }
    | { readonly _tag: "Stopped"; readonly reason: ConnectionClosed };

/*
 * Waits for the session that was just started to end. State events from before
 * the session are still queued, so first skip to the "active" state, then wait
 * for "idle".
 */
const awaitSessionEnd = (events: PubSub.Subscription<ProviderEvent>): Effect.Effect<_SessionEnd> =>
    Effect.gen(function* ()
    {
        let active: boolean = false;
        while (true)
        {
            const event: ProviderEvent = yield* PubSub.take(events);
            if (event._tag === "Stopped")
            {
                return event.reason === "requested"
                    ? { _tag: "Released" }
                    : { _tag: "Stopped", reason: event.reason };
            }
            if (event._tag === "Helper" && event.event.event === "state")
            {
                if (event.event.session === "active")
                {
                    active = true;
                }
                else if (active)
                {
                    return { _tag: "Released" };
                }
            }
        }
    });

/** Options for {@link forward}. */
export interface ForwardOptions
{
    /** The device to forward to. It must already be selected. */
    readonly deviceId: string;

    /**
     * Asks whether to forward again after the user releases capture. Completing
     * with false ends forwarding.
     */
    readonly resume: Effect.Effect<boolean>;

    /** Receives progress lines. */
    readonly say: Say;

    /** How long to wait for the device to be ready before each session. */
    readonly wait: Duration.Input;
}

export /**
        * Forwards the keyboard to a device until the user declines to resume.
        * Advertising must already be on. Each round waits for the device, starts
        * capture, and waits for Ctrl+Alt+F12, a disconnect, or another release.
        *
        * @param options - The target, timing, and prompts.
        */
const forward = (options: ForwardOptions): _Flow<void, Scope.Scope> => Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    const events: PubSub.Subscription<ProviderEvent> = yield* provider.subscribe;
    while (true)
    {
        const device: Device = yield* awaitReady(options.deviceId, options.wait, options.say);
        const started: CommandResult<"session.start"> = yield* provider.startSession.pipe(
            Effect.mapError(toProblematic)
        );
        yield* options.say(`Forwarding the keyboard to ${ started.device.name }. Windows typing is paused.`);
        yield* options.say("Press Ctrl+Alt+F12 to stop forwarding and restore Windows typing.");
        const ended: _SessionEnd = yield* awaitSessionEnd(events);
        if (ended._tag === "Stopped")
        {
            return yield* toProblematic(ended.reason);
        }

        yield* options.say("Forwarding stopped. Windows typing is restored.");
        const after: Device | undefined = (yield* listDevices).find((entry: Device) =>
            sameId(entry.id, device.id));
        const problem: Problem | null = after === undefined ? null : readinessProblem(after.readiness);
        if (problem !== null)
        {
            yield* options.say(formatProblem(problem));
        }
        if (!(yield* options.resume))
        {
            return;
        }
    }
});

export /**
        * Turns on advertising if it is off, so a bonded headset can reconnect.
        * Advertising that is already on is left as it is.
        */
const ensureAdvertising: _Flow<void> = Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    const status: CommandResult<"status"> = yield* provider.status.pipe(Effect.mapError(toProblematic));
    if (status.advertising !== "Started")
    {
        yield* provider.startAdvertising(reconnectAdvertising).pipe(Effect.mapError(toProblematic));
    }
});
