/**
 * Tests for saved preferences.
 *
 * @module vr-input-relay/Test/Preferences
 *
 * @file      Preferences.test.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { ConfigProvider, Effect } from "effect";
import { DefaultPreferences, Preferences, type PreferencesData } from "../Source/Preferences.ts";
import { existsSync, readFileSync, readdirSync, writeFileSync } from "node:fs";
import { failureOf, run, runOk, temporaryDirectory } from "./Support.ts";
import type { PreferencesError } from "../Source/Errors.ts";
import assert from "node:assert/strict";
import { join } from "node:path";
import { test } from "node:test";

type _Service = Preferences["Service"];

const withPreferences = <A, E>(directory: string, body: (preferences: _Service) => Effect.Effect<A, E>) =>
    Effect.gen(function* ()
    {
        return yield* body(yield* Preferences);
    }).pipe(Effect.provide(Preferences.at(directory)));

test("a missing file means defaults and creates nothing", async () =>
{
    const directory: string = join(temporaryDirectory(), "not-yet");
    const data: PreferencesData = await runOk(withPreferences(
        directory,
        (preferences: _Service) => preferences.get
    ));
    assert.deepEqual(data, DefaultPreferences);
    assert.ok(!existsSync(directory));
});

test("updates are saved atomically and read back", async () =>
{
    const directory: string = join(temporaryDirectory(), "nested", "folder");
    await runOk(withPreferences(directory, (preferences: Preferences["Service"]) => Effect.gen(function* ()
    {
        yield* preferences.update((current: PreferencesData) => ({ ...current, selectedDeviceId: "quest" }));
        assert.deepEqual(yield* preferences.get, { selectedDeviceId: "quest", version: 1 });
    })));
    assert.deepEqual(JSON.parse(readFileSync(join(directory, "preferences.json"), "utf8")), {
        selectedDeviceId: "quest",
        version: 1
    });
    assert.deepEqual(readdirSync(directory), [ "preferences.json" ]);
});

test("concurrent updates are serialized and none are lost", async () =>
{
    const directory: string = temporaryDirectory();
    const names: Array<string> = Array.from({ length: 20 }, (_: unknown, index: number) => `name-${ index }`);
    const final: PreferencesData = await runOk(withPreferences(directory, (preferences: _Service) =>
        Effect.gen(function* ()
        {
            yield* Effect.forEach(names, (name: string) => preferences.update((current: PreferencesData) => ({
                ...current,
                selectedDeviceName: `${ current.selectedDeviceName ?? "" }|${ name }`
            })), { concurrency: "unbounded" });
            return yield* preferences.get;
        })));
    assert.equal(final.selectedDeviceName?.split("|").filter(Boolean).length, names.length);
    assert.deepEqual(readdirSync(directory), [ "preferences.json" ]);
});

test("a corrupt or unexpected file is a typed error and is left untouched", async () =>
{
    const files: Array<string> = [
        "{ not json",
        "{\"version\":2}",
        "{\"version\":1,\"keys\":[4]}",
        "{\"version\":1,\"selectedDeviceId\":\"\"}"
    ];
    for (const contents of files)
    {
        const directory: string = temporaryDirectory();
        writeFileSync(join(directory, "preferences.json"), contents);
        const error: PreferencesError = failureOf(await run(withPreferences(directory,
            (preferences: _Service) => preferences.update((current: PreferencesData) => current))));
        assert.equal(error.reason, "corrupt", contents);
        assert.equal(readFileSync(join(directory, "preferences.json"), "utf8"), contents);
    }
});

test("the default location is %LOCALAPPDATA%\\QuestInputForwarder", async () =>
{
    const fileWith = (env: Record<string, string>) => Effect.gen(function* ()
    {
        return (yield* Preferences).file;
    }).pipe(
        Effect.provide(Preferences.layer),
        Effect.provide(ConfigProvider.layer(ConfigProvider.fromEnvRecord(env)))
    );

    const localAppData: string = temporaryDirectory();
    assert.equal(
        await runOk(fileWith({ LOCALAPPDATA: localAppData })),
        join(localAppData, "QuestInputForwarder", "preferences.json")
    );
    const error: PreferencesError = failureOf(await run(fileWith({})));
    assert.equal(error.reason, "location");
});
