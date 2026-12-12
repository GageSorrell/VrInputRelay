/**
 * The keyboard provider: at most one running helper per process, with typed
 * commands for device selection, pairing, and session control.
 *
 * A second `start` while one is starting or running fails with
 * {@link ProviderBusy}; the helper's own machine-wide lock rejects a second
 * process the same way. If the helper exits for any reason, the provider
 * becomes idle and publishes a `Stopped` event with the reason. The helper
 * ends capture whenever its stdin closes or this process exits.
 *
 * @module vr-input-relay/Provider
 *
 * @file      Provider.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import {
    type CommandArgs,
    type CommandName,
    type CommandResult,
    type Device,
    type HelloEvent,
    type HelperEvent
} from "./Protocol.ts";
import {
    type ConnectionClosed,
    type HelperRequestError,
    type HelperStartError,
    type PreferencesError,
    ProviderBusy,
    ProviderNotRunning
} from "./Errors.ts";
import { Context, Effect, Exit, Layer, Option, PubSub, Ref, Scope, Semaphore, Stream } from "effect";
import { type HelperConnection, type RequestOptions } from "./HelperConnection.ts";
import { Preferences, type PreferencesData } from "./Preferences.ts";
import { HelperLauncher } from "./HelperProcess.ts";

/** Lifecycle and helper events, in order. */
export type ProviderEvent =
    | { readonly _tag: "Helper"; readonly event: HelperEvent }
    | { readonly _tag: "SelectionNotRestored"; readonly deviceId: string; readonly reason: string }
    | { readonly _tag: "Started"; readonly hello: HelloEvent }
    | { readonly _tag: "Stopped"; readonly reason: ConnectionClosed | "requested" };

/** A failure from a provider command. */
export type ProviderRequestError = HelperRequestError | ProviderNotRunning;

interface _Running
{
    readonly connection: HelperConnection;
    readonly scope: Scope.Closeable;
}

/** Runs and controls the keyboard provider. */
export class Provider extends Context.Service<Provider, {
    /** Lists paired and subscribed devices. */
    readonly devices: Effect.Effect<ReadonlyArray<Device>, ProviderRequestError>;

    /** Lifecycle and helper events published after subscribing. */
    readonly events: Stream.Stream<ProviderEvent>;

    /** Whether a helper is running. */
    readonly isRunning: Effect.Effect<boolean>;

    /** Sends any protocol command to the running helper. */
    readonly request: <K extends CommandName>(
        command: K,
        args: CommandArgs<K>,
        options?: RequestOptions
    ) => Effect.Effect<CommandResult<K>, ProviderRequestError>;

    /** Selects the device that receives input and saves it as the preferred device. */
    readonly selectDevice: (
        deviceId: string
    ) => Effect.Effect<Device, PreferencesError | ProviderRequestError>;

    /** Sends one A key press and release to the selected device. */
    readonly sendTestKey: Effect.Effect<void, ProviderRequestError>;

    /** Starts the helper and restores the saved device selection. */
    readonly start: Effect.Effect<HelloEvent, HelperStartError>;

    /** Advertises the keyboard. Discoverable advertising lets a new headset pair. */
    readonly startAdvertising: (
        options: { readonly discoverable: boolean }
    ) => Effect.Effect<CommandResult<"advertising.start">, ProviderRequestError>;

    /** Captures the keyboard and forwards it to the selected, ready device. */
    readonly startSession: Effect.Effect<CommandResult<"session.start">, ProviderRequestError>;

    /** Reads adapter, advertising, selection, session, and device state. */
    readonly status: Effect.Effect<CommandResult<"status">, ProviderRequestError>;

    /** Ends capture, stops advertising, and stops the helper. Does nothing when stopped. */
    readonly stop: Effect.Effect<void>;

    /** Stops advertising, ending any session first. */
    readonly stopAdvertising: Effect.Effect<CommandResult<"advertising.stop">, ProviderRequestError>;

    /** Ends capture and restores local typing. */
    readonly stopSession: Effect.Effect<CommandResult<"session.stop">, ProviderRequestError>;

    /**
     * Subscribes to lifecycle and helper events. Unlike {@link events}, the
     * subscription exists as soon as this completes, so no event published
     * afterward is missed. It ends with the scope.
     */
    readonly subscribe: Effect.Effect<PubSub.Subscription<ProviderEvent>, never, Scope.Scope>;

