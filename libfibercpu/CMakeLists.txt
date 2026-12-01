cmake_minimum_required(VERSION 3.20)

option(FIBERCPU_ENABLE_LLVM_JIT "Enable the experimental IA-32 LLVM basic-block JIT" OFF)
option(FIBERCPU_ENABLE_AARCH64_BUILDER "Generate AArch64 interpreter handlers from the experimental Builder" OFF)
option(FIBERCPU_ENABLE_AARCH64_JIT "Enable the AArch64 direct JIT" OFF)
option(FIBERCPU_LLVM_SHARED_REGION_EXITS "Share cold exits within LLVM page regions" ON)
set(FIBERCPU_LINKED_BLOCK_CACHE_FILE "" CACHE FILEPATH "Offline LLVM block cache to link into the interpreter")
# Keep native objects aligned with the NativeAOT macOS deployment target.
if(APPLE AND NOT FIBERCPU_ENABLE_LLVM_JIT AND NOT FIBERCPU_LINKED_BLOCK_CACHE_FILE)
    set(CMAKE_OSX_DEPLOYMENT_TARGET "12.0" CACHE STRING "Minimum macOS deployment version" FORCE)
endif()

project(libfibercpu LANGUAGES C CXX)

# Enforce C++23 and C11
set(CMAKE_CXX_STANDARD 23)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_C_EXTENSIONS OFF)

# Single-config generators ignore --config on the build command. CMake can
# also clear the build type when reconfiguring with a different compiler.
if(NOT CMAKE_CONFIGURATION_TYPES AND NOT CMAKE_BUILD_TYPE)
    set(CMAKE_BUILD_TYPE Release CACHE STRING "Build type for a single-config generator" FORCE)
endif()

option(FIBERCPU_GUEST_I386 "Build the IA-32 guest interpreter" ON)
option(FIBERCPU_AARCH64_DFE "Eliminate dead NZCV writes in complete AArch64 blocks" ON)
option(FIBERCPU_AARCH64_NATIVE_COMPARE_BRANCH "Use host conditions inside fused AArch64 compare branches" ON)
option(FIBERCPU_AARCH64_MICRO_TLB "Enable the register micro-TLB in the AArch64 guest engine" OFF)
option(FIBERCPU_AARCH64_PIN_TOUCH_SPLIT "Use pin-free AArch64 handlers when decoded operands avoid pinned GPRs" ON)
set(FIBERCPU_AARCH64_PIN_REG "-1" CACHE STRING "AArch64 guest GPR held across threaded handlers (-1 or 0..30)")
if(NOT FIBERCPU_AARCH64_PIN_REG MATCHES "^(-1|[0-9]|[12][0-9]|30)$")
    message(FATAL_ERROR "FIBERCPU_AARCH64_PIN_REG must be -1 or a guest register number from 0 to 30")
endif()
set(FIBERCPU_AARCH64_PIN_REGISTERS "AUTO" CACHE STRING "AArch64 write-back GPRs: AUTO (X0,X1 on supported ARM64 Clang), OFF, or up to three of SP and X0..X30")
string(TOUPPER "${FIBERCPU_AARCH64_PIN_REGISTERS}" _arm_pin_request)
string(STRIP "${_arm_pin_request}" _arm_pin_request)
set(_arm_pins "")
if(_arm_pin_request STREQUAL "" OR _arm_pin_request STREQUAL "AUTO")
    if(FIBERCPU_AARCH64_PIN_REG GREATER_EQUAL 0)
        set(_arm_pins "X${FIBERCPU_AARCH64_PIN_REG}")
    elseif(CMAKE_CXX_COMPILER_ID MATCHES "Clang" AND NOT EMSCRIPTEN)
        include(CheckCXXSourceCompiles)
        check_cxx_source_compiles([=[
#if !(defined(__aarch64__) || defined(_M_ARM64)) || !__has_attribute(preserve_none) || !__has_cpp_attribute(clang::musttail)
#error Automatic AArch64 guest GPR pinning is only enabled on ARM64 Clang with preserve_none and musttail
#endif
#pragma clang diagnostic error "-Wignored-attributes"
using U64 = unsigned long long;
using Handler = U64(__attribute__((preserve_none)) *)(void*, const void*, U64, unsigned, U64, U64);
__attribute__((preserve_none)) U64 dispatch(void* state, const void* op, U64 limit, unsigned nzcv, U64 x0, U64 x1) {
    [[clang::musttail]] return (*static_cast<const Handler*>(op))(state, op, limit, nzcv, x0, x1);
}
int main() { return 0; }
]=] FIBERCPU_HAS_AARCH64_AUTO_PIN_ABI)
        if(FIBERCPU_HAS_AARCH64_AUTO_PIN_ABI)
            set(_arm_pins "X0;X1")
        endif()
    endif()
elseif(NOT _arm_pin_request STREQUAL "OFF")
    string(REPLACE "," ";" _arm_pins "${_arm_pin_request}")
    list(TRANSFORM _arm_pins STRIP)
endif()
list(LENGTH _arm_pins _arm_pin_count)
if(_arm_pin_count GREATER 3)
    message(FATAL_ERROR "FIBERCPU_AARCH64_PIN_REGISTERS supports up to three pins")
endif()
set(_arm_pin_items "")
set(_arm_seen_pins "")
set(_arm_pin_slot 0)
foreach(_pin IN LISTS _arm_pins)
    if(_pin STREQUAL "SP")
        set(_arm_pin_id 31)
    elseif(_pin MATCHES "^X([0-9]|[12][0-9]|30)$")
        set(_arm_pin_id "${CMAKE_MATCH_1}")
    else()
        message(FATAL_ERROR "Unknown AArch64 GPR '${_pin}' in FIBERCPU_AARCH64_PIN_REGISTERS")
    endif()
    if(_pin IN_LIST _arm_seen_pins)
        message(FATAL_ERROR "Duplicate AArch64 GPR '${_pin}' in FIBERCPU_AARCH64_PIN_REGISTERS")
    endif()
    list(APPEND _arm_seen_pins "${_pin}")
    string(APPEND _arm_pin_items " X(${_arm_pin_id}, ${_arm_pin_slot})")
    math(EXPR _arm_pin_slot "${_arm_pin_slot} + 1")
endforeach()
list(JOIN _arm_pins "," _arm_pin_config)
if(_arm_pin_count EQUAL 0)
    set(_arm_pin_config "OFF")
endif()
file(CONFIGURE OUTPUT "${CMAKE_CURRENT_BINARY_DIR}/generated/aarch64_gpr_pins.generated.h" CONTENT
    [=[#pragma once
#define FIBERCPU_AARCH64_PIN_COUNT @_arm_pin_count@
#define FIBERCPU_AARCH64_FOR_EACH_PIN(X) @_arm_pin_items@
#cmakedefine01 FIBERCPU_AARCH64_PIN_TOUCH_SPLIT
]=] @ONLY)
add_compile_definitions(FIBERCPU_AARCH64_DFE=$<BOOL:${FIBERCPU_AARCH64_DFE}>
                        FIBERCPU_AARCH64_NATIVE_COMPARE_BRANCH=$<BOOL:${FIBERCPU_AARCH64_NATIVE_COMPARE_BRANCH}>
                        FIBERCPU_AARCH64_MICRO_TLB=$<BOOL:${FIBERCPU_AARCH64_MICRO_TLB}>)
option(FIBERCPU_GUEST_AARCH64 "Build the AArch64 guest interpreter" ON)
option(FIBERCPU_AARCH64_SMP "Enable concurrent AArch64 virtual CPUs" OFF)
option(FIBERCPU_I386_SMP "Enable concurrent i386 virtual CPUs" OFF)
if(FIBERCPU_ENABLE_AARCH64_JIT)
    if(NOT FIBERCPU_GUEST_AARCH64 OR NOT CMAKE_CXX_COMPILER_ID MATCHES "Clang" OR FIBERCPU_AARCH64_MICRO_TLB)
        message(FATAL_ERROR "The AArch64 direct JIT requires the AArch64 guest, Clang, and the register micro-TLB disabled")
    endif()
    include(CheckCXXSourceCompiles)
    check_cxx_source_compiles([=[
#if !defined(__x86_64__) || !(defined(__APPLE__) || defined(__linux__))
#error The x64 direct JIT needs the System V x64 ABI
#endif
int main() { return 0; }
]=] FIBERCPU_AARCH64_JIT_X64)
    if(FIBERCPU_AARCH64_JIT_X64)
        if(_arm_pin_count)
            message(FATAL_ERROR "The x64 AArch64 direct JIT requires unpinned guest registers")
        endif()
        if(FIBERCPU_ENABLE_LLVM_JIT OR FIBERCPU_LINKED_BLOCK_CACHE_FILE)
            message(FATAL_ERROR "The IA-32 LLVM JIT and linked block caches require native macOS arm64")
        endif()
    elseif(NOT APPLE OR CMAKE_CROSSCOMPILING OR NOT CMAKE_HOST_SYSTEM_PROCESSOR STREQUAL "arm64" OR
           (CMAKE_OSX_ARCHITECTURES AND NOT CMAKE_OSX_ARCHITECTURES STREQUAL "arm64") OR
           NOT _arm_pin_config MATCHES "^X0,X1(,SP)?$")
        message(FATAL_ERROR "The ARM64 direct emitter requires native macOS arm64 and X0,X1[,SP] pins")
    endif()
endif()
if((FIBERCPU_ENABLE_LLVM_JIT OR FIBERCPU_LINKED_BLOCK_CACHE_FILE) AND NOT FIBERCPU_GUEST_I386)
    message(FATAL_ERROR "LLVM block JIT and linked block caches require the IA-32 guest")
endif()
if(FIBERCPU_ENABLE_AARCH64_BUILDER AND (NOT FIBERCPU_GUEST_AARCH64 OR CMAKE_CROSSCOMPILING))
    message(FATAL_ERROR "Experimental AArch64 Builder requires an AArch64 guest and a native build")
endif()
if(FIBERCPU_ENABLE_AARCH64_BUILDER)
    add_compile_definitions(FIBERCPU_AARCH64_BUILDER=1)
    add_executable(fibercpu_aarch64_handler_generator ../scripts/gen_aarch64_builder_handlers.cpp)
    target_include_directories(fibercpu_aarch64_handler_generator PRIVATE src include
        "${CMAKE_CURRENT_BINARY_DIR}/generated")
    set(_arm_builder_handlers "${CMAKE_CURRENT_BINARY_DIR}/generated/aarch64_builder_handlers.generated.h")
    set(_arm_builder_memory "${CMAKE_CURRENT_BINARY_DIR}/generated/aarch64_builder_memory.generated.h")
    add_custom_command(OUTPUT "${_arm_builder_handlers}" "${_arm_builder_memory}"
        COMMAND fibercpu_aarch64_handler_generator "${_arm_builder_handlers}" "${_arm_builder_memory}"
        DEPENDS fibercpu_aarch64_handler_generator VERBATIM)
    add_custom_target(fibercpu_aarch64_builder_handlers DEPENDS "${_arm_builder_handlers}" "${_arm_builder_memory}")
endif()
if(NOT FIBERCPU_GUEST_I386 AND NOT FIBERCPU_GUEST_AARCH64)
    message(FATAL_ERROR "Enable at least one guest architecture")
endif()
if(FIBERCPU_AARCH64_SMP)
    if(EMSCRIPTEN OR NOT FIBERCPU_GUEST_AARCH64)
        message(FATAL_ERROR "FIBERCPU_AARCH64_SMP requires an AArch64 guest on a native host")
    endif()
endif()
if(FIBERCPU_I386_SMP AND (EMSCRIPTEN OR NOT FIBERCPU_GUEST_I386))
    message(FATAL_ERROR "FIBERCPU_I386_SMP requires an i386 guest on a native host")
endif()
add_compile_definitions(FIBERCPU_GUEST_I386=$<BOOL:${FIBERCPU_GUEST_I386}>
                        FIBERCPU_GUEST_AARCH64=$<BOOL:${FIBERCPU_GUEST_AARCH64}>
                        FIBERCPU_AARCH64_SMP=$<BOOL:${FIBERCPU_AARCH64_SMP}>
                        FIBERCPU_I386_SMP=$<BOOL:${FIBERCPU_I386_SMP}>)

# CPM Integration
include(../cmake/CPM.cmake)
find_package(Python3 REQUIRED COMPONENTS Interpreter)

CPMAddPackage(
    NAME simde
    GITHUB_REPOSITORY simd-everywhere/simde
    VERSION 0.8.2
    OPTIONS "SIMDE_ENABLE_NATIVE_ALIASES OFF"
)

CPMAddPackage(
    NAME unordered_dense
    GITHUB_REPOSITORY martinus/unordered_dense
    VERSION 4.8.1
)

if(FIBERCPU_ENABLE_AARCH64_JIT)
    if(FIBERCPU_AARCH64_JIT_X64)
        set(_asmjit_arch_options "ASMJIT_NO_AARCH64 ON" "ASMJIT_NO_X86 OFF")
    else()
        set(_asmjit_arch_options "ASMJIT_NO_AARCH64 OFF" "ASMJIT_NO_X86 ON")
    endif()
    CPMAddPackage(
        NAME asmjit
        GITHUB_REPOSITORY asmjit/asmjit
        GIT_TAG c5e044a02494a0f01c2399940b7cd50e59880d67
        OPTIONS "ASMJIT_STATIC ON" "ASMJIT_NO_INSTALL ON" ${_asmjit_arch_options} "ASMJIT_NO_BUILDER ON"
                "ASMJIT_NO_COMPILER ON" "ASMJIT_NO_UJIT ON"
    )
endif()

