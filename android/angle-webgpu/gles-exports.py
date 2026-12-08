"""Select the GLES entry points accepted by the Android browser transport."""
import argparse
import json
from pathlib import Path
import re
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "graphics"))
from bridge.abi import GLES_FIRST, gles_declarations


POINTER_CALLS = {
    "glBindAttribLocation", "glBufferData", "glBufferSubData", "glDeleteBuffers", "glDeleteFramebuffers",
    "glDeleteRenderbuffers", "glDeleteSamplers", "glDeleteTextures", "glDeleteVertexArrays",
    "glDrawElements", "glDrawElementsInstanced", "glDrawRangeElements",
    "glGenBuffers", "glGenFramebuffers", "glGenRenderbuffers", "glGenSamplers", "glGenTextures", "glGenVertexArrays",
    "glGetActiveAttrib", "glGetActiveUniform", "glGetAttachedShaders", "glGetAttribLocation", "glGetBufferPointerv", "glGetIntegerv", "glGetInternalformativ",
    "glGetProgramInfoLog", "glGetProgramiv", "glGetShaderInfoLog", "glGetShaderiv", "glGetShaderPrecisionFormat",
    "glGetString", "glGetStringi", "glGetUniformLocation", "glGetVertexAttribiv", "glReadPixels", "glShaderSource", "glTexImage2D", "glTexSubImage2D",
    "glMapBufferRange", "glVertexAttribIPointer", "glVertexAttribPointer",
    "glCompressedTexImage2D", "glCompressedTexSubImage2D",
    "glCompressedTexImage3D", "glCompressedTexSubImage3D",
    # Reviewed ES3 staging. Do not export query-result, program-binary
    # or transform-feedback array entry points backed by incomplete WebGPU implementations.
    # Query object names are real frontend state; WebGPU query results
    # remain unimplemented and must not be exposed.
    "glGenQueries", "glDeleteQueries",
    "glGetFloatv", "glTexImage3D", "glTexSubImage3D", "glDrawBuffers",
    "glGetIntegeri_v", "glGetInteger64v", "glGetInteger64i_v", "glGetBufferParameteri64v",
    "glClearBufferiv", "glClearBufferuiv", "glClearBufferfv",
    "glGetUniformIndices", "glGetActiveUniformsiv", "glGetUniformBlockIndex",
    "glGetActiveUniformBlockiv", "glGetActiveUniformBlockName",
    "glFenceSync", "glIsSync", "glDeleteSync", "glClientWaitSync", "glWaitSync", "glGetSynciv",
    "glInvalidateFramebuffer", "glInvalidateSubFramebuffer",
}


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("header", type=Path)
parser.add_argument("output", type=Path)
parser.add_argument("--static-props", type=Path,
                    help="Also emit the opt-in CoreCLR native export list")
options = parser.parse_args()
header, output = options.header, options.output
declarations = gles_declarations(header)
commands = {}
for code, (result, name, arguments) in enumerate(declarations, GLES_FIRST):
    arguments = [] if arguments == "void" else arguments.split(", ")
    scalar = all("*" not in arg and "GLsync" not in arg and "GLuint64" not in arg for arg in arguments)
    uniform_array = re.fullmatch(r"glUniform(?:[1-4][fiu]+|Matrix[2-4](?:x[2-4])?f)v", name)
    if name not in POINTER_CALLS and not uniform_array and (not scalar or "*" in result or result == "GLsync"):
        continue
    commands[code] = [name, "".join("f" if arg.startswith("GLfloat ") else "q" if arg.startswith("GLuint64 ") else "i" for arg in arguments)]

output.write_text("export default " + json.dumps(commands, indent=2) + ";\n")
# Export ANGLE's entry points so the generated module avoids Emscripten's
# identically named WebGL shims.
gl_exports = ["GL_" + entry[0][2:] for entry in commands.values()]
if options.static_props:
    # Keep the exact command surface of the independent ANGLE module. The
    # namespaced GL_* symbols avoid Emscripten's WebGL gl* aliases.
    host_exports = [
        "podish_angle_webgpu_draw", "podish_angle_webgpu_device",
        "podish_angle_webgpu_surface", "podish_angle_webgpu_render_surface",
        "podish_angle_webgpu_release_surface", "podish_angle_webgpu_create_context",
        "podish_angle_webgpu_destroy_context", "podish_angle_webgpu_current",
        "podish_angle_webgpu_image", "podish_angle_webgpu_destroy_image",
        "podish_angle_webgpu_target_image", "podish_angle_webgpu_index_range",
        "podish_angle_webgpu_upload_2d", "wgpuTextureRelease",
    ]
    # Only the exact previously qualified synchronous GL query is left raw.
    # Existing EGL host wrapper contract is unchanged; async ones remain JSPI.
    async_exports = [name for name in gl_exports if name != "GL_GetError"] + [
        "podish_angle_webgpu_draw", "podish_angle_webgpu_device",
        "podish_angle_webgpu_render_surface", "podish_angle_webgpu_index_range",
        "podish_angle_webgpu_upload_2d", "podish_angle_probe_main",
    ]
    lines = ["<Project>", "  <PropertyGroup>",
             "    <AngleStaticAsyncExports>" + ",".join(async_exports) + "</AngleStaticAsyncExports>",
             "  </PropertyGroup>", "  <ItemGroup>"]
    lines += [f'    <EmccExportedFunction Include="_{name}" />'
              for name in host_exports + gl_exports + ["podish_angle_probe_main"]]
    lines += ['    <EmccExportedRuntimeMethod Include="WebGPU" />',
              '    <EmccExportedRuntimeMethod Include="UTF8ToString" />',
              "  </ItemGroup>", "</Project>"]
    options.static_props.write_text("\n".join(lines) + "\n")
print(json.dumps(gl_exports))
