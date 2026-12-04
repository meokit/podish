export function createAngleWebGpuProbe() {
    const gl = new OffscreenCanvas(16, 16).getContext('webgl', {
        antialias: false,
        premultipliedAlpha: false,
    });
    if (!gl)
        return null;

    const debug = gl.getExtension('WEBGL_debug_renderer_info');
    const renderer = debug ? gl.getParameter(debug.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER);
    if (!/(^|[^\w])ANGLE([^\w]|$)/i.test(renderer) || !/\bWebGPU\b/i.test(renderer)) {
        gl.getExtension('WEBGL_lose_context')?.loseContext();
        return null;
    }

    function compile(type, source) {
        const shader = gl.createShader(type);
        gl.shaderSource(shader, source);
        gl.compileShader(shader);
        if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS))
            throw new Error(gl.getShaderInfoLog(shader));
        return shader;
    }

    const vertex = compile(gl.VERTEX_SHADER, 'attribute vec2 xy; void main() { gl_Position = vec4(xy, 0., 1.); }');
    const fragment = compile(gl.FRAGMENT_SHADER, 'precision mediump float; uniform vec4 color; void main() { gl_FragColor = color; }');
    const program = gl.createProgram();
    gl.attachShader(program, vertex);
    gl.attachShader(program, fragment);
    gl.bindAttribLocation(program, 0, 'xy');
    gl.linkProgram(program);
    gl.deleteShader(vertex);
    gl.deleteShader(fragment);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS))
        throw new Error(gl.getProgramInfoLog(program));

    const color = gl.getUniformLocation(program, 'color');
    const vertices = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, vertices);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, 0, 1]), gl.STATIC_DRAW);
    gl.useProgram(program);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);
    gl.viewport(0, 0, 16, 16);

    function rgba(value) {
        return [value & 255, (value >>> 8) & 255, (value >>> 16) & 255, value >>> 24].map(channel => channel / 255);
    }

    return {
        renderer,
        draw(foreground, background) {
            if (gl.isContextLost())
                throw new Error('ANGLE WebGPU probe lost its context');
            gl.clearColor(...rgba(background));
            gl.clear(gl.COLOR_BUFFER_BIT);
            gl.uniform4f(color, ...rgba(foreground));
            gl.drawArrays(gl.TRIANGLES, 0, 3);
            const pixels = new Uint8Array(8);
            gl.readPixels(8, 8, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, pixels.subarray(0, 4));
            gl.readPixels(0, 15, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, pixels.subarray(4));
            const status = gl.getError();
            if (status !== gl.NO_ERROR)
                throw new Error(`ANGLE WebGPU draw failed (${status})`);
            return pixels;
        },
    };
}