option(USE_SOFTFLOAT "Use Berkeley SoftFloat 3 for x87 FPU emulation" ON)
option(ENABLE_TLB_STATS "Track TLB probes, memory replay and block dispatch" OFF)
set(FIBERCPU_DATA_TLB_ENTRIES "1024" CACHE STRING "Entries in each software data TLB table")
if(NOT FIBERCPU_DATA_TLB_ENTRIES MATCHES "^[1-9][0-9]*$" OR FIBERCPU_DATA_TLB_ENTRIES GREATER 1048576)
    message(FATAL_ERROR "FIBERCPU_DATA_TLB_ENTRIES must be a power of two between 1 and 1048576")
endif()
math(EXPR _data_tlb_index_mask "${FIBERCPU_DATA_TLB_ENTRIES} - 1")
math(EXPR _data_tlb_power_check "${FIBERCPU_DATA_TLB_ENTRIES} & ${_data_tlb_index_mask}")
if(NOT _data_tlb_power_check EQUAL 0)
    message(FATAL_ERROR "FIBERCPU_DATA_TLB_ENTRIES must be a power of two between 1 and 1048576")
endif()
add_compile_definitions(FIBERCPU_DATA_TLB_ENTRIES=${FIBERCPU_DATA_TLB_ENTRIES})
option(FIBERCPU_BUILD_STATIC "Build fibercpu as a static library instead of shared" OFF)
option(FIBERCPU_ENABLE_LTO "Enable interprocedural optimization (LTO/IPO)" ON)
option(FIBERCPU_ENABLE_BLOCK_PROFILE "Enable lightweight per-block execution counting" OFF)
option(FIBERCPU_ENABLE_HANDLER_PROFILE "Enable approximate per-handler execution profiling" OFF)
option(FIBERCPU_ENABLE_SEQUENCE_PROFILE "Count actual unfused within-block Continue edges (training only)" OFF)
include(cmake/BakingPresets.cmake)
if(EMSCRIPTEN AND FIBERCPU_GUEST_I386)
    set(_default_wasm_jit ON)
else()
    set(_default_wasm_jit OFF)
endif()
option(FIBERCPU_ENABLE_WASM_JIT "Enable the WebAssembly basic-block JIT for IA-32" ${_default_wasm_jit})
if(EMSCRIPTEN AND FIBERCPU_GUEST_AARCH64)
    set(_default_arm_wasm_jit ON)
else()
    set(_default_arm_wasm_jit OFF)
endif()
option(FIBERCPU_ENABLE_AARCH64_WASM_JIT "Enable the WebAssembly basic-block JIT for AArch64" ${_default_arm_wasm_jit})
if(FIBERCPU_ENABLE_AARCH64_WASM_JIT AND
   (NOT EMSCRIPTEN OR NOT FIBERCPU_GUEST_AARCH64 OR NOT CMAKE_SIZEOF_VOID_P EQUAL 4 OR
    _arm_pin_count OR FIBERCPU_AARCH64_MICRO_TLB))
    message(FATAL_ERROR "The AArch64 Wasm JIT requires Emscripten wasm32, an AArch64 guest, unpinned guest registers, and the register micro-TLB disabled")
endif()
if(EMSCRIPTEN)
    set(_default_handler_reflection OFF)
else()
    set(_default_handler_reflection ON)
endif()
option(FIBERCPU_ENABLE_HANDLER_REFLECTION "Generate handler symbol reflection tables for profiling and training" ${_default_handler_reflection})
set(FIBERCPU_I386_STATIC_SPECIALIZATION "AUTO" CACHE STRING "Build profile-baked i386 instruction variants (AUTO: OFF on Emscripten, follows FIBERCPU_STATIC_SPECIALIZATION elsewhere; ON/OFF)")
set_property(CACHE FIBERCPU_I386_STATIC_SPECIALIZATION PROPERTY STRINGS AUTO ON OFF)
string(TOUPPER "${FIBERCPU_I386_STATIC_SPECIALIZATION}" _i386_static_request)
if(_i386_static_request STREQUAL "AUTO")
    if(EMSCRIPTEN)
        set(_i386_static_specialization OFF)
    else()
        set(_i386_static_specialization ${FIBERCPU_STATIC_SPECIALIZATION})
    endif()
elseif(_i386_static_request STREQUAL "ON" OR _i386_static_request STREQUAL "TRUE" OR _i386_static_request STREQUAL "1")
    set(_i386_static_specialization ON)
elseif(_i386_static_request STREQUAL "OFF" OR _i386_static_request STREQUAL "FALSE" OR _i386_static_request STREQUAL "0")
    set(_i386_static_specialization OFF)
else()
    message(FATAL_ERROR "Invalid FIBERCPU_I386_STATIC_SPECIALIZATION '${FIBERCPU_I386_STATIC_SPECIALIZATION}'. Choose AUTO, ON or OFF.")
endif()
if(NOT FIBERCPU_GUEST_I386)
    set(FIBERCPU_LINKED_BLOCK_CACHE_FILE "")
endif()
if(NOT _i386_static_specialization OR NOT FIBERCPU_GUEST_I386)
    set(FIBERCPU_ENABLE_SUPEROPCODES OFF)
endif()
if(FIBERCPU_ENABLE_SEQUENCE_PROFILE AND FIBERCPU_ENABLE_SUPEROPCODES)
    message(FATAL_ERROR "Sequence training requires FIBERCPU_ENABLE_SUPEROPCODES=OFF")
endif()

if(MSVC AND FIBERCPU_BUILD_STATIC)
    set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>" CACHE STRING "MSVC runtime library" FORCE)
endif()

# Independent compile-time choices; AUTO selects the production defaults for the target.
set(FIBERCPU_DYNAMIC_OPERAND_PLAN_FILE "" CACHE FILEPATH "Decoded operand plan for runtime templates (macOS arm64)")
option(FIBERCPU_ENABLE_DYNAMIC_SPECIALIZATION "Enable native runtime instruction specialization" ON)
set(FIBERCPU_GPR_PIN "AUTO" CACHE STRING "Guest GPR pin (AUTO: supported ARM64 only; ON, OFF, ABI_ONLY, CONSERVATIVE, EAX_ESP, WRITE_BACK)")
set_property(CACHE FIBERCPU_GPR_PIN PROPERTY STRINGS AUTO ON OFF ABI_ONLY CONSERVATIVE EAX_ESP WRITE_BACK)
option(FIBERCPU_GPR_WRITE_BACK "Use delayed GPR write-back when GPR pin is AUTO or ON" ON)
set(FIBERCPU_GPR_PIN_REGISTERS "EAX,ESP" CACHE STRING "Pinned guest GPRs (comma- or semicolon-separated)")
set(FIBERCPU_PIN_SPECIALIZATION "AUTO" CACHE STRING "Pin access coverage (AUTO, BASE, SCALAR, MEMORY)")
set_property(CACHE FIBERCPU_PIN_SPECIALIZATION PROPERTY STRINGS AUTO BASE SCALAR MEMORY)

# Sequence training and custom fusion tables use their own configuration.
set(_production_optimizations ON)
if(FIBERCPU_ENABLE_SEQUENCE_PROFILE OR
   (FIBERCPU_BAKING_PRESET STREQUAL "custom" AND FIBERCPU_GENERATED_SUPEROPCODES_FILE))
    set(_production_optimizations OFF)
endif()

if(NOT FIBERCPU_GUEST_I386)
    set(FIBERCPU_ENABLE_DYNAMIC_SPECIALIZATION OFF)
    set(FIBERCPU_GPR_PIN OFF)
