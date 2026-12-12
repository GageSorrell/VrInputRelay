#!/usr/bin/env node

/**
 * The `vr-input-relay` executable.
 *
 * Logs and failure reports go to stderr, so stdout carries only command
 * output, and in `serve --json` mode only JSON lines.
 *
 * @module vr-input-relay/Main
 *
 * @file      Main.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { Cause, Effect, Layer, References, Runtime } from "effect";
import { NodeRuntime, NodeServices } from "@effect/platform-node";
import { Command } from "effect/cli";
import { RuntimeLayer } from "./Index.ts";
import { makeCli } from "./Cli.ts";
import { readFileSync } from "node:fs";

const version: string = (JSON.parse(
    readFileSync(new URL("../package.json", import.meta.url), "utf8")
) as { readonly version: string }).version;

makeCli(version).pipe(
    Command.run({ version }),
    /* Command.run already printed handler and usage failures; report anything else once, on stderr. */
    Effect.tapCause((cause: Cause.Cause<unknown>) =>
        Cause.hasInterruptsOnly(cause) || !Runtime.getErrorReported(Cause.squash(cause))
            ? Effect.void
            : Effect.logError(cause)),
    Effect.provideService(References.LogToStderr, true),
    Effect.provide(Layer.merge(RuntimeLayer, NodeServices.layer)),
    NodeRuntime.runMain({ disableErrorReporting: true })
);
