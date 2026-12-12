/**
 * Shared helpers for the runtime tests.
 *
 * @module vr-input-relay/Test/Support
 *
 * @file      Support.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { Cause, Deferred, Effect, Exit, Layer, Option, Queue, type Scope, Stream } from "effect";
import type { ConnectionOptions, HelperTransport } from "../Source/HelperConnection.ts";
import { type HelperCommand, HelperLauncher } from "../Source/HelperProcess.ts";
import { NodeServices } from "@effect/platform-node";
import { Preferences } from "../Source/Preferences.ts";
import { Provider } from "../Source/Provider.ts";
import { fileURLToPath } from "node:url";
import { mkdtempSync } from "node:fs";
import { setTimeout as sleep } from "node:timers/promises";
import { tmpdir } from "node:os";

type _TestServices = NodeServices.NodeServices | Scope.Scope;

export /** The fake helper script. */
const FakeHelperPath: string = fileURLToPath(new URL("./Fixture/FakeHelper.ts", import.meta.url));

export /**
        * Runs a scoped test effect with Node services.
        *
        * @param effect - The test body.
        */
const run = <A, E>(effect: Effect.Effect<A, E, _TestServices>) =>
    Effect.runPromiseExit(effect.pipe(Effect.scoped, Effect.provide(NodeServices.layer)));

export /**
        * Runs a test effect and returns its value, throwing on failure.
        *
        * @param effect - The test body.
        */
const runOk = async <A, E>(effect: Effect.Effect<A, E, _TestServices>): Promise<A> =>
{
    const exit: Exit.Exit<A, E> = await run(effect);
    if (Exit.isFailure(exit))
    {
        throw new Error(Cause.pretty(exit.cause));
    }
    return exit.value;
};

export /**
        * Returns an exit's typed failure, or throws if it succeeded or died.
        *
        * @param exit - A failed exit.
        */
const failureOf = <A, E>(exit: Exit.Exit<A, E>): E =>
{
    if (Exit.isSuccess(exit))
    {
        throw new Error("Expected a failure, but the effect succeeded.");
    }
    const error: Option.Option<E> = Cause.findErrorOption(exit.cause);
    if (Option.isNone(error))
    {
        throw new Error(`Expected a typed failure:\n${ Cause.pretty(exit.cause) }`);
    }
    return error.value;
};

export /**
        * The command that runs the fake helper.
        *
        * @param mode - The fake helper's behavior.
        */
const fakeHelper = (mode: string = "normal"): HelperCommand =>
    ({ args: [ FakeHelperPath, mode ], executable: process.execPath });

export /**
        * A provider backed by the fake helper, with preferences in a folder.
        *
        * @param mode - The fake helper's behavior.
        * @param directory - The preferences folder.
        * @param options - Connection timing limits.
        */
const fakeProvider = (
    mode: string,
    directory: string = temporaryDirectory(),
    options: ConnectionOptions = {}
) =>
{
    const launches: { count: number } = { count: 0 };
    const launcher: Layer.Layer<HelperLauncher, never, NodeServices.NodeServices> = Layer.effect(
        HelperLauncher,
        Effect.gen(function* ()
        {
            const inner: HelperLauncher["Service"] = yield* HelperLauncher;
            return HelperLauncher.of({
                launch: Effect.suspend(() =>
                {
                    launches.count++;
                    return inner.launch;
                })
            });
        })
    ).pipe(Layer.provide(HelperLauncher.fromCommand(fakeHelper(mode), options)));
    const layer: Layer.Layer<Provider, never, NodeServices.NodeServices> = Provider.layer.pipe(
        Layer.provide(Layer.merge(launcher, Preferences.at(directory)))
    );
    return { launches, layer };
};

export /**
        * Creates an empty temporary folder.
        */
const temporaryDirectory = (): string => mkdtempSync(`${ tmpdir() }/vr-input-relay-`);

export /**
        * Whether a process exists.
        *
        * @param pid - The process id.
        */
const isAlive = (pid: number): boolean =>
{
    try
    {
        process.kill(pid, 0);
        return true;
    }
    catch
    {
        return false;
    }
};

export /**
        * Waits until a process exits.
        *
        * @param pid - The process id.
        * @param milliseconds - The longest wait.
        */
const waitForExit = async (pid: number, milliseconds: number = 10_000): Promise<boolean> =>
{
    const deadline: number = Date.now() + milliseconds;
    while (Date.now() < deadline)
    {
        if (!isAlive(pid))
        {
            return true;
        }
        await sleep(50);
    }
    return !isAlive(pid);
};

/** An in-memory transport whose output the test writes and whose input the test reads. */
export interface MemoryTransport
{
    readonly closedInput: Deferred.Deferred<void>;
    readonly emit: (message: unknown) => Effect.Effect<void>;
    readonly emitRaw: (text: string) => Effect.Effect<void>;
    readonly exit: (code: number | null) => Effect.Effect<void>;
    readonly killed: Deferred.Deferred<void>;
    readonly sent: Queue.Queue<Record<string, unknown>>;
    readonly transport: HelperTransport;
}

export /** Builds a {@link MemoryTransport}. */
const memoryTransport: Effect.Effect<MemoryTransport> = Effect.gen(function* ()
{
    const output: Queue.Queue<Uint8Array, Cause.Done> = yield* Queue.unbounded<Uint8Array, Cause.Done>();
    const sent: Queue.Queue<Record<string, unknown>> = yield* Queue.unbounded<Record<string, unknown>>();
    const exitCode: Deferred.Deferred<number | null> = yield* Deferred.make<number | null>();
    const killed: Deferred.Deferred<void> = yield* Deferred.make<void>();
    const closedInput: Deferred.Deferred<void> = yield* Deferred.make<void>();
    const encoder: TextEncoder = new TextEncoder();
    const emitRaw = (text: string): Effect.Effect<void> =>
        Queue.offer(output, encoder.encode(text)).pipe(Effect.asVoid);
    const exit = (code: number | null): Effect.Effect<void> =>
        Queue.end(output).pipe(Effect.andThen(Deferred.succeed(exitCode, code)), Effect.asVoid);

    return {
        closedInput,
        emit: (message: unknown) => emitRaw(`${ JSON.stringify(message) }\n`),
        emitRaw,
        exit,
        killed,
        sent,
        transport: {
            closeInput: Deferred.succeed(closedInput, undefined).pipe(Effect.asVoid),
            exitCode: Deferred.await(exitCode),
            kill: Deferred.succeed(killed, undefined).pipe(Effect.andThen(exit(null))),
            output: Stream.fromQueue(output),
            write: (line: string) =>
                Queue.offer(sent, JSON.parse(line) as Record<string, unknown>).pipe(Effect.asVoid)
        }
    };
});

export /** A hello event for protocol 1. */
const hello = {
    adapter: { lowEnergy: true, name: "Memory", peripheralRole: true, radio: "On" },
    event: "hello",
    pid: 1,
    protocol: 1,
    type: "event"
};

export /** A valid state. */
const idleState = { advertising: "Created", discoverable: false, selectedDeviceId: null, session: "idle" };