    /** Removes a device's Windows bond and forgets it if it was preferred. */
    readonly unpairDevice: (deviceId: string) => Effect.Effect<void, PreferencesError | ProviderRequestError>;
}>()("vr-input-relay/Provider")
{
    /** The provider, stopped when its layer is released. */
    static readonly layer: Layer.Layer<Provider, never, HelperLauncher | Preferences> = Layer.effect(
        Provider,
        Effect.gen(function* ()
        {
            const launcher: HelperLauncher["Service"] = yield* HelperLauncher;
            const preferences: Preferences["Service"] = yield* Preferences;
            const layerScope: Scope.Scope = yield* Effect.scope;
            const gate: Semaphore.Semaphore = yield* Semaphore.make(1);
            const current: Ref.Ref<Option.Option<_Running>> = yield* Ref.make(Option.none<_Running>());
            const events: PubSub.PubSub<ProviderEvent> = yield* PubSub.unbounded<ProviderEvent>();

            const restoreSelection = (connection: HelperConnection): Effect.Effect<void> =>
                preferences.get.pipe(
                    Effect.flatMap((saved: PreferencesData) => saved.selectedDeviceId === undefined
                        ? Effect.void
                        : connection.request("device.select", { deviceId: saved.selectedDeviceId }).pipe(
                            Effect.asVoid,
                            Effect.catch((error: HelperRequestError) => PubSub.publish(events, {
                                _tag: "SelectionNotRestored",
                                deviceId: saved.selectedDeviceId ?? "",
                                reason: error.message
                            }))
                        )),
                    Effect.catchTag("PreferencesError", (error: PreferencesError) =>
                        Effect.logWarning(error.message))
                );

            const onClosed = (running: _Running, reason: ConnectionClosed): Effect.Effect<void> =>
                Effect.gen(function* ()
                {
                    const unexpected: boolean = yield* Ref.modify(current, (state: Option.Option<_Running>) =>
                        Option.isSome(state) && state.value === running
                            ? [ true, Option.none<_Running>() ]
                            : [ false, state ]);
                    if (unexpected)
                    {
                        yield* Scope.close(running.scope, Exit.void);
                        yield* PubSub.publish(events, { _tag: "Stopped", reason });
                    }
                });

            const launch: Effect.Effect<HelloEvent, HelperStartError> = Effect.gen(function* ()
            {
                if (Option.isSome(yield* Ref.get(current)))
                {
                    return yield* new ProviderBusy({ scope: "process" });
                }

                const scope: Scope.Closeable = yield* Scope.make();
                const connection: HelperConnection = yield* launcher.launch.pipe(
                    Scope.provide(scope),
                    Effect.onError(() => Scope.close(scope, Exit.void))
                );
                const running: _Running = { connection, scope };
                yield* Ref.set(current, Option.some(running));
                yield* connection.events.pipe(
                    Stream.runForEach((event: HelperEvent) =>
                        PubSub.publish(events, { _tag: "Helper", event })),
                    Effect.forkIn(scope)
                );
                yield* connection.closed.pipe(
                    Effect.flatMap((reason: ConnectionClosed) => onClosed(running, reason)),
                    Effect.forkIn(layerScope)
                );
                yield* PubSub.publish(events, { _tag: "Started", hello: connection.hello });
                yield* restoreSelection(connection);
                return connection.hello;
            });

            const start: Effect.Effect<HelloEvent, HelperStartError> = gate.withPermitsIfAvailable(1)(
                launch
            ).pipe(
                Effect.flatMap(Option.match({
                    onNone: () => Effect.fail(new ProviderBusy({ scope: "process" })),
                    onSome: Effect.succeed
                }))
            );

            const stop: Effect.Effect<void> = gate.withPermit(Effect.gen(function* ()
            {
                const state: Option.Option<_Running> = yield* Ref.getAndSet(current, Option.none<_Running>());
                if (Option.isNone(state))
                {
                    return;
                }

                yield* state.value.connection.shutdown;
                yield* Scope.close(state.value.scope, Exit.void);
                yield* PubSub.publish(events, { _tag: "Stopped", reason: "requested" });
            }));

            yield* Effect.addFinalizer(() => stop);

            const request = <K extends CommandName>(
                command: K,
                args: CommandArgs<K>,
                options?: RequestOptions
            ): Effect.Effect<CommandResult<K>, ProviderRequestError> => Ref.get(current).pipe(
                Effect.flatMap((state: Option.Option<_Running>): Effect.Effect<
                    CommandResult<K>,
                    ProviderRequestError
                > => Option.isSome(state)
                    ? state.value.connection.request(command, args, options)
                    : Effect.fail(new ProviderNotRunning()))
            );

            const selectDevice = (deviceId: string) => request("device.select", { deviceId }).pipe(
                Effect.flatMap(({ device }: CommandResult<"device.select">) => preferences.update(
                    (saved: PreferencesData): PreferencesData => ({
                        ...saved,
                        selectedDeviceId: device.id,
                        selectedDeviceName: device.name
                    })
                ).pipe(Effect.as(device)))
            );

            const unpairDevice = (deviceId: string) => request("device.unpair", { deviceId }).pipe(
                Effect.andThen(preferences.update((saved: PreferencesData): PreferencesData =>
                    saved.selectedDeviceId?.toLowerCase() === deviceId.toLowerCase()
                        ? { version: saved.version }
                        : saved)),
                Effect.asVoid
            );

            return Provider.of({
                devices: request("devices.list", {}).pipe(
                    Effect.map(({ devices }: CommandResult<"devices.list">) => devices)
                ),
                events: Stream.fromPubSub(events),
                isRunning: Ref.get(current).pipe(Effect.map(Option.isSome)),
                request,
                selectDevice,
                sendTestKey: request("key.test", {}).pipe(Effect.asVoid),
                start,
                startAdvertising: (options: { readonly discoverable: boolean }) =>
                    request("advertising.start", { discoverable: options.discoverable }),
                startSession: request("session.start", {}),
                status: request("status", {}),
                stop,
                stopAdvertising: request("advertising.stop", {}),
                stopSession: request("session.stop", {}),
                subscribe: PubSub.subscribe(events),
                unpairDevice
            });
        })
    );
}
