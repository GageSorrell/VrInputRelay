/**
 * Public API of the vr-input-relay runtime.
 *
 * @module vr-input-relay
 *
 * @file      Index.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import { HelperLauncher } from "./HelperProcess.ts";
import { Layer } from "effect";
import { NodeServices } from "@effect/platform-node";
import { Preferences } from "./Preferences.ts";
import { Provider } from "./Provider.ts";

export * from "./Errors.ts";
export * from "./Forwarding.ts";
export * from "./Framing.ts";
export * from "./Guidance.ts";
export * from "./HelperConnection.ts";
export * from "./HelperProcess.ts";
export * from "./Preferences.ts";
export * from "./Protocol.ts";
export * from "./Provider.ts";
export * from "./Service.ts";

export /** The provider with the built helper, `%LOCALAPPDATA%` preferences, and Node services. */
const RuntimeLayer = Provider.layer.pipe(
    Layer.provide(Layer.mergeAll(HelperLauncher.layer, Preferences.layer)),
    Layer.provide(NodeServices.layer)
);
