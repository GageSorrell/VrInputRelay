/**
 * A stand-in for `KeyboardPrototype.exe --service` that speaks the helper
 * protocol without Bluetooth. The first argument selects a behavior.
 *
 * It mirrors the real helper's lifecycle: it exits when stdin ends or when the
 * `--parent-pid` process exits. If `FAKE_HELPER_PID_FILE` is set, it writes
 * its process id there on startup.
 *
 * @module vr-input-relay/Test/Fixture/FakeHelper
 *
 * @file      FakeHelper.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { createInterface } from "node:readline";
import { writeFileSync } from "node:fs";

type _Json = Record<string, unknown>;

/* Run through VR_INPUT_RELAY_HELPER, the first argument is a flag; FAKE_HELPER_MODE picks the mode. */
const argumentMode: string | undefined = process.argv[2];
const mode: string = argumentMode !== undefined && !argumentMode.startsWith("--")
    ? argumentMode
    : process.env.FAKE_HELPER_MODE ?? "normal";
const parentIndex: number = process.argv.indexOf("--parent-pid");
const parentPid: number | undefined = parentIndex < 0 ? undefined : Number(process.argv[parentIndex + 1]);

const send = (message: _Json): void =>
{
    process.stdout.write(`${ JSON.stringify(message) }\n`);
};

const adapter: _Json = { lowEnergy: true, name: "Fake adapter", peripheralRole: true, radio: "On" };
const quest: _Json = {
    bootSubscribed: false,
    connected: true,
    id: "BluetoothLE#quest",
    name: "Quest 2",
    paired: true,
    protection: "EncryptionAndAuthentication",
    protocol: "Report",
    readiness: "ready",
    reportSubscribed: true,
    selected: false,
    suspended: false
};
interface _State
{
    advertising: string;
    discoverable: boolean;
    selectedDeviceId: string | null;
    session: string;
}

const state: _State = {
    advertising: "Created",
    discoverable: false,
    selectedDeviceId: null,
    session: "idle"
};
/*
 * When the Quest becomes visible and ready, as milliseconds since the epoch.
 * "reconnect" stays disconnected until shortly after advertising starts,
 * "asleep" stays suspended, and "pairing" shows no device until discoverable
 * advertising starts, then an unencrypted one, then a ready one.
 */
let visibleAt: number = mode === "pairing" ? Number.POSITIVE_INFINITY : 0;
let readyAt: number = mode === "reconnect" || mode === "pairing" ? Number.POSITIVE_INFINITY : 0;
const readiness = (): string =>
{
    if (mode === "asleep")
    {
        return "suspended";
    }
    if (Date.now() >= readyAt)
    {
        return "ready";
    }
    return mode === "pairing" ? "notEncrypted" : "disconnected";
};
const device = (): _Json => ({
    ...quest,
    connected: readiness() !== "disconnected",
    readiness: readiness(),
    selected: state.selectedDeviceId === quest.id
});
const devices = (): Array<_Json> => Date.now() >= visibleAt ? [ device() ] : [];
const publish = (reason: string): void => send({ ...state, event: "state", reason, type: "event" });

if (process.env.FAKE_HELPER_PID_FILE !== undefined)
{
    writeFileSync(process.env.FAKE_HELPER_PID_FILE, String(process.pid));
}

const exit = (code: number): never =>
{
    process.stdout.end(() => process.exit(code));
    return undefined as never;
};

if (parentPid !== undefined)
{
    setInterval(() =>
    {
        try
        {
            process.kill(parentPid, 0);
        }
        catch
        {
            process.stderr.write("parent exited\n");
            process.exit(0);
        }
    }, 100);
}

switch (mode)
{
    case "busy":
        send({ code: "ProviderBusy", event: "fatal", message: "Another provider runs.", type: "event" });
        exit(3);
        break;
    case "adapter":
        send({ code: "AdapterUnavailable", event: "fatal", message: "The radio is off.", type: "event" });
        exit(4);
        break;
    case "silent":
        break;
    case "old-protocol":
        send({ adapter, event: "hello", pid: process.pid, protocol: 0, type: "event" });
        break;
    default:
        send({ adapter, event: "hello", pid: process.pid, protocol: 1, type: "event" });
}

