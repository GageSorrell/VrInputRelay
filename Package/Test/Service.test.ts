/**
 * Tests for JSON service mode against the fake helper: repeated capture in
 * one process, shutdown and end of input, malformed commands, helper exit and
 * restart, and startup failures.
 *
 * @module vr-input-relay/Test/Service
 *
 * @file      Service.test.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { type Cause, Effect, Fiber, Queue, Stream } from "effect";
import { type ServiceMessage, serve } from "../Source/Service.ts";
import { fakeProvider, runOk, waitForExit } from "./Support.ts";
import { MaxLineLength } from "../Source/Protocol.ts";
import assert from "node:assert/strict";
import { test } from "node:test";

interface _Client
{
    /** Ends the service's input. */
    readonly end: Effect.Effect<void>;

    /** Every message the service wrote, in order. */
    readonly messages: Array<ServiceMessage>;

    /** Waits for the first message after `from` that matches. */
    readonly next: (
        matches: (message: ServiceMessage) => boolean,
        from?: number
    ) => Effect.Effect<ServiceMessage>;

    /** Sends one raw line. */
    readonly sendRaw: (line: string) => Effect.Effect<void>;

    /** Sends one command and waits for its response. */
    readonly send: (command: Record<string, unknown>) => Effect.Effect<ServiceMessage>;

    /** Completes when the service ends. */
    readonly service: Fiber.Fiber<void>;
}

/* Starts the service over in-memory stdio. */
const client = Effect.gen(function* ()
{
    const input: Queue.Queue<Uint8Array, Cause.Done> = yield* Queue.unbounded<Uint8Array, Cause.Done>();
    const messages: Array<ServiceMessage> = [];
    const encoder: TextEncoder = new TextEncoder();
    const service: Fiber.Fiber<void> = yield* Effect.scoped(serve({
        /* Round-trip through JSON, as a real client would see it. */
        emit: (message: ServiceMessage) => Effect.sync(() =>
            void messages.push(JSON.parse(JSON.stringify(message)) as ServiceMessage)),
        input: Stream.fromQueue(input),
        version: "9.9.9"
    })).pipe(Effect.forkChild);

    const next = (matches: (message: ServiceMessage) => boolean, from: number = 0) => Effect.gen(function* ()
    {
        while (true)
        {
            const found: ServiceMessage | undefined = messages.slice(from).find(matches);
            if (found !== undefined)
            {
                return found;
            }
            yield* Effect.sleep("10 millis");
        }
    }).pipe(Effect.timeoutOrElse({
        duration: "10 seconds",
        orElse: () => Effect.die(new Error(`No matching message in:\n${ JSON.stringify(messages, null, 2) }`))
    }));

    const sendRaw = (line: string) => Queue.offer(input, encoder.encode(`${ line }\n`)).pipe(Effect.asVoid);
    let lastId: number = 0;
    const send = (command: Record<string, unknown>) => Effect.gen(function* ()
    {
        const id: number = typeof command.id === "number" ? command.id : ++lastId;
        lastId = Math.max(lastId, id);
        const from: number = messages.length;
        yield* sendRaw(JSON.stringify({ id, ...command }));
        return yield* next((message: ServiceMessage) =>
            message.type === "response" && message.id === id, from);
    });

    return {
        end: Queue.end(input).pipe(Effect.asVoid),
        messages,
        next,
        send,
        sendRaw,
        service
    } satisfies _Client;
});

const isEvent = (name: string) => (message: ServiceMessage): boolean =>
    message.type === "event" && message.event === name;

const result = (response: ServiceMessage): Record<string, unknown> =>
{
    assert.equal(response.ok, true, JSON.stringify(response));
    return response.result as Record<string, unknown>;
};

test("capture starts and stops repeatedly with one helper, then shutdown stops it", async () =>
{
    const { messages, pid } = await runOk(Effect.gen(function* ()
    {
        const service: _Client = yield* client;
        const ready: ServiceMessage = yield* service.next(isEvent("ready"));
        assert.deepEqual(ready, { event: "ready", protocol: 1, type: "event", version: "9.9.9" });
        const started: ServiceMessage = yield* service.next(isEvent("started"));

        const select = result(yield* service.send({ command: "device.select", device: "Quest" }));
        assert.equal((select.device as Record<string, unknown>).id, "BluetoothLE#quest");
        for (let round = 0; round < 3; round++)
        {
            assert.equal(result(yield* service.send({ command: "session.start" })).session, "active");
            assert.equal(result(yield* service.send({ command: "session.stop" })).session, "idle");
        }
        assert.equal(result(yield* service.send({ command: "status" })).advertising, "Started");
        assert.deepEqual(result(yield* service.send({ command: "shutdown" })), {});
        yield* Fiber.join(service.service);
        return { messages: service.messages, pid: started.pid as number };
    }).pipe(Effect.provide(fakeProvider("normal").layer)));

    assert.equal(messages.filter(isEvent("started")).length, 1, "the helper never restarted");
    assert.ok(messages.some((message: ServiceMessage) =>
        isEvent("state")(message) && message.reason === "sessionStarted"));
    assert.deepEqual(messages.at(-1), { event: "stopped", reason: "requested", type: "event" });
    assert.ok(await waitForExit(pid), "the helper exited");
});

