/**
 * Tests for request correlation, cancellation, and connection failure, using
 * an in-memory transport.
 *
 * @module vr-input-relay/Test/Connection
 *
 * @file      Connection.test.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { Deferred, Effect, Exit, Fiber, Queue, Scope, Stream } from "effect";
import type {
    HelperCommandFailed,
    HelperCommandTimeout,
    HelperExited,
    HelperStartError,
    ProtocolViolation
} from "../Source/Errors.ts";
import { type HelperConnection, connect } from "../Source/HelperConnection.ts";
import { type MemoryTransport, failureOf, hello, idleState, memoryTransport, run, runOk } from "./Support.ts";
import assert from "node:assert/strict";
import { test } from "node:test";

const connected = Effect.gen(function* ()
{
    const memory: MemoryTransport = yield* memoryTransport;
    yield* memory.emit(hello);
    const connection: HelperConnection = yield* connect(memory.transport, { gracePeriod: "50 millis" });
    return { connection, memory };
});

const fatal = (code: string, message: string) => ({ code, event: "fatal", message, type: "event" });

const respond = (memory: MemoryTransport, id: unknown, result: unknown) =>
    memory.emit({ id, ok: true, result, type: "response" });

test("responses are matched to requests by id, in any order", async () =>
{
    await runOk(Effect.gen(function* ()
    {
        const { connection, memory } = yield* connected;
        const first = yield* Effect.forkChild(connection.request("session.stop", {}));
        const second = yield* Effect.forkChild(connection.request("devices.list", {}));
        const sent: Array<Record<string, unknown>> = [
            yield* Queue.take(memory.sent),
            yield* Queue.take(memory.sent)
        ];
        assert.deepEqual(
            sent.map((command: Record<string, unknown>) => command.command),
            [ "session.stop", "devices.list" ]
        );

        yield* respond(memory, sent[1]?.id, { devices: [] });
        yield* respond(memory, sent[0]?.id, { ...idleState, session: "idle" });
        assert.deepEqual(yield* Fiber.join(second), { devices: [] });
        assert.deepEqual(yield* Fiber.join(first), idleState);
    }));
});

test("a helper error code becomes a typed failure", async () =>
{
    const exit = await run(Effect.gen(function* ()
    {
        const { connection, memory } = yield* connected;
        const fiber = yield* Effect.forkChild(connection.request("session.start", {}));
        const command: Record<string, unknown> = yield* Queue.take(memory.sent);
        yield* memory.emit({
            error: { code: "NotReady", message: "The selected device is not ready: noSubscription." },
            id: command.id,
            ok: false,
            type: "response"
        });
        return yield* Fiber.join(fiber);
    }));
    const error: HelperCommandFailed = failureOf(exit) as HelperCommandFailed;
    assert.equal(error._tag, "HelperCommandFailed");
    assert.equal(error.code, "NotReady");
    assert.equal(error.command, "session.start");
});

test("an interrupted request drops its late response and the connection keeps working", async () =>
{
    await runOk(Effect.gen(function* ()
    {
        const { connection, memory } = yield* connected;
        const abandoned = yield* Effect.forkChild(connection.request("status", {}));
        const first: Record<string, unknown> = yield* Queue.take(memory.sent);
        yield* Fiber.interrupt(abandoned);
        yield* respond(memory, first.id, { garbage: "would fail strict decoding if it were delivered" });

        const next = yield* Effect.forkChild(connection.request("session.stop", {}));
        const second: Record<string, unknown> = yield* Queue.take(memory.sent);
        assert.notEqual(second.id, first.id);
        yield* respond(memory, second.id, idleState);
        assert.deepEqual(yield* Fiber.join(next), idleState);
    }));
});

test("a request that gets no answer times out", async () =>
{
    const exit = await run(Effect.gen(function* ()
    {
        const { connection } = yield* connected;
        return yield* connection.request("key.test", {}, { timeout: "30 millis" });
    }));
    const error: HelperCommandTimeout = failureOf(exit) as HelperCommandTimeout;
    assert.equal(error._tag, "HelperCommandTimeout");
    assert.equal(error.command, "key.test");
});

test("helper exit fails every pending request with the exit code and fatal report", async () =>
{
    await runOk(Effect.gen(function* ()
    {
        const { connection, memory } = yield* connected;
        const pending = yield* Effect.forkChild(Effect.all([
            connection.request("status", {}).pipe(Effect.flip),
            connection.request("devices.list", {}).pipe(Effect.flip)
        ], { concurrency: "unbounded" }));
        yield* Queue.take(memory.sent);
        yield* Queue.take(memory.sent);
        yield* memory.emit(fatal("ProviderFailed", "The HID service failed."));
        yield* memory.exit(1);

        for (const error of (yield* Fiber.join(pending)) as Array<HelperExited>)
        {
            assert.equal(error._tag, "HelperExited");
            assert.equal(error.exitCode, 1);
            assert.equal(error.message, "The HID service failed.");
        }
        assert.equal(((yield* connection.closed) as HelperExited).exitCode, 1);

        const late = (yield* connection.request("status", {}).pipe(Effect.flip)) as HelperExited;
        assert.equal(late._tag, "HelperExited");
    }));
});

test("malformed output terminates the helper and fails pending requests without echoing it", async () =>
{
    await runOk(Effect.gen(function* ()
    {
        const { connection, memory } = yield* connected;
        const pending = yield* Effect.forkChild(connection.request("status", {}).pipe(Effect.flip));
        yield* Queue.take(memory.sent);
        yield* memory.emitRaw("password=hunter2\n");

        const error: ProtocolViolation = (yield* Fiber.join(pending)) as ProtocolViolation;
        assert.equal(error._tag, "ProtocolViolation");
        assert.equal(error.reason, "invalidJson");
        assert.ok(!JSON.stringify(error).includes("hunter2"));
        yield* Deferred.await(memory.killed);
    }));
});

test("a result with an unexpected field terminates the helper", async () =>
{
    await runOk(Effect.gen(function* ()
    {
        const { connection, memory } = yield* connected;
        const pending = yield* Effect.forkChild(connection.request("session.stop", {}).pipe(Effect.flip));
        const command: Record<string, unknown> = yield* Queue.take(memory.sent);
        yield* respond(memory, command.id, { ...idleState, report: [ 0, 0, 4, 0, 0, 0, 0, 0 ] });

        assert.equal(((yield* Fiber.join(pending)) as ProtocolViolation).reason, "invalidResult");
        yield* Deferred.await(memory.killed);
        assert.equal(((yield* connection.closed) as ProtocolViolation).reason, "invalidResult");
    }));
});

test("a second hello is a protocol violation", async () =>
{
    await runOk(Effect.gen(function* ()
    {
        const { connection, memory } = yield* connected;
        yield* memory.emit(hello);
        assert.equal(((yield* connection.closed) as ProtocolViolation).reason, "unexpectedHandshake");
        yield* Deferred.await(memory.killed);
    }));
});

test("state events reach subscribers and the stream ends when the helper exits", async () =>
{
    await runOk(Effect.gen(function* ()
    {
        const { connection, memory } = yield* connected;
        const events = yield* Effect.forkChild(Stream.runCollect(connection.events));
        yield* Effect.sleep("20 millis");
        yield* memory.emit({ ...idleState, event: "state", reason: "subscriptions", type: "event" });
        yield* memory.emit({ code: "LineTooLong", event: "protocolError", message: "Long.", type: "event" });
        yield* memory.exit(0);
        const received: Array<{ readonly event: string }> = [ ...yield* Fiber.join(events) ];
        assert.deepEqual(
            received.map((event: { readonly event: string }) => event.event),
            [ "state", "protocolError" ]
        );
    }));
});

const startFailure = async (
    setup: (memory: MemoryTransport) => Effect.Effect<void>
): Promise<HelperStartError> =>
    failureOf(await run(Effect.gen(function* ()
    {
        const memory: MemoryTransport = yield* memoryTransport;
        yield* setup(memory);
        return yield* connect(memory.transport, { gracePeriod: "50 millis", handshakeTimeout: "50 millis" });
    })));

test("startup failures are typed", async () =>
{
    const busy: HelperStartError = await startFailure((memory: MemoryTransport) => Effect.andThen(
        memory.emit(fatal("ProviderBusy", "Busy.")),
        memory.exit(3)
    ));
    assert.equal(busy._tag, "ProviderBusy");

    const adapter: HelperStartError = await startFailure((memory: MemoryTransport) => Effect.andThen(
        memory.emit(fatal("AdapterUnavailable", "The radio is off.")),
        memory.exit(4)
    ));
    assert.equal(adapter._tag, "AdapterUnavailable");
    assert.equal(adapter.message, "The radio is off.");

    const crashed: HelperStartError = await startFailure((memory: MemoryTransport) => memory.exit(-1));
    assert.equal(crashed._tag, "HelperExited");

    const mismatch: HelperStartError = await startFailure((memory: MemoryTransport) =>
        memory.emit({ ...hello, protocol: 2 }));
    assert.equal(mismatch._tag, "ProtocolMismatch");

    const silent: HelperStartError = await startFailure(() => Effect.void);
    assert.equal(silent._tag, "HelperStartTimeout");
});

test("closing the scope closes stdin, then kills a helper that does not exit", async () =>
{
    await runOk(Effect.gen(function* ()
    {
        const memory: MemoryTransport = yield* memoryTransport;
        yield* memory.emit(hello);
        const scope: Scope.Closeable = yield* Scope.make();
        yield* connect(memory.transport, { gracePeriod: "50 millis" }).pipe(Scope.provide(scope));
        yield* Scope.close(scope, Exit.void);
        assert.ok(Deferred.isDoneUnsafe(memory.closedInput));
        assert.ok(Deferred.isDoneUnsafe(memory.killed));
    }));
});

test("a helper that exits after stdin closes is not killed", async () =>
{
    await runOk(Effect.gen(function* ()
    {
        const memory: MemoryTransport = yield* memoryTransport;
        yield* memory.emit(hello);
        const scope: Scope.Closeable = yield* Scope.make();
        yield* connect(memory.transport, { gracePeriod: "2 seconds" }).pipe(Scope.provide(scope));
        yield* Deferred.await(memory.closedInput).pipe(Effect.andThen(memory.exit(0)), Effect.forkChild);
        yield* Scope.close(scope, Exit.void);
        assert.ok(!Deferred.isDoneUnsafe(memory.killed));
    }));
});
