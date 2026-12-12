/**
 * Tests for the CLI flows against the fake helper: diagnostics, target
 * selection, waiting for readiness, pairing, the forwarding loop, and
 * interruption.
 *
 * @module vr-input-relay/Test/Forwarding
 *
 * @file      Forwarding.test.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import {
    type Check,
    type Diagnosis,
    type Say,
    awaitReady,
    chooseTarget,
    diagnose,
    ensureAdvertising,
    forward,
    pairHeadset,
    withProvider
} from "../Source/Forwarding.ts";
import { Effect, Fiber, PubSub } from "effect";
import { Provider, type ProviderEvent } from "../Source/Provider.ts";
import { failureOf, fakeProvider, run, runOk, temporaryDirectory, waitForExit } from "./Support.ts";
import type { Device } from "../Source/Protocol.ts";
import type { Problematic } from "../Source/Guidance.ts";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

const questId: string = "BluetoothLE#quest";

const readPreferences = (directory: string): Record<string, unknown> =>
    JSON.parse(readFileSync(`${ directory }/preferences.json`, "utf8")) as Record<string, unknown>;

const recorder = (): { readonly lines: Array<string>; readonly say: Say } =>
{
    const lines: Array<string> = [];
    return { lines, say: (line: string) => Effect.sync(() => void lines.push(line)) };
};

/* Resumes `times` times, then declines. */
interface _Resume
{
    readonly asked: { count: number };
    readonly resume: Effect.Effect<boolean>;
}

const resumeTimes = (times: number): _Resume =>
{
    const asked: { count: number } = { count: 0 };
    return { asked, resume: Effect.sync(() => ++asked.count <= times) };
};

test("diagnose passes every check with a working helper and stops it afterward", async () =>
{
    const diagnosis: Diagnosis = await runOk(Effect.gen(function* ()
    {
        const result: Diagnosis = yield* diagnose;
        assert.ok(!(yield* (yield* Provider).isRunning));
        return result;
    }).pipe(Effect.provide(fakeProvider("normal").layer)));
    assert.ok(diagnosis.ok);
    assert.deepEqual(diagnosis.checks.map((entry: Check) => `${ entry.name }:${ entry.status }`),
        [ "helper:ok", "adapter:ok", "advertising:ok", "device:ok" ]);
    assert.equal(diagnosis.adapter?.name, "Fake adapter");
});

test("diagnose reports an unavailable radio as a failed check with steps", async () =>
{
    const diagnosis: Diagnosis = await runOk(diagnose.pipe(Effect.provide(fakeProvider("adapter").layer)));
    assert.ok(!diagnosis.ok);
    assert.equal(diagnosis.checks[0]?.status, "fail");
    assert.equal(diagnosis.checks[0]?.message, "The radio is off.");
    assert.match(diagnosis.checks[0]?.guidance.join(" ") ?? "", /Turn Bluetooth on/u);
});

test("diagnose warns about a headset that is not ready without failing", async () =>
{
    const diagnosis: Diagnosis = await runOk(diagnose.pipe(Effect.provide(fakeProvider("asleep").layer)));
    assert.ok(diagnosis.ok);
    assert.equal(diagnosis.checks.at(-1)?.status, "warn");
    assert.match(diagnosis.checks.at(-1)?.message ?? "", /paused keyboard input/u);
});

test("chooseTarget selects a named device and saves it as preferred", async () =>
{
    const directory: string = temporaryDirectory();
    const device: Device = await runOk(withProvider(chooseTarget("quest")).pipe(
        Effect.provide(fakeProvider("normal", directory).layer)
    ));
    assert.equal(device.id, questId);
    assert.ok(device.selected);
    const saved: Record<string, unknown> = readPreferences(directory);
    assert.equal(saved.selectedDeviceId, questId);
});

test("chooseTarget without a query picks the only ready device", async () =>
{
    const device: Device = await runOk(withProvider(chooseTarget(undefined)).pipe(
        Effect.provide(fakeProvider("normal").layer)
    ));
    assert.equal(device.id, questId);
});

test("chooseTarget fails with the paired list for an unknown device", async () =>
{
    const exit = await run(withProvider(chooseTarget("Quest 3")).pipe(
        Effect.provide(fakeProvider("normal").layer)
    ));
    const error: Problematic = failureOf(exit);
    assert.equal(error.code, "UnknownDevice");
    assert.match(error.message, /1\. Quest 2/u);
    assert.ok(error.guidance.length > 0);
});

test("awaitReady describes a disconnected headset until it reconnects", async () =>
{
    const { lines, say } = recorder();
    const device: Device = await runOk(withProvider(Effect.gen(function* ()
    {
        yield* chooseTarget(questId);
        yield* ensureAdvertising;
        return yield* awaitReady(questId, "10 seconds", say);
    })).pipe(Effect.provide(fakeProvider("reconnect").layer)));
    assert.equal(device.readiness, "ready");
    assert.equal(lines.length, 1);
    assert.match(lines[0] ?? "", /^Waiting for Quest 2\. The headset is not connected\./u);
    assert.match(lines[0] ?? "", /Wake the headset/u);
});

