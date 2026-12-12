/**
 * Tests for the provider against real child processes running the fake helper:
 * single-provider enforcement, cancellation, child exit, parent exit,
 * preferences, and session control.
 *
 * @module vr-input-relay/Test/Provider
 *
 * @file      Provider.test.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { type ChildProcessWithoutNullStreams, spawn } from "node:child_process";
import { Effect, Exit, Fiber, Layer, Scope, Stream } from "effect";
import type { HelperCommandFailed, HelperExited, ProviderBusy } from "../Source/Errors.ts";
import { Provider, type ProviderEvent } from "../Source/Provider.ts";
import { failureOf, fakeProvider, isAlive, run, runOk, temporaryDirectory, waitForExit } from "./Support.ts";
import { readFileSync, writeFileSync } from "node:fs";
import type { HelloEvent } from "../Source/Protocol.ts";
import assert from "node:assert/strict";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";
import { once } from "node:events";
import { test } from "node:test";

const questId: string = "BluetoothLE#quest";

const startProvider = Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    return yield* provider.start;
});

test("start, query, and stop leave no helper process behind", async () =>
{
    const { layer } = fakeProvider("normal");
    const pid: number = await runOk(Effect.gen(function* ()
    {
        const provider: Provider["Service"] = yield* Provider;
        const hello: HelloEvent = yield* provider.start;
        assert.ok(yield* provider.isRunning);
        assert.equal((yield* provider.status).adapter.name, "Fake adapter");
        assert.equal((yield* provider.devices)[0]?.readiness, "ready");
        yield* provider.stop;
        assert.ok(!(yield* provider.isRunning));
        return hello.pid;
    }).pipe(Effect.provide(layer)));
    assert.ok(await waitForExit(pid), "the helper exited after stop");
});

test("concurrent starts launch one helper; the other start fails with ProviderBusy", async () =>
{
    const { launches, layer } = fakeProvider("normal");
    await runOk(Effect.gen(function* ()
    {
        const provider: Provider["Service"] = yield* Provider;
        const results: Array<Exit.Exit<HelloEvent, unknown>> = yield* Effect.all(
            [ Effect.exit(provider.start), Effect.exit(provider.start), Effect.exit(provider.start) ],
            { concurrency: "unbounded" }
        );
        assert.equal(results.filter(Exit.isSuccess).length, 1);
        for (const exit of results.filter(Exit.isFailure))
        {
            const error: ProviderBusy = failureOf(exit) as ProviderBusy;
            assert.equal(error._tag, "ProviderBusy");
            assert.equal(error.scope, "process");
        }
        assert.equal(launches.count, 1);

        const again: ProviderBusy = (yield* Effect.flip(provider.start)) as ProviderBusy;
        assert.equal(again.scope, "process");
        assert.equal(launches.count, 1);
    }).pipe(Effect.provide(layer)));
});

test("a helper that reports another provider fails with machine-wide ProviderBusy", async () =>
{
    const exit = await run(startProvider.pipe(
        Effect.provide(fakeProvider("busy").layer)
    ));
    const error: ProviderBusy = failureOf(exit) as ProviderBusy;
    assert.equal(error._tag, "ProviderBusy");
    assert.equal(error.scope, "machine");
});

test("an unusable adapter fails with AdapterUnavailable", async () =>
{
    const exit = await run(startProvider.pipe(
        Effect.provide(fakeProvider("adapter").layer)
    ));
    assert.equal((failureOf(exit) as { readonly _tag: string })._tag, "AdapterUnavailable");
});

test("interrupting a start kills the half-started helper and frees the provider", async () =>
{
    const pidFile: string = `${ temporaryDirectory() }/pid`;
    process.env.FAKE_HELPER_PID_FILE = pidFile;
    try
    {
        const { layer } = fakeProvider("silent", temporaryDirectory(), { handshakeTimeout: "1 minute" });
        await runOk(Effect.gen(function* ()
        {
            const provider: Provider["Service"] = yield* Provider;
            const starting = yield* Effect.forkChild(provider.start);
            const pid: number = yield* Effect.promise(async () =>
            {
                for (let attempt: number = 0; attempt < 200; attempt++)
                {
                    try
                    {
                        return Number(readFileSync(pidFile, "utf8"));
                    }
                    catch
                    {
                        await new Promise((resolve: (value: unknown) => void) => setTimeout(resolve, 25));
                    }
                }
                throw new Error("The fake helper did not start.");
            });
            assert.ok(isAlive(pid));
            yield* Fiber.interrupt(starting);
            assert.ok(yield* Effect.promise(() => waitForExit(pid)), "the helper exited after interruption");
            assert.ok(!(yield* provider.isRunning));
        }).pipe(Effect.provide(layer)));
    }
    finally
    {
        delete process.env.FAKE_HELPER_PID_FILE;
    }
});

test("a helper crash fails requests, publishes Stopped, and allows a restart", async () =>
{
    const { launches, layer } = fakeProvider("crash-after-hello");
    await runOk(Effect.gen(function* ()
    {
        const provider: Provider["Service"] = yield* Provider;
        const events = yield* Effect.forkChild(provider.events.pipe(
            Stream.filter((event: ProviderEvent) => event._tag === "Stopped"),
            Stream.take(1),
            Stream.runCollect
        ));
        yield* Effect.sleep("20 millis");
        yield* provider.start;

        const error: HelperExited = (yield* Effect.flip(provider.status)) as HelperExited;
        assert.equal(error._tag, "HelperExited");
        assert.equal(error.exitCode, 7);

        const [ stopped ] = yield* Fiber.join(events);
        assert.equal(stopped?._tag, "Stopped");
        assert.equal((stopped as { readonly reason: HelperExited }).reason.exitCode, 7);
        assert.ok(!(yield* provider.isRunning));
        assert.equal((yield* Effect.flip(provider.status))._tag, "ProviderNotRunning");

        yield* provider.start;
        assert.equal(launches.count, 2);
    }).pipe(Effect.provide(layer)));
});

test("garbage on helper stdout kills the helper", async () =>
{
    const { layer } = fakeProvider("garbage-after-hello");
    await runOk(Effect.gen(function* ()
    {
        const provider: Provider["Service"] = yield* Provider;
        const hello: HelloEvent = yield* provider.start;
        const error = yield* Effect.flip(provider.status);
        assert.equal(error._tag, "ProtocolViolation");
        assert.ok(!error.message.includes("must never be echoed"));
        assert.ok(yield* Effect.promise(() => waitForExit(hello.pid)));
    }).pipe(Effect.provide(layer)));
});

test("a field that is not in the protocol kills the helper", async () =>
{
    for (const mode of [ "leak-result", "leak-event" ])
    {
        const { layer } = fakeProvider(mode);
        await runOk(Effect.gen(function* ()
        {
            const provider: Provider["Service"] = yield* Provider;
            const hello: HelloEvent = yield* provider.start;
            const error = yield* Effect.flip(provider.status);
            assert.equal(error._tag, "ProtocolViolation", mode);
            assert.ok(yield* Effect.promise(() => waitForExit(hello.pid)), mode);
        }).pipe(Effect.provide(layer)));
    }
});

test("releasing the provider layer stops the helper", async () =>
{
    const { layer } = fakeProvider("normal");
    const pid: number = await runOk(Effect.gen(function* ()
    {
        const scope: Scope.Closeable = yield* Scope.make();
        const context = yield* Layer.buildWithScope(layer, scope);
        const hello: HelloEvent = yield* startProvider.pipe(Effect.provideContext(context));
        yield* Scope.close(scope, Exit.void);
        return hello.pid;
    }));
    assert.ok(await waitForExit(pid));
});

test("a selected device is saved and selected again on the next start", async () =>
{
    const directory: string = temporaryDirectory();
    await runOk(Effect.gen(function* ()
    {
        const provider: Provider["Service"] = yield* Provider;
        yield* provider.start;
        const device = yield* provider.selectDevice(questId);
        assert.equal(device.selected, true);
        yield* provider.stop;

        yield* provider.start;
        assert.equal((yield* provider.status).selectedDeviceId, questId);
    }).pipe(Effect.provide(fakeProvider("normal", directory).layer)));

    const saved: unknown = JSON.parse(readFileSync(`${ directory }/preferences.json`, "utf8"));
    assert.deepEqual(saved, { selectedDeviceId: questId, selectedDeviceName: "Quest 2", version: 1 });
});

test("a saved device the helper no longer knows is reported, not fatal", async () =>
{
    const directory: string = temporaryDirectory();
    const saved: string = JSON.stringify({ selectedDeviceId: "gone", version: 1 });
    writeFileSync(`${ directory }/preferences.json`, saved);
    await runOk(Effect.gen(function* ()
    {
        const provider: Provider["Service"] = yield* Provider;
        const events = yield* Effect.forkChild(provider.events.pipe(
            Stream.filter((event: ProviderEvent) => event._tag === "SelectionNotRestored"),
            Stream.take(1),
            Stream.runCollect
        ));
        yield* Effect.sleep("20 millis");
        yield* provider.start;
        const [ event ] = yield* Fiber.join(events);
        assert.deepEqual(
            event && { ...event, reason: "" },
            { _tag: "SelectionNotRestored", deviceId: "gone", reason: "" }
        );
        assert.equal((yield* provider.status).selectedDeviceId, null);
    }).pipe(Effect.provide(fakeProvider("normal", directory).layer)));
});

test("pairing and session commands are typed end to end", async () =>
{
    await runOk(Effect.gen(function* ()
    {
        const provider: Provider["Service"] = yield* Provider;
        yield* provider.start;

        const refused = (yield* Effect.flip(provider.startSession)) as HelperCommandFailed;
        assert.equal(refused.code, "NoSelection");

        const advertising = yield* provider.startAdvertising({ discoverable: true });
        assert.deepEqual([ advertising.advertising, advertising.discoverable ], [ "Started", true ]);
        yield* provider.selectDevice(questId);
        const session = yield* provider.startSession;
        assert.equal(session.session, "active");
        assert.equal(session.device.id, questId);
        assert.equal((yield* provider.stopSession).session, "idle");
        yield* provider.sendTestKey;
        assert.equal((yield* provider.stopAdvertising).advertising, "Stopped");
    }).pipe(Effect.provide(fakeProvider("normal").layer)));
});

const parentPath: string = fileURLToPath(new URL("./Fixture/Parent.ts", import.meta.url));

const killParent = async (mode: string): Promise<number> =>
{
    const parent: ChildProcessWithoutNullStreams = spawn(process.execPath, [ parentPath, mode ]);
    const lines = createInterface({ input: parent.stdout });
    const [ line ] = (await once(lines, "line")) as [ string ];
    const helperPid: number = Number(line);
    assert.ok(isAlive(helperPid));
    /* On Windows this is TerminateProcess: no finalizers or exit handlers run in the parent. */
    parent.kill("SIGKILL");
    await once(parent, "exit");
    return helperPid;
};

test("an abruptly killed runtime closes the helper's stdin, so the helper exits", async () =>
{
    assert.ok(await waitForExit(await killParent("normal"), 5000));
});

test("a helper that ignores end of input still exits when its parent dies", async () =>
{
    assert.ok(await waitForExit(await killParent("ignore-eof"), 5000));
});
