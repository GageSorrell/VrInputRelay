/**
 * Plain-language explanations and next steps for runtime failures, adapter
 * problems, and device readiness, plus device lookup for `--device`.
 *
 * Everything here is pure, so the interactive CLI and the JSON service give
 * the same advice for the same state.
 *
 * @module vr-input-relay/Guidance
 *
 * @file      Guidance.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import type { Adapter, Device, Readiness } from "./Protocol.ts";
import {
    AdapterUnavailable,
    HelperCommandFailed,
    HelperExited,
    ProtocolMismatch,
    ProtocolViolation,
    ProviderBusy
} from "./Errors.ts";
import { Effect, Predicate, Schema } from "effect";
import { CliError } from "effect/cli";

/** A failure as shown to a person or sent to a service client. */
export interface Problem
{
    /** A stable code, such as `AdapterUnavailable` or a helper error code like `NotReady`. */
    readonly code: string;

    /** Steps the user can take, most likely first. May be empty. */
    readonly guidance: ReadonlyArray<string>;

    /** What went wrong. */
    readonly message: string;
}

/** A failure that already carries its own explanation, raised by the CLI and the service. */
export class Problematic extends Schema.TaggedError<Problematic>()("Problematic", {
    code: Schema.String,
    guidance: Schema.Array(Schema.String),
    message: Schema.String
})
{
    /**
     * Wraps a {@link Problem}.
     *
     * @param problem - The explanation to carry.
     */
    static readonly of = (problem: Problem): Problematic => new Problematic({
        code: problem.code,
        guidance: problem.guidance,
        message: problem.message
    });

    /** The message and steps, which `Command.run` prints instead of a stack trace. */
    override get [CliError.userMessage](): string
    {
        return formatProblem(this);
    }
}

export /**
        * Formats a problem as a message followed by indented steps.
        *
        * @param problem - The problem to show.
        */
const formatProblem = (problem: Problem): string =>
    [ problem.message, ...problem.guidance.map((step: string) => `  - ${ step }`) ].join("\n");

const radioSteps: ReadonlyArray<string> = [
    "Turn Bluetooth on in Settings > Bluetooth & devices.",
    "If it is already on, turn it off and on again, then retry.",
    "Run `vr-input-relay doctor` to check the adapter."
];

const reconnectSteps: ReadonlyArray<string> = [
    "Wake the headset; it reconnects to a paired keyboard on its own.",
    "If it does not reconnect within a minute, open Settings > Devices > Bluetooth on the headset " +
        "and select the PC's keyboard entry."
];

const repairSteps: ReadonlyArray<string> = [
    "Forget the PC's keyboard entry on the headset, then run `vr-input-relay pair` to pair it again."
];

const helperCodeGuidance: Readonly<Record<string, ReadonlyArray<string>>> = {
    AdvertisingFailed: [
        "Close other apps that use Bluetooth advertising, then retry.",
        "Turn Bluetooth off and on in Windows, then retry."
    ],
    Bluetooth: [ ...reconnectSteps, ...radioSteps.slice(1, 2) ],
    NoSelection: [
        "Choose a headset: pass `--device <name, number, or id>` on the command line, " +
            "or send `device.select` to the service.",
        "Run `vr-input-relay devices` to see paired headsets.",
        "Run `vr-input-relay pair` if the headset is not paired yet."
    ],
    NotReady: reconnectSteps,
    SessionActive: [ "Press Ctrl+Alt+F12 or stop forwarding first." ],
    UnknownDevice: [
        "Run `vr-input-relay devices` to see paired headsets.",
        "Run `vr-input-relay pair` to pair a new headset."
    ]
};

export /**
        * Explains a failure from the runtime, the helper, or preferences.
        *
        * @param error - Any failure. Tagged runtime errors get specific advice.
        */
const describeProblem = (error: unknown): Problem =>
{
    if (error instanceof Problematic)
    {
        return { code: error.code, guidance: error.guidance, message: error.message };
    }
    if (error instanceof AdapterUnavailable)
    {
        return { code: "AdapterUnavailable", guidance: radioSteps, message: error.message };
    }
    if (error instanceof ProviderBusy)
    {
        return {
            code: "ProviderBusy",
            guidance: [
                "Close the other vr-input-relay window, service, or desktop app, then retry.",
                "Only one program at a time can present this PC as a keyboard."
            ],
            message: error.message
        };
    }
    if (error instanceof HelperCommandFailed)
    {
        return { code: error.code, guidance: helperCodeGuidance[error.code] ?? [], message: error.message };
    }
    if (error instanceof HelperExited)
    {
        return {
            code: error.fatal?.code ?? "HelperExited",
            guidance: [ "Run `vr-input-relay doctor` to check Bluetooth, then retry." ],
            message: error.message
        };
    }
    if (error instanceof ProtocolMismatch || error instanceof ProtocolViolation)
    {
        return {
            code: error._tag,
            guidance: [ "Rebuild the helper with `dotnet build Package/KeyboardPrototype -c Release`." ],
            message: error.message
        };
    }
    if (error instanceof Error && Predicate.hasProperty(error, "_tag") && Predicate.isString(error._tag))
    {
        /* HelperNotFound, timeouts, spawn failures, preferences: the message already says what to do. */
        return { code: error._tag, guidance: [], message: error.message };
    }
    return {
        code: "Internal",
        guidance: [],
        message: error instanceof Error ? error.message : String(error)
    };
};

