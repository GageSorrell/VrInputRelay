/**
 * Tests for line framing, strict decoding, and parity with the helper.
 *
 * @module vr-input-relay/Test/Framing
 *
 * @file      Framing.test.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { CommandNames, MaxLineLength, Readiness } from "../Source/Protocol.ts";
import { decodeMessage, decodeResult, encodeCommand, frames } from "../Source/Framing.ts";
import { failureOf, hello, idleState, run, runOk } from "./Support.ts";
import type { ProtocolViolation } from "../Source/Errors.ts";
import { Stream } from "effect";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

const bytes = (text: string): Uint8Array => new TextEncoder().encode(text);
const secret: string = "hunter2-typed-on-the-keyboard";

const helperSource = (file: string): string =>
    readFileSync(new URL(`../KeyboardPrototype/${ file }`, import.meta.url), "utf8");

const captures = (text: string, pattern: RegExp): Array<string> =>
    [ ...text.matchAll(pattern) ].map((match: RegExpExecArray) => match[1] ?? "");

const collect = (chunks: ReadonlyArray<Uint8Array>, maxLength?: number) =>
    Stream.fromIterable(chunks).pipe(frames(maxLength), Stream.runCollect);

test("lines split across chunk boundaries, including inside a multi-byte character", async () =>
{
    const encoded: Uint8Array = bytes("{\"a\":\"é😀\"}\r\n\n{\"b\":1}\n");
    const chunks: Array<Uint8Array> = [ ...encoded ].map((byte: number) => Uint8Array.of(byte));
    assert.deepEqual(await runOk(collect(chunks)), [ "{\"a\":\"é😀\"}", "", "{\"b\":1}" ]);
});

test("a partial final line is discarded", async () =>
{
    assert.deepEqual(await runOk(collect([ bytes("{\"a\":1}\n{\"b\":") ])), [ "{\"a\":1}" ]);
});

test("an oversized line fails before its newline arrives", async () =>
{
    const exit = await run(collect([ bytes("x".repeat(10)), bytes("x".repeat(10)) ], 16));
    const error: ProtocolViolation = failureOf(exit) as ProtocolViolation;
    assert.equal(error.reason, "lineTooLong");
    assert.equal(error.length, 20);
});

test("a line at the limit is accepted", async () =>
{
    const line: string = "y".repeat(MaxLineLength);
    assert.deepEqual(await runOk(collect([ bytes(`${ line }\n`) ])), [ line ]);
});

test("invalid JSON is rejected without echoing the line", async () =>
{
    const error: ProtocolViolation = failureOf(await run(decodeMessage(`{"oops": ${ secret }`)));
    assert.equal(error.reason, "invalidJson");
    assert.ok(!JSON.stringify(error).includes(secret));
    assert.ok(!error.message.includes(secret));
});

test("an unknown field is rejected, so keyboard data cannot ride along on an event", async () =>
{
    const line: string = JSON.stringify({
        ...idleState,
        event: "state",
        reason: "x",
        scanCode: 30,
        type: "event"
    });
    const error: ProtocolViolation = failureOf(await run(decodeMessage(line)));
    assert.equal(error.reason, "invalidMessage");
    assert.ok(!JSON.stringify(error).includes("scanCode"));
});

test("unknown message kinds and wrong field types are rejected", async () =>
{
    for (const message of [
        { event: "keystroke", type: "event", usage: 4 },
        { id: 0, ok: true, result: {}, type: "response" },
        { id: 1.5, ok: true, result: {}, type: "response" },
        { ...hello, protocol: "1" },
        [ 1, 2, 3 ],
        null
    ])
    {
        const error: ProtocolViolation = failureOf(await run(decodeMessage(JSON.stringify(message))));
        assert.equal(error.reason, "invalidMessage", JSON.stringify(message));
    }
});

test("every helper message kind decodes", async () =>
{
    const messages: Array<unknown> = [
        hello,
        { ...idleState, event: "state", reason: "selection", type: "event" },
        { code: "LineTooLong", event: "protocolError", message: "Too long.", type: "event" },
        { code: "ProviderBusy", event: "fatal", message: "Busy.", type: "event" },
        { id: 3, ok: true, result: { any: "thing" }, type: "response" },
        { error: { code: "NotReady", message: "Not ready." }, id: 4, ok: false, type: "response" }
    ];
    for (const message of messages)
    {
        assert.deepEqual(await runOk(decodeMessage(JSON.stringify(message))), message);
    }
});

test("command results are decoded strictly", async () =>
{
    assert.deepEqual(await runOk(decodeResult("session.stop", idleState)), idleState);
    const leaked: unknown = { ...idleState, keys: [ 4 ] };
    const error: ProtocolViolation = failureOf(await run(decodeResult("session.stop", leaked)));
    assert.equal(error.reason, "invalidResult");
    failureOf(await run(decodeResult("devices.list", { devices: [ { id: "x" } ] })));
});

test("commands encode as exactly one line, whatever their arguments contain", () =>
{
    const line: string = encodeCommand(7, "device.select", { deviceId: "a\nb\r\"c\"" });
    assert.equal(line.indexOf("\n"), line.length - 1);
    assert.deepEqual(JSON.parse(line), { command: "device.select", deviceId: "a\nb\r\"c\"", id: 7 });
    assert.deepEqual(JSON.parse(encodeCommand(1, "status", {})), { command: "status", id: 1 });
});

test("the command list matches the helper", () =>
{
    const block: string = /Commands\s*=\s*\[([^\]]*)\]/u.exec(helperSource("HelperProtocol.cs"))?.[1] ?? "";
    const helperCommands: Array<string> = captures(block, /"([^"]+)"/gu);
    assert.deepEqual([ ...CommandNames ].sort(), helperCommands.sort());
});

test("the readiness values match the helper", () =>
{
    const source: string = helperSource("KeyboardSession.cs");
    const block: string = /class KeyboardReadiness\s*\{([^}]*)\}/u.exec(source)?.[1] ?? "";
    const values: Array<string> = captures(block, /=\s*"([^"]+)"/gu);
    assert.deepEqual([ ...Readiness.literals ].sort(), values.sort());
});
