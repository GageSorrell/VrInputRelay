/**
 * Saved user preferences in `%LOCALAPPDATA%\QuestInputForwarder\preferences.json`.
 *
 * A missing file means defaults. A file that is not valid fails with a typed
 * error rather than being silently replaced. Writes go to a temporary file
 * that is then renamed over the original, so a crash never leaves a partial
 * file, and concurrent updates in this process are serialized.
 *
 * @module vr-input-relay/Preferences
 *
 * @file      Preferences.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { Config, Context, Effect, FileSystem, Layer, Path, Schema, Semaphore } from "effect";
import { PreferencesError } from "./Errors.ts";
import { StrictParse } from "./Protocol.ts";

export /** The original folder name under `%LOCALAPPDATA%`, kept to preserve saved preferences. */
const PreferencesFolder: string = "QuestInputForwarder";

export /** The stored preferences. */
const PreferencesData = Schema.Struct({
    selectedDeviceId: Schema.optionalKey(Schema.NonEmptyString),
    selectedDeviceName: Schema.optionalKey(Schema.String),
    version: Schema.Literal(1)
});

/** The decoded shape of {@link PreferencesData}. */
export type PreferencesData = typeof PreferencesData.Type;

export /** Preferences when nothing has been saved. */
const DefaultPreferences: PreferencesData = { version: 1 };

const PreferencesJson = Schema.fromJsonString(PreferencesData, { space: 4 });

/** Reads and writes saved preferences. */
export class Preferences extends Context.Service<Preferences, {
    /** The preferences file. */
    readonly file: string;

    /** Reads the current preferences. */
    readonly get: Effect.Effect<PreferencesData, PreferencesError>;

    /** Applies a change and saves the result atomically. */
    readonly update: (
        change: (current: PreferencesData) => PreferencesData
    ) => Effect.Effect<PreferencesData, PreferencesError>;
}>()("vr-input-relay/Preferences")
{
    /**
     * Stores preferences in a specific folder.
     *
     * @param directory - The folder that holds `preferences.json`.
     */
    static readonly at = (
        directory: string
    ): Layer.Layer<Preferences, never, FileSystem.FileSystem | Path.Path> =>
        Layer.effect(Preferences, Effect.gen(function* ()
        {
            const fileSystem: FileSystem.FileSystem = yield* FileSystem.FileSystem;
            const path: Path.Path = yield* Path.Path;
            const file: string = path.join(directory, "preferences.json");
            const writes: Semaphore.Semaphore = yield* Semaphore.make(1);

            const failure = (reason: "corrupt" | "read" | "write") =>
                (cause: unknown): PreferencesError => new PreferencesError({ cause, path: file, reason });

            const get: Effect.Effect<PreferencesData, PreferencesError> = Effect.gen(function* ()
            {
                const exists: boolean = yield* fileSystem.exists(file).pipe(Effect.mapError(failure("read")));
                if (!exists)
                {
                    return DefaultPreferences;
                }

                const text: string = yield* fileSystem.readFileString(file).pipe(
                    Effect.mapError(failure("read"))
                );
                return yield* Schema.decodeUnknownEffect(PreferencesJson)(text, StrictParse).pipe(
                    Effect.mapError(failure("corrupt"))
                );
            });

            const save = (data: PreferencesData): Effect.Effect<void, PreferencesError> =>
                Effect.gen(function* ()
                {
                    const text: string = yield* Schema.encodeEffect(PreferencesJson)(data);
                    const temporary: string = `${ file }.${ globalThis.process.pid }.tmp`;
                    yield* fileSystem.makeDirectory(directory, { recursive: true });
                    yield* fileSystem.writeFileString(temporary, `${ text }\n`);
                    yield* fileSystem.rename(temporary, file).pipe(
                        Effect.tapError(() => fileSystem.remove(temporary).pipe(Effect.ignore))
                    );
                }).pipe(Effect.mapError(failure("write")));

            const update = (change: (current: PreferencesData) => PreferencesData) =>
                writes.withPermit(Effect.gen(function* ()
                {
                    const next: PreferencesData = change(yield* get);
                    yield* save(next);
                    return next;
                }));

            return Preferences.of({ file, get, update });
        }));

    /** Stores preferences under `%LOCALAPPDATA%\QuestInputForwarder`. */
    static readonly layer: Layer.Layer<Preferences, PreferencesError, FileSystem.FileSystem | Path.Path> =
        Layer.unwrap(Effect.gen(function* ()
        {
            const path: Path.Path = yield* Path.Path;
            const localAppData: string = yield* Config.NonEmptyString("LOCALAPPDATA").pipe(
                Effect.mapError((cause: unknown) => new PreferencesError({
                    cause,
                    path: PreferencesFolder,
                    reason: "location"
                }))
            );
            return Preferences.at(path.join(localAppData, PreferencesFolder));
        }));
}
