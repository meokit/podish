#if FIBER_GUEST_AARCH64
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanShaderTargetTests
{
    // Explicitly opt in to the pinned trusted host validator, just like
    // production. The standard registry/policy tests need no host dependency.
    [Fact]
    public void PinnedValidatorNegotiatesCore11TargetsAndComputeElect()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("Core11ShaderFixtures")!);
        string fixtures = source.ReadToEnd();
        var modules = Regex.Matches(fixtures, @"static const uint32_t (\w+)\[\] = \{([^}]+)\};");
        Assert.Equal(4, modules.Count);
        foreach (Match module in modules)
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            var bytes = MemoryMarshal.AsBytes(words.AsSpan());
            bool subgroup = module.Groups[1].Value == "subgroup_elect_compute";
            Assert.Equal(-8, validator!.Check(bytes, false, false, true, ShaderTarget.Vulkan10, true, out _));
            Assert.Equal(subgroup ? -8 : 0, validator.Check(bytes, false, false, false, ShaderTarget.Vulkan11, false, out _));
            Assert.Equal(0, validator.Check(bytes, false, false, false, ShaderTarget.Vulkan11, true, out var shader));
            Assert.NotNull(shader?.Storage);
            Assert.Equal(2u, shader!.Storage!.Binding);
        }
    }
}
#endif