endif()
set(_can_pin_gprs OFF)
if(CMAKE_CXX_COMPILER_ID MATCHES "Clang" AND NOT EMSCRIPTEN AND NOT FIBERCPU_GPR_PIN STREQUAL "OFF" AND
   (NOT FIBERCPU_GPR_PIN STREQUAL "AUTO" OR _production_optimizations))
    include(CheckCXXSourceCompiles)
    set(_pin_abi_probe [=[
#if !(defined(__aarch64__) || defined(_M_ARM64) || defined(__x86_64__) || defined(_M_X64)) || !__has_attribute(preserve_none) || !__has_cpp_attribute(clang::musttail)
#error Native handler pin ABI unavailable
#endif
#pragma clang diagnostic error "-Wignored-attributes"
using U64 = unsigned long long;
using Handler = U64(__attribute__((preserve_none)) *)(void*, void*, U64, U64, U64, unsigned, U64, unsigned, unsigned);
__attribute__((preserve_none)) U64 dispatch(void* state, void* op, U64 limit, U64 tags, U64 addend, unsigned branch,
                                           U64 flags, unsigned eax, unsigned esp) {
    [[clang::musttail]] return (*static_cast<Handler*>(op))(state, op, limit, tags, addend, branch, flags, eax, esp);
}
int main() { return 0; }
]=])
    if(FIBERCPU_GPR_PIN STREQUAL "AUTO")
        # CoreMark regressed with pinning on Windows and Linux x86-64. Keep
        # x86-64 opt-in. Use the compiler target so cross/universal builds
        # don't accidentally enable pinning for an x86-64 slice.
        check_cxx_source_compiles("
#if !(defined(__aarch64__) || defined(_M_ARM64))
#error Automatic guest GPR pinning is only enabled on ARM64
#endif
${_pin_abi_probe}" FIBERCPU_HAS_AUTO_PIN_ABI)
        set(_can_pin_gprs ${FIBERCPU_HAS_AUTO_PIN_ABI})
    else()
        check_cxx_source_compiles("${_pin_abi_probe}" FIBERCPU_HAS_PIN_ABI)
        set(_can_pin_gprs ${FIBERCPU_HAS_PIN_ABI})
    endif()
endif()

if(FIBERCPU_GPR_PIN STREQUAL "AUTO" AND NOT _can_pin_gprs)
    set(FIBERCPU_GPR_PIN "OFF")
elseif(FIBERCPU_GPR_PIN MATCHES "^(AUTO|ON)$")
    if(FIBERCPU_GPR_WRITE_BACK)
        set(FIBERCPU_GPR_PIN "WRITE_BACK")
    else()
        set(FIBERCPU_GPR_PIN "EAX_ESP")
    endif()
endif()

# Normalize to architectural order. This fixes the parameter ABI independent
# of the spelling and order of names in the user's list.
set(_guest_gprs EAX ECX EDX EBX ESP EBP ESI EDI)
string(TOUPPER "${FIBERCPU_GPR_PIN_REGISTERS}" _requested_pin_regs)
string(STRIP "${_requested_pin_regs}" _requested_pin_regs)
string(REGEX REPLACE "[,; 	]+" ";" _requested_pin_regs "${_requested_pin_regs}")
if(NOT _requested_pin_regs)
    message(FATAL_ERROR "FIBERCPU_GPR_PIN_REGISTERS must name at least one guest GPR; use GPR_PIN=OFF to disable pin")
endif()
set(_seen_pin_regs "")
foreach(_reg IN LISTS _requested_pin_regs)
    if(NOT _reg IN_LIST _guest_gprs)
        message(FATAL_ERROR "Unknown guest GPR '${_reg}' in FIBERCPU_GPR_PIN_REGISTERS")
    endif()
    if(_reg IN_LIST _seen_pin_regs)
        message(FATAL_ERROR "Duplicate guest GPR '${_reg}' in FIBERCPU_GPR_PIN_REGISTERS")
    endif()
    list(APPEND _seen_pin_regs "${_reg}")
endforeach()

set(_active_pin_regs "")
set(_pin_gpr_ids "")
set(_pin_mask 0)
set(_pin_items "")
set(_pin_members "")
set(_pin_slots "")
set(_pin_count 0)
if(NOT FIBERCPU_GPR_PIN STREQUAL "OFF")
    foreach(_reg IN LISTS _guest_gprs)
        if(_reg IN_LIST _requested_pin_regs)
            list(FIND _guest_gprs "${_reg}" _id)
            string(TOLOWER "${_reg}" _field)
            list(APPEND _active_pin_regs "${_reg}")
            list(APPEND _pin_gpr_ids "${_id}")
            list(APPEND _pin_members "((index) == ${_id}u)")
            math(EXPR _pin_mask "${_pin_mask} | (1 << ${_id})")
            string(APPEND _pin_items " X(${_id}, ${_field}, ${_pin_count}, __VA_ARGS__)")
            string(APPEND _pin_slots "#define FIBERCPU_PIN_ID_${_pin_count} ${_id}u\n#define FIBERCPU_PIN_FIELD_${_pin_count} ${_field}\n")
            math(EXPR _pin_count "${_pin_count} + 1")
        endif()
    endforeach()
endif()
list(JOIN _active_pin_regs "," _pin_registers)
if(NOT _pin_count)
    set(_pin_registers "none")
endif()
math(EXPR _pin_keep_mask "(1 << ${_pin_count}) - 1")
list(JOIN _pin_members " || " _pin_membership)
if(_pin_count EQUAL 2)
    list(GET _pin_gpr_ids 0 _first_pin)
    list(GET _pin_gpr_ids 1 _second_pin)
    math(EXPR _different_bits "${_first_pin} ^ ${_second_pin}")
    math(EXPR _remaining_bits "${_different_bits} & (${_different_bits} - 1)")
    if(_remaining_bits EQUAL 0)
        set(_pin_membership "((index) & ~${_different_bits}u) == ${_first_pin}u")
    endif()
endif()

file(MAKE_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/generated")
if(_pin_count)
    file(CONFIGURE OUTPUT "${CMAKE_CURRENT_BINARY_DIR}/generated/gpr_pins.generated.h" CONTENT
"#pragma once
#define FIBERCPU_PIN_COUNT @_pin_count@
#define FIBERCPU_PIN_KEEP_MASK @_pin_keep_mask@u
#define FIBERCPU_FOR_EACH_PIN(X, ...)@_pin_items@
#define FIBERCPU_PIN_CONTAINS(index) (@_pin_membership@)
@_pin_slots@" @ONLY)
endif()

if(FIBERCPU_FUSION_STRATEGY STREQUAL "AUTO" OR FIBERCPU_FUSION_STRATEGY STREQUAL "SHAPED")
    set(FIBERCPU_FUSION_STRATEGY "EXTENDED")
endif()
if(NOT FIBERCPU_FUSION_STRATEGY MATCHES "^(BASE|EXTENDED)$")
    message(FATAL_ERROR "Unknown FIBERCPU_FUSION_STRATEGY")
endif()
if(FIBERCPU_PIN_SPECIALIZATION STREQUAL "AUTO")
    set(FIBERCPU_PIN_SPECIALIZATION "MEMORY")
endif()
set(_pin_specializations BASE SCALAR MEMORY)
list(FIND _pin_specializations "${FIBERCPU_PIN_SPECIALIZATION}" FIBERCPU_PIN_SPECIALIZATION_MODE)
set(_pin_modes OFF ABI_ONLY CONSERVATIVE EAX_ESP WRITE_BACK)
list(FIND _pin_modes "${FIBERCPU_GPR_PIN}" FIBERCPU_GPR_PIN_MODE)
if(FIBERCPU_PIN_SPECIALIZATION_MODE LESS 0 OR FIBERCPU_GPR_PIN_MODE LESS 0)
    message(FATAL_ERROR "Invalid pin specialization or GPR pin mode")
endif()
if(FIBERCPU_GPR_PIN_MODE GREATER 0 AND NOT _can_pin_gprs)
    message(FATAL_ERROR "GPR pin requires a Clang target that supports the preserve_none tail-call handler ABI")
endif()
if(FIBERCPU_OPERAND_BUDGET STREQUAL "AUTO")
    set(FIBERCPU_OPERAND_BUDGET "768")
endif()
if(NOT FIBERCPU_OPERAND_BUDGET MATCHES "^[0-9]+$" OR FIBERCPU_OPERAND_BUDGET GREATER 1024)
    message(FATAL_ERROR "Invalid baked fusion operand budget")
endif()
set(FIBERCPU_LOWER_OPERANDS ${FIBERCPU_ENABLE_SUPEROPCODES})
set(FIBERCPU_OPERAND_MODE 0)
if(FIBERCPU_LOWER_OPERANDS)
    set(FIBERCPU_OPERAND_MODE 1)
endif()
if(FIBERCPU_FUSION_STRATEGY STREQUAL "BASE")
    set(_default_fusion "${CMAKE_CURRENT_SOURCE_DIR}/src/generated/superopcodes.generated.cpp")
    set(_stock_fusion_plan "${CMAKE_CURRENT_SOURCE_DIR}/../benchmark/optimization/manifests/baked-fusion-operands-v3.json")
else()
    set(_default_fusion "${_default_baking_directory}/superopcodes.generated.cpp")
    set(_stock_fusion_plan "${_default_baking_directory}/fusion-operands.json")
endif()
# An explicit external table wins; an empty cache value follows the strategy.
if(NOT FIBERCPU_GENERATED_SUPEROPCODES_FILE)
    set(FIBERCPU_GENERATED_SUPEROPCODES_FILE "${_default_fusion}")
endif()

set(FIBERCPU_HAVE_GENERATED_SUPEROPCODES OFF)
if(FIBERCPU_ENABLE_SUPEROPCODES AND EXISTS "${FIBERCPU_GENERATED_SUPEROPCODES_FILE}")
    set(FIBERCPU_HAVE_GENERATED_SUPEROPCODES ON)
    file(SHA256 "${FIBERCPU_GENERATED_SUPEROPCODES_FILE}" FIBERCPU_SUPEROPCODE_SET_SHA256)
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${FIBERCPU_GENERATED_SUPEROPCODES_FILE}")
elseif(FIBERCPU_ENABLE_SUPEROPCODES)
    message(FATAL_ERROR "Selected superopcode source does not exist: ${FIBERCPU_GENERATED_SUPEROPCODES_FILE}")
else()
    set(FIBERCPU_SUPEROPCODE_SET_SHA256 "none")
endif()

set(PGO_MODE "OFF" CACHE STRING "PGO build mode (OFF, GENERATE, USE)")
set_property(CACHE PGO_MODE PROPERTY STRINGS "OFF" "GENERATE" "USE")

if(CMAKE_CXX_COMPILER_ID MATCHES "Clang")
    if(PGO_MODE STREQUAL "GENERATE")
        message(STATUS "PGO: Profile Generate mode enabled")
        add_compile_options("-fprofile-instr-generate")
        add_link_options("-fprofile-instr-generate")
    elseif(PGO_MODE STREQUAL "USE")
        message(STATUS "PGO: Profile Use mode enabled")
        if(EXISTS "${CMAKE_BINARY_DIR}/pgo_data/default.profdata")
             add_compile_options("-fprofile-instr-use=${CMAKE_BINARY_DIR}/pgo_data/default.profdata")
             add_link_options("-fprofile-instr-use=${CMAKE_BINARY_DIR}/pgo_data/default.profdata")
        else()
             message(FATAL_ERROR "PGO: ${CMAKE_BINARY_DIR}/pgo_data/default.profdata not found. Run training and merge profiles first.")
        endif()
    endif()
endif()

set(_instruction_catalog "${CMAKE_CURRENT_SOURCE_DIR}/src/instruction_catalog.json")
set(_catalog_generator "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/gen_instruction_catalog.py")
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${_instruction_catalog}")
file(READ "${_instruction_catalog}" _catalog_schema)
string(JSON _catalog_source_count ERROR_VARIABLE _catalog_source_error LENGTH "${_catalog_schema}" specialization_sources)
set(_catalog_inputs "${_instruction_catalog}")
set(_catalog_fragments "")
if(NOT _catalog_source_error AND _catalog_source_count GREATER 0)
    math(EXPR _catalog_source_last "${_catalog_source_count} - 1")
    foreach(index RANGE "${_catalog_source_last}")
        string(JSON source GET "${_catalog_schema}" specialization_sources "${index}")
        list(APPEND _catalog_fragments "${source}")
        list(APPEND _catalog_inputs "${CMAKE_CURRENT_SOURCE_DIR}/src/${source}")
    endforeach()
endif()
set(_catalog_fusion_args "")
set(_catalog_fusion_input "")
if(FIBERCPU_HAVE_GENERATED_SUPEROPCODES)
    set(_catalog_fusion_input "${FIBERCPU_GENERATED_SUPEROPCODES_FILE}")
    set(_catalog_fusion_args --fusion-source "${_catalog_fusion_input}")
endif()
set(_catalog_products "${CMAKE_CURRENT_BINARY_DIR}/generated/instruction_families.h"
                      "${CMAKE_CURRENT_BINARY_DIR}/generated/instruction_catalog.inc"
                      "${CMAKE_CURRENT_BINARY_DIR}/generated/block_link_opcodes.inc"
                      "${CMAKE_CURRENT_BINARY_DIR}/generated/extended_decode.inc"
                      "${CMAKE_CURRENT_BINARY_DIR}/generated/instruction_kernel_bindings.inc"
                      "${CMAKE_CURRENT_BINARY_DIR}/generated/llvm_block_operations.inc"
                      "${CMAKE_CURRENT_BINARY_DIR}/generated/llvm_op_ids.h"
                      "${CMAKE_CURRENT_BINARY_DIR}/generated/scalar_partial_config.h"
                      "${CMAKE_CURRENT_BINARY_DIR}/generated/training_scalar_handlers.inc"
                      "${CMAKE_CURRENT_BINARY_DIR}/generated/training_fusion_handlers.inc")
# Keep the scalar trampolines and baked bindings in separate translation units.
set(_scalar_bindings)
foreach(_shard RANGE 0 31)
    list(APPEND _scalar_bindings "${CMAKE_CURRENT_BINARY_DIR}/generated/scalar_bindings_${_shard}.cpp")
endforeach()
list(APPEND _catalog_products ${_scalar_bindings})
set(_modrm_plan_args)
set(_modrm_plan_input)
set(_static_operand_args)
set(_static_operand_inputs)
set(_static_operand_hashes)
if(FIBERCPU_GUEST_I386 AND _i386_static_specialization)
    set(_modrm_plan_input "${FIBERCPU_MODRM_PLAN_FILE}")
    set(_modrm_plan_args --modrm-plan "${_modrm_plan_input}")
    if(FIBERCPU_STATIC_OPERAND_PLAN_FILE)
        list(APPEND _static_operand_inputs "${FIBERCPU_STATIC_OPERAND_PLAN_FILE}")
    endif()
    foreach(plan IN LISTS _static_operand_inputs)
        list(APPEND _static_operand_args --static-operand-plan "${plan}")
        set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${plan}")
        file(SHA256 "${plan}" plan_hash)
        list(APPEND _static_operand_hashes "${plan_hash}")
    endforeach()
endif()
set(_catalog_options "${CMAKE_CURRENT_BINARY_DIR}/generated/catalog-options.txt")
file(CONFIGURE OUTPUT "${_catalog_options}" CONTENT
    "@_catalog_fusion_input@\n@_modrm_plan_input@\n@_static_operand_inputs@\n@FIBERCPU_PIN_SPECIALIZATION_MODE@\n@_pin_mask@\n" @ONLY)
add_custom_command(OUTPUT ${_catalog_products}
    COMMAND "${Python3_EXECUTABLE}" "${_catalog_generator}" --catalog "${_instruction_catalog}"
        --output "${CMAKE_CURRENT_BINARY_DIR}/generated" --pin-mode "${FIBERCPU_PIN_SPECIALIZATION_MODE}"
        --pin-mask "${_pin_mask}" ${_catalog_fusion_args} ${_modrm_plan_args} ${_static_operand_args}
    DEPENDS "${_catalog_generator}" "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/operand_specialization_data.py"
        "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/scalar_modrm.py" "${CMAKE_CURRENT_SOURCE_DIR}/src/decoder_lut.h"
        "${CMAKE_CURRENT_SOURCE_DIR}/src/decoder.h"
        "${_catalog_options}" ${_catalog_inputs} ${_catalog_fusion_input} ${_modrm_plan_input} ${_static_operand_inputs}
    VERBATIM)
add_custom_target(fibercpu_instruction_catalog DEPENDS ${_catalog_products})

# Source files
file(GLOB_RECURSE SOURCES CONFIGURE_DEPENDS RELATIVE "${CMAKE_CURRENT_SOURCE_DIR}" "src/*.cpp" "src/*.c" "src/*.h")
list(APPEND SOURCES ${_scalar_bindings})
list(FILTER SOURCES EXCLUDE REGEX "main.cpp")
list(FILTER SOURCES EXCLUDE REGEX "build/.*")
list(FILTER SOURCES EXCLUDE REGEX "3rdparty/softfloat/.*")
list(FILTER SOURCES EXCLUDE REGEX "generated/superopcodes.*\\.cpp$")
list(FILTER SOURCES EXCLUDE REGEX "^src/jit/")
if(FIBERCPU_HAVE_GENERATED_SUPEROPCODES)
    set(_operand_output "${CMAKE_CURRENT_BINARY_DIR}/generated/operand_specializations.inc")
    set(_operand_source "${FIBERCPU_GENERATED_SUPEROPCODES_FILE}")
    set(_combined "${CMAKE_CURRENT_BINARY_DIR}/generated/optimized_handlers.cpp")
    file(MAKE_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/generated")
    file(WRITE "${_combined}" "#include \"${_operand_source}\"\n#include \"${_operand_output}\"\n")
    set(_plan "${FIBERCPU_OPERAND_PLAN_FILE}")
    if(NOT _plan)
        set(_plan "${_stock_fusion_plan}")
    endif()
    set(_operand_options "${CMAKE_CURRENT_BINARY_DIR}/generated/operand-options.txt")
    file(GENERATE OUTPUT "${_operand_options}" CONTENT
        "${_operand_source};${_plan};${FIBERCPU_OPERAND_BUDGET};${FIBERCPU_PIN_SPECIALIZATION_MODE};${_pin_mask}\n")
    add_custom_command(OUTPUT "${_operand_output}"
        COMMAND "${Python3_EXECUTABLE}" "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/gen_operand_specializations.py"
            --source "${_operand_source}" --plan "${_plan}" --catalog "${_instruction_catalog}"
            --output "${_operand_output}" --budget "${FIBERCPU_OPERAND_BUDGET}"
            --pin-specialization "${FIBERCPU_PIN_SPECIALIZATION_MODE}" --pin-mask "${_pin_mask}"
        DEPENDS "${_operand_source}" "${_plan}" "${_operand_options}"
            "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/gen_operand_specializations.py"
            "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/operand_specialization_data.py"
            "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/scalar_modrm.py" ${_catalog_inputs} "${_catalog_generator}"
        VERBATIM)
    set_source_files_properties("${_combined}" PROPERTIES OBJECT_DEPENDS "${_operand_output}")
    list(APPEND SOURCES "${_combined}" "${_operand_output}")
endif()
list(FILTER SOURCES EXCLUDE REGEX "handler_reflection_exports\\.cpp$")
list(FILTER SOURCES EXCLUDE REGEX "dynamic_operand_specialization\\.cpp$")

if(NOT MSVC AND NOT EMSCRIPTEN)
    add_compile_options(
        "$<$<OR:$<CONFIG:Release>,$<CONFIG:RelWithDebugInfo>>:-O3>"
        "$<$<OR:$<CONFIG:Release>,$<CONFIG:RelWithDebugInfo>>:-fomit-frame-pointer>"
        "$<$<OR:$<CONFIG:Release>,$<CONFIG:RelWithDebugInfo>>:-fno-stack-protector>"
    )
    if(NOT CMAKE_CROSSCOMPILING AND
       (NOT CMAKE_OSX_ARCHITECTURES OR CMAKE_OSX_ARCHITECTURES STREQUAL CMAKE_HOST_SYSTEM_PROCESSOR))
        add_compile_options("$<$<OR:$<CONFIG:Release>,$<CONFIG:RelWithDebugInfo>>:-march=native>")
    endif()
endif()

# Fingerprint the semantic catalog independently of host addresses/compiler ABI.
set(INSTRUCTION_CATALOG_INPUTS
    instruction_spec.h instruction_kernel_spec.h instruction_catalog.json instruction_variants.cpp instruction_variants.h
    specialization.h ${_catalog_fragments})
set(INSTRUCTION_CATALOG_FINGERPRINT "")
foreach(input IN LISTS INSTRUCTION_CATALOG_INPUTS)
    set(path "${CMAKE_CURRENT_SOURCE_DIR}/src/${input}")
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${path}")
    file(READ "${path}" input_text)
    string(REPLACE "\r\n" "\n" input_text "${input_text}")
    string(SHA256 input_hash "${input_text}")
    string(APPEND INSTRUCTION_CATALOG_FINGERPRINT "${input}:${input_hash}\n")
endforeach()
string(SHA256 INSTRUCTION_CATALOG_SHA256 "${INSTRUCTION_CATALOG_FINGERPRINT}")
file(MAKE_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/generated")
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/generated/instruction_catalog_hash.h"
    "#pragma once\n#define FIBERCPU_INSTRUCTION_CATALOG_SHA256 \"${INSTRUCTION_CATALOG_SHA256}\"\n")

set(_operand_plan_hash "none")
set(_operand_plan_source "stock")
if(FIBERCPU_OPERAND_PLAN_FILE)
    set(_operand_plan_source "explicit")
endif()
if(FIBERCPU_LOWER_OPERANDS)
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${_plan}")
    file(SHA256 "${_plan}" _operand_plan_hash)
endif()
set(_modrm_hash "none")
if(_modrm_plan_input)
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${_modrm_plan_input}")
    file(SHA256 "${_modrm_plan_input}" _modrm_hash)
endif()
set(FIBERCPU_OPTIMIZATION_CONFIG "static=${FIBERCPU_STATIC_SPECIALIZATION};fusion=${FIBERCPU_FUSION_STRATEGY};enabled=${FIBERCPU_ENABLE_SUPEROPCODES};operand=${FIBERCPU_OPERAND_MODE};budget=${FIBERCPU_OPERAND_BUDGET};pin=${FIBERCPU_GPR_PIN};pins=${_pin_registers};coverage=${FIBERCPU_PIN_SPECIALIZATION};plan_source=${_operand_plan_source};plan=${_operand_plan_hash};modrm=${_modrm_hash}")
string(APPEND FIBERCPU_OPTIMIZATION_CONFIG ";baking_preset=${FIBERCPU_BAKING_PRESET};i386=${FIBERCPU_GUEST_I386};aarch64=${FIBERCPU_GUEST_AARCH64};aarch64_smp=${FIBERCPU_AARCH64_SMP}")
if(FIBERCPU_I386_SMP)
    string(APPEND FIBERCPU_OPTIMIZATION_CONFIG ";i386_smp=ON")
endif()
string(APPEND FIBERCPU_OPTIMIZATION_CONFIG ";data_tlb_entries=${FIBERCPU_DATA_TLB_ENTRIES}")
if(FIBERCPU_GUEST_AARCH64)
    string(APPEND FIBERCPU_OPTIMIZATION_CONFIG ";a64_dfe=${FIBERCPU_AARCH64_DFE};a64_pin=${_arm_pin_config};a64_pin_touch_split=${FIBERCPU_AARCH64_PIN_TOUCH_SPLIT};a64_native_compare_branch=${FIBERCPU_AARCH64_NATIVE_COMPARE_BRANCH};a64_micro_tlb=${FIBERCPU_AARCH64_MICRO_TLB}")
endif()
if(_static_operand_hashes)
    list(JOIN _static_operand_hashes "+" _static_operand_hash)
    string(APPEND FIBERCPU_OPTIMIZATION_CONFIG ";scalar_operands=${_static_operand_hash}")
endif()
set(FIBERCPU_DYNAMIC_OPERANDS OFF)
if(FIBERCPU_ENABLE_DYNAMIC_SPECIALIZATION AND FIBERCPU_DYNAMIC_OPERAND_PLAN_FILE)
    if(APPLE AND NOT CMAKE_CROSSCOMPILING AND CMAKE_HOST_SYSTEM_PROCESSOR STREQUAL "arm64" AND
       (NOT CMAKE_OSX_ARCHITECTURES OR CMAKE_OSX_ARCHITECTURES STREQUAL "arm64") AND
       CMAKE_CXX_COMPILER_ID MATCHES "Clang" AND PGO_MODE STREQUAL "OFF")
        set(FIBERCPU_DYNAMIC_OPERANDS ON)
    else()
        message(STATUS "Dynamic instruction specialization unavailable for this toolchain")
    endif()
endif()
if(FIBERCPU_DYNAMIC_OPERANDS)
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${FIBERCPU_DYNAMIC_OPERAND_PLAN_FILE}")
    file(SHA256 "${FIBERCPU_DYNAMIC_OPERAND_PLAN_FILE}" _dynamic_plan_hash)
    string(APPEND FIBERCPU_OPTIMIZATION_CONFIG ";dynamic_plan=${_dynamic_plan_hash}")
endif()
# Object library for core parts (contains the opcodes to scan)
if(NOT FIBERCPU_GUEST_AARCH64)
    list(FILTER SOURCES EXCLUDE REGEX "^src/aarch64")
endif()
if(NOT FIBERCPU_GUEST_I386)
    list(FILTER SOURCES EXCLUDE REGEX "(^src/(ops|instruction_variants|instruction_spec_checks|decoder|superopcodes)[.]cpp$|scalar_bindings_[0-9]+[.]cpp$)")
    list(FILTER _catalog_products EXCLUDE REGEX "[.]cpp$")
endif()
if(NOT FIBERCPU_I386_SMP)
    list(FILTER SOURCES EXCLUDE REGEX "^src/(mem/i386_shared_memory|ops/ops_locked)[.]cpp$")
endif()
set(FIBERCPU_AARCH64_OPERAND_PLAN_FILE "" CACHE FILEPATH "AArch64 instruction baking plan override")
set(FIBERCPU_AARCH64_OPERAND_BUDGET 128 CACHE STRING "Maximum number of baked AArch64 instruction words")
set(FIBERCPU_AARCH64_SEQUENCE_BUDGET 128 CACHE STRING "Maximum number of baked AArch64 instruction sequences")
set(FIBERCPU_AARCH64_PARTIAL_BUDGET 32 CACHE STRING "Maximum number of AArch64 partial-immediate shapes")
set(FIBERCPU_AARCH64_PAIR_BUDGET 128 CACHE STRING "Maximum number of baked AArch64 instruction pairs")
if(FIBERCPU_GUEST_AARCH64 AND FIBERCPU_STATIC_SPECIALIZATION)
    set(_arm_plan "${FIBERCPU_AARCH64_OPERAND_PLAN_FILE}")
    if(NOT _arm_plan)
        if(FIBERCPU_BAKING_PRESET STREQUAL "custom")
            set(_arm_plan "${CMAKE_CURRENT_SOURCE_DIR}/presets/aarch64/3m/scalar.json")
        else()
            set(_arm_plan "${CMAKE_CURRENT_SOURCE_DIR}/presets/aarch64/${FIBERCPU_BAKING_PRESET}/scalar.json")
            file(READ "${_arm_plan}" _arm_plan_json)
            string(JSON FIBERCPU_AARCH64_OPERAND_BUDGET LENGTH "${_arm_plan_json}" entries)
            string(JSON FIBERCPU_AARCH64_PARTIAL_BUDGET LENGTH "${_arm_plan_json}" partials)
            string(JSON FIBERCPU_AARCH64_PAIR_BUDGET LENGTH "${_arm_plan_json}" pairs)
            string(JSON FIBERCPU_AARCH64_SEQUENCE_BUDGET LENGTH "${_arm_plan_json}" sequences)
        endif()
    endif()
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${_arm_plan}")
    file(SHA256 "${_arm_plan}" _arm_plan_hash)
    string(APPEND FIBERCPU_OPTIMIZATION_CONFIG ";a64_plan=${_arm_plan_hash};a64_words=${FIBERCPU_AARCH64_OPERAND_BUDGET};a64_partials=${FIBERCPU_AARCH64_PARTIAL_BUDGET};a64_pairs=${FIBERCPU_AARCH64_PAIR_BUDGET};a64_sequences=${FIBERCPU_AARCH64_SEQUENCE_BUDGET}")
    set(_arm_generated "${CMAKE_CURRENT_BINARY_DIR}/generated/aarch64_operands.cpp")
    set(_arm_generator "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/gen_operand_specializations.py")
    add_custom_command(OUTPUT "${_arm_generated}"
        COMMAND "${Python3_EXECUTABLE}" "${_arm_generator}" --guest aarch64 --plan "${_arm_plan}"
            --budget "${FIBERCPU_AARCH64_OPERAND_BUDGET}" --pair-budget "${FIBERCPU_AARCH64_PAIR_BUDGET}"
            --partial-budget "${FIBERCPU_AARCH64_PARTIAL_BUDGET}" --sequence-budget "${FIBERCPU_AARCH64_SEQUENCE_BUDGET}" --output "${_arm_generated}"
        DEPENDS "${_arm_generator}" "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/aarch64_baked_words.py"
            "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/aarch64_baking.py" "${_arm_plan}" VERBATIM)
    list(APPEND SOURCES "${_arm_generated}")
    add_compile_definitions(FIBERCPU_AARCH64_BAKED=1)
endif()
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/generated/optimization_config.h"
    "#pragma once\n#define FIBERCPU_OPTIMIZATION_CONFIG \"${FIBERCPU_OPTIMIZATION_CONFIG}\"\n")

add_library(fibercpu_core OBJECT ${SOURCES} ${_catalog_products})
add_dependencies(fibercpu_core fibercpu_instruction_catalog)
if(FIBERCPU_ENABLE_AARCH64_BUILDER)
    add_dependencies(fibercpu_core fibercpu_aarch64_builder_handlers)
endif()
target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_STATIC_SPECIALIZATION=$<BOOL:${_i386_static_specialization}>)
set_target_properties(fibercpu_core PROPERTIES POSITION_INDEPENDENT_CODE ON)
target_include_directories(fibercpu_core PRIVATE . "${CMAKE_CURRENT_BINARY_DIR}/generated")
target_include_directories(fibercpu_core SYSTEM PRIVATE ${simde_SOURCE_DIR})
target_link_libraries(fibercpu_core PRIVATE unordered_dense::unordered_dense)

if(EMSCRIPTEN)
    target_compile_options(fibercpu_core PRIVATE
        $<$<COMPILE_LANGUAGE:C>:-mtail-call>
        $<$<COMPILE_LANGUAGE:C>:-msimd128>
        $<$<COMPILE_LANGUAGE:C>:-Wno-pass-failed>
        $<$<COMPILE_LANGUAGE:CXX>:-mtail-call>
        $<$<COMPILE_LANGUAGE:CXX>:-msimd128>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-pass-failed>
    )
endif()

if(CMAKE_CXX_COMPILER_ID MATCHES "Clang")
    target_compile_options(fibercpu_core PRIVATE
        $<$<COMPILE_LANGUAGE:CXX>:-Wall>
        $<$<COMPILE_LANGUAGE:CXX>:-Wextra>
        $<$<COMPILE_LANGUAGE:CXX>:-Wpedantic>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-c++98-compat>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-c++98-compat-pedantic>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-pre-c++17-compat>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-pre-c++20-compat-pedantic>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-unused-parameter>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-nested-anon-types>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-old-style-cast>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-sign-conversion>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-covered-switch-default>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-zero-as-null-pointer-constant>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-reserved-macro-identifier>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-unsafe-buffer-usage>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-implicit-int-conversion>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-global-constructors>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-exit-time-destructors>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-format-nonliteral>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-missing-prototypes>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-tautological-type-limit-compare>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-newline-eof>
        $<$<COMPILE_LANGUAGE:CXX>:-fno-strict-aliasing>
    )
endif()

if(CMAKE_CXX_COMPILER_ID MATCHES "Clang" AND NOT MSVC)
    target_compile_options(fibercpu_core PRIVATE
        $<$<COMPILE_LANGUAGE:CXX>:-fno-rtti>
        $<$<COMPILE_LANGUAGE:CXX>:-fno-exceptions>
    )
endif()

if(NOT MSVC)
    target_compile_options(fibercpu_core PRIVATE
        $<$<COMPILE_LANGUAGE:C>:-fno-strict-aliasing>
        $<$<COMPILE_LANGUAGE:CXX>:-fno-strict-aliasing>
    )
endif()

if(MSVC)
    target_compile_definitions(fibercpu_core PRIVATE _CRT_SECURE_NO_WARNINGS)
endif()



# SoftFloat library
option(FIBERCPU_AARCH64_SOFTFLOAT "Use Berkeley SoftFloat for AArch64 floating-point on native hosts" OFF)
if(FIBERCPU_GUEST_AARCH64 AND (EMSCRIPTEN OR FIBERCPU_AARCH64_SOFTFLOAT))
    set(_aarch64_software_fp ON)
    add_compile_definitions(FIBERCPU_AARCH64_SOFTFLOAT=1)
endif()
if(USE_SOFTFLOAT)
    add_definitions(-DX86EMU_USE_SOFTFLOAT)
endif()
if(USE_SOFTFLOAT OR _aarch64_software_fp)
    add_subdirectory(3rdparty/softfloat)
endif()

set(FIBERCPU_FINAL_SOURCES $<TARGET_OBJECTS:fibercpu_core>)
if(FIBERCPU_GUEST_I386)
    list(APPEND FIBERCPU_FINAL_SOURCES src/handler_reflection_exports.cpp)
    if(FIBERCPU_ENABLE_HANDLER_REFLECTION)
        set(FIBERCPU_GENERATED_HANDLER_REFLECTION_CPP
            "${CMAKE_CURRENT_BINARY_DIR}/generated/handler_reflection.generated.cpp")

        # The full macOS solution also puts the Emscripten LLVM tools on PATH.
        # Its llvm-nm may not understand the newer Apple Clang host LTO bitcode.
        # Select Xcode's matching symbol reader for host objects only.
        set(FIBERCPU_REFLECTION_TOOL_ARGS)
        if(APPLE AND CMAKE_CXX_COMPILER_ID STREQUAL "AppleClang" AND NOT EMSCRIPTEN)
            execute_process(COMMAND xcrun --find nm
                OUTPUT_VARIABLE FIBERCPU_APPLE_NM
                OUTPUT_STRIP_TRAILING_WHITESPACE
                COMMAND_ERROR_IS_FATAL ANY)
            list(APPEND FIBERCPU_REFLECTION_TOOL_ARGS --nm "${FIBERCPU_APPLE_NM}")
        endif()

        add_custom_command(
            OUTPUT ${FIBERCPU_GENERATED_HANDLER_REFLECTION_CPP}
            COMMAND ${CMAKE_COMMAND} -E make_directory "${CMAKE_CURRENT_BINARY_DIR}/generated"
            COMMAND ${Python3_EXECUTABLE} ${CMAKE_CURRENT_SOURCE_DIR}/../scripts/gen_handler_reflection.py
                    ${FIBERCPU_REFLECTION_TOOL_ARGS}
                    --output ${FIBERCPU_GENERATED_HANDLER_REFLECTION_CPP}
                    --compiler ${CMAKE_CXX_COMPILER}
                    $<TARGET_OBJECTS:fibercpu_core>
            # The object-library target supplies ordering, not file-level invalidation.
            # Re-scan after any handler object changes (including a different selected set).
            DEPENDS fibercpu_core $<TARGET_OBJECTS:fibercpu_core>
                    ${CMAKE_CURRENT_SOURCE_DIR}/../scripts/gen_handler_reflection.py
            COMMENT "Generating handler reflection table from fibercpu_core objects"
            COMMAND_EXPAND_LISTS
            VERBATIM
        )
        list(APPEND FIBERCPU_FINAL_SOURCES ${FIBERCPU_GENERATED_HANDLER_REFLECTION_CPP})
    endif()
endif()

# Final library includes objects from core
set(FIBERCPU_LIBRARY_TYPE SHARED)
if(FIBERCPU_BUILD_STATIC)
    set(FIBERCPU_LIBRARY_TYPE STATIC)
endif()

add_library(fibercpu ${FIBERCPU_LIBRARY_TYPE} ${FIBERCPU_FINAL_SOURCES})
target_compile_definitions(fibercpu PRIVATE FIBERCPU_ENABLE_HANDLER_REFLECTION=$<BOOL:${FIBERCPU_ENABLE_HANDLER_REFLECTION}>)
if(EMSCRIPTEN)
    target_compile_options(fibercpu PRIVATE
        $<$<COMPILE_LANGUAGE:C>:-mtail-call>
        $<$<COMPILE_LANGUAGE:C>:-msimd128>
        $<$<COMPILE_LANGUAGE:C>:-Wno-pass-failed>
        $<$<COMPILE_LANGUAGE:CXX>:-mtail-call>
        $<$<COMPILE_LANGUAGE:CXX>:-msimd128>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-pass-failed>
    )
endif()
fibercpu_report_baking_size(fibercpu)

# Instruction variant lookup uses handler addresses as identities.
if(MSVC)
    if(FIBERCPU_BUILD_STATIC)
        target_link_options(fibercpu INTERFACE /OPT:NOICF)
    else()
        target_link_options(fibercpu PRIVATE /OPT:NOICF)
    endif()
endif()

set(FIBERCPU_PRESET_TRAINING_CONFIG "" CACHE FILEPATH "Workload configuration for training the baking presets")
if(FIBERCPU_PRESET_TRAINING_CONFIG)
    if(NOT EXISTS "${FIBERCPU_PRESET_TRAINING_CONFIG}")
        message(FATAL_ERROR "Preset training config does not exist: ${FIBERCPU_PRESET_TRAINING_CONFIG}")
    endif()
    add_custom_target(fibercpu_train_presets
        COMMAND "${Python3_EXECUTABLE}" "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/train_nested_presets.py"
            --config "${FIBERCPU_PRESET_TRAINING_CONFIG}"
            --output "${CMAKE_CURRENT_BINARY_DIR}/preset-training/$<CONFIG>"
        COMMENT "Training nested instruction baking presets"
        USES_TERMINAL
        VERBATIM
    )
endif()

target_compile_definitions(fibercpu PRIVATE FIBERCPU_SUPEROPCODE_SET_SHA256="${FIBERCPU_SUPEROPCODE_SET_SHA256}")
target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_SUPEROPCODE_SET_SHA256="${FIBERCPU_SUPEROPCODE_SET_SHA256}")
target_compile_definitions(fibercpu_core PRIVATE)
target_include_directories(fibercpu_core PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/src")
set_target_properties(fibercpu PROPERTIES POSITION_INDEPENDENT_CODE ON)
if(WIN32 AND NOT FIBERCPU_BUILD_STATIC)
    # The managed runtime loads fibercpu.dll via P/Invoke and expects the X86_* symbols
    # to be exported directly on Windows shared builds.
    set_target_properties(fibercpu PROPERTIES WINDOWS_EXPORT_ALL_SYMBOLS ON)
endif()

target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_GPR_PIN_MODE=${FIBERCPU_GPR_PIN_MODE}
    FIBERCPU_OPERAND_MODE=${FIBERCPU_OPERAND_MODE} FIBERCPU_LOWER_OPERANDS=$<BOOL:${FIBERCPU_LOWER_OPERANDS}>)
target_compile_definitions(fibercpu PUBLIC FIBERCPU_GPR_PIN_MODE=${FIBERCPU_GPR_PIN_MODE})
target_compile_definitions(fibercpu PRIVATE FIBERCPU_STATIC_SPECIALIZATION=$<BOOL:${FIBERCPU_STATIC_SPECIALIZATION}>)
target_compile_definitions(fibercpu PRIVATE FIBERCPU_LOWER_OPERANDS=$<BOOL:${FIBERCPU_LOWER_OPERANDS}>)
target_compile_definitions(fibercpu PRIVATE FIBERCPU_OPERAND_MODE=${FIBERCPU_OPERAND_MODE})
target_include_directories(fibercpu PRIVATE src PUBLIC "$<BUILD_INTERFACE:${CMAKE_CURRENT_BINARY_DIR}/generated>")
target_include_directories(fibercpu SYSTEM PRIVATE ${simde_SOURCE_DIR})
target_link_libraries(fibercpu PRIVATE unordered_dense::unordered_dense)

if(MSVC AND CMAKE_CXX_COMPILER_ID MATCHES "Clang")
    # When using Clang-CL on Windows, we need to link the compiler-rt builtins
    # to support 128-bit integer operations like __udivti3.
    execute_process(
        COMMAND ${CMAKE_CXX_COMPILER} --print-resource-dir
        OUTPUT_VARIABLE CLANG_RESOURCE_DIR
        OUTPUT_STRIP_TRAILING_WHITESPACE
        ERROR_QUIET
    )
    if(CLANG_RESOURCE_DIR)
        file(TO_CMAKE_PATH "${CLANG_RESOURCE_DIR}" CLANG_RESOURCE_DIR)
        if(CMAKE_SYSTEM_PROCESSOR MATCHES "ARM64|aarch64")
            set(CLANG_RT_ARCH "aarch64")
        elseif(CMAKE_SIZEOF_VOID_P EQUAL 4)
            set(CLANG_RT_ARCH "i386")
        else()
            set(CLANG_RT_ARCH "x86_64")
        endif()
        
        set(CLANG_RT_BUILTINS "${CLANG_RESOURCE_DIR}/lib/windows/clang_rt.builtins-${CLANG_RT_ARCH}.lib")
        if(EXISTS "${CLANG_RT_BUILTINS}")
            message(STATUS "Linking Clang runtime builtins: ${CLANG_RT_BUILTINS}")
            target_link_libraries(fibercpu PRIVATE "${CLANG_RT_BUILTINS}")
        else()
            # Fallback for older Clang versions or different layouts
            file(GLOB CLANG_RT_LIBS "${CLANG_RESOURCE_DIR}/lib/windows/clang_rt.builtins-*.lib")
            if(CLANG_RT_LIBS)
                list(GET CLANG_RT_LIBS 0 CLANG_RT_BUILTIN_FALLBACK)
                message(STATUS "Linking Clang runtime builtin (fallback): ${CLANG_RT_BUILTIN_FALLBACK}")
                target_link_libraries(fibercpu PRIVATE "${CLANG_RT_BUILTIN_FALLBACK}")
            endif()
        endif()
    endif()
endif()

if(CMAKE_CXX_COMPILER_ID MATCHES "Clang")
    target_compile_options(fibercpu PRIVATE
        $<$<COMPILE_LANGUAGE:CXX>:-Wall>
        $<$<COMPILE_LANGUAGE:CXX>:-Wextra>
        $<$<COMPILE_LANGUAGE:CXX>:-Wpedantic>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-c++98-compat>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-c++98-compat-pedantic>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-pre-c++17-compat>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-pre-c++20-compat-pedantic>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-unused-parameter>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-nested-anon-types>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-old-style-cast>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-sign-conversion>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-covered-switch-default>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-zero-as-null-pointer-constant>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-reserved-macro-identifier>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-unsafe-buffer-usage>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-implicit-int-conversion>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-global-constructors>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-exit-time-destructors>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-format-nonliteral>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-missing-prototypes>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-tautological-type-limit-compare>
        $<$<COMPILE_LANGUAGE:CXX>:-Wno-newline-eof>
        $<$<COMPILE_LANGUAGE:CXX>:-fno-strict-aliasing>
    )
endif()

if(CMAKE_CXX_COMPILER_ID MATCHES "Clang" AND NOT MSVC)
    target_compile_options(fibercpu PRIVATE
        $<$<COMPILE_LANGUAGE:CXX>:-fno-rtti>
        $<$<COMPILE_LANGUAGE:CXX>:-fno-exceptions>
    )
endif()

if(NOT MSVC)
    target_compile_options(fibercpu PRIVATE
        $<$<COMPILE_LANGUAGE:C>:-fno-strict-aliasing>
        $<$<COMPILE_LANGUAGE:CXX>:-fno-strict-aliasing>
    )
endif()

if(MSVC)
    target_compile_definitions(fibercpu PRIVATE _CRT_SECURE_NO_WARNINGS)
endif()


# Link libraries
if(TARGET softfloat_obj)
    if(FIBERCPU_BUILD_STATIC)
        target_sources(fibercpu PRIVATE $<TARGET_OBJECTS:softfloat_obj>)
    else()
        target_link_libraries(fibercpu PRIVATE softfloat)
    endif()
endif()

if(ENABLE_TLB_STATS)
    target_compile_definitions(fibercpu_core PRIVATE ENABLE_TLB_STATS)
    target_compile_definitions(fibercpu PRIVATE ENABLE_TLB_STATS)
endif()
if(FIBERCPU_ENABLE_HANDLER_PROFILE)
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_ENABLE_HANDLER_PROFILE=1)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_ENABLE_HANDLER_PROFILE=1)
endif()
if(FIBERCPU_ENABLE_SEQUENCE_PROFILE)
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_ENABLE_SEQUENCE_PROFILE=1)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_ENABLE_SEQUENCE_PROFILE=1)
endif()
if(FIBERCPU_ENABLE_BLOCK_PROFILE)
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_ENABLE_BLOCK_PROFILE=1)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_ENABLE_BLOCK_PROFILE=1)
endif()
if(FIBERCPU_ENABLE_SUPEROPCODES)
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_ENABLE_SUPEROPCODES=1)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_ENABLE_SUPEROPCODES=1)
else()
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_ENABLE_SUPEROPCODES=0)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_ENABLE_SUPEROPCODES=0)
endif()
if(FIBERCPU_HAVE_GENERATED_SUPEROPCODES)
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_HAVE_GENERATED_SUPEROPCODES=1)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_HAVE_GENERATED_SUPEROPCODES=1)
else()
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_HAVE_GENERATED_SUPEROPCODES=0)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_HAVE_GENERATED_SUPEROPCODES=0)
endif()
if(FIBERCPU_BUILD_STATIC)
    target_compile_definitions(fibercpu PUBLIC FIBERCPU_STATIC_BUILD=1)
