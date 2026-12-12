/**
 * JSON service mode (`serve --json`) for the desktop wrapper.
 *
 * The client writes one JSON command per line to stdin. The service writes
 * one JSON object per line to stdout and nothing else: responses that echo
 * the command's `id`, and events. It keeps one helper running, so capture can
 * start and stop any number of times. If the helper exits, the next command
 * starts it again. End of input, or a `shutdown` command, ends capture, stops
 * the helper, and ends the service.
 *
 * Input is never echoed, and no message carries key presses.
 *
 * @module vr-input-relay/Service
 *
 * @file      Service.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { Effect, Fiber, PubSub, Schema, type Scope, Stream } from "effect";
import { MaxLineLength, StrictParse } from "./Protocol.ts";
import { type Problem, type Problematic, describeProblem, explain } from "./Guidance.ts";
import { Provider, type ProviderEvent } from "./Provider.ts";
import { ensureAdvertising, findDevice, forgetDevice } from "./Forwarding.ts";
import { ProtocolViolation } from "./Errors.ts";
import { frames } from "./Framing.ts";

export /** The service protocol version, sent in the `ready` event. */
const ServiceProtocolVersion: number = 1;

const Id = Schema.Int.check(Schema.isGreaterThan(0));
const DeviceQuery = Schema.NonEmptyString;

export /** Every command the service accepts. */
const ServiceRequest = Schema.Union([
    Schema.Struct({ command: Schema.Literal("status"), id: Id }),
    Schema.Struct({ command: Schema.Literal("devices"), id: Id }),
    Schema.Struct({ command: Schema.Literal("device.select"), device: DeviceQuery, id: Id }),
    Schema.Struct({ command: Schema.Literal("device.unpair"), device: DeviceQuery, id: Id }),
    Schema.Struct({ command: Schema.Literal("advertising.start"), discoverable: Schema.Boolean, id: Id }),
    Schema.Struct({ command: Schema.Literal("advertising.stop"), id: Id }),
    Schema.Struct({ command: Schema.Literal("pairing.start"), id: Id }),
    Schema.Struct({ command: Schema.Literal("pairing.stop"), id: Id }),
    Schema.Struct({
        command: Schema.Literal("session.start"),
        device: Schema.optionalKey(DeviceQuery),
        id: Id
    }),
    Schema.Struct({ command: Schema.Literal("session.stop"), id: Id }),
    Schema.Struct({ command: Schema.Literal("key.test"), id: Id }),
    Schema.Struct({ command: Schema.Literal("shutdown"), id: Id })
]);

/** The decoded shape of {@link ServiceRequest}. */
export type ServiceRequest = typeof ServiceRequest.Type;

/* Reads only the id of a command that failed strict decoding, so the failure can be answered. */
const RequestId = Schema.Struct({ id: Id });

/** One line of service output. */
export type ServiceMessage = Readonly<Record<string, unknown>>;

/** Options for {@link serve}. */
export interface ServeOptions
{
    /** Writes one message as a line of stdout. */
    readonly emit: (message: ServiceMessage) => Effect.Effect<void>;

    /** The client's commands as bytes. */
    readonly input: Stream.Stream<Uint8Array, unknown>;

    /** This package's version, reported in the `ready` event. */
    readonly version: string;
}

const problemJson = (problem: Problem): ServiceMessage =>
    ({ code: problem.code, guidance: problem.guidance, message: problem.message });

export /**
        * Translates a provider event into a service event.
        *
        * @param event - The provider event.
        */
const serviceEvent = (event: ProviderEvent): ServiceMessage =>
{
    switch (event._tag)
    {
        case "Started":
            return { adapter: event.hello.adapter, event: "started", pid: event.hello.pid, type: "event" };
        case "SelectionNotRestored":
            return {
                deviceId: event.deviceId,
                event: "selectionNotRestored",
                message: event.reason,
                type: "event"
            };
        case "Stopped":
            return event.reason === "requested"
                ? { event: "stopped", reason: "requested", type: "event" }
                : {
                    error: problemJson(describeProblem(event.reason)),
                    event: "stopped",
                    reason: "exited",
                    type: "event"
                };
        case "Helper":
            return event.event.event === "state"
                ? { ...event.event }
                : {
                    code: event.event.code,
                    event: "helperProtocolError",
                    message: event.event.message,
                    type: "event"
                };
    }
};

const protocolError = (code: string, message: string): ServiceMessage =>
    ({ code, event: "protocolError", message, type: "event" });

const parseJson = (line: string): unknown =>
{
    try
    {
        return JSON.parse(line) as unknown;
    }
    catch
    {
        return undefined;
    }
};

type _Handled = Effect.Effect<ServiceMessage, Problematic, Provider>;

type _Restore = <A, E, R>(effect: Effect.Effect<A, E, R>) => Effect.Effect<A, E, R>;

