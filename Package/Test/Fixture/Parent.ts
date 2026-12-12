/**
 * A runtime process the parent-exit tests kill abruptly. It starts the
 * provider with the fake helper, prints the helper's process id, and waits.
 *
 * @module vr-input-relay/Test/Fixture/Parent
 *
 * @file      Parent.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { Effect } from "effect";
import { NodeServices } from "@effect/platform-node";
import { Provider } from "../../Source/Provider.ts";
import { fakeProvider } from "../Support.ts";

Effect.gen(function* ()
{
    const provider: Provider["Service"] = yield* Provider;
    const hello: { readonly pid: number } = yield* provider.start;
    process.stdout.write(`${ hello.pid }\n`);
    return yield* Effect.never;
}).pipe(
    Effect.provide(fakeProvider(process.argv[2] ?? "normal").layer),
    Effect.provide(NodeServices.layer),
    Effect.runFork
);