endif()

if(FIBERCPU_BUILD_STATIC AND FIBERCPU_ENABLE_LTO)
    set(FIBERCPU_ENABLE_LTO OFF)
endif()

if(FIBERCPU_ENABLE_LTO)
    include(CheckIPOSupported)
    check_ipo_supported(RESULT result OUTPUT error)
    if(result)
        set_target_properties(fibercpu PROPERTIES INTERPROCEDURAL_OPTIMIZATION TRUE)
        set_target_properties(fibercpu_core PROPERTIES INTERPROCEDURAL_OPTIMIZATION TRUE)
    endif()
endif()

if(FIBERCPU_DYNAMIC_OPERANDS OR FIBERCPU_ENABLE_LLVM_JIT OR FIBERCPU_ENABLE_AARCH64_JIT)
    target_sources(fibercpu PRIVATE src/jit/executable_arena.cpp)
endif()

if(FIBERCPU_ENABLE_AARCH64_JIT)
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_AARCH64_JIT=1)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_AARCH64_JIT=1)
    target_sources(fibercpu PRIVATE src/jit/arm_direct_jit.cpp)
    target_link_libraries(fibercpu PRIVATE asmjit::asmjit)
    if(FIBERCPU_AARCH64_JIT_X64)
        target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_AARCH64_JIT_X64=1)
        target_compile_definitions(fibercpu PRIVATE FIBERCPU_AARCH64_JIT_X64=1)
        target_sources(fibercpu PRIVATE src/jit/arm_x64_builder.cpp)
    endif()