test("session.start can select a device by query", async () =>
{
    await runOk(Effect.gen(function* ()
    {
        const service: _Client = yield* client;
        const response = result(yield* service.send({ command: "session.start", device: "1" }));
        assert.equal(response.selectedDeviceId, "BluetoothLE#quest");
        assert.equal(response.session, "active");
        yield* service.end;
        yield* Fiber.join(service.service);
    }).pipe(Effect.provide(fakeProvider("normal").layer)));
});

test("end of input ends capture and stops the helper", async () =>
{
    const { messages, pid } = await runOk(Effect.gen(function* ()
    {
        const service: _Client = yield* client;
        const started: ServiceMessage = yield* service.next(isEvent("started"));
        result(yield* service.send({ command: "session.start", device: "Quest 2" }));
        yield* service.end;
        yield* Fiber.join(service.service);
        return { messages: service.messages, pid: started.pid as number };
    }).pipe(Effect.provide(fakeProvider("normal").layer)));
    assert.deepEqual(messages.at(-1), { event: "stopped", reason: "requested", type: "event" });
    assert.ok(await waitForExit(pid));
});

test("malformed and invalid commands get errors that never echo the input", async () =>
{
    const secret: string = "hunter2-secret-text";
    const messages: Array<ServiceMessage> = await runOk(Effect.gen(function* ()
    {
        const service: _Client = yield* client;
        yield* service.next(isEvent("started"));
        yield* service.sendRaw(`not json ${ secret }`);
        yield* service.next(isEvent("protocolError"));
        yield* service.sendRaw(JSON.stringify({ command: "status", note: secret }));
        const unknown = yield* service.send({ command: secret, id: 41 });
        assert.equal(unknown.ok, false);
        assert.equal((unknown.error as Record<string, unknown>).code, "InvalidCommand");
        const extra = yield* service.send({ command: "status", extra: secret, id: 42 });
        assert.equal((extra.error as Record<string, unknown>).code, "InvalidCommand");
        const mistyped = yield* service.send({ command: "advertising.start", discoverable: "yes", id: 43 });
        assert.equal((mistyped.error as Record<string, unknown>).code, "InvalidCommand");
        const unmatched = yield* service.send({ command: "device.select", device: "Quest 3", id: 44 });
        assert.equal((unmatched.error as Record<string, unknown>).code, "UnknownDevice");
        assert.ok(((unmatched.error as Record<string, unknown>).guidance as Array<string>).length > 0);
        yield* service.end;
        yield* Fiber.join(service.service);
        return service.messages;
    }).pipe(Effect.provide(fakeProvider("normal").layer)));

    assert.deepEqual(messages.filter(isEvent("protocolError")).map((message: ServiceMessage) => message.code),
        [ "MalformedCommand", "MalformedCommand" ]);
    assert.ok(!JSON.stringify(messages).includes(secret));
});

test("a helper that exits is reported, and the next command starts a new one", async () =>
{
    const messages: Array<ServiceMessage> = await runOk(Effect.gen(function* ()
    {
        const service: _Client = yield* client;
        yield* service.next(isEvent("started"));
        const first = yield* service.send({ command: "status" });
        assert.equal(first.ok, false);
        assert.equal((first.error as Record<string, unknown>).code, "HelperExited");
        yield* service.next((message: ServiceMessage) =>
            isEvent("stopped")(message) && message.reason === "exited");
        const second = yield* service.send({ command: "status" });
        assert.equal(second.ok, false);
        yield* service.end;
        yield* Fiber.join(service.service);
        return service.messages;
    }).pipe(Effect.provide(fakeProvider("crash-after-hello").layer)));
    assert.equal(messages.filter(isEvent("started")).length, 2, "the second command restarted the helper");
});

test("a startup failure is reported with steps and the service keeps answering", async () =>
{
    const messages: Array<ServiceMessage> = await runOk(Effect.gen(function* ()
    {
        const service: _Client = yield* client;
        const failed: ServiceMessage = yield* service.next(isEvent("error"));
        const error = failed.error as Record<string, unknown>;
        assert.equal(error.code, "AdapterUnavailable");
        assert.match((error.guidance as Array<string>).join(" "), /Turn Bluetooth on/u);
        const response = yield* service.send({ command: "session.start" });
        assert.equal((response.error as Record<string, unknown>).code, "AdapterUnavailable");
        yield* service.end;
        yield* Fiber.join(service.service);
        return service.messages;
    }).pipe(Effect.provide(fakeProvider("adapter").layer)));
    assert.equal(messages.filter(isEvent("started")).length, 0);
});

test("an oversized command line is rejected and ends the service", async () =>
{
    await runOk(Effect.gen(function* ()
    {
        const service: _Client = yield* client;
        yield* service.next(isEvent("started"));
        yield* service.sendRaw("x".repeat(MaxLineLength + 1));
        const rejected: ServiceMessage = yield* service.next(isEvent("protocolError"));
        assert.equal(rejected.code, "LineTooLong");
        yield* Fiber.join(service.service);
        assert.deepEqual(service.messages.at(-1), { event: "stopped", reason: "requested", type: "event" });
    }).pipe(Effect.provide(fakeProvider("normal").layer)));
});
