/**
 * Starts the native helper as a scoped child process and finds its executable.
 *
 * The helper receives `--service --parent-pid <pid>`, so it shuts down if this
 * process dies without closing its stdin. Closing the scope kills the helper's
 * process tree. Helper diagnostics on stderr are drained into debug logs so a
 * full pipe can never stall the helper.
 *
 * @module vr-input-relay/HelperProcess
 *
 * @file      HelperProcess.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import {
    type Cause,
    Config,
    Context,
    Effect,
    FileSystem,
    Layer,
    Option,
    Path,
    Queue,
    type Scope,
    Stream
} from "effect";
import { ChildProcess, ChildProcessSpawner } from "effect/process";
import {
    type ConnectionOptions,
    type HelperConnection,
    type HelperTransport,
    connect
} from "./HelperConnection.ts";
import { HelperNotFound, HelperSpawnFailed, type HelperStartError } from "./Errors.ts";

/** How to run the helper: an executable and the arguments placed before the service flags. */
export interface HelperCommand
{
    readonly args: ReadonlyArray<string>;
    readonly executable: string;
}

export /** The environment variable that overrides the helper executable path. */
const HelperPathVariable: string = "VR_INPUT_RELAY_HELPER";

const helperBuild: ReadonlyArray<string> = [
    "net10.0-windows10.0.22000.0",
    "win-x64",
    "KeyboardPrototype.exe"
];

export /**
        * Finds the helper. The environment override wins; otherwise the Release
        * build, then the Debug build, under `Distribution/KeyboardPrototype`.
        * Keep looking in the prototype's original bin folder for older builds.
        * An override that names a JavaScript or TypeScript file runs it with this
        * Node executable, which lets tests substitute a scripted helper.
        */
const locateHelper: Effect.Effect<HelperCommand, HelperNotFound, FileSystem.FileSystem | Path.Path> =
    Effect.gen(function* ()
    {
        const fileSystem: FileSystem.FileSystem = yield* FileSystem.FileSystem;
        const path: Path.Path = yield* Path.Path;
        const override: Option.Option<string> = yield* Config.option(
            Config.NonEmptyString(HelperPathVariable).pipe(
                Config.orElse(() => Config.NonEmptyString("QUEST_INPUT_FORWARDER_HELPER"))
            )
        ).pipe(Effect.orElseSucceed(() => Option.none<string>()));
        /* Source/HelperProcess.ts and Distribution/HelperProcess.js both sit one level below the root. */
        const here: string = yield* path.fromFileUrl(new URL(import.meta.url));
        const root: string = path.resolve(path.dirname(here), "..");
        const candidates: Array<string> = Option.isSome(override)
            ? [ path.resolve(override.value) ]
            : [ "Distribution/KeyboardPrototype", "KeyboardPrototype/bin" ].flatMap((directory: string) =>
                [ "Release", "Debug" ].map((configuration: string) =>
                    path.join(root, directory, configuration, ...helperBuild)));

        for (const candidate of candidates)
        {
            if (yield* fileSystem.exists(candidate).pipe(Effect.orElseSucceed(() => false)))
            {
                return /\.[cm]?[jt]s$/iu.test(candidate)
                    ? { args: [ candidate ], executable: globalThis.process.execPath }
                    : { args: [], executable: candidate };
            }
        }

        return yield* new HelperNotFound({ searched: candidates });
    }).pipe(Effect.catchTag("BadArgument", () => Effect.fail(new HelperNotFound({ searched: [] }))));

export /**
        * Spawns the helper and exposes its stdio as a transport bound to the scope.
        *
        * @param command - The helper command.
        */
const spawnTransport = Effect.fnUntraced(function* (
    command: HelperCommand
): Effect.fn.Return<HelperTransport, HelperSpawnFailed, ChildProcessSpawner.ChildProcessSpawner | Scope.Scope>
{
    const spawner: ChildProcessSpawner.ChildProcessSpawner["Service"] =
        yield* ChildProcessSpawner.ChildProcessSpawner;
    const input: Queue.Queue<Uint8Array, Cause.Done> = yield* Queue.unbounded<Uint8Array, Cause.Done>();
    const encoder: TextEncoder = new TextEncoder();
    const handle: ChildProcessSpawner.ChildProcessHandle = yield* spawner.spawn(
        ChildProcess.make(command.executable, [
            ...command.args,
            "--service",
            "--parent-pid",
            String(globalThis.process.pid)
        ], {
            forceKillAfter: "3 seconds",
            stderr: "pipe",
            stdin: Stream.fromQueue(input),
            stdout: "pipe",
            windowsHide: true
        })
    ).pipe(Effect.mapError((cause: unknown) => new HelperSpawnFailed({ cause })));

    yield* handle.stderr.pipe(
        Stream.decodeText(),
        Stream.splitLines,
        Stream.runForEach((line: string) => Effect.logDebug(line.slice(0, 1024))),
        Effect.annotateLogs("helper", "stderr"),
        Effect.ignore,
        Effect.forkScoped
    );

    return {
        closeInput: Queue.end(input).pipe(Effect.asVoid),
        exitCode: handle.exitCode.pipe(
            Effect.map((code: number): number | null => code),
            Effect.orElseSucceed((): number | null => null)
        ),
        kill: handle.kill({ forceKillAfter: "3 seconds" }).pipe(Effect.ignore),
        output: handle.stdout,
        write: (line: string) => Queue.offer(input, encoder.encode(line)).pipe(Effect.asVoid)
    } satisfies HelperTransport;
});

type _LauncherServices = ChildProcessSpawner.ChildProcessSpawner | FileSystem.FileSystem | Path.Path;

/** Starts helper connections. Replace it in tests to run a fake helper. */
export class HelperLauncher extends Context.Service<HelperLauncher, {
    /** Starts a helper and completes its handshake. The helper lives until the scope closes. */
    readonly launch: Effect.Effect<HelperConnection, HelperStartError, Scope.Scope>;
}>()("vr-input-relay/HelperProcess/HelperLauncher")
{
    /**
     * Launches a specific command.
     *
     * @param command - The executable and leading arguments to run.
     * @param options - Connection timing limits.
     */
    static readonly fromCommand = (
        command: HelperCommand,
        options: ConnectionOptions = {}
    ): Layer.Layer<HelperLauncher, never, ChildProcessSpawner.ChildProcessSpawner> => Layer.effect(
        HelperLauncher,
        Effect.gen(function* ()
        {
            const spawner: ChildProcessSpawner.ChildProcessSpawner["Service"] =
                yield* ChildProcessSpawner.ChildProcessSpawner;
            return HelperLauncher.of({
                launch: spawnTransport(command).pipe(
                    Effect.flatMap((transport: HelperTransport) => connect(transport, options)),
                    Effect.provideService(ChildProcessSpawner.ChildProcessSpawner, spawner)
                )
            });
        })
    );

    /** Launches the built helper found by {@link locateHelper}, looking it up on each launch. */
    static readonly layer: Layer.Layer<
        HelperLauncher,
        never,
        ChildProcessSpawner.ChildProcessSpawner | FileSystem.FileSystem | Path.Path
    > = Layer.effect(
        HelperLauncher,
        Effect.gen(function* ()
        {
            const context: Context.Context<_LauncherServices> = yield* Effect.context<_LauncherServices>();
            return HelperLauncher.of({
                launch: locateHelper.pipe(
                    Effect.flatMap(spawnTransport),
                    Effect.flatMap((transport: HelperTransport) => connect(transport)),
                    Effect.provideContext(context)
                ) as Effect.Effect<HelperConnection, HelperStartError, Scope.Scope>
            });
        })
    );
}
