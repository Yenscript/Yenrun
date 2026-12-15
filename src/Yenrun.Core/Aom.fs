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
    member val Handle = 0 with get, set
    /// Strong references are stored as slot index + 1; 0 means null.
    member val Fields = ResizeArray<int>() with get, set
    /// Weak references are stored as handles; handles are never reused.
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
    let handleCacheSize = 1024
    let handleCacheKeys = Array.zeroCreate<int> handleCacheSize
    let handleCacheSlots = Array.zeroCreate<int> handleCacheSize
    let visitMarks = ResizeArray<int>()
    let visitStack = ResizeArray<int>()
    let pendingDestroy = Stack<int>()
    let mutable nextHandle = 1
    let mutable totalAllocated = 0
    let mutable totalDestroyed = 0
    let mutable slotsReused = 0
    let mutable callDepth = 0
    let mutable visitStamp = 0

    do
        if maxObjects <= 0 then
            invalidArg "maxObjects" "must be positive"

    let fail message = raise (TrapException("AOM: " + message))

    let slotIndex (handle: int) =
        if handle <= 0 then
            fail ("null or invalid handle " + string handle)

        let cacheIndex = handle &&& (handleCacheSize - 1)

        if handleCacheKeys.[cacheIndex] = handle then
            handleCacheSlots.[cacheIndex]
        else
            match handleToSlot.TryGetValue handle with
            | true, index ->
                handleCacheKeys.[cacheIndex] <- handle
                handleCacheSlots.[cacheIndex] <- index
                index
            | _ -> fail ("invalid or destroyed handle " + string handle)

    let valueIndex (value: int) =
        if value = 0 then
            -1
        else
            slotIndex value

    let slotOfKind (handle: int) (kind: int) =
        let index = slotIndex handle
        let slot = slots.[index]

        if slot.Kind <> kind then
            fail "wrong object kind"

        index

    let retainIndex (index: int) =
        let slot = slots.[index]

        if slot.RefCount = Int32.MaxValue then
            fail "reference count overflow"

        slot.RefCount <- slot.RefCount + 1

    let retainHandle (handle: int) =
        let index = slotIndex handle
        retainIndex index
        handle

    let releaseIndex (index: int) =
        let slot = slots.[index]

        if slot.RefCount <= 0 then
            fail "reference count underflow"

        slot.RefCount <- slot.RefCount - 1

        if slot.RefCount = 0 then
            pendingDestroy.Clear()
            pendingDestroy.Push index

            while pendingDestroy.Count > 0 do
                let currentIndex = pendingDestroy.Pop()
                let currentSlot = slots.[currentIndex]

                if currentSlot.RefCount = 0 then
                    let currentHandle = currentSlot.Handle
                    let childCount = currentSlot.Fields.Count
                    handleToSlot.Remove currentHandle |> ignore
                    let cacheIndex = currentHandle &&& (handleCacheSize - 1)

                    if handleCacheKeys.[cacheIndex] = currentHandle then
                        handleCacheKeys.[cacheIndex] <- 0

                    currentSlot.Kind <- -1
                    currentSlot.Handle <- 0
                    currentSlot.WeakFields.Clear()
                    currentSlot.Bytes <- Array.empty
                    freeSlots.Push currentIndex
                    totalDestroyed <- totalDestroyed + 1

                    for childPosition in 0 .. childCount - 1 do
                        let encoded = currentSlot.Fields.[childPosition]

                        if encoded <> 0 then
                            let childIndex = encoded - 1
                            let childSlot = slots.[childIndex]

                            if childSlot.RefCount <= 0 then
                                fail "reference count underflow"

                            childSlot.RefCount <- childSlot.RefCount - 1

                            if childSlot.RefCount = 0 then
                                pendingDestroy.Push childIndex

                    currentSlot.Fields.Clear()

    let wouldCreateStrongCycle (ownerIndex: int) (valueSlotIndex: int) =
        if valueSlotIndex < 0 then
            false
        elif valueSlotIndex = ownerIndex then
            true
        else
            visitStamp <- visitStamp + 1

            if visitStamp = Int32.MaxValue then
                for index in 0 .. visitMarks.Count - 1 do
                    visitMarks.[index] <- 0

                visitStamp <- 1

            visitStack.Clear()
            visitMarks.[valueSlotIndex] <- visitStamp
            visitStack.Add valueSlotIndex
            let mutable found = false

            while visitStack.Count > 0 && not found do
                let position = visitStack.Count - 1
                let index = visitStack.[position]
                visitStack.RemoveAt position

                if index = ownerIndex then
                    found <- true
                else
                    let fields = slots.[index].Fields

                    for childPosition in 0 .. fields.Count - 1 do
                        let encoded = fields.[childPosition]

                        if encoded <> 0 then
                            let childIndex = encoded - 1

                            if visitMarks.[childIndex] <> visitStamp then
                                visitMarks.[childIndex] <- visitStamp
                                visitStack.Add childIndex

            found

    let newSlot (kind: int) =
        if handleToSlot.Count >= maxObjects then
            fail "heap object limit exceeded"

        let index, reused =
            if freeSlots.Count > 0 then
                freeSlots.Pop(), true
            else
                slots.Count, false

        let slot =
            if reused then
                let existing = slots.[index]
                existing.Kind <- kind
                existing.RefCount <- 1
                existing.Bytes <- Array.empty
                existing.Fields.Clear()
                existing.WeakFields.Clear()
                existing
            else
                let created = AomSlot()
                created.Kind <- kind
                created.RefCount <- 1
                slots.Add created
                visitMarks.Add 0
                created

        if nextHandle = Int32.MaxValue then
            fail "handle space exhausted"

        let handle = nextHandle
        nextHandle <- nextHandle + 1
        slot.Handle <- handle
        handleToSlot.Add(handle, index)
        let cacheIndex = handle &&& (handleCacheSize - 1)
        handleCacheKeys.[cacheIndex] <- handle
        handleCacheSlots.[cacheIndex] <- index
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
    member _.Release(handle: int) = releaseIndex (slotIndex handle)

    member _.SetField(objectHandle: int, index: int, value: int) =
        if index < 0 then
            fail "negative field index"

        if index >= maxFieldsPerObject then
            fail "field index too large"

        let targetIndex = valueIndex value
        let objectIndex = slotOfKind objectHandle 0
        let slot = slots.[objectIndex]

        if wouldCreateStrongCycle objectIndex targetIndex then
            fail "strong reference cycle; use set_weak_field"

        while slot.Fields.Count <= index do
            slot.Fields.Add 0

        let previous = slot.Fields.[index]

        if targetIndex >= 0 then
            retainIndex targetIndex

        slot.Fields.[index] <- (if targetIndex >= 0 then targetIndex + 1 else 0)

        if previous <> 0 then
            releaseIndex (previous - 1)

    member _.GetField(objectHandle: int, index: int) : int =
        if index < 0 then
            fail "negative field index"

        let objectIndex = slotOfKind objectHandle 0
        let slot = slots.[objectIndex]

        if index >= slot.Fields.Count then
            0
        else
            let encoded = slot.Fields.[index]

            if encoded = 0 then
                0
            else
                let childIndex = encoded - 1
                retainIndex childIndex
                slots.[childIndex].Handle

    member _.SetWeakField(objectHandle: int, index: int, value: int) =
        if index < 0 then
            fail "negative weak field index"

        if index >= maxFieldsPerObject then
            fail "weak field index too large"

        valueIndex value |> ignore
        let objectIndex = slotOfKind objectHandle 0
        let slot = slots.[objectIndex]

        while slot.WeakFields.Count <= index do
            slot.WeakFields.Add 0

        slot.WeakFields.[index] <- value

    member _.GetWeakField(objectHandle: int, index: int) : int =
        if index < 0 then
            fail "negative weak field index"

        let objectIndex = slotOfKind objectHandle 0
        let slot = slots.[objectIndex]

        if index >= slot.WeakFields.Count then
            0
        else
            let value = slot.WeakFields.[index]

            if value <> 0 then
                match handleToSlot.TryGetValue value with
                | true, targetIndex ->
                    retainIndex targetIndex
                    value
                | _ ->
                    slot.WeakFields.[index] <- 0
                    0
            else
                0

    member _.ArrayPush(arrayHandle: int, value: int) =
        let targetIndex = valueIndex value
        let arrayIndex = slotOfKind arrayHandle 1
        let slot = slots.[arrayIndex]

        if slot.Fields.Count >= maxArrayLength then
            fail "array length limit exceeded"

        if wouldCreateStrongCycle arrayIndex targetIndex then
            fail "strong reference cycle; use a weak object field"

        if targetIndex >= 0 then
            retainIndex targetIndex

        slot.Fields.Add(if targetIndex >= 0 then targetIndex + 1 else 0)

    member _.ArrayGet(arrayHandle: int, index: int) : int =
        if index < 0 then
            fail "negative array index"

        let arrayIndex = slotOfKind arrayHandle 1
        let slot = slots.[arrayIndex]

        if index >= slot.Fields.Count then
            fail "array index out of range"

        let encoded = slot.Fields.[index]

        if encoded = 0 then
            0
        else
            let childIndex = encoded - 1
            retainIndex childIndex
            slots.[childIndex].Handle

    member _.ArraySet(arrayHandle: int, index: int, value: int) =
        if index < 0 then
            fail "negative array index"

        let targetIndex = valueIndex value
        let arrayIndex = slotOfKind arrayHandle 1
        let slot = slots.[arrayIndex]

        if index >= slot.Fields.Count then
            fail "array index out of range"

        if wouldCreateStrongCycle arrayIndex targetIndex then
            fail "strong reference cycle; use a weak object field"

        let previous = slot.Fields.[index]

        if targetIndex >= 0 then
            retainIndex targetIndex

        slot.Fields.[index] <- (if targetIndex >= 0 then targetIndex + 1 else 0)

        if previous <> 0 then
            releaseIndex (previous - 1)

    member _.ArrayLength(arrayHandle: int) : int =
        let arrayIndex = slotOfKind arrayHandle 1
        slots.[arrayIndex].Fields.Count

    member _.StringLength(stringHandle: int) : int =
        let index = slotOfKind stringHandle 2
        slots.[index].Bytes.Length

    member _.StringByte(stringHandle: int, index: int) : int =
        if index < 0 then
            fail "negative string index"

        let stringIndex = slotOfKind stringHandle 2
        let bytes = slots.[stringIndex].Bytes

        if index >= bytes.Length then
            fail "string index out of range"

        int bytes.[index]

    member _.Kind(handle: int) : int = slots.[slotIndex handle].Kind

    member this.CreateRootSet() : AomRootSet =
        let rootSet = AomRootSet(this)
        rootSets.Add rootSet
        rootSet

    member this.Stats =
        let mutable heapBytes = 0L

        for KeyValue(_, index) in handleToSlot do
            let slot = slots.[index]

            heapBytes <-
                heapBytes
                + 32L
                + int64 slot.Fields.Count * 4L
                + int64 slot.WeakFields.Count * 4L
                + int64 slot.Bytes.Length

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
                releaseIndex (slotIndex handle)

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
        visitMarks.Clear()
        visitStack.Clear()
        pendingDestroy.Clear()
        visitStamp <- 0
        nextHandle <- 1
        totalAllocated <- 0
        totalDestroyed <- 0
        slotsReused <- 0
        callDepth <- 0

        for index in 0 .. handleCacheSize - 1 do
            handleCacheKeys.[index] <- 0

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