export /**
        * Replaces any failure with a {@link Problematic} that explains it.
        *
        * @param effect - The effect whose failures to explain.
        */
const explain = <A, E, R>(effect: Effect.Effect<A, E, R>): Effect.Effect<A, Problematic, R> =>
    Effect.mapError(effect, (error: E): Problematic =>
        error instanceof Problematic ? error : Problematic.of(describeProblem(error)));

export /**
        * Problems with the adapter that stop the PC from acting as a keyboard.
        *
        * @param adapter - The adapter as the helper reports it.
        */
const adapterProblems = (adapter: Adapter): ReadonlyArray<Problem> =>
{
    const problems: Array<Problem> = [];
    if (adapter.radio !== "On")
    {
        problems.push({
            code: "RadioOff",
            guidance: radioSteps,
            message: `The Bluetooth radio is ${ adapter.radio }.`
        });
    }
    if (!adapter.lowEnergy)
    {
        problems.push({
            code: "NoLowEnergy",
            guidance: [ "Use a Bluetooth 4.0 or newer adapter, such as a USB Bluetooth 5 dongle." ],
            message: `${ adapter.name } does not support Bluetooth Low Energy.`
        });
    }
    else if (!adapter.peripheralRole)
    {
        problems.push({
            code: "NoPeripheralRole",
            guidance: [
                "Update the Bluetooth driver from the adapter or PC maker.",
                "If that does not help, use an adapter that supports the LE peripheral role."
            ],
            message: `${ adapter.name } cannot act as a Bluetooth LE peripheral.`
        });
    }
    return problems;
};

export /**
        * What a device's readiness means and how to make it ready. Returns null
        * for a ready device.
        *
        * @param readiness - The device's readiness.
        */
const readinessProblem = (readiness: Readiness): Problem | null =>
{
    switch (readiness)
    {
        case "ready":
            return null;
        case "notEncrypted":
            return {
                code: "notEncrypted",
                guidance: [
                    "Compare the pairing codes in Windows and on the headset, then select Pair on both.",
                    "If pairing stalls after confirming the code, turn Bluetooth off and on in Windows, " +
                        "then pair again.",
                    ...repairSteps
                ],
                message: "The headset is not paired with encryption yet."
            };
        case "disconnected":
            return {
                code: "disconnected",
                guidance: reconnectSteps,
                message: "The headset is not connected."
            };
        case "notificationFailed":
            return {
                code: "notificationFailed",
                guidance: reconnectSteps,
                message: "Sending to the headset failed; waiting for it to reconnect."
            };
        case "suspended":
            return {
                code: "suspended",
                guidance: [ "Wake the headset. Input resumes when it asks for keyboard reports again." ],
                message: "The headset has paused keyboard input, usually because it is asleep."
            };
        case "noSubscription":
            return {
                code: "noSubscription",
                guidance: [ ...reconnectSteps, ...repairSteps ],
                message: "The headset is paired but has not connected and subscribed to keyboard input."
            };
        case "unresolved":
            return {
                code: "unresolved",
                guidance: [ "Wait for the headset to reconnect.", ...repairSteps ],
                message: "Windows cannot find the headset right now."
            };
    }
};

/** The result of matching `--device` against the device list. */
export type DeviceMatch =
    | { readonly _tag: "Found"; readonly device: Device }
    | { readonly _tag: "Ambiguous"; readonly candidates: ReadonlyArray<Device> }
    | { readonly _tag: "NotFound" };

export /**
        * Finds the device a user means. A query matches, in order: a 1-based
        * number from `devices`, an exact id, an exact name, then a unique part of
        * a name. Text matching ignores case.
        *
        * @param devices - The devices in `devices` order.
        * @param query - The user's text.
        */
const matchDevice = (devices: ReadonlyArray<Device>, query: string): DeviceMatch =>
{
    const text: string = query.trim();
    const lower: string = text.toLowerCase();
    const found = (device: Device): DeviceMatch => ({ _tag: "Found", device });
    const pick = (candidates: ReadonlyArray<Device>): DeviceMatch | null =>
    {
        if (candidates.length === 1 && candidates[0] !== undefined)
        {
            return found(candidates[0]);
        }
        return candidates.length > 1 ? { _tag: "Ambiguous", candidates } : null;
    };

    if (/^\d+$/u.test(text))
    {
        const device: Device | undefined = devices[Number(text) - 1];
        if (device !== undefined)
        {
            return found(device);
        }
    }

    return pick(devices.filter((device: Device) => device.id.toLowerCase() === lower))
        ?? pick(devices.filter((device: Device) => device.name.toLowerCase() === lower))
        ?? (lower.length === 0
            ? null
            : pick(devices.filter((device: Device) => device.name.toLowerCase().includes(lower))))
        ?? { _tag: "NotFound" };
};

export /**
        * The device to forward to when the user names none: the selected device,
        * otherwise the only ready device, otherwise the only device named like a
        * Quest. Windows also lists other paired BLE devices, such as mice, so an
        * unrelated device is never chosen on its own.
        *
        * @param devices - The current devices.
        */
const defaultDevice = (devices: ReadonlyArray<Device>): Device | null =>
{
    const only = (candidates: ReadonlyArray<Device>): Device | null =>
        candidates.length === 1 ? candidates[0] ?? null : null;
    return devices.find((device: Device) => device.selected)
        ?? only(devices.filter((device: Device) => device.readiness === "ready"))
        ?? only(devices.filter((device: Device) => /quest/iu.test(device.name)));
};
