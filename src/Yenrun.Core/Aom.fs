namespace Yenrun.Core

open System
open System.Collections.Generic
open System.Text
open Wasmtime

/// Summary of the host-side AOM heap.
type AomStats =
    { LiveObjects: int
      SlotsAllocated: int
      FreeSlots: int
      SlotsReused: int
      TotalAllocated: int
      TotalDestroyed: int
      HeapBytes: int64 }

type private AomSlot() =
    member val Kind = 0 with get, set
    member val RefCount = 0 with get, set
    member val Fields = ResizeArray<int>() with get, set
    member val WeakFields = ResizeArray<int>() with get, set
    member val Bytes: byte[] = Array.empty with get, set

/// Host-side deterministically managed object heap used by the optional AOM
/// Wasm ABI. There is no tracing collector: objects are destroyed immediately
/// when their last strong reference is released. Strong cycles are rejected;
/// weak fields are available for cyclic graphs.
type AomHeap(maxObjects: int) =
    let strictUtf8 = UTF8Encoding(false, true)
    let slots = ResizeArray<AomSlot>()
    let freeSlots = Stack<int>()
    let handleToSlot = Dictionary<int, int>()
    let rootSets = ResizeArray<AomRootSet>()
    let tempHandles = ResizeArray<int>()
    let maxFieldsPerObject = 1_000_000
    let maxArrayLength = 1_000_000
    let mutable nextHandle = 1
    let mutable totalAllocated = 0
    let mutable totalDestroyed = 0
    let mutable slotsReused = 0
    let mutable callDepth = 0

    do
        if maxObjects <= 0 then
            invalidArg "maxObjects" "must be positive"

    let fail message = raise (TrapException("AOM: " + message))

    let slotIndex (handle: int) =
        if handle <= 0 then
            fail ("null or invalid handle " + string handle)

        match handleToSlot.TryGetValue handle with
        | true, index -> index
        | _ -> fail ("invalid or destroyed handle " + string handle)

    let validateValue (value: int) =
        if value <> 0 then
            slotIndex value |> ignore

    let slotOfKind (handle: int) (kind: int) =
        let index = slotIndex handle
        let slot = slots.[index]

        if slot.Kind <> kind then
            fail "wrong object kind"

        index

    let retainHandle (handle: int) =
        let index = slotIndex handle
        let slot = slots.[index]

        if slot.RefCount = Int32.MaxValue then
            fail "reference count overflow"

        slot.RefCount <- slot.RefCount + 1
        handle

    let releaseHandle (handle: int) =
        let index = slotIndex handle
        let slot = slots.[index]

        if slot.RefCount <= 0 then
            fail "reference count underflow"

        slot.RefCount <- slot.RefCount - 1

        if slot.RefCount = 0 then
            let pending = Stack<int>()
            pending.Push handle

            while pending.Count > 0 do
                let current = pending.Pop()

                match handleToSlot.TryGetValue current with
                | true, currentIndex ->
                    let currentSlot = slots.[currentIndex]

                    if currentSlot.RefCount = 0 then
                        handleToSlot.Remove current |> ignore
                        let children = currentSlot.Fields
                        currentSlot.Kind <- -1
                        currentSlot.Fields <- ResizeArray<int>()
                        currentSlot.WeakFields <- ResizeArray<int>()
                        currentSlot.Bytes <- Array.empty
                        freeSlots.Push currentIndex
                        totalDestroyed <- totalDestroyed + 1

                        for child in children do
                            if child <> 0 then
                                match handleToSlot.TryGetValue child with
                                | true, childIndex ->
                                    let childSlot = slots.[childIndex]

                                    if childSlot.RefCount <= 0 then
                                        fail "reference count underflow"

                                    childSlot.RefCount <- childSlot.RefCount - 1

                                    if childSlot.RefCount = 0 then
                                        pending.Push child
                                | _ -> fail "dangling strong reference"
                | _ -> ()

    let wouldCreateStrongCycle (owner: int) (value: int) =
        if value = 0 then
            false
        elif value = owner then
            true
        else
            let visited = HashSet<int>()
            let pending = Stack<int>()
            pending.Push value
            let mutable found = false

            while pending.Count > 0 && not found do
                let current = pending.Pop()

                if current = owner then
                    found <- true
                elif visited.Add current then
                    match handleToSlot.TryGetValue current with
                    | true, index ->
                        for child in slots.[index].Fields do
                            if child <> 0 && not (visited.Contains child) then
                                pending.Push child
                    | _ -> ()

            found

    let newSlot (kind: int) =
        if handleToSlot.Count >= maxObjects then
            fail "heap object limit exceeded"

        let index, reused =
            if freeSlots.Count > 0 then
                freeSlots.Pop(), true
            else
                slots.Count, false

        if reused then
            let slot = slots.[index]
            slot.Kind <- kind
            slot.RefCount <- 1
            slot.Fields <- ResizeArray<int>()
            slot.WeakFields <- ResizeArray<int>()
            slot.Bytes <- Array.empty
        else
            let slot = AomSlot()
            slot.Kind <- kind
            slot.RefCount <- 1
            slots.Add slot

        if nextHandle = Int32.MaxValue then
            fail "handle space exhausted"

        let handle = nextHandle
        nextHandle <- nextHandle + 1
        handleToSlot.Add(handle, index)
        totalAllocated <- totalAllocated + 1

        if reused then
            slotsReused <- slotsReused + 1

        handle

    member _.MaxObjects = maxObjects
    member _.CreateObject() = newSlot 0
    member _.CreateArray() = newSlot 1

    member _.CreateString(bytes: byte[]) : int =
        if isNull (box bytes) then
            invalidArg "bytes" "must not be null"

        try
            strictUtf8.GetString bytes |> ignore
        with :? DecoderFallbackException ->
            fail "string is not valid UTF-8"

        let handle = newSlot 2
        let index = handleToSlot.[handle]
        slots.[index].Bytes <- Array.copy bytes
        handle

    member _.Retain(handle: int) = retainHandle handle
    member _.Release(handle: int) = releaseHandle handle

    member _.SetField(objectHandle: int, index: int, value: int) =
        if index < 0 then
            fail "negative field index"

        if index >= maxFieldsPerObject then
            fail "field index too large"

        validateValue value
        let slotIndex = slotOfKind objectHandle 0
        let slot = slots.[slotIndex]

        if value <> 0 && wouldCreateStrongCycle objectHandle value then
            fail "strong reference cycle; use set_weak_field"

        while slot.Fields.Count <= index do
            slot.Fields.Add 0

        let previous = slot.Fields.[index]

        if value <> 0 then
            retainHandle value |> ignore

        slot.Fields.[index] <- value

        if previous <> 0 then
            releaseHandle previous

    member _.GetField(objectHandle: int, index: int) : int =
        if index < 0 then
            fail "negative field index"

        let slotIndex = slotOfKind objectHandle 0
        let slot = slots.[slotIndex]

        if index >= slot.Fields.Count then
            0
        else
            let value = slot.Fields.[index]

            if value <> 0 then
                retainHandle value |> ignore

            value

    member _.SetWeakField(objectHandle: int, index: int, value: int) =
        if index < 0 then
            fail "negative weak field index"

        if index >= maxFieldsPerObject then
            fail "weak field index too large"

        validateValue value
        let slotIndex = slotOfKind objectHandle 0
        let slot = slots.[slotIndex]

        while slot.WeakFields.Count <= index do
            slot.WeakFields.Add 0

        slot.WeakFields.[index] <- value

    member _.GetWeakField(objectHandle: int, index: int) : int =
        if index < 0 then
            fail "negative weak field index"

        let slotIndex = slotOfKind objectHandle 0
        let slot = slots.[slotIndex]

        if index >= slot.WeakFields.Count then
            0
        else
            let value = slot.WeakFields.[index]

            if value <> 0 then
                if handleToSlot.ContainsKey value then
                    retainHandle value |> ignore
                    value
                else
                    slot.WeakFields.[index] <- 0
                    0
            else
                0

    member _.ArrayPush(arrayHandle: int, value: int) =
        validateValue value
        let slotIndex = slotOfKind arrayHandle 1
        let slot = slots.[slotIndex]

        if slot.Fields.Count >= maxArrayLength then
            fail "array length limit exceeded"

        if value <> 0 && wouldCreateStrongCycle arrayHandle value then
            fail "strong reference cycle; use a weak object field"

        if value <> 0 then
            retainHandle value |> ignore

        slot.Fields.Add value

    member _.ArrayGet(arrayHandle: int, index: int) : int =
        if index < 0 then
            fail "negative array index"

        let slotIndex = slotOfKind arrayHandle 1
        let slot = slots.[slotIndex]

        if index >= slot.Fields.Count then
            fail "array index out of range"

        let value = slot.Fields.[index]

        if value <> 0 then
            retainHandle value |> ignore

        value

    member _.ArraySet(arrayHandle: int, index: int, value: int) =
        if index < 0 then
            fail "negative array index"

        validateValue value
        let slotIndex = slotOfKind arrayHandle 1
        let slot = slots.[slotIndex]

        if index >= slot.Fields.Count then
            fail "array index out of range"

        if value <> 0 && wouldCreateStrongCycle arrayHandle value then
            fail "strong reference cycle; use a weak object field"

        let previous = slot.Fields.[index]

        if value <> 0 then
            retainHandle value |> ignore

        slot.Fields.[index] <- value

        if previous <> 0 then
            releaseHandle previous

    member _.ArrayLength(arrayHandle: int) : int =
        let slotIndex = slotOfKind arrayHandle 1
        slots.[slotIndex].Fields.Count

    member _.StringLength(stringHandle: int) : int =
        let slotIndex = slotOfKind stringHandle 2
        slots.[slotIndex].Bytes.Length

    member _.StringByte(stringHandle: int, index: int) : int =
        if index < 0 then
            fail "negative string index"

        let slotIndex = slotOfKind stringHandle 2
        let bytes = slots.[slotIndex].Bytes

        if index >= bytes.Length then
            fail "string index out of range"

        int bytes.[index]

    member _.Kind(handle: int) : int =
        let index = slotIndex handle
        slots.[index].Kind

    member this.CreateRootSet() : AomRootSet =
        let rootSet = AomRootSet(this)
        rootSets.Add rootSet
        rootSet

    member this.Stats =
        let mutable heapBytes = 0L

        for KeyValue(_, index) in handleToSlot do
            let slot = slots.[index]
            heapBytes <- heapBytes + 32L + int64 slot.Fields.Count * 4L + int64 slot.Bytes.Length

        { LiveObjects = handleToSlot.Count
          SlotsAllocated = slots.Count
          FreeSlots = freeSlots.Count
          SlotsReused = slotsReused
          TotalAllocated = totalAllocated
          TotalDestroyed = totalDestroyed
          HeapBytes = heapBytes }

    member internal _.BeginCall() =
        if callDepth = 0 then
            tempHandles.Clear()

        callDepth <- callDepth + 1

    member internal _.TrackTemporary(handle: int) =
        if handle <> 0 then
            if callDepth <= 0 then
                fail "temporary handle created outside a call scope"

            tempHandles.Add handle

    member internal _.EndCall(resultHandle: int) : int =
        try
            if resultHandle <> 0 then
                retainHandle resultHandle |> ignore

            resultHandle
        finally
            for handle in tempHandles do
                releaseHandle handle

            tempHandles.Clear()
            callDepth <- callDepth - 1

    member this.Clear() =
        for rootSet in rootSets do
            rootSet.Clear()

        rootSets.Clear()
        handleToSlot.Clear()
        freeSlots.Clear()
        slots.Clear()
        tempHandles.Clear()
        nextHandle <- 1
        totalAllocated <- 0
        totalDestroyed <- 0
        slotsReused <- 0
        callDepth <- 0

    member internal _.ValidateRootHandle(handle: int) = slotIndex handle |> ignore

