;; Independently authored matching shared-memory module for the same
;; synthetic scalar operation, not a rewrite of the production binary.
(module
  (import "env" "memory" (memory 1 65536 shared))
  (import "env" "__indirect_function_table" (table 0 funcref))
  (func (export "f") (param i32 i32 i64 i32) (result i64)
    local.get 0
    i32.load
    i64.extend_i32_u))
