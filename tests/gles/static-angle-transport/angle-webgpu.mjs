import { dotnet } from '/_framework/dotnet.js';

// Test adapter for the unmodified standalone ANGLE HTML probes. The host
// runtime is the actual opt-in Podish publish, not a second ANGLE instance.
export default async function createAngle() {
    const runtime = await dotnet.create();
    void runtime.runMain();
    return runtime.Module;
}
