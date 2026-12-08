"""Select the GLES entry points accepted by the Android browser transport."""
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


header, output = map(Path, sys.argv[1:])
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
print(json.dumps(["GL_" + entry[0][2:] for entry in commands.values()]))
