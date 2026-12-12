/**
 * Tests for device lookup, default selection, and the guidance attached to
 * failures, adapter problems, and readiness.
 *
 * @module vr-input-relay/Test/Guidance
 *
 * @file      Guidance.test.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import {
    AdapterUnavailable,
    HelperCommandFailed,
    HelperExited,
    HelperNotFound,
    ProviderBusy
} from "../Source/Errors.ts";
import type { Device, Readiness } from "../Source/Protocol.ts";
import {
    type Problem,
    Problematic,
    adapterProblems,
    defaultDevice,
    describeProblem,
    formatProblem,
    matchDevice,
    readinessProblem
} from "../Source/Guidance.ts";
import { CliError } from "effect/cli";
import assert from "node:assert/strict";
import { test } from "node:test";

const device = (
    name: string,
    id: string,
    readiness: Readiness = "ready",
    selected: boolean = false
): Device => ({
    bootSubscribed: false,
    connected: readiness !== "disconnected",
    id,
    name,
    paired: true,
    protection: "EncryptionAndAuthentication",
    protocol: "Report",
    readiness,
    reportSubscribed: readiness === "ready",
    selected,
    suspended: readiness === "suspended"
});

const quest: Device = device("Quest 2", "BluetoothLE#quest", "ready");
const questPro: Device = device("Quest Pro", "BluetoothLE#pro", "disconnected");
const mouse: Device = device("MX Mouse", "BluetoothLE#mouse", "noSubscription");
const all: ReadonlyArray<Device> = [ quest, questPro, mouse ];

const found = (devices: ReadonlyArray<Device>, query: string): string | undefined =>
{
    const match = matchDevice(devices, query);
    return match._tag === "Found" ? match.device.id : undefined;
};

test("matchDevice accepts a list number, an id, a name, or a unique part of a name", () =>
{
    assert.equal(found(all, "1"), quest.id);
    assert.equal(found(all, "3"), mouse.id);
    assert.equal(found(all, "bluetoothle#PRO"), questPro.id);
    assert.equal(found(all, "quest 2"), quest.id);
    assert.equal(found(all, " mouse "), mouse.id);
});

test("matchDevice reports ambiguous and unknown queries", () =>
{
    const ambiguous = matchDevice(all, "quest");
    assert.equal(ambiguous._tag, "Ambiguous");
    const ids: ReadonlyArray<string> = ambiguous._tag === "Ambiguous"
        ? ambiguous.candidates.map((entry: Device) => entry.id)
        : [];
    assert.deepEqual(ids, [ quest.id, questPro.id ]);
    assert.equal(matchDevice(all, "keyboard")._tag, "NotFound");
    assert.equal(matchDevice(all, "9")._tag, "NotFound");
    assert.equal(matchDevice(all, "")._tag, "NotFound");
    assert.equal(matchDevice([], "1")._tag, "NotFound");
});

test("matchDevice prefers an exact name over a partial one", () =>
{
    const devices: ReadonlyArray<Device> = [ device("Quest 2 Living Room", "a"), device("Quest 2", "b") ];
    assert.equal(found(devices, "Quest 2"), "b");
});

test("defaultDevice picks the selected device, then the only ready one, then the only Quest", () =>
{
    assert.equal(defaultDevice([ quest, { ...questPro, selected: true } ])?.id, questPro.id);
    assert.equal(defaultDevice(all)?.id, quest.id);
    assert.equal(defaultDevice([ questPro, mouse ])?.id, questPro.id);
    assert.equal(defaultDevice([ mouse ]), null, "an unrelated BLE device is never chosen on its own");
    assert.equal(defaultDevice([ quest, device("Quest 3", "q3") ]), null, "two ready devices need a choice");
    assert.equal(defaultDevice([]), null);
});

test("describeProblem gives specific steps for radio, busy, and helper failures", () =>
{
    const radio: Problem = describeProblem(new AdapterUnavailable({
        detail: "The default Bluetooth radio must be on."
    }));
    assert.equal(radio.code, "AdapterUnavailable");
    assert.equal(radio.message, "The default Bluetooth radio must be on.");
    assert.match(radio.guidance.join(" "), /Turn Bluetooth on/u);

    const busy = describeProblem(new ProviderBusy({ scope: "machine" }));
    assert.equal(busy.code, "ProviderBusy");
    assert.ok(busy.guidance.length > 0);

    const notReady = describeProblem(new HelperCommandFailed({
        code: "NotReady",
        command: "session.start",
        detail: "The selected device is not ready: disconnected."
    }));
    assert.equal(notReady.code, "NotReady");
    assert.match(notReady.guidance.join(" "), /Wake the headset/u);

    const unknownCode: Problem = describeProblem(new HelperCommandFailed({
        code: "Internal",
        command: "status",
        detail: "x"
    }));
    assert.deepEqual(unknownCode.guidance, []);

    const fatal: Problem = describeProblem(new HelperExited({
        exitCode: 5,
        fatal: { code: "ProviderFailed", message: "m" }
    }));
    assert.equal(fatal.code, "ProviderFailed");

    const missing = describeProblem(new HelperNotFound({ searched: [] }));
    assert.equal(missing.code, "HelperNotFound");
    assert.match(missing.message, /dotnet build/u);

    assert.equal(describeProblem(new Error("boom")).code, "Internal");
    assert.equal(describeProblem("text").message, "text");
});

test("a Problematic error keeps its problem and renders it for Command.run", () =>
{
    const problem = { code: "X", guidance: [ "Do this.", "Then that." ], message: "It broke." };
    const error: Problematic = Problematic.of(problem);
    assert.deepEqual(describeProblem(error), problem);
    assert.equal(formatProblem(problem), "It broke.\n  - Do this.\n  - Then that.");
    assert.equal(CliError.getUserMessage(error), formatProblem(problem));
});

test("adapterProblems flags a radio that is off and a missing peripheral role", () =>
{
    assert.deepEqual(adapterProblems({ lowEnergy: true, name: "A", peripheralRole: true, radio: "On" }), []);
    assert.deepEqual(
        adapterProblems({ lowEnergy: true, name: "A", peripheralRole: false, radio: "Off" })
            .map((problem: Problem) => problem.code),
        [ "RadioOff", "NoPeripheralRole" ]
    );
    assert.deepEqual(
        adapterProblems({ lowEnergy: false, name: "A", peripheralRole: false, radio: "On" })
            .map((problem: Problem) => problem.code),
        [ "NoLowEnergy" ]
    );
});

test("every readiness except ready has a message and at least one step", () =>
{
    const states: ReadonlyArray<Readiness> = [
        "notEncrypted",
        "disconnected",
        "notificationFailed",
        "suspended",
        "noSubscription",
        "unresolved"
    ];
    assert.equal(readinessProblem("ready"), null);
    for (const readiness of states)
    {
        const problem = readinessProblem(readiness);
        assert.ok(problem !== null && problem.message.length > 0 && problem.guidance.length > 0, readiness);
    }
    assert.match(readinessProblem("notEncrypted")?.guidance.join(" ") ?? "", /off and on/u);
});
