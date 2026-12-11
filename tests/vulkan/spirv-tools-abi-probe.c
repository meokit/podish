// Host-only check of the C callback ABI consumed by DirectVulkanShaderValidator.
// Compile against the pinned Khronos SPIRV-Tools headers; not part of generation.
#include <spirv-tools/libspirv.h>
#include <stddef.h>
#include <stdio.h>
_Static_assert(sizeof(spv_parsed_operand_t) == 20, "operand LP64");
_Static_assert(offsetof(spv_parsed_operand_t, offset) == 0, "operand offset");
_Static_assert(offsetof(spv_parsed_operand_t, num_words) == 2, "operand words");
_Static_assert(offsetof(spv_parsed_operand_t, type) == 4, "operand type");
_Static_assert(sizeof(spv_parsed_instruction_t) == 40, "instruction LP64");
_Static_assert(offsetof(spv_parsed_instruction_t, words) == 0, "instruction words");
_Static_assert(offsetof(spv_parsed_instruction_t, num_words) == 8, "instruction size");
_Static_assert(offsetof(spv_parsed_instruction_t, opcode) == 10, "instruction opcode");
_Static_assert(offsetof(spv_parsed_instruction_t, type_id) == 16, "instruction type ID");
_Static_assert(offsetof(spv_parsed_instruction_t, result_id) == 20, "instruction result ID");
_Static_assert(offsetof(spv_parsed_instruction_t, operands) == 24, "instruction operand pointer");
_Static_assert(offsetof(spv_parsed_instruction_t, num_operands) == 32, "instruction operand count");
_Static_assert(SPV_OPERAND_TYPE_ID == 1, "ID operand");
_Static_assert(SPV_ENV_VULKAN_1_0 == 1, "target env");
_Static_assert(SPV_SUCCESS == 0 && SPV_UNSUPPORTED == 1 && SPV_ERROR_OUT_OF_MEMORY == -2 &&
                   SPV_ERROR_INVALID_BINARY == -4,
               "SPIRV-Tools result ABI");
int main(void) {
    puts("PASS: pinned libspirv.h LP64 callback layouts and enums");
}