endif()

if(FIBERCPU_ENABLE_LLVM_JIT OR FIBERCPU_LINKED_BLOCK_CACHE_FILE)
    if(NOT APPLE OR CMAKE_CROSSCOMPILING OR NOT CMAKE_HOST_SYSTEM_PROCESSOR STREQUAL "arm64" OR
       (CMAKE_OSX_ARCHITECTURES AND NOT CMAKE_OSX_ARCHITECTURES STREQUAL "arm64") OR
       NOT CMAKE_CXX_COMPILER_ID STREQUAL "Clang" OR NOT PGO_MODE STREQUAL "OFF" OR
       FIBERCPU_ENABLE_HANDLER_PROFILE OR FIBERCPU_ENABLE_SEQUENCE_PROFILE)
        message(FATAL_ERROR "LLVM block JIT and linked block caches require native macOS arm64, upstream Clang, and no PGO or handler tracing")
    endif()
endif()

if(FIBERCPU_GUEST_I386 AND (FIBERCPU_ENABLE_LLVM_JIT OR FIBERCPU_LINKED_BLOCK_CACHE_FILE))
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_BLOCK_COMPILATION=1)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_BLOCK_COMPILATION=1)
    target_sources(fibercpu PRIVATE src/jit/block_recipe.cpp)

    # Linked machine code embeds VM structure offsets and uses the native threaded ABI.
    # Hash the sources which define those contracts and the relevant compiler settings
    # without depending on LLVM or a binary built for this machine.
    set(_linked_abi "fibercpu-linked-block-cache-v1")
    foreach(setting CMAKE_CXX_COMPILER_VERSION CMAKE_OSX_DEPLOYMENT_TARGET
                    CMAKE_BUILD_TYPE CMAKE_CXX_FLAGS CMAKE_CXX_FLAGS_DEBUG
                    CMAKE_CXX_FLAGS_RELEASE CMAKE_CXX_FLAGS_MINSIZEREL CMAKE_CXX_FLAGS_RELWITHDEBINFO
                    USE_SOFTFLOAT ENABLE_TLB_STATS FIBERCPU_DATA_TLB_ENTRIES FIBERCPU_ENABLE_BLOCK_PROFILE
                    FIBERCPU_GPR_PIN_MODE _pin_registers FIBERCPU_PIN_SPECIALIZATION
                    FIBERCPU_ENABLE_HANDLER_PROFILE FIBERCPU_ENABLE_SEQUENCE_PROFILE
                    FIBERCPU_LLVM_SHARED_REGION_EXITS
                    INSTRUCTION_CATALOG_SHA256)
        string(APPEND _linked_abi "
${setting}=${${setting}}")
    endforeach()
    # Native i386 SMP changes both state offsets and data access helpers.
    if(FIBERCPU_I386_SMP)
        string(APPEND _linked_abi "\nFIBERCPU_I386_SMP=ON")
    endif()
    file(GLOB_RECURSE _linked_abi_sources RELATIVE "${CMAKE_CURRENT_SOURCE_DIR}"
        CONFIGURE_DEPENDS "src/*.h")
    list(APPEND _linked_abi_sources CMakeLists.txt cmake/BakingPresets.cmake src/decoder.cpp src/jit/block_recipe.cpp src/jit/llvm_block_ir.cpp
        src/jit/llvm_block_jit.cpp src/jit/llvm_ir_common.h src/jit/llvm_ir_common.cpp src/jit/llvm_operand_ir.cpp ../scripts/gen_instruction_catalog.py)
    foreach(source IN LISTS _linked_abi_sources)
        set(path "${CMAKE_CURRENT_SOURCE_DIR}/${source}")
        set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${path}")
        file(SHA256 "${path}" source_hash)
        string(APPEND _linked_abi "
${source}=${source_hash}")
    endforeach()
    string(SHA256 _linked_abi_sha256 "${_linked_abi}")
    file(CONFIGURE OUTPUT "${CMAKE_CURRENT_BINARY_DIR}/generated/linked_block_cache_abi.h" CONTENT
        [=[#pragma once
#define FIBERCPU_LINKED_BLOCK_CACHE_ABI "@_linked_abi_sha256@"
]=] @ONLY)
endif()

if(FIBERCPU_LINKED_BLOCK_CACHE_FILE)
    get_filename_component(_linked_cache "${FIBERCPU_LINKED_BLOCK_CACHE_FILE}" ABSOLUTE)
    set(_linked_script "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/extract_linked_block_cache.py")
    set(_linked_dir "${CMAKE_CURRENT_BINARY_DIR}/generated/linked_cache")
    set(_linked_table "${_linked_dir}/linked_block_cache.inc")
    set(_linked_args "${_linked_script}" --input "${_linked_cache}" --abi "${_linked_abi_sha256}"
        --catalog "${_instruction_catalog}")
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${_linked_cache}" "${_linked_script}" ${_catalog_inputs})
    execute_process(COMMAND "${Python3_EXECUTABLE}" ${_linked_args}
        OUTPUT_VARIABLE _linked_count OUTPUT_STRIP_TRAILING_WHITESPACE
        COMMAND_ERROR_IS_FATAL ANY)
    math(EXPR _linked_last "${_linked_count} - 1")
    set(_linked_objects "")
    foreach(index RANGE 0 ${_linked_last})
        list(APPEND _linked_objects "${_linked_dir}/block_${index}.o")
    endforeach()
    add_custom_command(OUTPUT "${_linked_table}" ${_linked_objects}
        COMMAND "${Python3_EXECUTABLE}" ${_linked_args} --output "${_linked_dir}"
        DEPENDS "${_linked_cache}" "${_linked_script}"
                "${CMAKE_CURRENT_BINARY_DIR}/generated/linked_block_cache_abi.h"
        VERBATIM)
    set_source_files_properties(${_linked_objects} PROPERTIES EXTERNAL_OBJECT TRUE)
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_LINKED_BLOCK_CACHE=1)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_LINKED_BLOCK_CACHE=1)
    target_include_directories(fibercpu PRIVATE "${_linked_dir}")
    target_sources(fibercpu PRIVATE src/jit/linked_block_cache.cpp "${_linked_table}" ${_linked_objects})
    message(STATUS "Linking ${_linked_count} precompiled LLVM block objects")
