# WABT opcode table

`opcode.def` is the unmodified upstream [WABT 1.0.39 opcode table](https://github.com/WebAssembly/wabt/blob/ad75c5edcdff96d73c245b57fbc07607aaca9f95/include/wabt/opcode.def). The SHA-256 of the file is `8929ae3170516c6987c89d1e4c36f43803438c5065e7ba05088c623468a2a2c2`.

FiberCPU expands the table into a C++ opcode enum at compile time. The table and its accompanying Apache 2.0 license are sufficient for offline builds of the Wasm JIT.
