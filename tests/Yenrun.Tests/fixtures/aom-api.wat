(module
  (import "aom" "new_object" (func $new_object (result i32)))
  (import "aom" "new_child" (func $new_child (param i32 i32) (result i32)))
  (import "aom" "new_child_with_weak" (func $new_child_with_weak (param i32 i32 i32 i32) (result i32)))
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
)