endif()

if(FIBERCPU_DYNAMIC_OPERANDS OR FIBERCPU_ENABLE_LLVM_JIT)
    find_package(LLVM REQUIRED CONFIG)
    string(REGEX MATCH "^[0-9]+" _clang_major "${CMAKE_CXX_COMPILER_VERSION}")
    if(NOT CMAKE_CXX_COMPILER_ID STREQUAL "Clang" OR LLVM_VERSION_MAJOR LESS 21 OR
       NOT _clang_major STREQUAL "${LLVM_VERSION_MAJOR}")
        message(FATAL_ERROR "LLVM templates require upstream Clang and LLVM with matching major versions (21 or newer)")
    endif()
    if(TARGET LLVM)
        set(_llvm_components LLVM)
    else()
        llvm_map_components_to_libnames(_llvm_components native orcjit passes)
    endif()

    function(fibercpu_add_llvm_template_ir target source)
        cmake_parse_arguments(ARG "" "" "DEPENDS;DEFINITIONS;INCLUDE_DIRS" ${ARGN})
        add_library(${target} OBJECT "${source}")
        if(ARG_DEPENDS)
            add_dependencies(${target} ${ARG_DEPENDS})
        endif()
        set_target_properties(${target} PROPERTIES INTERPROCEDURAL_OPTIMIZATION OFF POSITION_INDEPENDENT_CODE ON)
        target_compile_definitions(${target} PRIVATE $<TARGET_PROPERTY:fibercpu_core,COMPILE_DEFINITIONS> ${ARG_DEFINITIONS})
        target_compile_options(${target} PRIVATE $<TARGET_PROPERTY:fibercpu_core,COMPILE_OPTIONS>
            -O1 -fno-lto -fno-stack-protector -emit-llvm)
        target_include_directories(${target} PRIVATE ${ARG_INCLUDE_DIRS} $<TARGET_PROPERTY:fibercpu_core,INCLUDE_DIRECTORIES>)
        target_link_libraries(${target} PRIVATE unordered_dense::unordered_dense)
    endfunction()

    function(fibercpu_embed_llvm_template_bitcode target output)
        set(_embed_script "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/embed_llvm_bitcode.py")
        get_filename_component(_output_dir "${output}" DIRECTORY)
        add_custom_command(OUTPUT "${output}"
            COMMAND "${CMAKE_COMMAND}" -E make_directory "${_output_dir}"
            COMMAND "${Python3_EXECUTABLE}" "${_embed_script}" $<TARGET_OBJECTS:${target}> "${output}"
            DEPENDS ${target} $<TARGET_OBJECTS:${target}> "${_embed_script}"
            COMMAND_EXPAND_LISTS VERBATIM)
        target_sources(fibercpu PRIVATE "${output}")
    endfunction()

    if(FIBERCPU_GUEST_I386)
        set(_block_ir_defs "")
        if(FIBERCPU_ENABLE_LLVM_JIT AND FIBERCPU_LLVM_SHARED_REGION_EXITS)
            list(APPEND _block_ir_defs FIBERCPU_LLVM_SHARED_REGION_EXITS=1)
        endif()
        fibercpu_add_llvm_template_ir(fibercpu_block_ir src/jit/llvm_block_ir.cpp
            DEPENDS fibercpu_instruction_catalog
            DEFINITIONS ${_block_ir_defs})
    endif()

    add_library(fibercpu_llvm_codegen OBJECT src/jit/llvm_ir_common.cpp src/jit/llvm_operand_ir.cpp)
    set_target_properties(fibercpu_llvm_codegen PROPERTIES POSITION_INDEPENDENT_CODE ON)
    add_dependencies(fibercpu_llvm_codegen fibercpu_instruction_catalog)
    target_compile_definitions(fibercpu_llvm_codegen PRIVATE $<TARGET_PROPERTY:fibercpu_core,COMPILE_DEFINITIONS>)
    target_include_directories(fibercpu_llvm_codegen PRIVATE src $<TARGET_PROPERTY:fibercpu_core,INCLUDE_DIRECTORIES>)
    target_include_directories(fibercpu_llvm_codegen SYSTEM PRIVATE ${LLVM_INCLUDE_DIRS})
    target_link_libraries(fibercpu_llvm_codegen PRIVATE unordered_dense::unordered_dense)

    if(FIBERCPU_ENABLE_LLVM_JIT AND FIBERCPU_GUEST_I386 AND FIBERCPU_LLVM_SHARED_REGION_EXITS)
        target_compile_definitions(fibercpu_llvm_codegen PRIVATE FIBERCPU_LLVM_SHARED_REGION_EXITS=1)
    endif()

    set(_llvm_dir "${CMAKE_CURRENT_BINARY_DIR}/generated")
    if(CMAKE_CONFIGURATION_TYPES)
        string(APPEND _llvm_dir "/$<CONFIG>")
    endif()
endif()

if(FIBERCPU_DYNAMIC_OPERANDS)
    add_executable(fibercpu_operand_stencils src/jit/llvm_operand_stencil_main.cpp)
    target_compile_definitions(fibercpu_operand_stencils PRIVATE $<TARGET_PROPERTY:fibercpu_core,COMPILE_DEFINITIONS>)
    target_include_directories(fibercpu_operand_stencils PRIVATE src $<TARGET_PROPERTY:fibercpu_core,INCLUDE_DIRECTORIES>)
    target_include_directories(fibercpu_operand_stencils SYSTEM PRIVATE ${LLVM_INCLUDE_DIRS})
    target_link_libraries(fibercpu_operand_stencils PRIVATE fibercpu_llvm_codegen unordered_dense::unordered_dense ${_llvm_components})

    set(_dynamic_script "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/gen_dynamic_operand_specializations.py")
    set(_dynamic_data "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/operand_specialization_data.py")
    set(_dynamic_arm64 "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/operand_stencil_arm64.py")
    set(_bundle_dir "${_llvm_dir}/dynamic_operands")
    set(_requests "${_bundle_dir}/requests.txt")
    set(_manifest "${_bundle_dir}/manifest.json")
    set(_objects "${_bundle_dir}/objects.bin")
    set(_bundle "${_bundle_dir}/dynamic_operand_bundle.inc")
    set(_report "${_bundle_dir}/report.json")
    set(_dynamic_fusion_args "")
    if(_catalog_fusion_input)
        set(_dynamic_fusion_args --fusions "${_catalog_fusion_input}")
    endif()
    add_custom_command(OUTPUT "${_requests}" "${_manifest}"
        COMMAND "${CMAKE_COMMAND}" -E make_directory "${_bundle_dir}"
        COMMAND "${Python3_EXECUTABLE}" "${_dynamic_script}" plan
            --src "${CMAKE_CURRENT_SOURCE_DIR}/src" --plan "${FIBERCPU_DYNAMIC_OPERAND_PLAN_FILE}"
            --requests "${_requests}" --manifest "${_manifest}" ${_dynamic_fusion_args}
        DEPENDS "${FIBERCPU_DYNAMIC_OPERAND_PLAN_FILE}" "${_dynamic_script}" "${_dynamic_data}"
            "${_dynamic_arm64}" ${_catalog_fusion_input} ${_catalog_inputs} "${_catalog_generator}"
        VERBATIM)
    add_custom_command(OUTPUT "${_objects}"
        COMMAND fibercpu_operand_stencils $<TARGET_OBJECTS:fibercpu_block_ir> "${_requests}" "${_objects}"
        DEPENDS fibercpu_operand_stencils fibercpu_block_ir $<TARGET_OBJECTS:fibercpu_block_ir> "${_requests}"
        VERBATIM)
    add_custom_command(OUTPUT "${_bundle}" "${_report}"
        COMMAND "${Python3_EXECUTABLE}" "${_dynamic_script}" bundle --src "${CMAKE_CURRENT_SOURCE_DIR}/src"
            --manifest "${_manifest}" --output "${_bundle}" --report "${_report}" "${_objects}"
        DEPENDS "${_objects}" "${_manifest}" "${_dynamic_script}" "${_dynamic_data}" "${_dynamic_arm64}"
        VERBATIM)
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_DYNAMIC_OPERANDS=1)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_DYNAMIC_OPERANDS=1)
    target_include_directories(fibercpu PRIVATE "${_bundle_dir}")
    target_sources(fibercpu PRIVATE src/dynamic_operand_specialization.cpp "${_bundle}")
