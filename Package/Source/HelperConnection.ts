/**
 * A typed connection to one running helper process.
 *
 * The connection correlates responses with requests by id, publishes state
 * events, and turns process exit or invalid output into one typed reason that
 * fails every pending request. Closing the connection's scope first closes the
 * helper's stdin, which makes the helper end capture, stop advertising, and
 * exit. If it has not exited after a grace period, the helper is killed.
 *
 * @module vr-input-relay/HelperConnection
 *
 * @file      HelperConnection.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import {
    AdapterUnavailable,
    type ConnectionClosed,
    HelperCommandFailed,
    HelperCommandTimeout,
    HelperExited,
    type HelperFatal,
    type HelperRequestError,
    type HelperStartError,
    HelperStartTimeout,
    ProtocolMismatch,
    ProtocolViolation,
    ProviderBusy
} from "./Errors.ts";
import {
    type CommandArgs,
    type CommandName,
    type CommandResult,
    type HelloEvent,
    type HelperEvent,
    type HelperMessage,
    ProtocolVersion
} from "./Protocol.ts";
import { Deferred, Duration, Effect, PubSub, type Scope, Stream } from "effect";
import { decodeMessage, decodeResult, encodeCommand, frames } from "./Framing.ts";

/** The byte-level channel to a helper. The process implementation is in `HelperProcess.ts`. */
export interface HelperTransport
{
    /** Ends the helper's stdin. The helper treats end of input as a shutdown request. */
    readonly closeInput: Effect.Effect<void>;

    /** Waits for the process to exit and returns its exit code, or null when unknown. */
    readonly exitCode: Effect.Effect<number | null>;

    /** Terminates the process and its descendants. */
    readonly kill: Effect.Effect<void>;

    /** The helper's stdout. */
    readonly output: Stream.Stream<Uint8Array, unknown>;

    /** Writes one complete protocol line to the helper's stdin. */
    readonly write: (line: string) => Effect.Effect<void>;
}

/** Timing limits for a connection. */
export interface ConnectionOptions
{
    /** How long the helper may take to exit after its stdin closes. */
    readonly gracePeriod?: Duration.Input;

    /** How long the helper may take to send its hello event. */
    readonly handshakeTimeout?: Duration.Input;

    /** The default time limit for one command. */
    readonly requestTimeout?: Duration.Input;
}

/** Per-request options. */
export interface RequestOptions
{
    /** Overrides the connection's default time limit. */
    readonly timeout?: Duration.Input;
}

/** A live, handshaken helper. */
export interface HelperConnection
{
    /** Completes with the reason once the helper exits or is terminated. */
    readonly closed: Effect.Effect<ConnectionClosed>;

    /**
     * State and protocol-error events published after subscribing. The stream
     * ends when the connection closes.
     */
    readonly events: Stream.Stream<HelperEvent>;

    /** The helper's handshake. */
    readonly hello: HelloEvent;

    /** Sends one command and waits for its typed result. Interrupting abandons the response. */
    readonly request: <K extends CommandName>(
        command: K,
        args: CommandArgs<K>,
        options?: RequestOptions
    ) => Effect.Effect<CommandResult<K>, HelperRequestError>;

    /** Closes stdin, waits for the helper to exit, and kills it after the grace period. */
    readonly shutdown: Effect.Effect<ConnectionClosed>;
}

interface _Pending
{
    readonly command: CommandName;
    readonly deferred: Deferred.Deferred<unknown, HelperRequestError>;
}

const startError = (reason: ConnectionClosed): HelperStartError =>
{
    if (reason._tag === "HelperExited" && reason.fatal !== null)
    {
        switch (reason.fatal.code)
        {
            case "ProviderBusy":
                return new ProviderBusy({ scope: "machine" });
            case "AdapterUnavailable":
                return new AdapterUnavailable({ detail: reason.fatal.message });
        }
    }

    return reason;
};

export /**
        * Performs the handshake over a transport and returns a connection whose
        * lifetime is bound to the current scope.
        *
        * @param transport - The helper's stdio.
        * @param options - Timing limits.
        */
