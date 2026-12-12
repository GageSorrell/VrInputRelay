/**
 * Line framing and strict decoding for helper messages.
 *
 * Output is split on `\n` (a trailing `\r` is dropped) without buffering more
 * than {@link MaxLineLength} characters. A partial line left when the stream
 * ends is discarded, as the helper does with partial commands. Failures keep
 * only a reason and a length, never the text.
 *
 * @module vr-input-relay/Framing
 *
 * @file      Framing.ts
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import {
    type CommandArgs,
    type CommandName,
    type CommandResult,
    Commands,
    HelperMessage,
    MaxLineLength,
    StrictParse
} from "./Protocol.ts";
import { Effect, Schema, Stream } from "effect";
import { ProtocolViolation } from "./Errors.ts";

export /**
        * Serializes one command as a protocol line.
        *
        * @param id - The request id the response will echo.
        * @param command - The command's wire name.
        * @param args - The command's arguments.
        */
const encodeCommand = <K extends CommandName>(id: number, command: K, args: CommandArgs<K>): string =>
    `${ JSON.stringify({ ...args, command, id }) }\n`;

type _Frame = string | { readonly tooLong: number };

const splitChunk = (maxLength: number) =>
    (pending: string, chunk: string): readonly [ string, ReadonlyArray<_Frame> ] =>
    {
        const parts: Array<string> = (pending + chunk).split("\n");
        const rest: string = parts.pop() ?? "";
        const frames: Array<_Frame> = parts.map((part: string): _Frame =>
        {
            const line: string = part.endsWith("\r") ? part.slice(0, -1) : part;
            return line.length > maxLength ? { tooLong: line.length } : line;
        });

        if (rest.length > maxLength)
        {
            // Fail before the line ends, so an endless line cannot exhaust memory.
            frames.push({ tooLong: rest.length });
            return [ "", frames ];
        }

        return [ rest, frames ];
    };

export /**
        * Splits decoded text into protocol lines. An oversized line fails the stream.
        *
        * @param maxLength - The longest accepted line.
        */
const splitLines = (maxLength: number = MaxLineLength) =>
    <E, R>(self: Stream.Stream<string, E, R>): Stream.Stream<string, E | ProtocolViolation, R> =>
        self.pipe(
            Stream.mapAccum(() => "", splitChunk(maxLength)),
            Stream.mapEffect((frame: _Frame) => typeof frame === "string"
                ? Effect.succeed(frame)
                : Effect.fail(new ProtocolViolation({ length: frame.tooLong, reason: "lineTooLong" })))
        );

export /**
        * Decodes UTF-8 bytes into protocol lines.
        *
        * @param maxLength - The longest accepted line.
        */
const frames = (maxLength: number = MaxLineLength) =>
    <E, R>(self: Stream.Stream<Uint8Array, E, R>): Stream.Stream<string, E | ProtocolViolation, R> =>
        self.pipe(Stream.decodeText(), splitLines(maxLength));

export /**
        * Parses and strictly validates one line of helper output.
        *
        * @param line - One line without its newline.
        */
const decodeMessage = (line: string): Effect.Effect<HelperMessage, ProtocolViolation> =>
    Effect.try({
        catch: () => new ProtocolViolation({ length: line.length, reason: "invalidJson" }),
        try: (): unknown => JSON.parse(line)
    }).pipe(
        Effect.flatMap((json: unknown) => Schema.decodeUnknownEffect(HelperMessage)(json, StrictParse)),
        Effect.mapError((error: ProtocolViolation | Schema.SchemaError) => error instanceof ProtocolViolation
            ? error
            : new ProtocolViolation({ length: line.length, reason: "invalidMessage" }))
    );

export /**
        * Strictly validates a successful response against its command's result schema.
        *
        * @param command - The command that was sent.
        * @param result - The response's `result` object.
        */
const decodeResult = <K extends CommandName>(
    command: K,
    result: unknown
): Effect.Effect<CommandResult<K>, ProtocolViolation> =>
    (Schema.decodeUnknownEffect(Commands[command].result)(result, StrictParse) as Effect.Effect<
        CommandResult<K>,
        Schema.SchemaError
    >).pipe(
        Effect.mapError(() => new ProtocolViolation({ length: 0, reason: "invalidResult" }))
    );