endif()

if(NOT FIBERCPU_GUEST_I386)
    set(FIBERCPU_ENABLE_WASM_JIT OFF)
endif()
if(FIBERCPU_ENABLE_WASM_JIT)
    if(NOT EMSCRIPTEN)
        message(FATAL_ERROR "FIBERCPU_ENABLE_WASM_JIT requires EMSCRIPTEN")
    endif()
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_WASM_JIT=1)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_WASM_JIT=1)
    target_sources(fibercpu PRIVATE src/jit/wasm_block_jit.cpp)
endif()
if(FIBERCPU_ENABLE_AARCH64_WASM_JIT)
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_AARCH64_JIT=1 FIBERCPU_AARCH64_WASM_JIT=1)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_AARCH64_JIT=1 FIBERCPU_AARCH64_WASM_JIT=1)
    target_sources(fibercpu PRIVATE src/jit/arm_direct_jit.cpp src/jit/arm_wasm_builder.cpp)
endif()
if(FIBERCPU_ENABLE_WASM_JIT OR FIBERCPU_ENABLE_AARCH64_WASM_JIT)
    target_sources(fibercpu PRIVATE src/jit/wasm_runtime.cpp)
endif()

if(FIBERCPU_ENABLE_LLVM_JIT)
    if(FIBERCPU_GUEST_I386)
        fibercpu_embed_llvm_template_bitcode(fibercpu_block_ir "${_llvm_dir}/llvm_block_bitcode.inc")
    endif()
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_LLVM_JIT=1)
    target_compile_definitions(fibercpu PRIVATE FIBERCPU_LLVM_JIT=1)
    target_include_directories(fibercpu PRIVATE "${_llvm_dir}")
    target_include_directories(fibercpu SYSTEM PRIVATE ${LLVM_INCLUDE_DIRS})
    target_sources(fibercpu PRIVATE src/jit/llvm_block_jit.cpp src/jit/llvm_block_memory.cpp)
    target_link_libraries(fibercpu PRIVATE fibercpu_llvm_codegen ${_llvm_components})
    if(FIBERCPU_GUEST_I386)
        add_executable(fibercpu_llvm_cache src/jit/llvm_cache_main.cpp)
        target_include_directories(fibercpu_llvm_cache PRIVATE src)
        target_include_directories(fibercpu_llvm_cache SYSTEM PRIVATE ${simde_SOURCE_DIR})
        target_link_libraries(fibercpu_llvm_cache PRIVATE fibercpu)
    endif()
endif()

# macOS codesign support
if(APPLE)
    option(CODESIGN_IDENTITY "Codesign identity to sign the built library. Use empty for ad-hoc, SKIP to disable" "")
    if(NOT CODESIGN_IDENTITY STREQUAL "SKIP" AND NOT CODESIGN_IDENTITY STREQUAL "OFF")
        if(CODESIGN_IDENTITY STREQUAL "")
            set(_codesign_identity "-")
        else()
            set(_codesign_identity "${CODESIGN_IDENTITY}")
        endif()
        add_custom_command(TARGET fibercpu POST_BUILD
            COMMAND /usr/bin/codesign -f -s "${_codesign_identity}" --timestamp=none "$<TARGET_FILE:fibercpu>"
            COMMENT "Codesigning fibercpu with identity: ${_codesign_identity}"
            VERBATIM)
    endif()
endif()

option(FIBERCPU_BUILD_WASM_BENCH "Build the standalone i386 static-ELF Wasm/native benchmark and self-test runner" OFF)
if(FIBERCPU_BUILD_WASM_BENCH AND FIBERCPU_GUEST_I386)
    add_executable(fibercpu_wasm_bench ../benchmark/wasm_jit/fibercpu_wasm_bench.cpp)
    target_include_directories(fibercpu_wasm_bench PRIVATE src)
    target_link_libraries(fibercpu_wasm_bench PRIVATE fibercpu)
    if(EMSCRIPTEN)
        target_compile_options(fibercpu_wasm_bench PRIVATE -O3 -mtail-call -msimd128 -Wno-pass-failed)
        target_link_options(fibercpu_wasm_bench PRIVATE
            -O3 -mtail-call -msimd128
            -sALLOW_TABLE_GROWTH=1
            -sWASM_BIGINT=1
            -sINITIAL_MEMORY=268435456
            -sNODERAWFS=1
            -sEXIT_RUNTIME=1)
    endif()
endif()

option(FIBERCPU_BUILD_DECODE_BENCHMARK "Build the block decode and cache benchmarks" OFF)
if(FIBERCPU_BUILD_DECODE_BENCHMARK AND FIBERCPU_GUEST_I386)
    add_executable(decode_benchmark ../benchmark/decode/decode_benchmark.cpp)
    target_include_directories(decode_benchmark PRIVATE src ${simde_SOURCE_DIR})
    target_link_libraries(decode_benchmark PRIVATE fibercpu unordered_dense::unordered_dense)
    foreach(feature ENABLE_TLB_STATS FIBERCPU_ENABLE_HANDLER_PROFILE FIBERCPU_ENABLE_SEQUENCE_PROFILE FIBERCPU_ENABLE_BLOCK_PROFILE)
        if(${feature})
            target_compile_definitions(decode_benchmark PRIVATE ${feature}=1)
        endif()
    endforeach()
    add_executable(block_cache_benchmark ../benchmark/decode/block_cache_benchmark.cpp)
    target_include_directories(block_cache_benchmark PRIVATE src)
    target_include_directories(block_cache_benchmark SYSTEM PRIVATE ${simde_SOURCE_DIR})
    target_link_libraries(block_cache_benchmark PRIVATE unordered_dense::unordered_dense)
endif()

option(FIBERCPU_TEST_AARCH64 "Build the native AArch64 instruction conformance test" OFF)
if(FIBERCPU_GUEST_AARCH64 AND FIBERCPU_TEST_AARCH64)
    enable_testing()
    add_executable(fibercpu_aarch64_test ../benchmark/decode/aarch64_test.cpp src/aarch64/aarch64.cpp)
    if(FIBERCPU_ENABLE_AARCH64_BUILDER)
        add_dependencies(fibercpu_aarch64_test fibercpu_aarch64_builder_handlers)
        add_executable(fibercpu_aarch64_builder_test ../benchmark/decode/aarch64_builder_semantics_test.cpp)
        add_dependencies(fibercpu_aarch64_builder_test fibercpu_aarch64_builder_handlers)
        target_compile_definitions(fibercpu_aarch64_builder_test PRIVATE FIBERCPU_AARCH64_BUILDER_REFERENCE_TEST=1)
        target_include_directories(fibercpu_aarch64_builder_test PRIVATE src include "${CMAKE_CURRENT_BINARY_DIR}/generated")
        add_test(NAME aarch64_builder_semantics COMMAND fibercpu_aarch64_builder_test)
    endif()
    if(FIBERCPU_AARCH64_SMP)
        target_sources(fibercpu_aarch64_test PRIVATE src/aarch64/shared_memory.cpp)
    endif()
    target_compile_definitions(fibercpu_aarch64_test PRIVATE FIBERCPU_AARCH64_UNMANAGED_CACHE=1)
    target_include_directories(fibercpu_aarch64_test PRIVATE src "${CMAKE_CURRENT_BINARY_DIR}/generated")
    target_include_directories(fibercpu_aarch64_test SYSTEM PRIVATE ${simde_SOURCE_DIR})
    if(EMSCRIPTEN)
        target_compile_options(fibercpu_aarch64_test PRIVATE -msimd128 -mtail-call -Wno-pass-failed)
        target_link_options(fibercpu_aarch64_test PRIVATE -msimd128 -mtail-call -sSTACK_SIZE=1048576)
    endif()
    if(_aarch64_software_fp)
        target_link_libraries(fibercpu_aarch64_test PRIVATE softfloat)
    endif()
    add_test(NAME aarch64_instructions COMMAND fibercpu_aarch64_test)

    add_executable(fibercpu_aarch64_mmu_test ../benchmark/decode/aarch64_mmu_test.cpp)
    target_include_directories(fibercpu_aarch64_mmu_test PRIVATE src)
    target_link_libraries(fibercpu_aarch64_mmu_test PRIVATE fibercpu)
    if(EMSCRIPTEN)
        target_link_options(fibercpu_aarch64_mmu_test PRIVATE -msimd128 -mtail-call)
    endif()
    add_test(NAME aarch64_mmu COMMAND fibercpu_aarch64_mmu_test)
    if(FIBERCPU_ENABLE_AARCH64_WASM_JIT)
        add_executable(fibercpu_aarch64_wasm_jit_test ../benchmark/decode/aarch64_wasm_jit_test.cpp)
        target_compile_definitions(fibercpu_aarch64_wasm_jit_test PRIVATE
            $<TARGET_PROPERTY:fibercpu_core,COMPILE_DEFINITIONS>)
        target_include_directories(fibercpu_aarch64_wasm_jit_test PRIVATE
            $<TARGET_PROPERTY:fibercpu_core,INCLUDE_DIRECTORIES>)
        target_link_libraries(fibercpu_aarch64_wasm_jit_test PRIVATE fibercpu unordered_dense::unordered_dense)
        target_compile_options(fibercpu_aarch64_wasm_jit_test PRIVATE -mtail-call -msimd128)
        target_link_options(fibercpu_aarch64_wasm_jit_test PRIVATE
            -mtail-call -msimd128 -sALLOW_TABLE_GROWTH=1 -sALLOW_MEMORY_GROWTH=1 -sWASM_BIGINT=1)
        add_test(NAME aarch64_wasm_jit COMMAND fibercpu_aarch64_wasm_jit_test)
    endif()
    if(FIBERCPU_AARCH64_SMP)
        find_package(Threads REQUIRED)
        add_executable(fibercpu_aarch64_smp_memory_test ../benchmark/decode/aarch64_smp_memory_test.cpp)
        target_include_directories(fibercpu_aarch64_smp_memory_test PRIVATE src)
        target_include_directories(fibercpu_aarch64_smp_memory_test SYSTEM PRIVATE ${simde_SOURCE_DIR})
        target_link_libraries(fibercpu_aarch64_smp_memory_test PRIVATE fibercpu Threads::Threads)
        if(FIBERCPU_ENABLE_AARCH64_JIT)
            target_compile_definitions(fibercpu_aarch64_smp_memory_test PRIVATE $<TARGET_PROPERTY:fibercpu_core,COMPILE_DEFINITIONS>)
            target_include_directories(fibercpu_aarch64_smp_memory_test PRIVATE $<TARGET_PROPERTY:fibercpu_core,INCLUDE_DIRECTORIES>)
            target_link_libraries(fibercpu_aarch64_smp_memory_test PRIVATE unordered_dense::unordered_dense)
        endif()
        add_test(NAME aarch64_smp_memory COMMAND fibercpu_aarch64_smp_memory_test)
        if(FIBERCPU_ENABLE_AARCH64_JIT AND NOT FIBERCPU_AARCH64_JIT_X64)
            add_test(NAME aarch64_shared_file_fault_exact COMMAND fibercpu_aarch64_smp_memory_test exact)
            add_test(NAME aarch64_shared_file_fault_region COMMAND fibercpu_aarch64_smp_memory_test region)
            set_tests_properties(aarch64_shared_file_fault_exact aarch64_shared_file_fault_region PROPERTIES
                ENVIRONMENT "FIBERCPU_ARM_FAST_SHARED=1;FIBERCPU_ARM_FAST_SHORT=1;FIBERCPU_ARM_FAST_LINK=1")
        endif()
    endif()
    if(FIBERCPU_ENABLE_AARCH64_JIT AND FIBERCPU_AARCH64_JIT_X64)
        add_executable(fibercpu_aarch64_x64_jit_test ../benchmark/decode/aarch64_x64_jit_test.cpp)
        target_compile_definitions(fibercpu_aarch64_x64_jit_test PRIVATE $<TARGET_PROPERTY:fibercpu_core,COMPILE_DEFINITIONS>)
        target_include_directories(fibercpu_aarch64_x64_jit_test PRIVATE $<TARGET_PROPERTY:fibercpu_core,INCLUDE_DIRECTORIES>)
        target_link_libraries(fibercpu_aarch64_x64_jit_test PRIVATE fibercpu unordered_dense::unordered_dense)
        add_test(NAME aarch64_x64_jit COMMAND fibercpu_aarch64_x64_jit_test)
    endif()
    if(FIBERCPU_ENABLE_AARCH64_JIT AND NOT FIBERCPU_AARCH64_JIT_X64)
        add_executable(fibercpu_aarch64_jit_test ../benchmark/decode/aarch64_jit_test.cpp)
        target_compile_definitions(fibercpu_aarch64_jit_test PRIVATE $<TARGET_PROPERTY:fibercpu_core,COMPILE_DEFINITIONS>)
        target_include_directories(fibercpu_aarch64_jit_test PRIVATE $<TARGET_PROPERTY:fibercpu_core,INCLUDE_DIRECTORIES>)
        target_link_libraries(fibercpu_aarch64_jit_test PRIVATE fibercpu unordered_dense::unordered_dense)
        add_test(NAME aarch64_indirect_interpreter COMMAND fibercpu_aarch64_jit_test off)
        add_test(NAME aarch64_jit_exact COMMAND fibercpu_aarch64_jit_test)
        add_test(NAME aarch64_jit_region COMMAND fibercpu_aarch64_jit_test region)
        set_tests_properties(aarch64_jit_exact aarch64_jit_region PROPERTIES
            ENVIRONMENT "FIBERCPU_ARM_FAST_SHARED=1;FIBERCPU_ARM_FAST_DIRECT_EDGES=1;FIBERCPU_ARM_FAST_LINK=1;FIBERCPU_ARM_FAST_INDIRECT_CACHE=1;FIBERCPU_ARM_FAST_SHORT=1;FIBERCPU_ARM_FAST_VECTOR=1")
        if(UNIX AND CMAKE_SYSTEM_PROCESSOR MATCHES "^(arm64|aarch64)$")
            add_executable(fibercpu_aarch64_differential_test
                ../tests/aarch64/native-differential.cpp src/aarch64/aarch64.cpp)
            target_compile_definitions(fibercpu_aarch64_differential_test PRIVATE
                $<TARGET_PROPERTY:fibercpu_core,COMPILE_DEFINITIONS>
                FIBERCPU_AARCH64_UNMANAGED_CACHE=1 FIBERCPU_TEST_ARM_JIT=1)
            target_include_directories(fibercpu_aarch64_differential_test PRIVATE
                $<TARGET_PROPERTY:fibercpu_core,INCLUDE_DIRECTORIES>)
            target_link_libraries(fibercpu_aarch64_differential_test PRIVATE fibercpu unordered_dense::unordered_dense)
            if(FIBERCPU_ENABLE_AARCH64_BUILDER)
                add_dependencies(fibercpu_aarch64_differential_test fibercpu_aarch64_builder_handlers)
            endif()
            if(_aarch64_software_fp)
                target_link_libraries(fibercpu_aarch64_differential_test PRIVATE softfloat)
            endif()
            add_test(NAME aarch64_jit_hardware_differential COMMAND fibercpu_aarch64_differential_test)
            set_tests_properties(aarch64_jit_hardware_differential PROPERTIES
                ENVIRONMENT "FIBERCPU_ARM_FAST_SHARED=1;FIBERCPU_ARM_FAST_VECTOR=1")
        endif()
    endif()