const connect = Effect.fnUntraced(function* (
    transport: HelperTransport,
    options: ConnectionOptions = {}
): Effect.fn.Return<HelperConnection, HelperStartError, Scope.Scope>
{
    const requestTimeout: Duration.Duration =
        Duration.fromInputUnsafe(options.requestTimeout ?? "30 seconds");
    const gracePeriod: Duration.Duration = Duration.fromInputUnsafe(options.gracePeriod ?? "5 seconds");
    const handshakeTimeout: Duration.Duration =
        Duration.fromInputUnsafe(options.handshakeTimeout ?? "30 seconds");

    const pending: Map<number, _Pending> = new Map<number, _Pending>();
    const hello: Deferred.Deferred<HelloEvent, HelperStartError> =
        yield* Deferred.make<HelloEvent, HelperStartError>();
    const closed: Deferred.Deferred<ConnectionClosed> = yield* Deferred.make<ConnectionClosed>();
    const events: PubSub.PubSub<HelperEvent> = yield* PubSub.unbounded<HelperEvent>();
    let nextId: number = 1;
    let fatal: HelperFatal | null = null;
    let violation: ProtocolViolation | null = null;
    /* Set synchronously when the connection ends, before pending requests are failed. */
    let closedReason: ConnectionClosed | null = null;

    /* Stop trusting the helper: remember why, then kill it. The reader then sees output end. */
    const terminate = (reason: ProtocolViolation): Effect.Effect<void> => Effect.suspend(() =>
    {
        violation ??= reason;
        return transport.kill;
    });

    const dispatch = (message: HelperMessage): Effect.Effect<void, ProtocolViolation> =>
    {
        if (message.type === "response")
        {
            const entry: _Pending | undefined = pending.get(message.id);
            if (entry === undefined)
            {
                /* The request timed out or was interrupted; its late response is dropped. */
                return Effect.void;
            }

            pending.delete(message.id);
            return message.ok
                ? Deferred.succeed(entry.deferred, message.result).pipe(Effect.asVoid)
                : Deferred.fail(entry.deferred, new HelperCommandFailed({
                    code: message.error.code,
                    command: entry.command,
                    detail: message.error.message
                })).pipe(Effect.asVoid);
        }

        switch (message.event)
        {
            case "hello":
                return Deferred.isDoneUnsafe(hello)
                    ? Effect.fail(new ProtocolViolation({ length: 0, reason: "unexpectedHandshake" }))
                    : Deferred.succeed(hello, message).pipe(Effect.asVoid);
            case "fatal":
                fatal = { code: message.code, message: message.message };
                return Effect.void;
            default:
                return PubSub.publish(events, message).pipe(Effect.asVoid);
        }
    };

    /*
     * Uninterruptible, and `closed` completes last: observers of `closed` may close
     * this connection's scope, which would otherwise interrupt the reader fiber
     * before pending requests learn why the helper is gone.
     */
    const finish = (failure: unknown): Effect.Effect<void> => Effect.uninterruptible(Effect.gen(function* ()
    {
        if (failure instanceof ProtocolViolation)
        {
            yield* terminate(failure);
        }

        const exitCode: number | null = yield* transport.exitCode;
        const reason: ConnectionClosed = violation ?? new HelperExited({ exitCode, fatal });
        closedReason = reason;
        const abandoned: Array<_Pending> = [ ...pending.values() ];
        pending.clear();
        for (const entry of abandoned)
        {
            yield* Deferred.fail(entry.deferred, reason);
        }

        yield* Deferred.fail(hello, startError(reason));
        yield* PubSub.shutdown(events);
        yield* Deferred.succeed(closed, reason);
    }));

    yield* transport.output.pipe(
        frames(),
        Stream.mapEffect(decodeMessage),
        Stream.runForEach(dispatch),
        Effect.matchEffect({
            onFailure: finish,
            onSuccess: () => finish(null)
        }),
        Effect.forkScoped
    );

    const shutdown: Effect.Effect<ConnectionClosed> = Effect.gen(function* ()
    {
        if (closedReason === null)
        {
            yield* transport.closeInput;
            yield* Deferred.await(closed).pipe(
                Effect.timeoutOrElse({
                    duration: gracePeriod,
                    orElse: () => transport.kill
                })
            );
        }

        return yield* Deferred.await(closed);
    });

    yield* Effect.addFinalizer(() => shutdown);

    const handshake: HelloEvent = yield* Deferred.await(hello).pipe(
        Effect.timeoutOrElse({
            duration: handshakeTimeout,
            orElse: () => Effect.fail(new HelperStartTimeout({
                milliseconds: Duration.toMillis(handshakeTimeout)
            }))
        })
    );
    if (handshake.protocol !== ProtocolVersion)
    {
        return yield* new ProtocolMismatch({ actual: handshake.protocol, expected: ProtocolVersion });
    }

    const request = <K extends CommandName>(
        command: K,
        args: CommandArgs<K>,
        requestOptions: RequestOptions = {}
    ): Effect.Effect<CommandResult<K>, HelperRequestError> => Effect.suspend(() =>
    {
        if (closedReason !== null)
        {
            return Effect.fail(closedReason);
        }

        const id: number = nextId++;
        const deferred: Deferred.Deferred<unknown, HelperRequestError> =
            Deferred.makeUnsafe<unknown, HelperRequestError>();
        pending.set(id, { command, deferred });
        const timeout: Duration.Duration = requestOptions.timeout === undefined
            ? requestTimeout
            : Duration.fromInputUnsafe(requestOptions.timeout);

        return transport.write(encodeCommand(id, command, args)).pipe(
            Effect.andThen(Deferred.await(deferred)),
            Effect.timeoutOrElse({
                duration: timeout,
                orElse: () => Effect.fail(new HelperCommandTimeout({
                    command,
                    milliseconds: Duration.toMillis(timeout)
                }))
            }),
            Effect.flatMap((result: unknown) => decodeResult(command, result).pipe(
                Effect.tapError(terminate)
            )),
            Effect.ensuring(Effect.sync(() => pending.delete(id)))
        );
    });

    return {
        closed: Deferred.await(closed),
        events: Stream.fromPubSub(events),
        hello: handshake,
        request,
        shutdown
    } satisfies HelperConnection;
});
