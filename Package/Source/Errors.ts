/**
 * Typed failures raised by the runtime, the helper connection, and preferences.
 *
 * None of these errors carry raw helper output, so a malformed or unexpected
 * message can never leak its contents into logs or JSON service output.
 *
 * @module vr-input-relay/Errors
 *
 * @file      Errors.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { Schema } from "effect";

export /** A fatal report the helper sent before exiting. */
const HelperFatal = Schema.Struct({
    code: Schema.String,
    message: Schema.String
});

/** The decoded shape of {@link HelperFatal}. */
export type HelperFatal = typeof HelperFatal.Type;

/** The native helper executable could not be found. */
export class HelperNotFound extends Schema.TaggedError<HelperNotFound>()("HelperNotFound", {
    searched: Schema.Array(Schema.String)
})
{
    override get message(): string
    {
        return "The native helper is not built. Run `dotnet build Package/KeyboardPrototype -c Release`, " +
            "or set VR_INPUT_RELAY_HELPER to its path.";
    }
}

/** The operating system refused to start the helper process. */
export class HelperSpawnFailed extends Schema.TaggedError<HelperSpawnFailed>()("HelperSpawnFailed", {
    cause: Schema.Defect()
})
{
    override get message(): string
    {
        return "The native helper could not be started.";
    }
}

/** The helper did not finish its startup handshake in time. */
export class HelperStartTimeout extends Schema.TaggedError<HelperStartTimeout>()("HelperStartTimeout", {
    milliseconds: Schema.Number
})
{
    override get message(): string
    {
        return `The native helper did not become ready within ${ this.milliseconds } ms.`;
    }
}

/** The helper process ended, with the fatal report it sent if any. */
export class HelperExited extends Schema.TaggedError<HelperExited>()("HelperExited", {
    exitCode: Schema.NullOr(Schema.Number),
    fatal: Schema.NullOr(HelperFatal)
})
{
    override get message(): string
    {
        return this.fatal === null
            ? `The native helper exited unexpectedly (exit code ${ this.exitCode ?? "unknown" }).`
            : this.fatal.message;
    }
}

export /** Why the helper's output was rejected. */
const ProtocolViolationReason = Schema.Literals([
    "invalidJson",
    "invalidMessage",
    "lineTooLong",
    "unexpectedHandshake",
    "invalidResult"
]);

/** The decoded shape of {@link ProtocolViolationReason}. */
export type ProtocolViolationReason = typeof ProtocolViolationReason.Type;

/**
 * The helper wrote output that does not match the protocol. The runtime stops
 * trusting a helper after one violation and terminates it. Only the reason and
 * the line length are kept, never the offending text.
 */
export class ProtocolViolation extends Schema.TaggedError<ProtocolViolation>()("ProtocolViolation", {
    length: Schema.Number,
    reason: ProtocolViolationReason
})
{
    override get message(): string
    {
        return `The native helper sent an invalid message (${ this.reason }, ${ this.length } characters).`;
    }
}

/** The helper speaks a different protocol version than this runtime. */
export class ProtocolMismatch extends Schema.TaggedError<ProtocolMismatch>()("ProtocolMismatch", {
    actual: Schema.Number,
    expected: Schema.Number
})
{
    override get message(): string
    {
        return `The native helper speaks protocol ${ this.actual }, ` +
            `but this runtime needs ${ this.expected }. Rebuild the helper.`;
    }
}

/** The helper rejected a command. `code` is one of the helper's error codes, such as `NotReady`. */
export class HelperCommandFailed extends Schema.TaggedError<HelperCommandFailed>()("HelperCommandFailed", {
    code: Schema.String,
    command: Schema.String,
    detail: Schema.String
})
{
    override get message(): string
    {
        return this.detail;
    }
}

/** The helper did not answer a command in time. */
export class HelperCommandTimeout extends Schema.TaggedError<HelperCommandTimeout>()("HelperCommandTimeout", {
    command: Schema.String,
    milliseconds: Schema.Number
})
{
    override get message(): string
    {
        return `The native helper did not answer ${ this.command } within ${ this.milliseconds } ms.`;
    }
}

/** Another provider already owns the Bluetooth HID service, in this process or another. */
export class ProviderBusy extends Schema.TaggedError<ProviderBusy>()("ProviderBusy", {
    scope: Schema.Literals([ "process", "machine" ])
})
{
    override get message(): string
    {
        return this.scope === "process"
            ? "The keyboard provider is already running."
            : "Another VrInputRelay provider is already running on this PC.";
    }
}

/** The default Bluetooth adapter is missing, off, or cannot act as a BLE peripheral. */
export class AdapterUnavailable extends Schema.TaggedError<AdapterUnavailable>()("AdapterUnavailable", {
    detail: Schema.String
})
{
    override get message(): string
    {
        return this.detail;
    }
}

/** A command needs a running provider. */
export class ProviderNotRunning extends Schema.TaggedError<ProviderNotRunning>()("ProviderNotRunning", {})
{
    override get message(): string
    {
        return "The keyboard provider is not running.";
    }
}

/** Preferences could not be read or written. */
export class PreferencesError extends Schema.TaggedError<PreferencesError>()("PreferencesError", {
    cause: Schema.Defect(),
    path: Schema.String,
    reason: Schema.Literals([ "corrupt", "read", "write", "location" ])
})
{
    override get message(): string
    {
        switch (this.reason)
        {
            case "corrupt":
                return `Preferences at ${ this.path } are not valid. Delete the file to reset them.`;
            case "location":
                return "LOCALAPPDATA is not set, so preferences have no location.";
            default:
                return `Could not ${ this.reason } preferences at ${ this.path }.`;
        }
    }
}

/** Any failure that ends a helper connection. */
export type ConnectionClosed = HelperExited | ProtocolViolation;

/** Any failure from starting the helper. */
export type HelperStartError =
    | AdapterUnavailable
    | HelperExited
    | HelperNotFound
    | HelperSpawnFailed
    | HelperStartTimeout
    | ProtocolMismatch
    | ProtocolViolation
    | ProviderBusy;

/** Any failure from sending one command. */
export type HelperRequestError = ConnectionClosed | HelperCommandFailed | HelperCommandTimeout;