const respond = (id: number, result: _Json): void => send({ id, ok: true, result, type: "response" });
const fail = (id: number, code: string, message: string): void =>
    send({ error: { code, message }, id, ok: false, type: "response" });

const handle = (command: _Json): void =>
{
    const id: number = command.id as number;
    if (mode === "crash-after-hello")
    {
        process.exit(7);
    }
    if (mode === "garbage-after-hello")
    {
        process.stdout.write("this is not JSON, and it must never be echoed\n");
        return;
    }
    if (mode === "leak-event")
    {
        send({ ...state, event: "state", reason: "leak", scanCode: 30, type: "event" });
        return;
    }

    switch (command.command)
    {
        case "status":
            respond(id, mode === "leak-result"
                ? { ...state, adapter, devices: devices(), keys: [ 4 ] }
                : { ...state, adapter, devices: devices() });
            break;
        case "devices.list":
            respond(id, { devices: devices() });
            break;
        case "device.select":
            if (command.deviceId !== quest.id || devices().length === 0)
            {
                fail(id, "UnknownDevice", "The device is neither paired nor subscribed.");
                break;
            }
            state.selectedDeviceId = quest.id as string;
            respond(id, { device: device() });
            publish("selection");
            break;
        case "pairing.start":
        case "advertising.start":
            state.advertising = "Started";
            state.discoverable = command.command === "pairing.start" || command.discoverable as boolean;
            if (mode === "reconnect")
            {
                readyAt = Math.min(readyAt, Date.now() + 700);
            }
            if (mode === "pairing" && command.command === "pairing.start")
            {
                visibleAt = Math.min(visibleAt, Date.now() + 300);
                readyAt = Math.min(readyAt, Date.now() + 900);
            }
            respond(id, { ...state });
            publish("advertising");
            break;
        case "pairing.stop":
            respond(id, {});
            break;
        case "advertising.stop":
            state.advertising = "Stopped";
            state.session = "idle";
            respond(id, { ...state });
            break;
        case "session.start":
            if (state.selectedDeviceId === null)
            {
                fail(id, "NoSelection", "Select a device before starting a session.");
                break;
            }
            if (readiness() !== "ready")
            {
                fail(id, "NotReady", `The selected device is not ready: ${ readiness() }.`);
                break;
            }
            state.session = "active";
            respond(id, { ...state, device: device() });
            publish("sessionStarted");
            if (mode === "release")
            {
                /* Simulate Ctrl+Alt+F12 shortly after capture starts. */
                setTimeout(() =>
                {
                    state.session = "idle";
                    publish("sessionStopped");
                }, 200);
            }
            break;
        case "session.stop":
            state.session = "idle";
            respond(id, { ...state });
            break;
        case "key.test":
            respond(id, {});
            break;
        case "device.unpair":
            if (command.deviceId !== quest.id || devices().length === 0)
            {
                fail(id, "UnknownDevice", "The device is neither paired nor subscribed.");
                break;
            }
            visibleAt = Number.POSITIVE_INFINITY;
            state.selectedDeviceId = null;
            state.session = "idle";
            respond(id, {});
            publish("unpaired");
            break;
        case "shutdown":
            respond(id, {});
            exit(0);
            break;
        default:
            fail(id, "UnknownCommand", "The helper does not support this command.");
    }
};

const lines = createInterface({ input: process.stdin });
lines.on("line", (line: string) =>
{
    try
    {
        handle(JSON.parse(line) as _Json);
    }
    catch
    {
        send({ code: "MalformedCommand", event: "protocolError", message: "Not JSON.", type: "event" });
    }
});
lines.on("close", () =>
{
    if (mode === "ignore-eof")
    {
        /* Simulate a helper that will not exit on its own. */
        setInterval(() => undefined, 1000);
        return;
    }
    process.stderr.write("stdin closed\n");
    exit(0);
});
