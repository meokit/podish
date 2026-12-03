set(_i386_source_dir "${CMAKE_CURRENT_SOURCE_DIR}/src/i386")
set(_instruction_catalog "${_i386_source_dir}/instruction_catalog.json")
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
        list(APPEND _catalog_inputs "${_i386_source_dir}/${source}")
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
                      "${CMAKE_CURRENT_BINARY_DIR}/generated/block_cache_operations.inc"
                      "${CMAKE_CURRENT_BINARY_DIR}/generated/block_cache_op_ids.h"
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
if(_i386_static_specialization)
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
        "${CMAKE_CURRENT_SOURCE_DIR}/../scripts/scalar_modrm.py" "${_i386_source_dir}/decoder_lut.h"
        "${_i386_source_dir}/decoder.h"
        "${_catalog_options}" ${_catalog_inputs} ${_catalog_fusion_input} ${_modrm_plan_input} ${_static_operand_inputs}
    VERBATIM)
add_custom_target(fibercpu_instruction_catalog DEPENDS ${_catalog_products})

# Fingerprint the semantic catalog independently of host addresses/compiler ABI.
set(INSTRUCTION_CATALOG_INPUTS
    instruction_spec.h instruction_kernel_spec.h instruction_catalog.json instruction_variants.cpp instruction_variants.h
    specialization.h ${_catalog_fragments})
set(INSTRUCTION_CATALOG_FINGERPRINT "")
foreach(input IN LISTS INSTRUCTION_CATALOG_INPUTS)
    set(path "${_i386_source_dir}/${input}")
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
