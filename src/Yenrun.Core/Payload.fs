namespace Yenrun.Core

open System
open System.Buffers.Binary
open System.IO
open System.Text

/// Self-executing payload: a host executable with the wasm module appended
/// followed by an 8-byte little-endian length and an 8-byte magic trailer.
/// The host reads its own file, sees the trailer and runs the appended module.
///
/// Format v1 ("YENRUN01"): [host][wasm][length:i64][magic].
/// Format v2 ("YENRUN02"): [host][wasm][fuel:i64][maxMemoryMiB:i64][length:i64][magic].
/// A zero fuel/maxMemoryMiB means "unset": the host default applies, and the
/// environment variables still override. Packing with both values unset writes v1.
module Payload =
    [<Literal>]
    let Magic = "YENRUN01"

    [<Literal>]
    let MagicV2 = "YENRUN02"

    [<Literal>]
    let TrailerSize = 16

    [<Literal>]
    let TrailerSizeV2 = 32

    /// Embedded module with baked-in resource defaults; zero means unset.
    type PackedModule =
        { Wasm: byte[]
          Fuel: int64
          MaxMemoryMiB: int64 }

    let private magicBytes = Encoding.ASCII.GetBytes Magic
    let private magicBytesV2 = Encoding.ASCII.GetBytes MagicV2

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

    let private magicAt (bytes: byte[]) (offset: int) (magic: byte[]) =
        let mutable equal = true

        for index in 0 .. magic.Length - 1 do
            if bytes.[offset + index] <> magic.[index] then
                equal <- false

        equal

    let private isV2 (bytes: byte[]) =
        bytes.Length >= TrailerSizeV2 && magicAt bytes (bytes.Length - 8) magicBytesV2

    /// Returns the appended module with its baked-in defaults, or null when none.
    let tryReadPacked (bytes: byte[] | null) : PackedModule | null =
        match bytes with
        | null -> null
        | bytes when bytes.Length < TrailerSize -> null
        | bytes when isV2 bytes ->
            let trailer = bytes.Length - TrailerSizeV2
            let fuel = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(trailer, 8))
            let maxMemory = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(trailer + 8, 8))
            let length = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(trailer + 16, 8))

            if length < 0L || length > int64 trailer || fuel < 0L || maxMemory < 0L then
                null
            else
                let payload = Array.zeroCreate<byte> (int length)
                Array.Copy(bytes, trailer - int length, payload, 0, int length)
                { Wasm = payload; Fuel = fuel; MaxMemoryMiB = maxMemory }
        | bytes ->
            let trailer = bytes.Length - TrailerSize

            if not (magicAt bytes (trailer + 8) magicBytes) then
                null
            else
                let length = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(trailer, 8))

                if length < 0L || length > int64 trailer then
                    null
                else
                    let payload = Array.zeroCreate<byte> (int length)
                    Array.Copy(bytes, trailer - int length, payload, 0, int length)
                    { Wasm = payload; Fuel = 0L; MaxMemoryMiB = 0L }

    /// Reads only the trailer and payload from a file, without loading the host.
    let tryReadPackedFromFile (path: string) : PackedModule | null =
        use stream = File.OpenRead path

        if stream.Length < int64 TrailerSize then
            null
        else
            let magic = Array.zeroCreate<byte> 8
            stream.Seek(stream.Length - 8L, SeekOrigin.Begin) |> ignore

            if stream.Read(magic, 0, 8) <> 8 then
                null
            else
                let v2 = magicAt magic 0 magicBytesV2
                let trailerSize = if v2 then TrailerSizeV2 else TrailerSize

                if not v2 && not (magicAt magic 0 magicBytes) then
                    null
                elif stream.Length < int64 trailerSize then
                    null
                else
                    let trailer = Array.zeroCreate<byte> trailerSize
                    stream.Seek(stream.Length - int64 trailerSize, SeekOrigin.Begin) |> ignore

                    if stream.Read(trailer, 0, trailerSize) <> trailerSize then
                        null
                    else
                        let fuel, maxMemory, length =
                            if v2 then
                                BinaryPrimitives.ReadInt64LittleEndian(trailer.AsSpan(0, 8)),
                                BinaryPrimitives.ReadInt64LittleEndian(trailer.AsSpan(8, 8)),
                                BinaryPrimitives.ReadInt64LittleEndian(trailer.AsSpan(16, 8))
                            else
                                0L, 0L, BinaryPrimitives.ReadInt64LittleEndian(trailer.AsSpan(0, 8))

                        if length < 0L || length > stream.Length - int64 trailerSize || fuel < 0L || maxMemory < 0L then
                            null
                        else
                            let payload = Array.zeroCreate<byte> (int length)
                            stream.Seek(stream.Length - int64 trailerSize - length, SeekOrigin.Begin) |> ignore

                            let mutable read = 0

                            while read < payload.Length do
                                let count = stream.Read(payload, read, payload.Length - read)

                                if count <= 0 then
                                    raise (IOException("Unexpected end of file while reading the payload"))

                                read <- read + count

                            { Wasm = payload; Fuel = fuel; MaxMemoryMiB = maxMemory }

    /// Returns the appended wasm payload, or null when the file has none.
    let tryReadPayload (bytes: byte[] | null) : byte[] | null =
        match tryReadPacked bytes with
        | null -> null
        | packed -> packed.Wasm

    let tryReadPayloadFromFile (path: string) : byte[] | null =
        match tryReadPackedFromFile path with
        | null -> null
        | packed -> packed.Wasm

    let hasPayload (bytes: byte[] | null) = not (isNull (tryReadPacked bytes))

    /// Host bytes without a previously appended payload.
    let stripPayload (bytes: byte[]) : byte[] =
        match tryReadPacked bytes with
        | null -> bytes
        | packed ->
            let trailerSize = if isV2 bytes then TrailerSizeV2 else TrailerSize
            let hostLength = bytes.Length - trailerSize - packed.Wasm.Length
            let host = Array.zeroCreate<byte> hostLength
            Array.Copy(bytes, host, hostLength)
            host

    /// Builds a self-executing image with baked-in resource defaults.
    /// Zero fuel/maxMemoryMiB means unset and writes the v1 format.
    let appendWithConfig (host: byte[], wasm: byte[], fuel: int64, maxMemoryMiB: int64) : byte[] =
        if not (isWasm wasm) then
            invalidArg "wasm" "Not a core WebAssembly module"

        if fuel < 0L || maxMemoryMiB < 0L then
            invalidArg "fuel" "Resource defaults must be non-negative"

        let cleanHost = stripPayload host

        if fuel = 0L && maxMemoryMiB = 0L then
            let result = Array.zeroCreate<byte> (cleanHost.Length + wasm.Length + TrailerSize)
            Array.Copy(cleanHost, 0, result, 0, cleanHost.Length)
            Array.Copy(wasm, 0, result, cleanHost.Length, wasm.Length)
            BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(cleanHost.Length + wasm.Length), int64 wasm.Length)
            Array.Copy(magicBytes, 0, result, result.Length - magicBytes.Length, magicBytes.Length)
            result
        else
            let result = Array.zeroCreate<byte> (cleanHost.Length + wasm.Length + TrailerSizeV2)
            Array.Copy(cleanHost, 0, result, 0, cleanHost.Length)
            Array.Copy(wasm, 0, result, cleanHost.Length, wasm.Length)
            let config = cleanHost.Length + wasm.Length
            BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(config), fuel)
            BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(config + 8), maxMemoryMiB)
            BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(config + 16), int64 wasm.Length)
            Array.Copy(magicBytesV2, 0, result, result.Length - magicBytesV2.Length, magicBytesV2.Length)
            result

    /// Builds a self-executing executable image from host bytes and wasm bytes.
    let append (host: byte[], wasm: byte[]) : byte[] = appendWithConfig (host, wasm, 0L, 0L)