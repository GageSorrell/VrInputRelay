/**
 * Schemas for the newline-delimited JSON protocol between this runtime and the
 * native helper (`KeyboardPrototype.exe --service`).
 *
 * Commands go to the helper's stdin; responses and events come back on its
 * stdout, one JSON object per line. Every message is decoded strictly: an
 * unknown field fails decoding. Because no schema here has a field for key
 * presses, captured keystrokes cannot cross the IPC boundary unnoticed.
 *
 * @module vr-input-relay/Protocol
 *
 * @file      Protocol.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { Schema } from "effect";

export /** The protocol version both sides must agree on during the handshake. */
const ProtocolVersion: number = 1;

export /** The longest line, in UTF-16 code units, that either side accepts. Matches the helper. */
const MaxLineLength: number = 64 * 1024;

export /** The default Bluetooth adapter as the helper sees it. */
const Adapter = Schema.Struct({
    lowEnergy: Schema.Boolean,
    name: Schema.String,
    peripheralRole: Schema.Boolean,
    radio: Schema.String
});

/** The decoded shape of {@link Adapter}. */
export type Adapter = typeof Adapter.Type;

export /** Why a device can or cannot receive input. Matches `KeyboardReadiness` in the helper. */
const Readiness = Schema.Literals([
    "ready",
    "notEncrypted",
    "disconnected",
    "notificationFailed",
    "suspended",
    "noSubscription",
    "unresolved"
]);

/** The decoded shape of {@link Readiness}. */
export type Readiness = typeof Readiness.Type;

export /** A paired or subscribed Bluetooth host. */
const Device = Schema.Struct({
    bootSubscribed: Schema.Boolean,
    connected: Schema.Boolean,
    id: Schema.String,
    name: Schema.String,
    paired: Schema.Boolean,
    protection: Schema.String,
    protocol: Schema.Literals([ "Report", "Boot" ]),
    readiness: Readiness,
    reportSubscribed: Schema.Boolean,
    selected: Schema.Boolean,
    suspended: Schema.Boolean
});

/** The decoded shape of {@link Device}. */
export type Device = typeof Device.Type;

export /** Whether keyboard capture is forwarding to the selected device. */
const SessionState = Schema.Literals([ "idle", "active" ]);

/** The decoded shape of {@link SessionState}. */
export type SessionState = typeof SessionState.Type;

const stateFields = {
    advertising: Schema.String,
    discoverable: Schema.Boolean,
    selectedDeviceId: Schema.NullOr(Schema.String),
    session: SessionState
};

export /** Provider state included in state events and several command results. */
const HelperState = Schema.Struct(stateFields);

/** The decoded shape of {@link HelperState}. */
export type HelperState = typeof HelperState.Type;

const Empty = Schema.Struct({});

export /**
        * Every command the helper accepts, with its arguments and the shape of its
        * successful result. The keys are the wire names.
        */
const Commands = {
    "advertising.start": {
        args: Schema.Struct({ discoverable: Schema.Boolean }),
        result: HelperState
    },
    "advertising.stop": { args: Empty, result: HelperState },
    "device.select": {
        args: Schema.Struct({ deviceId: Schema.NonEmptyString }),
        result: Schema.Struct({ device: Device })
    },
    "device.unpair": {
        args: Schema.Struct({ deviceId: Schema.NonEmptyString }),
        result: Empty
    },
    "devices.list": {
        args: Empty,
        result: Schema.Struct({ devices: Schema.Array(Device) })
    },
    "key.test": { args: Empty, result: Empty },
    "pairing.start": { args: Empty, result: HelperState },
    "pairing.stop": { args: Empty, result: Empty },
    "session.start": {
        args: Empty,
        result: Schema.Struct({ ...stateFields, device: Device })
    },
    "session.stop": { args: Empty, result: HelperState },
    shutdown: { args: Empty, result: Empty },
    status: {
        args: Empty,
        result: Schema.Struct({ ...stateFields, adapter: Adapter, devices: Schema.Array(Device) })
    }
} as const;

/** A command's wire name. */
export type CommandName = keyof typeof Commands;

/** The arguments a command takes. */
export type CommandArgs<K extends CommandName> = typeof Commands[K]["args"]["Type"];

/** The decoded result of a command. */
export type CommandResult<K extends CommandName> = typeof Commands[K]["result"]["Type"];

export /** All command names, for help text and parity checks. */
const CommandNames: ReadonlyArray<CommandName> = Object.keys(Commands) as Array<CommandName>;

export /** A successful response. `result` is decoded later against the command's own schema. */
const SuccessResponse = Schema.Struct({
    id: Schema.Int.check(Schema.isGreaterThan(0)),
    ok: Schema.Literal(true),
    result: Schema.Record(Schema.String, Schema.Unknown),
    type: Schema.Literal("response")
});

export /** A failed response with the helper's error code. */
const FailureResponse = Schema.Struct({
    error: Schema.Struct({ code: Schema.String, message: Schema.String }),
    id: Schema.Int.check(Schema.isGreaterThan(0)),
    ok: Schema.Literal(false),
    type: Schema.Literal("response")
});

export /** Sent once after the helper owns the provider lock and has built the HID service. */
const HelloEvent = Schema.Struct({
    adapter: Adapter,
    event: Schema.Literal("hello"),
    pid: Schema.Int,
    protocol: Schema.Int,
    type: Schema.Literal("event")
});

/** The decoded shape of {@link HelloEvent}. */
export type HelloEvent = typeof HelloEvent.Type;

export /** Sent whenever advertising, subscriptions, selection, or the session change. */
const StateEvent = Schema.Struct({
    ...stateFields,
    event: Schema.Literal("state"),
    reason: Schema.String,
    type: Schema.Literal("event")
});

/** The decoded shape of {@link StateEvent}. */
export type StateEvent = typeof StateEvent.Type;

export /** The helper rejected a command line that had no usable id. */
const ProtocolErrorEvent = Schema.Struct({
    code: Schema.String,
    event: Schema.Literal("protocolError"),
    message: Schema.String,
    type: Schema.Literal("event")
});

/** The decoded shape of {@link ProtocolErrorEvent}. */
export type ProtocolErrorEvent = typeof ProtocolErrorEvent.Type;

export /** Sent immediately before the helper exits because it cannot run. */
const FatalEvent = Schema.Struct({
    code: Schema.String,
    event: Schema.Literal("fatal"),
    message: Schema.String,
    type: Schema.Literal("event")
});

export /** Any message the helper may write to stdout. */
const HelperMessage = Schema.Union([
    SuccessResponse,
    FailureResponse,
    HelloEvent,
    StateEvent,
    ProtocolErrorEvent,
    FatalEvent
]);

/** The decoded shape of {@link HelperMessage}. */
export type HelperMessage = typeof HelperMessage.Type;

/** Events published to subscribers after the handshake. */
export type HelperEvent = ProtocolErrorEvent | StateEvent;

export /** Strict decoding: unknown fields are errors, so nothing unexpected passes silently. */
const StrictParse = { errors: "first", onExcessProperty: "error" } as const;