and AomRootSet internal (heap: AomHeap) =
    let handles = HashSet<int>()

    /// Takes ownership of one strong reference; the caller must not release it
    /// separately. Use AomHeap.Retain first when adding a handle to another set.
    member _.Add(handle: int) =
        heap.ValidateRootHandle handle

        if not (handles.Add handle) then
            raise (InvalidOperationException("handle is already rooted in this root set"))

    member _.Remove(handle: int) =
        if handles.Remove handle then
            heap.Release handle
            true
        else
            false

    member _.Clear() =
        let snapshot = handles |> Seq.toArray
        handles.Clear()

        for handle in snapshot do
            heap.Release handle

    member _.Count = handles.Count

/// Definitions of the optional `aom.*` host imports.
module AomHost =
    let private readBytes (caller: Caller) (pointer: int) (length: int) =
        if pointer < 0 || length < 0 then
            raise (TrapException("AOM: invalid string range"))

        match caller.GetMemory("memory") with
        | null -> raise (TrapException("AOM: missing memory export"))
        | memory ->
            if int64 pointer + int64 length > memory.GetLength() then
                raise (TrapException("AOM: invalid string range"))

            let bytes = Array.zeroCreate<byte> length
            memory.GetSpan<byte>(int64 pointer, length).CopyTo(Span<byte>(bytes, 0, length))
            bytes

    let private temporary (heap: AomHeap) (handle: int) =
        heap.TrackTemporary handle
        handle

    let defineImports (linker: Linker) (heap: AomHeap) =
        linker.DefineFunction(
            "aom",
            "new_object",
            CallerFunc<int>(fun _ -> temporary heap (heap.CreateObject()))
        )

        linker.DefineFunction(
            "aom",
            "new_array",
            CallerFunc<int>(fun _ -> temporary heap (heap.CreateArray()))
        )

        linker.DefineFunction(
            "aom",
            "new_string",
            CallerFunc<int, int, int>(fun caller pointer length ->
                temporary heap (heap.CreateString(readBytes caller pointer length)))
        )

        linker.DefineFunction(
            "aom",
            "set_field",
            CallerAction<int, int, int>(fun _ objectHandle index value -> heap.SetField(objectHandle, index, value))
        )

        linker.DefineFunction(
            "aom",
            "get_field",
            CallerFunc<int, int, int>(fun _ objectHandle index -> temporary heap (heap.GetField(objectHandle, index)))
        )

        linker.DefineFunction(
            "aom",
            "set_weak_field",
            CallerAction<int, int, int>(fun _ objectHandle index value ->
                heap.SetWeakField(objectHandle, index, value))
        )

        linker.DefineFunction(
            "aom",
            "get_weak_field",
            CallerFunc<int, int, int>(fun _ objectHandle index ->
                temporary heap (heap.GetWeakField(objectHandle, index)))
        )

        linker.DefineFunction(
            "aom",
            "array_push",
            CallerAction<int, int>(fun _ arrayHandle value -> heap.ArrayPush(arrayHandle, value))
        )

        linker.DefineFunction(
            "aom",
            "array_get",
            CallerFunc<int, int, int>(fun _ arrayHandle index -> temporary heap (heap.ArrayGet(arrayHandle, index)))
        )

        linker.DefineFunction(
            "aom",
            "array_set",
            CallerAction<int, int, int>(fun _ arrayHandle index value -> heap.ArraySet(arrayHandle, index, value))
        )

        linker.DefineFunction(
            "aom",
            "array_length",
            CallerFunc<int, int>(fun _ arrayHandle -> heap.ArrayLength arrayHandle)
        )

        linker.DefineFunction(
            "aom",
            "string_length",
            CallerFunc<int, int>(fun _ stringHandle -> heap.StringLength stringHandle)
        )

        linker.DefineFunction(
            "aom",
            "string_byte",
            CallerFunc<int, int, int>(fun _ stringHandle index -> heap.StringByte(stringHandle, index))
        )

        linker.DefineFunction("aom", "kind", CallerFunc<int, int>(fun _ handle -> heap.Kind handle))