endif()

option(FIBERCPU_TEST_I386_SMP "Build i386 SMP memory conformance tests" OFF)
if(FIBERCPU_TEST_I386_SMP AND FIBERCPU_I386_SMP)
    enable_testing()
    find_package(Threads REQUIRED)
    add_executable(fibercpu_i386_smp_atomic_test ../benchmark/decode/i386_smp_atomic_test.cpp)
    target_include_directories(fibercpu_i386_smp_atomic_test PRIVATE src)
    target_link_libraries(fibercpu_i386_smp_atomic_test PRIVATE fibercpu Threads::Threads)
    add_test(NAME i386_smp_atomics COMMAND fibercpu_i386_smp_atomic_test)
    add_executable(fibercpu_i386_smp_memory_test ../benchmark/decode/i386_smp_memory_test.cpp)
    add_dependencies(fibercpu_i386_smp_memory_test fibercpu_instruction_catalog)
    target_compile_definitions(fibercpu_i386_smp_memory_test PRIVATE $<TARGET_PROPERTY:fibercpu_core,COMPILE_DEFINITIONS>)
    target_include_directories(fibercpu_i386_smp_memory_test PRIVATE src "${CMAKE_CURRENT_BINARY_DIR}/generated")
    target_include_directories(fibercpu_i386_smp_memory_test SYSTEM PRIVATE ${simde_SOURCE_DIR})
    target_link_libraries(fibercpu_i386_smp_memory_test PRIVATE fibercpu Threads::Threads unordered_dense::unordered_dense)
    add_test(NAME i386_smp_memory COMMAND fibercpu_i386_smp_memory_test)
    if(FIBERCPU_ENABLE_LLVM_JIT)
        add_test(NAME i386_smp_memory_exact COMMAND fibercpu_i386_smp_memory_test exact)
        add_test(NAME i386_smp_memory_region COMMAND fibercpu_i386_smp_memory_test region)
    endif()
endif()

option(FIBERCPU_TEST_SPECIALIZATION_INDEX "Build specialization lookup equivalence test" OFF)
if(FIBERCPU_TEST_SPECIALIZATION_INDEX AND FIBERCPU_GUEST_I386)
    target_compile_definitions(fibercpu_core PRIVATE FIBERCPU_VALIDATE_SPECIALIZATION_INDEX=1)
    enable_testing()
    add_executable(specialization_index_test ../benchmark/decode/specialization_test.cpp)
    target_include_directories(specialization_index_test PRIVATE src ${simde_SOURCE_DIR})
    target_link_libraries(specialization_index_test PRIVATE fibercpu unordered_dense::unordered_dense)
    if(FIBERCPU_DYNAMIC_OPERANDS)
        target_compile_definitions(fibercpu PRIVATE FIBERCPU_VALIDATE_SPECIALIZATION_INDEX=1)
        target_compile_definitions(specialization_index_test PRIVATE FIBERCPU_DYNAMIC_OPERANDS=1)
    endif()
    if(FIBERCPU_HAVE_GENERATED_SUPEROPCODES)
        target_compile_definitions(specialization_index_test PRIVATE FIBERCPU_TEST_GENERATED_SUPEROPCODES=1)
    endif()
    add_test(NAME specialization_index COMMAND specialization_index_test)
    add_executable(decode_storage_test ../benchmark/decode/decode_storage_test.cpp)
    target_include_directories(decode_storage_test PRIVATE src ${simde_SOURCE_DIR})
    target_link_libraries(decode_storage_test PRIVATE fibercpu unordered_dense::unordered_dense)
    foreach(feature ENABLE_TLB_STATS FIBERCPU_ENABLE_HANDLER_PROFILE FIBERCPU_ENABLE_SEQUENCE_PROFILE FIBERCPU_ENABLE_BLOCK_PROFILE)
        if(${feature})
            target_compile_definitions(decode_storage_test PRIVATE ${feature}=1)
        endif()
    endforeach()
    add_test(NAME decode_storage COMMAND decode_storage_test)
    if(FIBERCPU_ENABLE_LLVM_JIT OR FIBERCPU_LINKED_BLOCK_CACHE_FILE)
        add_executable(llvm_block_test ../benchmark/decode/llvm_block_test.cpp)
        target_include_directories(llvm_block_test PRIVATE src)
        target_include_directories(llvm_block_test SYSTEM PRIVATE ${simde_SOURCE_DIR})
        target_link_libraries(llvm_block_test PRIVATE fibercpu)
        add_test(NAME llvm_block_disabled COMMAND llvm_block_test)
        set_tests_properties(llvm_block_disabled PROPERTIES
            ENVIRONMENT "FIBERCPU_LLVM_JIT=0;FIBERCPU_LINKED_BLOCK_CACHE=0")
    endif()
    if(FIBERCPU_ENABLE_LLVM_JIT)
        target_compile_definitions(llvm_block_test PRIVATE FIBERCPU_LLVM_JIT=1)
        add_test(NAME llvm_block_generic COMMAND llvm_block_test enabled)
        set_tests_properties(llvm_block_generic PROPERTIES ENVIRONMENT
            "FIBERCPU_LLVM_JIT=generic;FIBERCPU_LLVM_JIT_HOT_THRESHOLD=1;FIBERCPU_LLVM_JIT_WORKERS=0")
        add_test(NAME llvm_block_specialized COMMAND llvm_block_test enabled)
        set_tests_properties(llvm_block_specialized PROPERTIES ENVIRONMENT
            "FIBERCPU_LLVM_JIT=1;FIBERCPU_LLVM_JIT_HOT_THRESHOLD=1;FIBERCPU_LLVM_JIT_WORKERS=0;FIBERCPU_LLVM_FOLD_OPERAND_LOADS=0")
        add_test(NAME llvm_block_folded COMMAND llvm_block_test enabled)
        set_tests_properties(llvm_block_folded PROPERTIES ENVIRONMENT
            "FIBERCPU_LLVM_JIT=1;FIBERCPU_LLVM_JIT_HOT_THRESHOLD=1;FIBERCPU_LLVM_JIT_WORKERS=0;FIBERCPU_LLVM_FOLD_OPERAND_LOADS=1")
        add_test(NAME llvm_block_hot COMMAND llvm_block_test hot)
        set_tests_properties(llvm_block_hot PROPERTIES ENVIRONMENT
            "FIBERCPU_LLVM_JIT=1;FIBERCPU_LLVM_JIT_HOT_THRESHOLD=4;FIBERCPU_LLVM_JIT_WORKERS=0")
        add_test(NAME llvm_block_reuse COMMAND llvm_block_test reuse)
        set_tests_properties(llvm_block_reuse PROPERTIES ENVIRONMENT
            "FIBERCPU_LLVM_JIT=1;FIBERCPU_LLVM_JIT_HOT_THRESHOLD=1;FIBERCPU_LLVM_JIT_WORKERS=0")
        add_test(NAME llvm_block_reuse_generic COMMAND llvm_block_test reuse)
        set_tests_properties(llvm_block_reuse_generic PROPERTIES ENVIRONMENT
            "FIBERCPU_LLVM_JIT=generic;FIBERCPU_LLVM_JIT_HOT_THRESHOLD=1;FIBERCPU_LLVM_JIT_WORKERS=0")
        add_test(NAME llvm_block_budget COMMAND llvm_block_test budget)
        set_tests_properties(llvm_block_budget PROPERTIES ENVIRONMENT
            "FIBERCPU_LLVM_JIT=1;FIBERCPU_LLVM_JIT_HOT_THRESHOLD=1;FIBERCPU_LLVM_JIT_WORKERS=0")
        add_test(NAME llvm_block_packed COMMAND llvm_block_test packed)
        set_tests_properties(llvm_block_packed PROPERTIES ENVIRONMENT
            "FIBERCPU_LLVM_JIT=1;FIBERCPU_LLVM_JIT_HOT_THRESHOLD=1;FIBERCPU_LLVM_JIT_WORKERS=0")
        add_test(NAME llvm_block_async COMMAND llvm_block_test async)
        set_tests_properties(llvm_block_async PROPERTIES ENVIRONMENT
            "FIBERCPU_LLVM_JIT=1;FIBERCPU_LLVM_JIT_HOT_THRESHOLD=1;FIBERCPU_LLVM_JIT_WORKERS=2")
        add_test(NAME llvm_block_async_folded COMMAND llvm_block_test async)
        set_tests_properties(llvm_block_async_folded PROPERTIES ENVIRONMENT
            "FIBERCPU_LLVM_JIT=1;FIBERCPU_LLVM_JIT_HOT_THRESHOLD=1;FIBERCPU_LLVM_JIT_WORKERS=2;FIBERCPU_LLVM_FOLD_OPERAND_LOADS=1")
        foreach(_region_workers 0 2)
            add_test(NAME llvm_page_region_${_region_workers} COMMAND llvm_block_test region)
            set_tests_properties(llvm_page_region_${_region_workers} PROPERTIES ENVIRONMENT
                "FIBERCPU_LLVM_JIT=region;FIBERCPU_LLVM_JIT_HOT_THRESHOLD=1;FIBERCPU_LLVM_JIT_WORKERS=${_region_workers};FIBERCPU_LLVM_FOLD_OPERAND_LOADS=1;FIBERCPU_LINKED_BLOCK_CACHE=0")
        endforeach()
        set(_weighted_test_profile "${CMAKE_CURRENT_BINARY_DIR}/llvm-weighted-block-test.profile")
        add_test(NAME llvm_cpu_run_options COMMAND llvm_block_test options "${_weighted_test_profile}")
        set_tests_properties(llvm_cpu_run_options PROPERTIES FIXTURES_SETUP llvm_weighted_profile
            ENVIRONMENT "FIBERCPU_LLVM_JIT=0;FIBERCPU_LINKED_BLOCK_CACHE=0")
        add_test(NAME llvm_block_weighted_bundle COMMAND fibercpu_llvm_cache --linked
            "${_weighted_test_profile}" "${CMAKE_CURRENT_BINARY_DIR}/llvm-weighted-block-test.linked"
            --top 1 --llvm-pass-pipeline "default<O1>")
        set_tests_properties(llvm_block_weighted_bundle PROPERTIES FIXTURES_REQUIRED llvm_weighted_profile
            PASS_REGULAR_EXPRESSION "Compiled 1 LLVM block objects")
        set(_linked_test_profile "${CMAKE_CURRENT_BINARY_DIR}/llvm-block-test.profile")
        set(_linked_test_bundle "${CMAKE_CURRENT_BINARY_DIR}/llvm-block-test.linked")
        add_test(NAME llvm_block_profile COMMAND llvm_block_test)
        set_tests_properties(llvm_block_profile PROPERTIES FIXTURES_SETUP llvm_block_profile
            ENVIRONMENT "FIBERCPU_LLVM_JIT=profile;FIBERCPU_LLVM_JIT_PROFILE=${_linked_test_profile};FIBERCPU_LLVM_JIT_HOT_THRESHOLD=1")
        add_test(NAME llvm_block_linked_bundle COMMAND fibercpu_llvm_cache --linked "${_linked_test_profile}" "${_linked_test_bundle}")
        set_tests_properties(llvm_block_linked_bundle PROPERTIES FIXTURES_REQUIRED llvm_block_profile)
        set_property(TEST llvm_block_generic llvm_block_specialized llvm_block_hot llvm_block_reuse llvm_block_reuse_generic llvm_block_budget
            llvm_block_packed llvm_block_async
            llvm_block_profile APPEND PROPERTY ENVIRONMENT "FIBERCPU_LINKED_BLOCK_CACHE=0")
    endif()
endif()
