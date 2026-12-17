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
    member val Generation = 0 with get, set
    /// Strong references are stored as slot index + 1; 0 means null.
    member val Fields: int[] = Array.empty with get, set
    member val FieldCount = 0 with get, set
    /// Weak references are encoded as (generation << 32) | (slot index + 1).
    member val WeakFields: int64[] = Array.empty with get, set
    member val WeakCount = 0 with get, set
    member val Bytes: byte[] = Array.empty with get, set

/// Host-side deterministically managed object heap used by the optional AOM
/// Wasm ABI. There is no tracing collector: objects are destroyed immediately
/// when their last strong reference is released. Strong cycles are rejected;
/// weak fields are available for cyclic graphs.
type AomHeap(maxObjects: int) =
    let strictUtf8 = UTF8Encoding(false, true)
    let slots = ResizeArray<AomSlot>()
    let freeSlots = Stack<int>()
    let rootSets = ResizeArray<AomRootSet>()
    let tempHandles = ResizeArray<int>()
    let maxFieldsPerObject = 1_000_000
    let maxArrayLength = 1_000_000
    let chunkBits = 12
    let chunkSize = 1 <<< chunkBits
    let chunkMask = chunkSize - 1
    let handleChunks = ResizeArray<int[]>()
    let handleChunkLive = ResizeArray<int>()
    let emptyChunk = Array.empty<int>
    let mutable liveCount = 0
    let mutable nextHandle = 1
    let slotCacheSize = 1024
    let slotCacheKeys = Array.zeroCreate<int> slotCacheSize
    let slotCacheValues = Array.zeroCreate<int> slotCacheSize
    let visitMarks = ResizeArray<int>()
    let visitStack = ResizeArray<int>()
    let pendingDestroy = Stack<int>()
    let mutable totalDestroyed = 0
    let mutable callDepth = 0
    let mutable visitStamp = 0

    do
        if maxObjects <= 0 then
            invalidArg "maxObjects" "must be positive"

    let ensureChunk (chunkIndex: int) =
        while handleChunks.Count <= chunkIndex do
            handleChunks.Add emptyChunk
            handleChunkLive.Add 0

        let chunk = handleChunks.[chunkIndex]

        if chunk.Length = 0 then
            let created = Array.zeroCreate<int> chunkSize
            handleChunks.[chunkIndex] <- created
            created
        else
            chunk

    let handleAdd (handle: int) (index: int) =
        let chunkIndex = handle >>> chunkBits
        let chunk = ensureChunk chunkIndex
        chunk.[handle &&& chunkMask] <- index + 1
        handleChunkLive.[chunkIndex] <- handleChunkLive.[chunkIndex] + 1

    let handleFind (handle: int) =
        let chunkIndex = handle >>> chunkBits

        if chunkIndex < handleChunks.Count then
            let chunk = handleChunks.[chunkIndex]

            if chunk.Length = 0 then
                -1
            else
                let encoded = chunk.[handle &&& chunkMask]

                if encoded > 0 then
                    encoded - 1
                else
                    -1
        else
            -1

    let handleRemove (handle: int) =
        let chunkIndex = handle >>> chunkBits

        if chunkIndex < handleChunks.Count then
            let chunk = handleChunks.[chunkIndex]

            if chunk.Length > 0 then
                let offset = handle &&& chunkMask

                if chunk.[offset] > 0 then
                    chunk.[offset] <- 0
                    let live = handleChunkLive.[chunkIndex] - 1
                    handleChunkLive.[chunkIndex] <- live

                    // Chunks below the current allocation chunk will never
                    // receive new handles again, so an empty one can be freed.
                    if live = 0 && chunkIndex < (nextHandle >>> chunkBits) then
                        handleChunks.[chunkIndex] <- emptyChunk

    let handleClear () =
        handleChunks.Clear()
        handleChunkLive.Clear()

    let fail message = raise (TrapException("AOM: " + message))

    /// Assigns a handle lazily to an object that was created internally and has
    /// not been exposed to the module yet. Exposed strong fields call this on
    /// read; objects that are only traversed internally avoid handle-table work.
    let ensureHandle (index: int) =
        let slot = slots.[index]

        if slot.Handle <> 0 then
            slot.Handle
        else
            if nextHandle = Int32.MaxValue then
                fail "handle space exhausted"

            let handle = nextHandle
            nextHandle <- handle + 1
            slot.Handle <- handle
            handleAdd handle index
            let cacheIndex = handle &&& (slotCacheSize - 1)
            slotCacheKeys.[cacheIndex] <- handle
            slotCacheValues.[cacheIndex] <- index
            handle

    let ensureFieldCapacity (slot: AomSlot) (required: int) =
        if required > slot.Fields.Length then
            let capacity = max 4 (max required (slot.Fields.Length * 2))
            let resized = Array.zeroCreate<int> capacity
            Array.Copy(slot.Fields, resized, slot.Fields.Length)
            slot.Fields <- resized

    let ensureWeakCapacity (slot: AomSlot) (required: int) =
        if required > slot.WeakFields.Length then
            let capacity = max 4 (max required (slot.WeakFields.Length * 2))
            let resized = Array.zeroCreate<int64> capacity
            Array.Copy(slot.WeakFields, resized, slot.WeakFields.Length)
            slot.WeakFields <- resized

    let encodeWeak (index: int) (generation: int) : int64 =
        (int64 (uint32 generation) <<< 32) ||| int64 (uint32 (index + 1))

    let decodeWeak (value: int64) : int * int =
        let low = int (uint32 value)

        if low <= 0 then
            -1, 0
        else
            low - 1, int (uint32 (value >>> 32))

    let slotIndex (handle: int) =
        if handle <= 0 then
            fail ("null or invalid handle " + string handle)

        let cacheIndex = handle &&& (slotCacheSize - 1)

        if slotCacheKeys.[cacheIndex] = handle then
            slotCacheValues.[cacheIndex]
        else
            let index = handleFind handle

            if index < 0 then
                fail ("invalid or destroyed handle " + string handle)

            slotCacheKeys.[cacheIndex] <- handle
            slotCacheValues.[cacheIndex] <- index
            index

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
                    let childCount = currentSlot.FieldCount

                    if currentHandle <> 0 then
                        handleRemove currentHandle
                        let cacheIndex = currentHandle &&& (slotCacheSize - 1)

                        if slotCacheKeys.[cacheIndex] = currentHandle then
                            slotCacheKeys.[cacheIndex] <- 0

                    currentSlot.Kind <- -1
                    currentSlot.Handle <- 0
                    currentSlot.WeakCount <- 0
                    currentSlot.Bytes <- Array.empty
                    freeSlots.Push currentIndex
                    totalDestroyed <- totalDestroyed + 1
                    liveCount <- liveCount - 1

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

                    currentSlot.FieldCount <- 0

    let wouldCreateStrongCycle (ownerIndex: int) (valueSlotIndex: int) =
        if valueSlotIndex < 0 then
            false
        elif valueSlotIndex = ownerIndex then
            true
        elif slots.[valueSlotIndex].FieldCount = 0 then
            false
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
                    let fieldCount = slots.[index].FieldCount

                    for childPosition in 0 .. fieldCount - 1 do
                        let encoded = fields.[childPosition]

                        if encoded <> 0 then
                            let childIndex = encoded - 1

                            if visitMarks.[childIndex] <> visitStamp then
                                visitMarks.[childIndex] <- visitStamp
                                visitStack.Add childIndex

            found

    let newSlotCore (kind: int) (assignHandle: bool) : int =
        if liveCount >= maxObjects then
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
                existing.Generation <-
                    if existing.Generation = Int32.MaxValue then 1 else existing.Generation + 1
                existing
            else
                let created = AomSlot()
                created.Kind <- kind
                created.RefCount <- 1
                created.Generation <- 1
                slots.Add created
                visitMarks.Add 0
                created

        liveCount <- liveCount + 1

        if assignHandle then
            if nextHandle = Int32.MaxValue then
                fail "handle space exhausted"

            let handle = nextHandle
            nextHandle <- nextHandle + 1
            slot.Handle <- handle
            handleAdd handle index
            let cacheIndex = handle &&& (slotCacheSize - 1)
            slotCacheKeys.[cacheIndex] <- handle
            slotCacheValues.[cacheIndex] <- index
        else
            slot.Handle <- 0

        index

    let newSlot (kind: int) =
        let index = newSlotCore kind true
        slots.[index].Handle

    let newSlotInternal (kind: int) = newSlotCore kind false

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
        let index = slotIndex handle
        slots.[index].Bytes <- Array.copy bytes
        handle

    member _.Retain(handle: int) = retainHandle handle
    member _.Release(handle: int) = releaseIndex (slotIndex handle)

    /// Creates an object and stores it as a strong field of parent in one host
    /// operation. The new object has no outgoing edges, so this cannot form a
    /// cycle; attaching it is therefore safe without a graph search.
    member _.CreateChild(parentHandle: int, index: int) : int =
        if index < 0 then
            fail "negative field index"

        if index >= maxFieldsPerObject then
            fail "field index too large"

        let parentIndex = slotOfKind parentHandle 0
        let parentSlot = slots.[parentIndex]
        let childHandle = newSlot 0
        let childIndex = slotIndex childHandle
        let previous = if index < parentSlot.FieldCount then parentSlot.Fields.[index] else 0
        ensureFieldCapacity parentSlot (index + 1)

        if index >= parentSlot.FieldCount then
            for gap in parentSlot.FieldCount .. index - 1 do
                parentSlot.Fields.[gap] <- 0

            parentSlot.FieldCount <- index + 1

        retainIndex childIndex
        parentSlot.Fields.[index] <- childIndex + 1

        if previous <> 0 then
            releaseIndex (previous - 1)

        childHandle

    /// Creates an object, attaches it to a strong parent field, and sets a weak
    /// field on the new object, all in one operation. The weak target and indices
    /// are validated before any mutation. The new object has no outgoing strong
    /// edges, so attaching it cannot form a strong cycle.
    member _.CreateChildWithWeak(parentHandle: int, index: int, weakTarget: int, weakIndex: int) : int =
        if index < 0 then
            fail "negative field index"

        if index >= maxFieldsPerObject then
            fail "field index too large"

        if weakIndex < 0 then
            fail "negative weak field index"

        if weakIndex >= maxFieldsPerObject then
            fail "weak field index too large"

        let weakTargetIndex = valueIndex weakTarget
        let parentIndex = slotOfKind parentHandle 0
        let parentSlot = slots.[parentIndex]
        let weakTargetEncoded =
            if weakTargetIndex >= 0 then
                encodeWeak weakTargetIndex slots.[weakTargetIndex].Generation
            else
                0L
        let childHandle = newSlot 0
        let childIndex = slotIndex childHandle
        let childSlot = slots.[childIndex]

        ensureWeakCapacity childSlot (weakIndex + 1)

        if weakIndex >= childSlot.WeakCount then
            for gap in childSlot.WeakCount .. weakIndex - 1 do
                childSlot.WeakFields.[gap] <- 0L

            childSlot.WeakCount <- weakIndex + 1

        childSlot.WeakFields.[weakIndex] <- weakTargetEncoded
        let previous = if index < parentSlot.FieldCount then parentSlot.Fields.[index] else 0
        ensureFieldCapacity parentSlot (index + 1)

        if index >= parentSlot.FieldCount then
            for gap in parentSlot.FieldCount .. index - 1 do
                parentSlot.Fields.[gap] <- 0

            parentSlot.FieldCount <- index + 1

        retainIndex childIndex
        parentSlot.Fields.[index] <- childIndex + 1

        if previous <> 0 then
            releaseIndex (previous - 1)

        childHandle

    /// Creates parent -> first -> second strong chain and sets the second
    /// object's weak field to first. When keepReturnRef is true the first object
    /// keeps its creation reference for the ABI caller; otherwise that reference
    /// is transferred into the parent field. All indices are validated before
    /// mutation; the new objects have no outgoing strong cycle, so no graph
    /// search is needed.
    member private _.CreateLinkedChildCore
        (parentHandle: int, parentField: int, childField: int, weakIndex: int, keepReturnRef: bool)
        : int =
        if parentField < 0 then
            fail "negative field index"

        if parentField >= maxFieldsPerObject then
            fail "field index too large"

        if childField < 0 then
            fail "negative field index"

        if childField >= maxFieldsPerObject then
            fail "field index too large"

        if weakIndex < 0 then
            fail "negative weak field index"

        if weakIndex >= maxFieldsPerObject then
            fail "weak field index too large"

        if parentField = 0 && childField = 0 && weakIndex = 0 then
            let parentSlotIndex = slotOfKind parentHandle 0
            let parentSlot = slots.[parentSlotIndex]
            let firstIndex, firstHandle =
                if keepReturnRef then
                    let handle = newSlot 0
                    slotIndex handle, handle
                else
                    newSlotInternal 0, 0

            if parentSlot.FieldCount > 0 then
                let previous = parentSlot.Fields.[0]
                slots.[firstIndex].RefCount <- (if keepReturnRef then 2 else 1)
                parentSlot.Fields.[0] <- firstIndex + 1

                if previous <> 0 then
                    releaseIndex (previous - 1)
            else
                ensureFieldCapacity parentSlot 1
                slots.[firstIndex].RefCount <- (if keepReturnRef then 2 else 1)
                parentSlot.Fields.[0] <- firstIndex + 1
                parentSlot.FieldCount <- 1

            let secondIndex = newSlotInternal 0
            let firstSlot = slots.[firstIndex]
            let secondSlot = slots.[secondIndex]
            ensureFieldCapacity firstSlot 1
            firstSlot.Fields.[0] <- secondIndex + 1
            firstSlot.FieldCount <- 1
            ensureWeakCapacity secondSlot 1
            secondSlot.WeakFields.[0] <- encodeWeak firstIndex firstSlot.Generation
            secondSlot.WeakCount <- 1
            firstHandle
        else
            let parentSlotIndex = slotOfKind parentHandle 0
            let parentSlot = slots.[parentSlotIndex]
            let previous = if parentField < parentSlot.FieldCount then parentSlot.Fields.[parentField] else 0
            let firstIndex, firstHandle =
                if keepReturnRef then
                    let handle = newSlot 0
                    slotIndex handle, handle
                else
                    newSlotInternal 0, 0

            // The returned first handle keeps the creation reference; the parent
            // field adds the second reference. Release the old parent graph now so
            // its slots are available before creating the second object.
            ensureFieldCapacity parentSlot (parentField + 1)

            if parentField >= parentSlot.FieldCount then
                for gap in parentSlot.FieldCount .. parentField - 1 do
                    parentSlot.Fields.[gap] <- 0

                parentSlot.FieldCount <- parentField + 1

            slots.[firstIndex].RefCount <- (if keepReturnRef then 2 else 1)
            parentSlot.Fields.[parentField] <- firstIndex + 1

            if previous <> 0 then
                releaseIndex (previous - 1)

            let secondIndex = newSlotInternal 0
            let firstSlot = slots.[firstIndex]
            let secondSlot = slots.[secondIndex]

            // Transfer the second object's creation reference into first's field;
            // no retain/release pair is needed. The weak edge does not retain.
            ensureFieldCapacity firstSlot (childField + 1)

            if childField >= firstSlot.FieldCount then
                for gap in firstSlot.FieldCount .. childField - 1 do
                    firstSlot.Fields.[gap] <- 0

                firstSlot.FieldCount <- childField + 1

            firstSlot.Fields.[childField] <- secondIndex + 1

            ensureWeakCapacity secondSlot (weakIndex + 1)

            if weakIndex >= secondSlot.WeakCount then
                for gap in secondSlot.WeakCount .. weakIndex - 1 do
                    secondSlot.WeakFields.[gap] <- 0L

                secondSlot.WeakCount <- weakIndex + 1

            secondSlot.WeakFields.[weakIndex] <- encodeWeak firstIndex firstSlot.Generation
            firstHandle

    member this.CreateLinkedChild(parentHandle: int, parentField: int, childField: int, weakIndex: int) : int =
        this.CreateLinkedChildCore(parentHandle, parentField, childField, weakIndex, true)

    member this.CreateLinkedChildVoid(parentHandle: int, parentField: int, childField: int, weakIndex: int) =
        this.CreateLinkedChildCore(parentHandle, parentField, childField, weakIndex, false) |> ignore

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

        let previous = if index < slot.FieldCount then slot.Fields.[index] else 0
        ensureFieldCapacity slot (index + 1)

        if index >= slot.FieldCount then
            for gap in slot.FieldCount .. index - 1 do
                slot.Fields.[gap] <- 0

            slot.FieldCount <- index + 1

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

        if index >= slot.FieldCount then
            0
        else
            let encoded = slot.Fields.[index]

            if encoded = 0 then
                0
            else
                let childIndex = encoded - 1
                retainIndex childIndex
                ensureHandle childIndex

    member _.SetWeakField(objectHandle: int, index: int, value: int) =
        if index < 0 then
            fail "negative weak field index"

        if index >= maxFieldsPerObject then
            fail "weak field index too large"

        let targetIndex = valueIndex value
        let objectIndex = slotOfKind objectHandle 0
        let slot = slots.[objectIndex]
        let encoded =
            if targetIndex >= 0 then
                encodeWeak targetIndex slots.[targetIndex].Generation
            else
                0L

        ensureWeakCapacity slot (index + 1)

        if index >= slot.WeakCount then
            for gap in slot.WeakCount .. index - 1 do
                slot.WeakFields.[gap] <- 0L

            slot.WeakCount <- index + 1

        slot.WeakFields.[index] <- encoded

    member _.GetWeakField(objectHandle: int, index: int) : int =
        if index < 0 then
            fail "negative weak field index"

        let objectIndex = slotOfKind objectHandle 0
        let slot = slots.[objectIndex]

        if index >= slot.WeakCount then
            0
        else
            let value = slot.WeakFields.[index]

            if value <> 0L then
                let targetIndex, generation = decodeWeak value

                if
                    targetIndex >= 0
                    && targetIndex < slots.Count
                    && slots.[targetIndex].Kind >= 0
                    && slots.[targetIndex].Generation = generation
                then
                    retainIndex targetIndex
                    ensureHandle targetIndex
                else
                    slot.WeakFields.[index] <- 0L
                    0
            else
                0

    member _.ArrayPush(arrayHandle: int, value: int) =
        let targetIndex = valueIndex value
        let arrayIndex = slotOfKind arrayHandle 1
        let slot = slots.[arrayIndex]

        if slot.FieldCount >= maxArrayLength then
            fail "array length limit exceeded"

        if wouldCreateStrongCycle arrayIndex targetIndex then
            fail "strong reference cycle; use a weak object field"

        ensureFieldCapacity slot (slot.FieldCount + 1)

        if targetIndex >= 0 then
            retainIndex targetIndex

        slot.Fields.[slot.FieldCount] <- (if targetIndex >= 0 then targetIndex + 1 else 0)
        slot.FieldCount <- slot.FieldCount + 1

    member _.ArrayGet(arrayHandle: int, index: int) : int =
        if index < 0 then
            fail "negative array index"

        let arrayIndex = slotOfKind arrayHandle 1
        let slot = slots.[arrayIndex]

        if index >= slot.FieldCount then
            fail "array index out of range"

        let encoded = slot.Fields.[index]

        if encoded = 0 then
            0
        else
            let childIndex = encoded - 1
            retainIndex childIndex
            ensureHandle childIndex

    member _.ArraySet(arrayHandle: int, index: int, value: int) =
        if index < 0 then
            fail "negative array index"

        let targetIndex = valueIndex value
        let arrayIndex = slotOfKind arrayHandle 1
        let slot = slots.[arrayIndex]

        if index >= slot.FieldCount then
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
        slots.[arrayIndex].FieldCount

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

        for slot in slots do
            if slot.Kind >= 0 then
                heapBytes <-
                    heapBytes
                    + 32L
                    + int64 slot.FieldCount * 4L
                    + int64 slot.WeakCount * 8L
                    + int64 slot.Bytes.Length

        let totalAllocated = totalDestroyed + liveCount

        { LiveObjects = liveCount
          SlotsAllocated = slots.Count
          FreeSlots = freeSlots.Count
          SlotsReused = totalAllocated - slots.Count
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

    /// Removes one temporary handle from the current call scope without changing
    /// its reference count. The caller takes ownership of that reference.
    member internal _.AdoptTemporary(handle: int) : int =
        if handle = 0 then
            0
        else
            if callDepth <= 0 then
                fail "temporary handle adopted outside a call scope"

            let mutable found = false
            let mutable position = tempHandles.Count - 1

            while position >= 0 && not found do
                if tempHandles.[position] = handle then
                    tempHandles.RemoveAt position
                    found <- true

                position <- position - 1

            if not found then
                fail "handle is not a temporary"

            handle

    /// Transfers one owned reference into the current call scope so an exported
    /// function can return it as a transferred temporary. The reference count is
    /// unchanged.
    member internal _.PublishTemporary(handle: int) : int =
        if handle = 0 then
            0
        else
            if callDepth <= 0 then
                fail "temporary handle published outside a call scope"

            slotIndex handle |> ignore
            tempHandles.Add handle
            handle

    member internal _.EndCall(resultHandle: int) : int =
        try
            if resultHandle <> 0 then
                let mutable transferred = false
                let mutable position = tempHandles.Count - 1

                while position >= 0 && not transferred do
                    if tempHandles.[position] = resultHandle then
                        tempHandles.RemoveAt position
                        transferred <- true

                    position <- position - 1

                if not transferred then
                    retainHandle resultHandle |> ignore

            for handle in tempHandles do
                releaseIndex (slotIndex handle)

            resultHandle
        finally
            tempHandles.Clear()
            callDepth <- callDepth - 1

    member this.Clear() =
        for rootSet in rootSets do
            rootSet.Clear()

        rootSets.Clear()
        handleClear ()
        liveCount <- 0
        freeSlots.Clear()
        slots.Clear()
        tempHandles.Clear()
        visitMarks.Clear()
        visitStack.Clear()
        pendingDestroy.Clear()
        visitStamp <- 0
        nextHandle <- 1
        totalDestroyed <- 0
        callDepth <- 0

        for index in 0 .. slotCacheSize - 1 do
            slotCacheKeys.[index] <- 0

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
    let private readBytesFromMemory (memory: Memory) (pointer: int) (length: int) =
        if pointer < 0 || length < 0 then
            raise (TrapException("AOM: invalid string range"))

        if int64 pointer + int64 length > memory.GetLength() then
            raise (TrapException("AOM: invalid string range"))

        let bytes = Array.zeroCreate<byte> length
        memory.GetSpan<byte>(int64 pointer, length).CopyTo(Span<byte>(bytes, 0, length))
        bytes

    let private temporary (heap: AomHeap) (handle: int) =
        heap.TrackTemporary handle
        handle

    let private newChild (heap: AomHeap) (parent: int) (index: int) =
        let child = heap.CreateChild(parent, index)
        heap.TrackTemporary child
        child

    let private newChildWithWeak (heap: AomHeap) (parent: int) (index: int) (weakTarget: int) (weakIndex: int) =
        let child = heap.CreateChildWithWeak(parent, index, weakTarget, weakIndex)
        heap.TrackTemporary child
        child

    let private newLinkedChild (heap: AomHeap) (parent: int) (parentField: int) (childField: int) (weakIndex: int) =
        let child = heap.CreateLinkedChild(parent, parentField, childField, weakIndex)
        heap.TrackTemporary child
        child

    let defineImports (linker: Linker) (heap: AomHeap) (memoryRef: Memory option ref) =
        let mutable batchResultValues = Array.empty<int>
        let mutable batchResultSet = Array.empty<bool>

        let executeBatch (memory: Memory) (tablePointer: int) : int =
            let batchFail message = raise (TrapException("AOM: " + message))

            if tablePointer <= 0 || (tablePointer &&& 3) <> 0 then
                batchFail "invalid batch table"

            match box memory with
            | null -> batchFail "missing memory export"
            | _ ->
                let memoryInts = memory.GetSpan<int>(0)
                let baseIndex = tablePointer >>> 2

                if baseIndex < 0 || baseIndex + 2 > memoryInts.Length then
                    batchFail "invalid batch table"

                let elementCount = memoryInts.[baseIndex]

                if elementCount < 1 || elementCount > 1_000_000 then
                    batchFail "invalid batch table size"

                let legacyElementBase = baseIndex + 2

                let elementBase =
                    if baseIndex + 4 <= memoryInts.Length then
                        let capacity = memoryInts.[baseIndex + 1]
                        let payloadPointer = memoryInts.[baseIndex + 2]

                        if capacity >= 0 && capacity >= elementCount && payloadPointer > 0 && (payloadPointer &&& 3) = 0 then
                            let elementBase = payloadPointer >>> 2

                            if elementBase < 0 || elementBase + elementCount > memoryInts.Length then
                                batchFail "invalid batch table range"

                            elementBase
                        else
                            if memoryInts.[baseIndex + 1] <> 4 then
                                batchFail "invalid batch table stride"

                            if legacyElementBase + elementCount > memoryInts.Length then
                                batchFail "invalid batch table range"

                            legacyElementBase
                    else
                        if memoryInts.[baseIndex + 1] <> 4 then
                            batchFail "invalid batch table stride"

                        if legacyElementBase + elementCount > memoryInts.Length then
                            batchFail "invalid batch table range"

                        legacyElementBase

                let commandCount = memoryInts.[elementBase]

                if commandCount < 0 || commandCount > 1_000_000 then
                    batchFail "invalid batch command count"

                let required = 1L + int64 commandCount * 6L

                if required > int64 elementCount then
                    batchFail "batch table too small for commands"

                let resultCount = int elementCount - int required

                if resultCount > batchResultValues.Length then
                    batchResultValues <- Array.zeroCreate<int> resultCount
                    batchResultSet <- Array.zeroCreate<bool> resultCount
                elif resultCount > 0 then
                    Array.Clear(batchResultSet, 0, resultCount)

                let commandBase = elementBase + 1
                let resultBase = elementBase + 1 + commandCount * 6

                let resolve (raw: int) =
                    if raw < 0 then
                        if raw = Int32.MinValue then
                            batchFail "invalid batch result reference"

                        let slot = -raw - 1

                        if slot < 0 || slot >= resultCount then
                            batchFail "batch result reference out of range"

                        if not batchResultSet.[slot] then
                            batchFail "batch result referenced before it was produced"

                        batchResultValues.[slot]
                    else
                        raw

                let mutable executed = 0

                for commandIndex in 0 .. commandCount - 1 do
                    let baseIndex = commandBase + commandIndex * 6
                    let opcode = memoryInts.[baseIndex]
                    let rawA = memoryInts.[baseIndex + 1]
                    let rawB = memoryInts.[baseIndex + 2]
                    let rawC = memoryInts.[baseIndex + 3]
                    let rawD = memoryInts.[baseIndex + 4]
                    let resultSlot = memoryInts.[baseIndex + 5]

                    if resultSlot < -1 || resultSlot >= resultCount then
                        batchFail "batch result slot out of range"

                    let mutable produced = 0

                    match opcode with
                    | 0 ->
                        let handle = heap.CreateObject()
                        heap.TrackTemporary handle
                        produced <- handle
                    | 1 ->
                        let handle = heap.CreateArray()
                        heap.TrackTemporary handle
                        produced <- handle
                    | 2 ->
                        let handle = heap.CreateString(readBytesFromMemory memory (resolve rawA) (resolve rawB))
                        heap.TrackTemporary handle
                        produced <- handle
                    | 3 -> heap.SetField(resolve rawA, resolve rawB, resolve rawC)
                    | 4 ->
                        let handle = heap.GetField(resolve rawA, resolve rawB)
                        heap.TrackTemporary handle
                        produced <- handle
                    | 5 -> heap.SetWeakField(resolve rawA, resolve rawB, resolve rawC)
                    | 6 ->
                        let handle = heap.GetWeakField(resolve rawA, resolve rawB)
                        heap.TrackTemporary handle
                        produced <- handle
                    | 7 -> heap.ArrayPush(resolve rawA, resolve rawB)
                    | 8 ->
                        let handle = heap.ArrayGet(resolve rawA, resolve rawB)
                        heap.TrackTemporary handle
                        produced <- handle
                    | 9 -> heap.ArraySet(resolve rawA, resolve rawB, resolve rawC)
                    | 10 -> produced <- heap.ArrayLength(resolve rawA)
                    | 11 -> produced <- heap.StringLength(resolve rawA)
                    | 12 -> produced <- heap.StringByte(resolve rawA, resolve rawB)
                    | 13 -> produced <- heap.Kind(resolve rawA)
                    | 14 ->
                        let handle = heap.CreateChild(resolve rawA, resolve rawB)
                        heap.TrackTemporary handle
                        produced <- handle
                    | 15 ->
                        let handle =
                            heap.CreateChildWithWeak(resolve rawA, resolve rawB, resolve rawC, resolve rawD)

                        heap.TrackTemporary handle
                        produced <- handle
                    | 16 ->
                        let handle =
                            heap.CreateLinkedChild(resolve rawA, resolve rawB, resolve rawC, resolve rawD)

                        heap.TrackTemporary handle
                        produced <- handle
                    | 17 ->
                        heap.CreateLinkedChildVoid(resolve rawA, resolve rawB, resolve rawC, resolve rawD)
                        produced <- 0
                    | _ -> batchFail ("unknown batch opcode " + string opcode)

                    if resultSlot >= 0 then
                        batchResultSet.[resultSlot] <- true
                        batchResultValues.[resultSlot] <- produced
                        memoryInts.[resultBase + resultSlot] <- produced

                    executed <- commandIndex + 1

                executed

        /// Executes the same command table many times. The table is parsed and
        /// validated once, then only side-effecting/primitive commands are
        /// executed; handle-producing commands are rejected so repeated calls
        /// cannot accumulate temporary references beyond the call scope.
        let executeBatchRepeat (memory: Memory) (tablePointer: int) (iterations: int) : int =
            let batchFail message = raise (TrapException("AOM: " + message))

            if iterations < 0 then
                batchFail "negative batch repeat count"

            if tablePointer <= 0 || (tablePointer &&& 3) <> 0 then
                batchFail "invalid batch table"

            match box memory with
            | null -> batchFail "missing memory export"
            | _ ->
                let memoryInts = memory.GetSpan<int>(0)
                let baseIndex = tablePointer >>> 2

                if baseIndex < 0 || baseIndex + 2 > memoryInts.Length then
                    batchFail "invalid batch table"

                let elementCount = memoryInts.[baseIndex]

                if elementCount < 1 || elementCount > 1_000_000 then
                    batchFail "invalid batch table size"

                let legacyElementBase = baseIndex + 2

                let elementBase =
                    if baseIndex + 4 <= memoryInts.Length then
                        let capacity = memoryInts.[baseIndex + 1]
                        let payloadPointer = memoryInts.[baseIndex + 2]

                        if capacity >= 0 && capacity >= elementCount && payloadPointer > 0 && (payloadPointer &&& 3) = 0 then
                            let elementBase = payloadPointer >>> 2

                            if elementBase < 0 || elementBase + elementCount > memoryInts.Length then
                                batchFail "invalid batch table range"

                            elementBase
                        else
                            if memoryInts.[baseIndex + 1] <> 4 then
                                batchFail "invalid batch table stride"

                            if legacyElementBase + elementCount > memoryInts.Length then
                                batchFail "invalid batch table range"

                            legacyElementBase
                    else
                        if memoryInts.[baseIndex + 1] <> 4 then
                            batchFail "invalid batch table stride"

                        if legacyElementBase + elementCount > memoryInts.Length then
                            batchFail "invalid batch table range"

                        legacyElementBase

                let commandCount = memoryInts.[elementBase]

                if commandCount < 0 || commandCount > 1_000_000 then
                    batchFail "invalid batch command count"

                let required = 1L + int64 commandCount * 6L

                if required > int64 elementCount then
                    batchFail "batch table too small for commands"

                let total = int64 iterations * int64 commandCount

                if total > int64 Int32.MaxValue then
                    batchFail "batch repeat result overflow"

                let resultCount = int elementCount - int required

                if resultCount > batchResultValues.Length then
                    batchResultValues <- Array.zeroCreate<int> resultCount
                    batchResultSet <- Array.zeroCreate<bool> resultCount

                let commandBase = elementBase + 1
                let resultBase = elementBase + 1 + commandCount * 6
                let opcodes = Array.zeroCreate<int> commandCount
                let argA = Array.zeroCreate<int> commandCount
                let argB = Array.zeroCreate<int> commandCount
                let argC = Array.zeroCreate<int> commandCount
                let argD = Array.zeroCreate<int> commandCount
                let resultSlots = Array.zeroCreate<int> commandCount

                for commandIndex in 0 .. commandCount - 1 do
                    let baseIndex = commandBase + commandIndex * 6
                    let opcode = memoryInts.[baseIndex]
                    let resultSlot = memoryInts.[baseIndex + 5]

                    if resultSlot < -1 || resultSlot >= resultCount then
                        batchFail "batch result slot out of range"

                    match opcode with
                    | 3
                    | 5
                    | 7
                    | 9
                    | 10
                    | 11
                    | 12
                    | 13
                    | 17 -> ()
                    | 0
                    | 1
                    | 2
                    | 4
                    | 6
                    | 8
                    | 14
                    | 15
                    | 16 ->
                        batchFail "batch_repeat does not allow handle-producing commands"
                    | _ -> batchFail ("unknown batch opcode " + string opcode)

                    opcodes.[commandIndex] <- opcode
                    argA.[commandIndex] <- memoryInts.[baseIndex + 1]
                    argB.[commandIndex] <- memoryInts.[baseIndex + 2]
                    argC.[commandIndex] <- memoryInts.[baseIndex + 3]
                    argD.[commandIndex] <- memoryInts.[baseIndex + 4]
                    resultSlots.[commandIndex] <- resultSlot

                let resolve (raw: int) =
                    if raw < 0 then
                        if raw = Int32.MinValue then
                            batchFail "invalid batch result reference"

                        let slot = -raw - 1

                        if slot < 0 || slot >= resultCount then
                            batchFail "batch result reference out of range"

                        if not batchResultSet.[slot] then
                            batchFail "batch result referenced before it was produced"

                        batchResultValues.[slot]
                    else
                        raw

                for _ in 0 .. iterations - 1 do
                    if resultCount > 0 then
                        Array.Clear(batchResultSet, 0, resultCount)

                    for commandIndex in 0 .. commandCount - 1 do
                        let opcode = opcodes.[commandIndex]
                        let rawA = argA.[commandIndex]
                        let rawB = argB.[commandIndex]
                        let rawC = argC.[commandIndex]
                        let rawD = argD.[commandIndex]
                        let resultSlot = resultSlots.[commandIndex]
                        let mutable produced = 0

                        match opcode with
                        | 3 -> heap.SetField(resolve rawA, resolve rawB, resolve rawC)
                        | 5 -> heap.SetWeakField(resolve rawA, resolve rawB, resolve rawC)
                        | 7 -> heap.ArrayPush(resolve rawA, resolve rawB)
                        | 9 -> heap.ArraySet(resolve rawA, resolve rawB, resolve rawC)
                        | 10 -> produced <- heap.ArrayLength(resolve rawA)
                        | 11 -> produced <- heap.StringLength(resolve rawA)
                        | 12 -> produced <- heap.StringByte(resolve rawA, resolve rawB)
                        | 13 -> produced <- heap.Kind(resolve rawA)
                        | 17 ->
                            heap.CreateLinkedChildVoid(
                                resolve rawA,
                                resolve rawB,
                                resolve rawC,
                                resolve rawD
                            )
                        | _ -> batchFail ("unknown batch opcode " + string opcode)

                        if resultSlot >= 0 then
                            batchResultSet.[resultSlot] <- true
                            batchResultValues.[resultSlot] <- produced
                            memoryInts.[resultBase + resultSlot] <- produced

                int total

        // Plain typed delegates avoid the extra Caller parameter on all AOM
        // operations that do not need to read Wasm memory.
        linker.DefineFunction(
            "aom",
            "batch",
            Func<int, int>(fun tablePointer ->
                match memoryRef.Value with
                | Some memory -> executeBatch memory tablePointer
                | None -> raise (TrapException("AOM: missing memory export")))
        )

        linker.DefineFunction(
            "aom",
            "batch_repeat",
            Func<int, int, int>(fun tablePointer iterations ->
                match memoryRef.Value with
                | Some memory -> executeBatchRepeat memory tablePointer iterations
                | None -> raise (TrapException("AOM: missing memory export")))
        )

        linker.DefineFunction(
            "aom",
            "retain",
            Func<int, int>(fun handle -> if handle = 0 then 0 else heap.Retain handle)
        )

        linker.DefineFunction(
            "aom",
            "release",
            Action<int>(fun handle ->
                if handle <> 0 then
                    heap.Release handle)
        )

        linker.DefineFunction("aom", "adopt", Func<int, int>(fun handle -> heap.AdoptTemporary handle))

        linker.DefineFunction("aom", "publish", Func<int, int>(fun handle -> heap.PublishTemporary handle))

        linker.DefineFunction("aom", "new_object", Func<int>(fun () -> temporary heap (heap.CreateObject())))
        linker.DefineFunction("aom", "new_array", Func<int>(fun () -> temporary heap (heap.CreateArray())))

        linker.DefineFunction(
            "aom",
            "new_child",
            Func<int, int, int>(fun parent index -> newChild heap parent index)
        )

        linker.DefineFunction(
            "aom",
            "new_child_with_weak",
            Func<int, int, int, int, int>(fun parent index weakTarget weakIndex ->
                newChildWithWeak heap parent index weakTarget weakIndex)
        )

        linker.DefineFunction(
            "aom",
            "new_linked_child",
            Func<int, int, int, int, int>(fun parent parentField childField weakIndex ->
                newLinkedChild heap parent parentField childField weakIndex)
        )

        linker.DefineFunction(
            "aom",
            "new_linked_child_void",
            Action<int, int, int, int>(fun parent parentField childField weakIndex ->
                heap.CreateLinkedChildVoid(parent, parentField, childField, weakIndex))
        )

        linker.DefineFunction(
            "aom",
            "new_string",
            Func<int, int, int>(fun pointer length ->
                match memoryRef.Value with
                | Some memory -> temporary heap (heap.CreateString(readBytesFromMemory memory pointer length))
                | None -> raise (TrapException("AOM: missing memory export")))
        )

        linker.DefineFunction(
            "aom",
            "set_field",
            Action<int, int, int>(fun objectHandle index value -> heap.SetField(objectHandle, index, value))
        )

        linker.DefineFunction(
            "aom",
            "get_field",
            Func<int, int, int>(fun objectHandle index -> temporary heap (heap.GetField(objectHandle, index)))
        )

        linker.DefineFunction(
            "aom",
            "set_weak_field",
            Action<int, int, int>(fun objectHandle index value -> heap.SetWeakField(objectHandle, index, value))
        )

        linker.DefineFunction(
            "aom",
            "get_weak_field",
            Func<int, int, int>(fun objectHandle index -> temporary heap (heap.GetWeakField(objectHandle, index)))
        )

        linker.DefineFunction(
            "aom",
            "array_push",
            Action<int, int>(fun arrayHandle value -> heap.ArrayPush(arrayHandle, value))
        )

        linker.DefineFunction(
            "aom",
            "array_get",
            Func<int, int, int>(fun arrayHandle index -> temporary heap (heap.ArrayGet(arrayHandle, index)))
        )

        linker.DefineFunction(
            "aom",
            "array_set",
            Action<int, int, int>(fun arrayHandle index value -> heap.ArraySet(arrayHandle, index, value))
        )

        linker.DefineFunction(
            "aom",
            "array_length",
            Func<int, int>(fun arrayHandle -> heap.ArrayLength arrayHandle)
        )

        linker.DefineFunction(
            "aom",
            "string_length",
            Func<int, int>(fun stringHandle -> heap.StringLength stringHandle)
        )

        linker.DefineFunction(
            "aom",
            "string_byte",
            Func<int, int, int>(fun stringHandle index -> heap.StringByte(stringHandle, index))
        )

        linker.DefineFunction("aom", "kind", Func<int, int>(fun handle -> heap.Kind handle))
