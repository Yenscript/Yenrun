(module
  (import "aom" "new_object" (func $new_object (result i32)))
  (import "aom" "new_child" (func $new_child (param i32 i32) (result i32)))
  (import "aom" "new_child_with_weak" (func $new_child_with_weak (param i32 i32 i32 i32) (result i32)))
  (import "aom" "new_linked_child" (func $new_linked_child (param i32 i32 i32 i32) (result i32)))
  (import "aom" "new_linked_child_void" (func $new_linked_child_void (param i32 i32 i32 i32)))
  (import "aom" "batch" (func $batch (param i32) (result i32)))
  (import "aom" "batch_repeat" (func $batch_repeat (param i32 i32) (result i32)))
  (import "aom" "new_array" (func $new_array (result i32)))
  (import "aom" "new_string" (func $new_string (param i32 i32) (result i32)))
  (import "aom" "set_field" (func $set_field (param i32 i32 i32)))
  (import "aom" "get_field" (func $get_field (param i32 i32) (result i32)))
  (import "aom" "set_weak_field" (func $set_weak_field (param i32 i32 i32)))
  (import "aom" "get_weak_field" (func $get_weak_field (param i32 i32) (result i32)))
  (import "aom" "array_push" (func $array_push (param i32 i32)))
  (import "aom" "array_get" (func $array_get (param i32 i32) (result i32)))
  (import "aom" "array_set" (func $array_set (param i32 i32 i32)))
  (import "aom" "array_length" (func $array_length (param i32) (result i32)))
  (import "aom" "string_length" (func $string_length (param i32) (result i32)))
  (import "aom" "string_byte" (func $string_byte (param i32 i32) (result i32)))
  (import "aom" "kind" (func $kind (param i32) (result i32)))

  (memory (export "memory") 1)
  (data (i32.const 0) "hello")
  (global $batchInitialized (mut i32) (i32.const 0))
  (global $manyInitialized (mut i32) (i32.const 0))

  (func $ensure_batch
    global.get $batchInitialized
    i32.eqz
    if
      ;; Table at 64: [elementCount=14, stride=4, elements...].
      ;; Elements: 0=commandCount, 1..6=command0, 7..12=command1, 13=result slot.
      i32.const 64
      i32.const 14
      i32.store
      i32.const 68
      i32.const 4
      i32.store
      i32.const 72
      i32.const 2
      i32.store
      i32.const 76
      i32.const 14
      i32.store
      i32.const 100
      i32.const 15
      i32.store
      i32.const 104
      i32.const -1
      i32.store
      i32.const 112
      i32.const -1
      i32.store
      i32.const 120
      i32.const -1
      i32.store
      i32.const 1
      global.set $batchInitialized
    end)

  (func (export "step_batch") (param $root i32) (result i32)
    call $ensure_batch
    i32.const 80
    local.get $root
    i32.store
    i32.const 64
    call $batch
    drop
    i32.const 124
    i32.load)

  (func $ensure_many
    (local $i i32)
    (local $base i32)
    global.get $manyInitialized
    i32.eqz
    if
      i32.const 300
      i32.const 25
      i32.store
      i32.const 304
      i32.const 4
      i32.store
      i32.const 308
      i32.const 4
      i32.store
      i32.const 0
      local.set $i
      block
        loop
          local.get $i
          i32.const 24
          i32.mul
          i32.const 312
          i32.add
          local.set $base
          local.get $base
          i32.const 13
          i32.store
          local.get $base
          i32.const 20
          i32.add
          i32.const -1
          i32.store
          local.get $i
          i32.const 1
          i32.add
          local.set $i
          local.get $i
          i32.const 4
          i32.lt_s
          br_if 0
        end
      end
      i32.const 1
      global.set $manyInitialized
    end)

  (func (export "batch_kinds4") (param $root i32) (result i32)
    (local $i i32)
    (local $base i32)
    call $ensure_many
    i32.const 0
    local.set $i
    block
      loop
        local.get $i
        i32.const 24
        i32.mul
        i32.const 316
        i32.add
        local.set $base
        local.get $base
        local.get $root
        i32.store
        local.get $i
        i32.const 1
        i32.add
        local.set $i
        local.get $i
        i32.const 4
        i32.lt_s
        br_if 0
      end
    end
    i32.const 300
    call $batch
    drop
    i32.const 0)

  (func (export "kind4") (param $root i32) (result i32)
    local.get $root
    call $kind
    drop
    local.get $root
    call $kind
    drop
    local.get $root
    call $kind
    drop
    local.get $root
    call $kind
    drop
    i32.const 0)

  (func (export "batch_string_length") (result i32)
    ;; Table at 500: elementCount=15, stride=4, commandCount=2,
    ;; command0=new_string(0,5) result0, command1=string_length(result0) result1.
    i32.const 500
    i32.const 15
    i32.store
    i32.const 504
    i32.const 4
    i32.store
    i32.const 508
    i32.const 2
    i32.store
    i32.const 512
    i32.const 2
    i32.store
    i32.const 516
    i32.const 0
    i32.store
    i32.const 520
    i32.const 5
    i32.store
    i32.const 532
    i32.const 0
    i32.store
    i32.const 536
    i32.const 11
    i32.store
    i32.const 540
    i32.const -1
    i32.store
    i32.const 556
    i32.const 1
    i32.store
    i32.const 500
    call $batch
    drop
    i32.const 564
    i32.load)

  (func (export "batch_noop") (result i32)
    i32.const 200
    i32.const 1
    i32.store
    i32.const 204
    i32.const 4
    i32.store
    i32.const 208
    i32.const 0
    i32.store
    i32.const 200
    call $batch
    drop
    i32.const 0)

  (func (export "_start"))

  (func (export "noop") (result i32)
    i32.const 0)

  (func (export "ping5") (param $root i32) (result i32)
    local.get $root
    call $kind
    drop
    local.get $root
    call $kind
    drop
    local.get $root
    call $kind
    drop
    local.get $root
    call $kind
    drop
    local.get $root
    call $kind
    drop
    i32.const 0)

  (func (export "discard") (result i32)
    call $new_object
    drop
    i32.const 0)

  (func (export "new_object") (result i32)
    call $new_object)

  (func (export "new_array") (result i32)
    call $new_array)

  (func (export "new_string") (param $pointer i32) (param $length i32) (result i32)
    local.get $pointer
    local.get $length
    call $new_string)

  (func (export "new_string_hello") (result i32)
    i32.const 0
    i32.const 5
    call $new_string)

  (func (export "set_field") (param $object i32) (param $index i32) (param $value i32)
    local.get $object
    local.get $index
    local.get $value
    call $set_field)

  (func (export "get_field") (param $object i32) (param $index i32) (result i32)
    local.get $object
    local.get $index
    call $get_field)

  (func (export "set_weak_field") (param $object i32) (param $index i32) (param $value i32)
    local.get $object
    local.get $index
    local.get $value
    call $set_weak_field)

  (func (export "get_weak_field") (param $object i32) (param $index i32) (result i32)
    local.get $object
    local.get $index
    call $get_weak_field)

  (func (export "array_push") (param $array i32) (param $value i32)
    local.get $array
    local.get $value
    call $array_push)

  (func (export "array_get") (param $array i32) (param $index i32) (result i32)
    local.get $array
    local.get $index
    call $array_get)

  (func (export "array_set") (param $array i32) (param $index i32) (param $value i32)
    local.get $array
    local.get $index
    local.get $value
    call $array_set)

  (func (export "array_length") (param $array i32) (result i32)
    local.get $array
    call $array_length)

  (func (export "string_length") (param $string i32) (result i32)
    local.get $string
    call $string_length)

  (func (export "string_byte") (param $string i32) (param $index i32) (result i32)
    local.get $string
    local.get $index
    call $string_byte)

  (func (export "kind") (param $handle i32) (result i32)
    local.get $handle
    call $kind)

  (func (export "make_cycle") (result i32)
    (local $a i32)
    (local $b i32)
    call $new_object
    local.set $a
    call $new_object
    local.set $b
    local.get $a
    i32.const 0
    local.get $b
    call $set_field
    local.get $b
    i32.const 0
    local.get $a
    call $set_weak_field
    local.get $a)

  (func (export "step") (param $root i32) (result i32)
    (local $a i32)
    (local $b i32)
    call $new_object
    local.set $a
    call $new_object
    local.set $b
    local.get $a
    i32.const 0
    local.get $b
    call $set_field
    local.get $b
    i32.const 0
    local.get $a
    call $set_weak_field
    local.get $root
    i32.const 0
    local.get $a
    call $set_field
    local.get $a)

  (func (export "step_child") (param $root i32) (result i32)
    (local $a i32)
    local.get $root
    i32.const 0
    call $new_child
    local.set $a
    local.get $a
    i32.const 0
    local.get $a
    i32.const 0
    call $new_child_with_weak
    drop
    local.get $a)

  (func (export "step_linked") (param $root i32) (result i32)
    local.get $root
    i32.const 0
    i32.const 0
    i32.const 0
    call $new_linked_child)

  (func (export "step_linked_void") (param $root i32)
    local.get $root
    i32.const 0
    i32.const 0
    i32.const 0
    call $new_linked_child_void)

  (func (export "run_linked_many") (param $root i32) (param $count i32)
    (local $i i32)
    block
      loop
        local.get $i
        local.get $count
        i32.ge_s
        br_if 1
        local.get $root
        i32.const 0
        i32.const 0
        i32.const 0
        call $new_linked_child_void
        local.get $i
        i32.const 1
        i32.add
        local.set $i
        br 0
      end
    end)

  (func (export "run_linked_batch") (param $root i32) (param $count i32) (param $batchSize i32)
    (local $i i32)
    (local $base i32)
    (local $remaining i32)
    ;; Table at 4096 bytes: [elementCount, stride=4, commandCount, commands...].
    i32.const 4096
    local.get $batchSize
    i32.const 6
    i32.mul
    i32.const 1
    i32.add
    i32.store
    i32.const 4100
    i32.const 4
    i32.store
    i32.const 4104
    local.get $batchSize
    i32.store
    block
      loop
        local.get $i
        local.get $batchSize
        i32.ge_s
        br_if 1
        local.get $i
        i32.const 24
        i32.mul
        i32.const 4108
        i32.add
        local.set $base
        local.get $base
        i32.const 17
        i32.store
        local.get $base
        i32.const 4
        i32.add
        local.get $root
        i32.store
        local.get $base
        i32.const 8
        i32.add
        i32.const 0
        i32.store
        local.get $base
        i32.const 12
        i32.add
        i32.const 0
        i32.store
        local.get $base
        i32.const 16
        i32.add
        i32.const 0
        i32.store
        local.get $base
        i32.const 20
        i32.add
        i32.const -1
        i32.store
        local.get $i
        i32.const 1
        i32.add
        local.set $i
        br 0
      end
    end
    local.get $count
    local.get $batchSize
    i32.div_s
    local.set $remaining
    block
      loop
        local.get $remaining
        i32.const 0
        i32.le_s
        br_if 1
        i32.const 4096
        call $batch
        drop
        local.get $remaining
        i32.const 1
        i32.sub
        local.set $remaining
        br 0
      end
    end)

  (func (export "run_linked_batch_repeat") (param $root i32) (param $count i32) (param $batchSize i32)
    (local $i i32)
    (local $base i32)
    ;; Table at 4096 bytes: [elementCount, stride=4, commandCount, commands...].
    i32.const 4096
    local.get $batchSize
    i32.const 6
    i32.mul
    i32.const 1
    i32.add
    i32.store
    i32.const 4100
    i32.const 4
    i32.store
    i32.const 4104
    local.get $batchSize
    i32.store
    block
      loop
        local.get $i
        local.get $batchSize
        i32.ge_s
        br_if 1
        local.get $i
        i32.const 24
        i32.mul
        i32.const 4108
        i32.add
        local.set $base
        local.get $base
        i32.const 17
        i32.store
        local.get $base
        i32.const 4
        i32.add
        local.get $root
        i32.store
        local.get $base
        i32.const 8
        i32.add
        i32.const 0
        i32.store
        local.get $base
        i32.const 12
        i32.add
        i32.const 0
        i32.store
        local.get $base
        i32.const 16
        i32.add
        i32.const 0
        i32.store
        local.get $base
        i32.const 20
        i32.add
        i32.const -1
        i32.store
        local.get $i
        i32.const 1
        i32.add
        local.set $i
        br 0
      end
    end
    i32.const 4096
    local.get $count
    local.get $batchSize
    i32.div_s
    call $batch_repeat
    drop)
)