test("awaitReady times out with the last readiness and its steps", async () =>
{
    const { say } = recorder();
    const exit = await run(withProvider(awaitReady(questId, "1200 millis", say)).pipe(
        Effect.provide(fakeProvider("asleep").layer)
    ));
    const error: Problematic = failureOf(exit);
    assert.equal(error.code, "NotReady");
    assert.match(error.message, /paused keyboard input/u);
    assert.match(error.guidance.join(" "), /Wake the headset/u);
});

test("forward runs a session per resume and ends when the user declines", async () =>
{
    const { lines, say } = recorder();
    const { asked, resume } = resumeTimes(2);
    await runOk(withProvider(Effect.gen(function* ()
    {
        const device: Device = yield* chooseTarget(undefined);
        yield* ensureAdvertising;
        yield* Effect.scoped(forward({ deviceId: device.id, resume, say, wait: "10 seconds" }));
    })).pipe(Effect.provide(fakeProvider("release").layer)));
    assert.equal(asked.count, 3);
    assert.equal(lines.filter((line: string) => line.startsWith("Forwarding the keyboard to")).length, 3);
    assert.equal(lines.filter((line: string) => line.includes("Windows typing is restored")).length, 3);
});

test("forward fails with an explanation when the helper exits during a session", async () =>
{
    const { say } = recorder();
    const exit = await run(withProvider(Effect.gen(function* ()
    {
        const provider: Provider["Service"] = yield* Provider;
        yield* chooseTarget(undefined);
        yield* ensureAdvertising;
        const session = yield* Effect.scoped(forward({
            deviceId: questId,
            resume: Effect.succeed(false),
            say,
            wait: "10 seconds"
        })).pipe(Effect.forkChild);
        yield* Effect.sleep("500 millis");
        /* Shutdown makes the fake helper exit without the provider asking it to stop. */
        yield* provider.request("shutdown", {}).pipe(Effect.ignore);
        return yield* Fiber.join(session);
    })).pipe(Effect.provide(fakeProvider("normal").layer)));
    const error: Problematic = failureOf(exit);
    assert.equal(error.code, "HelperExited");
});

test("interrupting forward stops the helper, which ends capture", async () =>
{
    const { lines, say } = recorder();
    const pid: number = await runOk(Effect.gen(function* ()
    {
        const provider: Provider["Service"] = yield* Provider;
        const events: PubSub.Subscription<ProviderEvent> = yield* provider.subscribe;
        const fiber = yield* withProvider(Effect.gen(function* ()
        {
            yield* chooseTarget(undefined);
            yield* ensureAdvertising;
            yield* Effect.scoped(forward({
                deviceId: questId,
                resume: Effect.succeed(true),
                say,
                wait: "10 seconds"
            }));
        })).pipe(Effect.forkChild);
        let started: number | undefined;
        while (started === undefined)
        {
            const event: ProviderEvent = yield* PubSub.take(events);
            started = event._tag === "Started" ? event.hello.pid : undefined;
        }
        while (!lines.some((line: string) => line.startsWith("Forwarding")))
        {
            yield* Effect.sleep("20 millis");
        }
        yield* Fiber.interrupt(fiber);
        assert.ok(!(yield* provider.isRunning));
        return started;
    }).pipe(Effect.provide(fakeProvider("normal").layer)));
    assert.ok(await waitForExit(pid), "the helper exited after interruption");
});

test("pairHeadset waits for a new headset, explains each step, and selects it", async () =>
{
    const { lines, say } = recorder();
    const directory: string = temporaryDirectory();
    const device: Device = await runOk(withProvider(pairHeadset({
        pcName: "TESTPC",
        say,
        timeout: "10 seconds"
    })).pipe(Effect.provide(fakeProvider("pairing", directory).layer)));
    assert.equal(device.id, questId);
    assert.ok(device.selected);
    assert.ok(lines.some((line: string) => line.includes("as a Bluetooth keyboard named TESTPC")));
    assert.ok(lines.some((line: string) => line.startsWith("Quest 2: The headset is not paired with")));
    assert.equal(lines.at(-1), "Paired with Quest 2. It is selected for forwarding.");
    const saved: Record<string, unknown> = readPreferences(directory);
    assert.equal(saved.selectedDeviceId, questId);
});

test("pairHeadset ignores an already-ready headset and times out with steps", async () =>
{
    const { lines, say } = recorder();
    const exit = await run(withProvider(pairHeadset({ pcName: "TESTPC", say, timeout: "1 second" })).pipe(
        Effect.provide(fakeProvider("normal").layer)
    ));
    const error: Problematic = failureOf(exit);
    assert.equal(error.code, "PairingTimeout");
    assert.match(error.guidance.join(" "), /VR Input Relay dialog/u);
    assert.ok(lines.includes("Quest 2 is already paired and ready. Waiting for another headset."));
});