/** Runs one decoded command against a running provider. */
const execute = (request: ServiceRequest): _Handled => Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    switch (request.command)
    {
        case "status":
            return yield* explain(provider.status);
        case "devices":
            return { devices: yield* explain(provider.devices) };
        case "device.select":
        {
            const device = yield* findDevice(request.device);
            return { device: yield* explain(provider.selectDevice(device.id)) };
        }
        case "device.unpair":
        {
            yield* forgetDevice(request.device);
            return {};
        }
        case "advertising.start":
            return yield* explain(provider.startAdvertising({ discoverable: request.discoverable }));
        case "advertising.stop":
            return yield* explain(provider.stopAdvertising);
        case "pairing.start":
            return yield* explain(provider.request("pairing.start", {}));
        case "pairing.stop":
            return yield* explain(provider.request("pairing.stop", {}));
        case "session.start":
        {
            if (request.device !== undefined)
            {
                const device = yield* findDevice(request.device);
                yield* explain(provider.selectDevice(device.id));
            }
            yield* ensureAdvertising;
            return yield* explain(provider.startSession);
        }
        case "session.stop":
            return yield* explain(provider.stopSession);
        case "key.test":
            yield* explain(provider.sendTestKey);
            return {};
        case "shutdown":
            /* The service stops the helper after answering, so `stopped` is the last message. */
            return {};
    }
});

export /**
        * Runs the service until input ends or a `shutdown` command arrives.
        *
        * @param options - Where commands come from and where output goes.
        */
const serve = (
    options: ServeOptions
): Effect.Effect<void, never, Provider | Scope.Scope> => Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    const emit = (message: ServiceMessage): Effect.Effect<void> =>
        Effect.uninterruptible(options.emit(message));
    const events: PubSub.Subscription<ProviderEvent> = yield* provider.subscribe;
    /* Take interruptibly, but finish writing an event once it is taken, so none is lost. */
    const relay: Fiber.Fiber<never> = yield* Effect.uninterruptibleMask((restore: _Restore) =>
        restore(PubSub.take(events)).pipe(
            Effect.flatMap((event: ProviderEvent) => emit(serviceEvent(event)))
        )).pipe(Effect.forever, Effect.forkScoped);

    /* Starts the helper and advertising when the helper is not running. */
    const ensureRunning: Effect.Effect<void, Problematic> = Effect.gen(function* ()
    {
        if (!(yield* provider.isRunning))
        {
            yield* explain(provider.start);
            yield* ensureAdvertising.pipe(Effect.provideService(Provider, provider));
        }
    });

    const respond = (
        id: number,
        outcome: Effect.Effect<ServiceMessage, Problematic, Provider>
    ): Effect.Effect<void, never, Provider> => outcome.pipe(
        Effect.matchEffect({
            onFailure: (error: Problematic) =>
                emit({ error: problemJson(error), id, ok: false, type: "response" }),
            onSuccess: (result: ServiceMessage) => emit({ id, ok: true, result, type: "response" })
        })
    );

    /* Handles one line. Returns true when the service should stop. */
    const handle = (line: string): Effect.Effect<boolean, never, Provider> => Effect.gen(function* ()
    {
        if (line.trim().length === 0)
        {
            return false;
        }

        const json: unknown = parseJson(line);
        if (json === undefined)
        {
            yield* emit(protocolError("MalformedCommand", "The command line is not valid JSON."));
            return false;
        }

        const decoded = Schema.decodeUnknownExit(ServiceRequest)(json, StrictParse);
        if (decoded._tag === "Failure")
        {
            const id = Schema.decodeUnknownExit(RequestId)(json);
            if (id._tag === "Failure")
            {
                yield* emit(protocolError("MalformedCommand", "A command needs a positive integer id."));
            }
            else
            {
                yield* emit({
                    error: {
                        code: "InvalidCommand",
                        guidance: [],
                        message: "The command is unknown or has a missing, unexpected, or mistyped field."
                    },
                    id: id.value.id,
                    ok: false,
                    type: "response"
                });
            }
            return false;
        }

        const request: ServiceRequest = decoded.value;
        if (request.command === "shutdown")
        {
            yield* respond(request.id, execute(request));
            return true;
        }

        yield* respond(request.id, ensureRunning.pipe(Effect.andThen(execute(request))));
        return false;
    });

    yield* emit({
        event: "ready",
        protocol: ServiceProtocolVersion,
        type: "event",
        version: options.version
    });
    yield* ensureRunning.pipe(Effect.catch((error: Problematic) =>
        emit({ error: problemJson(error), event: "error", type: "event" })));

    yield* options.input.pipe(
        frames(MaxLineLength),
        Stream.mapEffect(handle),
        Stream.takeUntil((stop: boolean) => stop),
        Stream.runDrain,
        Effect.catch((error: unknown) => error instanceof ProtocolViolation
            ? emit(protocolError("LineTooLong", `A command line exceeded ${ MaxLineLength } characters.`))
            : Effect.void)
    );

    /* Stop the helper, then flush the events it produced, including the final stopped event. */
    yield* provider.stop;
    yield* Fiber.interrupt(relay);
    for (const event of yield* PubSub.takeUpTo(events, Number.MAX_SAFE_INTEGER))
    {
        yield* emit(serviceEvent(event));
    }
});
