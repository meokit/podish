(module
  (import "webcil" "memory" (memory 1 65536 shared))
  (import "webcil" "__memory_base" (global $memoryBase i32))
  (global (export "webcilVersion") i32 (i32.const 2))
  (func (export "getWebcilSize") (param $destPtr i32)
    local.get $destPtr
    i32.const 0
    i32.const 4
    memory.init 0)
  (data "\0f\00\00\00")
  (data (global.get $memoryBase) "webcil Payload\cc"))
