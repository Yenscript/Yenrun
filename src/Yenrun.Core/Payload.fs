namespace Yenrun.Core

open System
open System.Buffers.Binary
open System.IO
open System.Text

/// Self-executing payload: a host executable with the wasm module appended
/// followed by an 8-byte little-endian length and an 8-byte magic trailer.
/// The host reads its own file, sees the trailer and runs the appended module.
module Payload =
    [<Literal>]
    let Magic = "YENRUN01"

    [<Literal>]
    let TrailerSize = 16

    let private magicBytes = Encoding.ASCII.GetBytes Magic

    let isWasm (bytes: byte[] | null) =
        match bytes with
        | null -> false
        | bytes ->
            bytes.Length >= 8
            && bytes.[0] = 0x00uy
            && bytes.[1] = 0x61uy
            && bytes.[2] = 0x73uy
            && bytes.[3] = 0x6Duy
            && bytes.[4] = 0x01uy
            && bytes.[5] = 0x00uy
            && bytes.[6] = 0x00uy
            && bytes.[7] = 0x00uy

    let private isMagicAt (bytes: byte[]) (offset: int) =
        let mutable equal = true

        for index in 0 .. magicBytes.Length - 1 do
            if bytes.[offset + index] <> magicBytes.[index] then
                equal <- false

        equal

    /// Returns the appended wasm payload, or null when the file has none.
    let tryReadPayload (bytes: byte[] | null) : byte[] | null =
        match bytes with
        | null -> null
        | bytes when bytes.Length < TrailerSize -> null
        | bytes ->
            let trailer = bytes.Length - TrailerSize

            if not (isMagicAt bytes (trailer + 8)) then
                null
            else
                let length = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(trailer, 8))

                if length < 0L || length > int64 trailer then
                    null
                else
                    let payload = Array.zeroCreate<byte> (int length)
                    Array.Copy(bytes, trailer - int length, payload, 0, int length)
                    payload

    /// Reads only the trailer and payload from a file, without loading the host.
    let tryReadPayloadFromFile (path: string) : byte[] | null =
        use stream = File.OpenRead path

        if stream.Length < int64 TrailerSize then
            null
        else
            let trailer = Array.zeroCreate<byte> TrailerSize

            stream.Seek(stream.Length - int64 TrailerSize, SeekOrigin.Begin) |> ignore

            if stream.Read(trailer, 0, TrailerSize) <> TrailerSize then
                null
            elif not (isMagicAt trailer 8) then
                null
            else
                let length = BinaryPrimitives.ReadInt64LittleEndian(trailer.AsSpan(0, 8))

                if length < 0L || length > stream.Length - int64 TrailerSize then
                    null
                else
                    let payload = Array.zeroCreate<byte> (int length)

                    stream.Seek(stream.Length - int64 TrailerSize - length, SeekOrigin.Begin) |> ignore

                    let mutable read = 0

                    while read < payload.Length do
                        let count = stream.Read(payload, read, payload.Length - read)

                        if count <= 0 then
                            raise (IOException("Unexpected end of file while reading the payload"))

                        read <- read + count

                    payload

    let hasPayload (bytes: byte[] | null) = not (isNull (tryReadPayload bytes))

    /// Host bytes without a previously appended payload.
    let stripPayload (bytes: byte[]) : byte[] =
        match tryReadPayload bytes with
        | null -> bytes
        | payload ->
            let hostLength = bytes.Length - TrailerSize - payload.Length
            let host = Array.zeroCreate<byte> hostLength
            Array.Copy(bytes, host, hostLength)
            host

    /// Builds a self-executing executable image from host bytes and wasm bytes.
    let append (host: byte[], wasm: byte[]) : byte[] =
        if not (isWasm wasm) then
            invalidArg "wasm" "Not a core WebAssembly module"

        let cleanHost = stripPayload host
        let result = Array.zeroCreate<byte> (cleanHost.Length + wasm.Length + TrailerSize)
        Array.Copy(cleanHost, 0, result, 0, cleanHost.Length)
        Array.Copy(wasm, 0, result, cleanHost.Length, wasm.Length)
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(cleanHost.Length + wasm.Length), int64 wasm.Length)
        Array.Copy(magicBytes, 0, result, result.Length - magicBytes.Length, magicBytes.Length)
        result
