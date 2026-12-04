"""Select the GLES entry points accepted by the Android browser transport."""
import json
from pathlib import Path
import re
import sys


POINTER_CALLS = {
    "glBufferData", "glBufferSubData", "glDeleteBuffers", "glDeleteFramebuffers",
    "glDeleteTextures", "glDeleteVertexArrays", "glGenBuffers", "glGenFramebuffers",
    "glGenTextures", "glGenVertexArrays", "glGetAttribLocation", "glGetIntegerv",
    "glGetProgramInfoLog", "glGetProgramiv", "glGetShaderInfoLog", "glGetShaderiv",
    "glGetString", "glGetUniformLocation", "glShaderSource", "glVertexAttribPointer",
}


header, output = map(Path, sys.argv[1:])
declarations = re.findall(r"^GL_APICALL (.+?)\s*GL_APIENTRY (gl\w+) \(([^\n]*)\);",
                          header.read_text(), re.M)
assert len(declarations) == 246
commands = {}
for code, (result, name, arguments) in enumerate(declarations, 64):
    arguments = [] if arguments == "void" else arguments.split(", ")
    scalar = all("*" not in arg and "GLsync" not in arg and "GLuint64" not in arg for arg in arguments)
    if name not in POINTER_CALLS and (not scalar or "*" in result or result == "GLsync"):
        continue
    commands[code] = [name, "".join("f" if arg.startswith("GLfloat ") else "i" for arg in arguments)]

output.write_text("export default " + json.dumps(commands, indent=2) + ";\n")
# Export ANGLE's entry points so the generated module avoids Emscripten's
# identically named WebGL shims.
print(json.dumps(["GL_" + entry[0][2:] for entry in commands.values()]))
