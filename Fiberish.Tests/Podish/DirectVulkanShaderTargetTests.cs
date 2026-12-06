#if FIBER_GUEST_AARCH64
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanShaderTargetTests
{
    [Fact]
    public void PinnedValidatorReflectsWideWorkgroupStorageAndSharedCaps()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("ComputeWideShaderFixtures")!);
        int accepted = 0;
        foreach (Match m in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(m.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(w => Convert.ToUInt32(w.Groups[1].Value, 16)).ToArray();
            string name = m.Groups[1].Value;
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            if (name.Contains("unsafe"))
            {
                Assert.Equal(-8, rc);
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            accepted++;
            Assert.Equal(new DirectVulkanComputeWorkgroup(16, 8, 1), shader!.ComputeDomain!.Workgroup);
            Assert.True(shader.ComputeDomain.Allows(2, 1, 1));
            Assert.False(shader.ComputeDomain.Allows(1, 2, 1));
            Assert.Equal(name.Contains("shared") ? 1024u : 0u, shader.SharedBytes);
            Assert.All(shader.Storages, s =>
            {
                Assert.Equal(1024u, s.MinimumBytes);
                Assert.False(s.RobustEligible);
                Assert.Equal(1024u, Assert.Single(s.Accesses).Length);
            });
        }
        Assert.Equal(2, accepted);
    }

    [Fact]
    public void PinnedValidatorAcceptsConstantLoopsAndRejectsUnprovedTerminationOrIndex()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("ComputeBoundedLoopShaderFixtures")!);
        int accepted = 0;
        foreach (Match m in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(m.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(w => Convert.ToUInt32(w.Groups[1].Value, 16)).ToArray();
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            if (m.Groups[1].Value.Contains("unsafe"))
            {
                Assert.Equal(-8, rc);
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            accepted++;
            Assert.True(shader!.ComputeDomain!.Allows(3, 1, 1));
            Assert.Equal(2, shader.Storages.Length);
            Assert.All(shader.ComputeDomain.Arrays, a => Assert.Equal(new DirectVulkanComputeIndex(true, 1, 0), a.Index));
            Assert.True(Assert.Single(Assert.Single(shader.Storages.Where(s => s.Address.Binding == 1)).Accesses).Write);
        }
        Assert.Equal(2, accepted);
    }

    [Fact]
    public void PinnedValidatorReflectsConditionalBufferAccessAndRejectsUnprovedJoins()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("ComputeSelectionShaderFixtures")!);
        foreach (Match m in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(m.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(w => Convert.ToUInt32(w.Groups[1].Value, 16)).ToArray();
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            if (m.Groups[1].Value.Contains("unsafe"))
            {
                Assert.Equal(-8, rc);
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            Assert.True(shader!.ComputeDomain!.Allows(3, 1, 1));
            Assert.Equal(2, shader.Storages.Length);
            Assert.All(shader.ComputeDomain.Arrays, array => Assert.Equal(new DirectVulkanComputeIndex(true, 1, 0), array.Index));
            var output = Assert.Single(shader.Storages.Where(storage => storage.Address.Binding == 1));
            var access = Assert.Single(output.Accesses);
            Assert.True(access.Read && access.Write);
            Assert.Equal(256u, access.Length);
        }
    }

    [Fact]
    public void PinnedValidatorReflectsSharedMemoryAndRejectsUnorderedCommunication()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("WorkgroupReductionShaderFixtures")!);
        var accepted = new Dictionary<string, DirectVulkanShaderValidator.Shader>();
        foreach (Match m in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(m.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(w => Convert.ToUInt32(w.Groups[1].Value, 16)).ToArray();
            string name = m.Groups[1].Value;
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            if (name is not ("workgroup_reduction" or "workgroup_pingpong"))
            {
                Assert.Equal(-8, rc);
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            accepted[name] = shader!;
        }
        Assert.Equal(2, accepted.Count);
        Assert.Equal(32u, accepted["workgroup_reduction"].SharedBytes);
        Assert.True(accepted["workgroup_reduction"].ComputeDomain!.Allows(3, 1, 1));
        Assert.Equal(128u, accepted["workgroup_pingpong"].SharedBytes);
        Assert.True(accepted["workgroup_pingpong"].ComputeDomain!.Allows(2, 2, 1));
    }

    [Fact]
    public void PinnedValidatorReflectsSeparatedStorageImageAccessAndRejectsUnprovedCoordinates()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("StorageImageShaderFixtures")!);
        foreach (Match m in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(m.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(w => Convert.ToUInt32(w.Groups[1].Value, 16)).ToArray();
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            if (m.Groups[1].Value.Contains("unsafe"))
            {
                Assert.Equal(-8, rc);
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            Assert.Empty(shader!.Storages);
            Assert.NotNull(shader.ComputeDomain);
            Assert.True(shader.ComputeDomain!.HasImages);
            Assert.True(shader.ComputeDomain.Allows(2, 2, 1));
            Assert.False(shader.ComputeDomain.Allows(3, 2, 1));
            var images = shader.StorageImages!.OrderBy(i => i.Address.Binding).ToArray();
            Assert.Equal(m.Groups[1].Value.Contains("four") ? 4 : 2, images.Length);
            Assert.Equal(new DirectVulkanShaderValidator.StorageImageRequirement(new(0, 0, 0), true, true, false), images[0]);
            Assert.Equal(new DirectVulkanShaderValidator.StorageImageRequirement(new(0, 1, 0), true, false, true), images[1]);
            if (images.Length == 4)
            {
                Assert.Equal(new DirectVulkanShaderValidator.StorageImageRequirement(new(0, 2, 0), true, true, false), images[2]);
                Assert.Equal(new DirectVulkanShaderValidator.StorageImageRequirement(new(0, 3, 0), true, false, true), images[3]);
            }
        }
    }

    [Fact]
    public void PinnedValidatorReflectsComputeIndexDomainsAndRejectsRacingAccess()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("MultiInvocationShaderFixtures")!);
        var modules = new Dictionary<string, DirectVulkanShaderValidator.Shader>();
        foreach (Match m in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(m.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(w => Convert.ToUInt32(w.Groups[1].Value, 16)).ToArray();
            string name = m.Groups[1].Value;
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            if (name.Contains("unsafe"))
            {
                Assert.Equal(-8, rc);
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            Assert.NotNull(shader!.ComputeDomain);
            Assert.True(shader.ComputeDomain!.Multi);
            Assert.Equal(2, shader.ComputeDomain.Arrays.Length);
            Assert.Equal(2, shader.Storages.Length);
            foreach (var resource in shader.Storages)
            {
                Assert.Equal(256u, resource.MinimumBytes);
                Assert.False(resource.RobustEligible);
                Assert.Equal(256u, Assert.Single(resource.Accesses).Length);
            }
            modules[name] = shader;
        }
        var globalX = modules["compute_global_x"].ComputeDomain!;
        Assert.Equal(new DirectVulkanComputeWorkgroup(8, 1, 1), globalX.Workgroup);
        Assert.True(globalX.Allows(8, 1, 1));
        Assert.False(globalX.Allows(9, 1, 1));
        var local = modules["compute_local_xy"].ComputeDomain!;
        Assert.All(local.Arrays, a => Assert.Equal(new DirectVulkanComputeIndex(false, 1, 4), a.Index));
        Assert.False(local.Allows(2, 1, 1));
        var globalXY = modules["compute_global_xy"].ComputeDomain!;
        Assert.All(globalXY.Arrays, a => Assert.Equal(new DirectVulkanComputeIndex(true, 1, 8), a.Index));
        Assert.True(globalXY.Allows(2, 2, 1));
        Assert.False(globalXY.Allows(3, 1, 1));
    }

    [Fact]
    public void PinnedValidatorReflectsAndMergesVertexTextureStages()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("VertexTextureShaderFixtures")!);
        var modules = new Dictionary<string, DirectVulkanShaderValidator.Shader>();
        foreach (Match m in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(m.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(w => Convert.ToUInt32(w.Groups[1].Value, 16)).ToArray();
            string name = m.Groups[1].Value;
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            if (name.Contains("dynamic"))
            {
                Assert.Equal(-8, rc); // legal SPIR-V, outside the reviewed vertex constant-LOD profile
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            modules[name] = shader!;
        }
        var vertex = modules["vertex_texture_lod_vert"];
        var fragment = modules["vertex_texture_lod_frag"];
        Assert.Equal(1u, Assert.Single(vertex.Samples).Stages);
        Assert.Equal(16u, Assert.Single(fragment.Samples).Stages);
        var merged = Assert.Single(DirectVulkanShaderValidator.MergeSamples(vertex.Samples, fragment.Samples));
        Assert.Equal((1u, 17u), (merged.ViewType, merged.Stages));
        Assert.Equal(new DirectVulkanShaderValidator.DescriptorAddress(0, 3, 0), merged.Image);
        Assert.Null(merged.Sampler);
        merged = Assert.Single(DirectVulkanShaderValidator.MergeSamples(modules["vertex_array_separate_vert"].Samples,
            modules["vertex_array_separate_frag"].Samples));
        Assert.Equal((5u, 17u), (merged.ViewType, merged.Stages));
        Assert.Equal(new DirectVulkanShaderValidator.DescriptorAddress(0, 3, 0), merged.Image);
        Assert.Equal(new DirectVulkanShaderValidator.DescriptorAddress(0, 7, 0), merged.Sampler);
    }

    [Fact]
    public void PinnedValidatorReflectsFullMat4ExtentAndRejectsOtherLayoutProfiles()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("VertexMatrixShaderFixtures")!);
        var shaders = new Dictionary<string, DirectVulkanShaderValidator.Shader>();
        foreach (Match m in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(m.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(w => Convert.ToUInt32(w.Groups[1].Value, 16)).ToArray();
            string name = m.Groups[1].Value;
            var rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            if (name.Contains("row_major"))
            {
                Assert.Equal(-8, rc); // valid SPIR-V, unsupported reviewed resource layout
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            shaders.Add(name, shader!);
            if (name == "vertex_matrix_uniform_vert")
            {
                // Change only MatrixStride in the independent fixture to
                // another legal std140 stride; official validation succeeds
                // but the reviewed mat4 profile must reject it.
                var wideStride = words.ToArray();
                bool found = false;
                for (int i = 5; i < wideStride.Length;)
                {
                    int length = (int)(wideStride[i] >> 16);
                    if ((wideStride[i] & 0xffff) == 72 && length == 5 && wideStride[i+3] == 7)
                    {
                        Assert.Equal(16u, wideStride[i+4]);
                        wideStride[i+4] = 32;
                        found = true;
                    }
                    i += length;
                }
                Assert.True(found);
                Assert.Equal(-8, validator.Check(MemoryMarshal.AsBytes(wideStride.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out _));
            }
        }
        var uniform = Assert.Single(shaders["vertex_matrix_uniform_vert"].Uniforms);
        Assert.Equal(64u, uniform.MinimumBytes);
        Assert.Equal(1u, uniform.Stages);
        Assert.False(uniform.RobustEligible); // no shortened descriptor for a whole matrix load
        Assert.Equal(80u, shaders["vertex_matrix_push_vert"].PushBytes);
        Assert.Equal(0xffff0u, shaders["vertex_matrix_push_vert"].PushMask);
        Assert.Equal(0xf00000u, shaders["vertex_matrix_push_frag"].PushMask);
    }

    [Fact]
    public void PinnedValidatorReflectsNonzeroPushOffsetsAndStaticWords()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("VertexPushShaderFixtures")!);
        var shaders = new Dictionary<string, DirectVulkanShaderValidator.Shader>();
        foreach (Match m in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(m.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(w => Convert.ToUInt32(w.Groups[1].Value, 16)).ToArray();
            Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader));
            shaders.Add(m.Groups[1].Value, shader!);
        }
        Assert.Equal((1u, 0xfu), (shaders["vertex_push_vert"].Stage, shaders["vertex_push_vert"].PushMask));
        Assert.Equal((16u, 0xf00u), (shaders["vertex_push_distinct_frag"].Stage, shaders["vertex_push_distinct_frag"].PushMask));
        Assert.Equal((16u, 0xf0u), (shaders["vertex_push_overlap_frag"].Stage, shaders["vertex_push_overlap_frag"].PushMask));
    }

    [Fact]
    public void PinnedValidatorReflectsVertexUniformAndMergesStageRequirements()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("VertexUniformShaderFixtures")!);
        var shaders = new Dictionary<string, DirectVulkanShaderValidator.Shader>();
        foreach (Match m in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(m.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(w => Convert.ToUInt32(w.Groups[1].Value, 16)).ToArray();
            Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader));
            shaders.Add(m.Groups[1].Value, shader!);
        }
        var vertex = shaders["vertex_uniform_vert"];
        var shared = shaders["vertex_uniform_shared_frag"];
        var separate = shaders["vertex_uniform_separate_frag"];
        Assert.Equal(1u, Assert.Single(vertex.Uniforms).Stages);
        Assert.Equal(16u, Assert.Single(vertex.Uniforms).MinimumBytes);
        Assert.Equal(16u, Assert.Single(shared.Uniforms).Stages);
        var requirement = Assert.Single(DirectVulkanShaderValidator.MergeUniforms(vertex.Uniforms, shared.Uniforms));
        Assert.Equal(17u, requirement.Stages);
        Assert.Equal(32u, requirement.MinimumBytes);
        var distinct = DirectVulkanShaderValidator.MergeUniforms(vertex.Uniforms, separate.Uniforms);
        Assert.Equal(2, distinct.Length);
        Assert.Equal(new[] {1u,16u}, distinct.Select(r=>r.Stages));
        Assert.Single(shared.Samples);
        Assert.Single(separate.Samples);
    }

    [Fact]
    public void SharedUniformMergePreservesLargestArrayCountAndConservativeRobustness()
    {
        var address = new DirectVulkanShaderValidator.DescriptorAddress(3, 7, 1);
        var merged = Assert.Single(DirectVulkanShaderValidator.MergeUniforms(
            [new(address, 2, 64, true, 1)], [new(address, 4, 16, false, 16)]));
        Assert.Equal(4u, merged.DeclaredCount);
        Assert.Equal(64u, merged.MinimumBytes);
        Assert.Equal(17u, merged.Stages);
        Assert.False(merged.RobustEligible);
    }

    [Theory]
    [InlineData("ArraySampleFixtures", 2, 5u)]
    [InlineData("CubeSampleFixtures", 1, 3u)]
    public void PinnedValidatorReflectsTypedSampleViewIdentity(string fixture, int count, uint viewType)
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream(fixture)!);
        var modules = Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};");
        Assert.Equal(count, modules.Count);
        foreach (Match module in modules)
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader));
            var sample = Assert.Single(shader!.Samples);
            Assert.Equal(viewType, sample.ViewType);
            Assert.Equal(new DirectVulkanShaderValidator.DescriptorAddress(0, 3, 0), sample.Image);
            Assert.Equal(module.Groups[1].Value.Contains("separate")
                ? new DirectVulkanShaderValidator.DescriptorAddress(0, 7, 0) : (DirectVulkanShaderValidator.DescriptorAddress?)null, sample.Sampler);
        }
    }

    [Fact]
    public void PinnedValidatorReflectsFragmentInterpolationAndMatchesMonolithicStages()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("InterpolationShaderFixtures")!);
        var modules = Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};");
        Assert.Equal(3, modules.Count);
        var shaders = new Dictionary<string, DirectVulkanShaderValidator.Shader>();
        foreach (Match module in modules)
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader));
            shaders.Add(module.Groups[1].Value, shader!);
        }
        var plain=shaders["interpolation_plain_vert"];
        var decorated=shaders["interpolation_decorated_vert"];
        var fragment=shaders["interpolation_frag"];
        Assert.All(plain.Outputs, value => Assert.Equal(DirectVulkanShaderValidator.Interpolation.Smooth, value.Mode));
        var modes = new[] { DirectVulkanShaderValidator.Interpolation.Flat,
            DirectVulkanShaderValidator.Interpolation.NoPerspective, DirectVulkanShaderValidator.Interpolation.Smooth };
        Assert.Equal(modes, fragment.Inputs.OrderBy(v=>v.Location).Select(v=>v.Mode));
        Assert.Equal(modes, decorated.Outputs.OrderBy(v=>v.Location).Select(v=>v.Mode));
        Assert.True(DirectVulkanShaderValidator.VaryingsCompatible(plain.Outputs, fragment.Inputs));
        Assert.True(DirectVulkanShaderValidator.VaryingsCompatible(decorated.Outputs, fragment.Inputs));
        Assert.False(DirectVulkanShaderValidator.VaryingsCompatible(plain.Outputs,
            [new(0, 2, DirectVulkanShaderValidator.Interpolation.Flat)]));
    }

    [Fact]
    public void PinnedValidatorReflectsExplicitUnitPointSize()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("PrimitiveShaderFixtures")!);
        var modules = Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};");
        Assert.Equal(2, modules.Count);
        foreach (Match module in modules)
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader));
            Assert.Equal(module.Groups[1].Value == "primitive_point_vert", shader!.PointSizeOne);
        }
    }

    [Fact]
    public void PinnedValidatorPreservesAggregateInstanceZeroProofForAttributeShaders()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("InstanceShaderFixtures")!);
        var modules = Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};");
        Assert.Equal(2, modules.Count);
        foreach (Match module in modules)
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader));
            bool bound = module.Groups[1].Value == "instanced_bound_vert";
            Assert.Equal(bound, shader!.RequiresInstanceZero);
            Assert.Equal(bound ? 1 : 3, shader.Inputs.Length);
        }
    }

    [Fact]
    public void PinnedValidatorReflectsAndMatchesTypedSmoothVaryingInterfaces()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("VaryingShaderFixtures")!);
        var modules = Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};");
        Assert.Equal(4, modules.Count);
        var shaders = new Dictionary<string, DirectVulkanShaderValidator.Shader>();
        foreach (Match module in modules)
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader));
            shaders.Add(module.Groups[1].Value, shader!);
        }
        var vertex = shaders["varying_mesh_vert"];
        var color = shaders["varying_color_frag"];
        var texture = shaders["varying_texture_frag"];
        var mismatch = shaders["varying_mismatch_frag"];
        Assert.Equal(new[] { new DirectVulkanShaderValidator.InterfaceVariable(0, 1), new DirectVulkanShaderValidator.InterfaceVariable(1, 3), new DirectVulkanShaderValidator.InterfaceVariable(2, 2), new DirectVulkanShaderValidator.InterfaceVariable(3, 4) },
            vertex.Outputs.OrderBy(i => i.Location));
        Assert.True(DirectVulkanShaderValidator.VaryingsCompatible(vertex.Outputs, color.Inputs));
        Assert.True(DirectVulkanShaderValidator.VaryingsCompatible(vertex.Outputs, texture.Inputs)); // extra producer legal
        Assert.False(DirectVulkanShaderValidator.VaryingsCompatible(vertex.Outputs, mismatch.Inputs));
        Assert.False(DirectVulkanShaderValidator.VaryingsCompatible(vertex.Outputs.Where(i => i.Location != 2).ToArray(), texture.Inputs));
        Assert.True(DirectVulkanShaderValidator.InterfaceFits(vertex.Outputs, 16));
        Assert.False(DirectVulkanShaderValidator.InterfaceFits(vertex.Outputs, 15));
        Assert.Single(texture.Samples);
    }

    [Fact]
    public void PinnedValidatorReflectsAndMergesReadOnlyGraphicsStorageStages()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("GraphicsStorageReadShaderFixtures")!);
        var shaders = new Dictionary<string, DirectVulkanShaderValidator.Shader>();
        foreach (Match module in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u").Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            string fixture = module.Groups[1].Value;
            if (fixture.Contains("unsupported"))
            {
                Assert.Equal(-8, rc);
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            Assert.Equal(2, shader!.Storages.Length);
            Assert.All(shader.Storages, requirement =>
            {
                Assert.Equal(shader.Stage, requirement.Stages);
                Assert.Equal(16u, requirement.MinimumBytes);
                Assert.Equal(new DirectVulkanShaderValidator.StorageAccess(0, 16, true, false), Assert.Single(requirement.Accesses));
            });
            shaders.Add(fixture, shader);
        }
        Assert.Equal(2, shaders.Count);
        var resources = DirectVulkanShaderValidator.MergeStorageReads(shaders["graphics_storage_read_vert"].Storages,
            shaders["graphics_storage_read_frag"].Storages).ToDictionary(r => r.Address);
        Assert.Equal(3, resources.Count);
        Assert.Equal(1u, resources[new(0, 0, 0)].Stages);
        Assert.Equal(17u, resources[new(0, 0, 1)].Stages);
        Assert.Equal(2u, resources[new(0, 0, 1)].DeclaredCount);
        Assert.Equal(16u, resources[new(0, 1, 0)].Stages);
    }

    [Fact]
    public void PinnedValidatorReflectsComputeSamplerAndDistinctStorageWrite()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("ComputeSampledImageShaderFixtures")!);
        int accepted = 0;
        foreach (Match module in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u").Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            if (module.Groups[1].Value.Contains("unsupported"))
            {
                Assert.Equal(-8, rc);
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            Assert.Equal(32u, shader!.Stage);
            if (module.Groups[1].Value.Contains("array_separate"))
            {
                Assert.Equal(new DirectVulkanShaderValidator.SampleRequirement(new(0, 0, 0),
                    new DirectVulkanShaderValidator.DescriptorAddress(0, 2, 0), 5, 32), Assert.Single(shader.Samples));
            }
            else Assert.Equal(new DirectVulkanShaderValidator.SampleRequirement(new(0, 0, 0), null, 1, 32),
                Assert.Single(shader.Samples));
            Assert.Equal(new DirectVulkanShaderValidator.StorageImageRequirement(new(0, 1, 0), true, false, true),
                Assert.Single(shader.StorageImages!));
            Assert.True(shader.ComputeDomain!.Allows(2, 2, 1));
            ++accepted;
        }
        Assert.Equal(2, accepted);
    }

    [Fact]
    public void PinnedValidatorReflectsDepthComparisonSeparatelyFromOrdinarySampling()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("DepthShadowShaderFixtures")!);
        foreach (Match module in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u").Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            if (module.Groups[1].Value.Contains("unsupported"))
            {
                Assert.Equal(-8, rc);
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            if (module.Groups[1].Value.EndsWith("_vert"))
            {
                Assert.Equal(1u, shader!.Stage);
                Assert.Empty(shader.Samples);
                continue;
            }
            Assert.Equal(16u, shader!.Stage);
            bool pcf = module.Groups[1].Value.Contains("pcf");
            uint viewType = module.Groups[1].Value.Contains("array") ? 5u : 1u;
            Assert.Equal(pcf ? 3 : 2, shader.Samples.Length);
            if (pcf) Assert.Contains(new DirectVulkanShaderValidator.SampleRequirement(new(0, 9, 0), null, 1, 16, Compare: true), shader.Samples);
            Assert.Contains(new DirectVulkanShaderValidator.SampleRequirement(new(0, 3, 0), null, viewType, 16, Compare: true), shader.Samples);
            Assert.Contains(new DirectVulkanShaderValidator.SampleRequirement(new(0, 7, 0), null, viewType, 16), shader.Samples);
        }
    }

    [Fact]
    public void PinnedValidatorReflectsScalarSubpassInputAndRejectsUnsupportedIndex()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("InputAttachmentShaderFixtures")!);
        int accepted = 0;
        foreach (Match module in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u").Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            var rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            string fixture = module.Groups[1].Value;
            if (fixture.Contains("unsupported"))
            {
                Assert.Equal(-8, rc);
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            if (fixture.EndsWith("_vert") || fixture == "gbuffer_outputs_frag") Assert.Empty(shader!.InputAttachments!);
            else
            {
                Assert.Equal(16u, shader!.Stage);
                if (fixture == "gbuffer_composite_frag")
                {
                    var expected = new uint[] {3, 7, 1, 5};
                    Assert.Equal(4, shader.InputAttachments!.Length);
                    foreach (var i in Enumerable.Range(0, 4))
                        Assert.Contains(new DirectVulkanShaderValidator.InputAttachmentRequirement(new(0, expected[i], 0), (uint)i), shader.InputAttachments);
                }
                else Assert.Equal(new DirectVulkanShaderValidator.InputAttachmentRequirement(new(0, 3, 0), 0), Assert.Single(shader.InputAttachments!));
                Assert.Empty(shader.Samples);
                Assert.Empty(shader.StorageImages!);
            }
            ++accepted;
        }
        Assert.Equal(4, accepted);
    }

    [Fact]
    public void PinnedValidatorReflectsAllStorageDescriptorElementsAndReadWriteOwnership()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("StorageMinimaShaderFixtures")!);
        int accepted = 0;
        foreach (Match module in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u").Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader));
            bool mixed = module.Groups[1].Value.Contains("mixed");
            int count = mixed ? 55 : int.Parse(module.Groups[1].Value.Split('_').Last());
            Assert.Equal(32u, shader!.Stage);
            Assert.Equal(mixed ? 72 : 0, shader.Uniforms.Length);
            Assert.Equal(count + 1, shader.Storages.Length);
            Assert.Equal(count + 1, shader.Storages.Select(s => s.Address).Distinct().Count());
            Assert.All(shader.Storages, s =>
            {
                Assert.Equal(16u, s.MinimumBytes);
                var access = Assert.Single(s.Accesses);
                Assert.Equal(s.Address.Set == 3, access.Write);
                Assert.Equal(s.Address.Set != 3, access.Read);
                Assert.Equal(16u, access.Length);
            });
            ++accepted;
        }
        Assert.Equal(3, accepted);
    }

    [Fact]
    public void PinnedValidatorReflectsSixteenCombinedOrSeparateSamplerPairs()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("SamplerMinimaShaderFixtures")!);
        int accepted = 0;
        foreach (Match module in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u").Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            string fixture = module.Groups[1].Value;
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader);
            if (fixture.Contains("unsafe"))
            {
                Assert.Equal(-8, rc);
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            bool separate = fixture.Contains("separate"), vertex = fixture.EndsWith("_vert");
            uint stage = vertex ? 1u : 16u;
            bool array = fixture.Contains("array");
            int count = array ? 48 : separate && vertex ? 0 : 16;
            Assert.Equal(count, shader!.Samples.Length);
            Assert.Equal(count, shader.Samples.Select(s => s.Image).Distinct().Count());
            Assert.All(shader.Samples, s =>
            {
                Assert.Equal(stage, s.Stages);
                Assert.Equal(separate, s.Sampler.HasValue);
                Assert.Equal(1u, s.ViewType);
                Assert.Equal(array ? 48u : 1u, s.ImageCount);
            });
            if (array) Assert.Equal(Enumerable.Range(0, 48).Select(i => (uint)i), shader.Samples.Select(s => s.Image.Element).Order());
            if (separate && !vertex) Assert.Equal(16, shader.Samples.Select(s => s.Sampler).Distinct().Count());
            ++accepted;
        }
        Assert.Equal(6, accepted);
    }

    [Fact]
    public void MergedSamplerArrayReflectionKeepsMaximumDeclaredCount()
    {
        var address = new DirectVulkanShaderValidator.DescriptorAddress(0, 3, 1);
        var merged = Assert.Single(DirectVulkanShaderValidator.MergeSamples(
            [new(address, null, 1, 1, 4)], [new(address, null, 1, 16, 48)]));
        Assert.Equal(48u, merged.ImageCount);
        Assert.Equal(17u, merged.Stages);
        Assert.Equal(address, merged.Image);
    }

    [Fact]
    public void PinnedValidatorReflectsEveryUniformElementWithCorrectStage()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("UniformMinimaShaderFixtures")!);
        int accepted = 0;
        foreach (Match module in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u").Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader));
            string fixture = module.Groups[1].Value;
            uint stage = fixture.EndsWith("_vert") ? 1u : fixture.EndsWith("_frag") ? 16u : 32u;
            int count = stage == 32 ? int.Parse(fixture.Split('_').Last()) : 36;
            Assert.Equal(count, shader!.Uniforms.Length);
            Assert.Equal(stage, shader.Stage);
            Assert.Equal(count, shader.Uniforms.Select(u => u.Address).Distinct().Count());
            Assert.All(shader.Uniforms, u =>
            {
                Assert.Equal(stage, u.Stages);
                Assert.Equal(16u, u.MinimumBytes);
                Assert.Equal((uint)(stage == 32 ? count / 3 : count), u.DeclaredCount);
            });
            ++accepted;
        }
        Assert.Equal(5, accepted);
    }

    [Fact]
    public void PinnedValidatorReflectsSixteenStreamsScalarAndSixtyFourVaryingComponents()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("WideVertexShaderFixtures")!);
        var shaders = new Dictionary<string, DirectVulkanShaderValidator.Shader>();
        foreach (Match module in Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};"))
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader));
            shaders.Add(module.Groups[1].Value, shader!);
        }
        Assert.Equal(6, shaders.Count);
        var vertex = shaders["wide_vertex_vert"];
        Assert.Equal(Enumerable.Range(0, 16).Select(i => (uint)i), vertex.Inputs.OrderBy(i => i.Location).Select(i => i.Location));
        Assert.Equal(new uint[] {0, 15}, shaders["sparse_vertex_vert"].Inputs.OrderBy(i => i.Location).Select(i => i.Location));
        Assert.Equal(new DirectVulkanShaderValidator.InterfaceVariable(15, 1),
            Assert.Single(shaders["wide_stride_vert"].Inputs.Where(i => i.Location == 15)));
        var producer = shaders["wide_varyings_vert"].Outputs;
        var consumer = shaders["wide_varyings_frag"].Inputs;
        var expected = Enumerable.Range(0, 16).Select(i => new DirectVulkanShaderValidator.InterfaceVariable((uint)i, 4));
        Assert.Equal(expected, producer.OrderBy(i => i.Location));
        Assert.Equal(expected, consumer.OrderBy(i => i.Location));
        Assert.True(DirectVulkanShaderValidator.VaryingsCompatible(producer, consumer));
        Assert.False(DirectVulkanShaderValidator.VaryingsCompatible(producer.Where(i => i.Location != 15).ToArray(), consumer));
        Assert.True(DirectVulkanShaderValidator.InterfaceFits(consumer, 64));
        Assert.False(DirectVulkanShaderValidator.InterfaceFits(consumer, 63));
        // A sparse high location costs its actual location range, not the count of declared variables.
        Assert.False(DirectVulkanShaderValidator.InterfaceFits([new(15, 4)], 60));
        Assert.True(DirectVulkanShaderValidator.InterfaceFits([new(15, 4)], 64));
    }

    [Fact]
    public void PinnedValidatorReflectsFourTypedVertexInputs()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("MultiVertexShaderFixture")!);
        var words = Regex.Matches(source.ReadToEnd(), @"0x([\da-fA-F]{8})u")
            .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
        Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader));
        Assert.Equal(new uint[] { 2, 3, 4, 2 }, shader!.Inputs.OrderBy(i => i.Location).Select(i => i.Components));
        Assert.Equal(new uint[] { 0, 1, 2, 3 }, shader.Inputs.OrderBy(i => i.Location).Select(i => i.Location));
    }

    [Fact]
    public void PinnedValidatorReflectsMipSamplingWithImplicitExplicitAndGradients()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("MipChainShaderFixtures")!);
        var modules = Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};");
        Assert.Equal(6, modules.Count);
        foreach (Match module in modules)
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false,
                ShaderTarget.Vulkan10, false, out var shader);
            if (module.Groups[1].Value == "mip_offset_frag")
            {
                Assert.Equal(-8, rc); // formally valid but unsupported ConstOffset operand
                Assert.Null(shader);
                continue;
            }
            Assert.Equal(0, rc);
            var sample = Assert.Single(shader!.Samples);
            Assert.Equal(new DirectVulkanShaderValidator.DescriptorAddress(0, 3, 0), sample.Image);
            Assert.Null(sample.Sampler);
        }
    }

    [Fact]
    public void PinnedValidatorReflectsContiguousFragmentOutputs()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("MrtShaderFixtures")!);
        var modules = Regex.Matches(source.ReadToEnd(), @"static const uint32_t mrt_(\d+)_frag\[\] = \{([^}]+)\};");
        Assert.Equal(3, modules.Count);
        foreach (Match module in modules)
        {
            int count = int.Parse(module.Groups[1].Value);
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false,
                ShaderTarget.Vulkan10, false, out var shader);
            if (count > DirectVulkanPhysicalProfile.ColorAttachmentCap) Assert.Equal(-8, rc);
            else
            {
                Assert.Equal(0, rc);
                Assert.Equal((1u << count) - 1, shader!.FragmentOutputMask);
            }
        }
    }

    [Fact]
    public void PinnedValidatorReflectsCombinedAndSeparateSampling()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("SampleTextureShaderFixtures")!);
        var modules = Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};");
        Assert.Equal(2, modules.Count);
        foreach (Match module in modules)
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false,
                ShaderTarget.Vulkan10, false, out var shader));
            Assert.Equal(16u, shader!.Stage);
            var texture = Assert.Single(shader.Samples);
            Assert.Equal(new DirectVulkanShaderValidator.DescriptorAddress(0, 3, 0), texture.Image);
            if (module.Groups[1].Value == "sample_separate_frag")
                Assert.Equal(new DirectVulkanShaderValidator.DescriptorAddress(0, 7, 0), texture.Sampler);
            else Assert.Null(texture.Sampler);
        }
    }

    [Fact]
    public void PinnedValidatorReflectsOnlyStaticallyAccessedArrayElements()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("DescriptorArrayShaderFixtures")!);
        var modules = Regex.Matches(source.ReadToEnd(), @"static const uint32_t descriptor_array_(\d+)\[\] = \{([^}]+)\};");
        Assert.Equal(4, modules.Count);
        foreach (Match module in modules)
        {
            uint count = uint.Parse(module.Groups[1].Value);
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            int rc = validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false,
                ShaderTarget.Vulkan10, false, out var shader);
            if (count > DirectVulkanPhysicalProfile.DescriptorSlotsCap)
            {
                Assert.Equal(-8, rc);
                continue;
            }
            Assert.Equal(0, rc);
            var reads = shader!.Storages.Where(s => s.Address.Set == 0).OrderBy(s => s.Address.Element).ToArray();
            Assert.Equal(new uint[] { 0, count / 2, count - 1 }, reads.Select(x => x.Address.Element));
            Assert.All(reads, r =>
            {
                Assert.Equal(count, r.DeclaredCount);
                Assert.Equal(3u, r.Address.Binding);
                Assert.Equal(new DirectVulkanShaderValidator.StorageAccess(0, 16, true, false), Assert.Single(r.Accesses));
            });
            var output = Assert.Single(shader.Storages.Where(s => s.Address.Set == 1));
            Assert.Equal(new DirectVulkanShaderValidator.StorageAccess(0, 16, false, true), Assert.Single(output.Accesses));
        }
    }

    [Fact]
    public void PinnedValidatorReflectsSeparateFourSetResources()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("FourSetsShaderFixture")!);
        var words = Regex.Matches(source.ReadToEnd(), @"0x([\da-fA-F]{8})u")
            .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
        Assert.Equal(0, validator!.Check(MemoryMarshal.AsBytes(words.AsSpan()), false, false, false, ShaderTarget.Vulkan10, false, out var shader));
        Assert.NotNull(shader);
        Assert.Equal(new[] { new DirectVulkanShaderValidator.DescriptorAddress(0, 3, 0), new(1, 3, 0) },
            shader!.Uniforms.Select(x => x.Address).OrderBy(x => x.Set));
        var storage = shader.Storages.OrderBy(x => x.Address.Set).ToArray();
        Assert.Equal(new[] { new DirectVulkanShaderValidator.DescriptorAddress(2, 7, 0), new(3, 7, 0) }, storage.Select(x => x.Address));
        Assert.Equal(new DirectVulkanShaderValidator.StorageAccess(0, 16, true, false), Assert.Single(storage[0].Accesses));
        Assert.Equal(new DirectVulkanShaderValidator.StorageAccess(0, 16, false, true), Assert.Single(storage[1].Accesses));
    }

    [Fact]
    public void PinnedValidatorReflectsExact16BitResourceIntervals()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("Storage16ShaderFixture")!);
        var words = Regex.Matches(source.ReadToEnd(), @"0x([\da-fA-F]{8})u")
            .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
        var bytes = MemoryMarshal.AsBytes(words.AsSpan());
        Assert.Equal(-8, validator!.Check(bytes, false, false, true, ShaderTarget.Vulkan10, false, out _));
        Assert.Equal(0, validator.Check(bytes, false, false, true, ShaderTarget.Vulkan10, false, out var shader, storage16: true));
        Assert.NotNull(shader);
        Assert.Single(shader!.Storages);
        Assert.Equal(18u, shader!.Storages[0].MinimumBytes);
        Assert.False(shader.Storages[0].RobustEligible);
        Assert.Equal(new DirectVulkanShaderValidator.StorageAccess[] {
            new(0, 8, true, false), new(8, 8, false, true), new(16, 2, false, true)
        }, shader.Storages[0].Accesses);
    }

    [Fact]
    public void PinnedValidatorNegotiatesRelaxedLayoutAndReflectsMembers()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("RelaxedLayoutShaderFixtures")!);
        var modules = Regex.Matches(source.ReadToEnd(), @"static const uint32_t (\w+)\[\] = \{([^}]+)\};");
        Assert.Equal(2, modules.Count);
        foreach (Match module in modules)
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            var bytes = MemoryMarshal.AsBytes(words.AsSpan());
            Assert.Equal(-3, validator!.Check(bytes, false, false, true, ShaderTarget.Vulkan10, false, out _));
            Assert.Equal(0, validator.Check(bytes, false, false, true, ShaderTarget.Vulkan10, false, out var shader, relaxedLayout: true));
            Assert.Equal(0, validator.Check(bytes, false, false, true, ShaderTarget.Vulkan11, false, out _));
            if (module.Groups[1].Value == "relaxed_compute")
            {
                Assert.Equal(32u, shader!.Storages[0].MinimumBytes);
                Assert.False(shader.Storages[0].RobustEligible);
                Assert.Equal(new DirectVulkanShaderValidator.StorageAccess[] {
                    new(0, 4, true, false), new(4, 12, true, false), new(20, 12, false, true)
                }, shader.Storages[0].Accesses);
            }
            else
            {
                Assert.Equal(16u, shader!.Uniforms[0].MinimumBytes);
                Assert.False(shader.Uniforms[0].RobustEligible);
                Assert.Equal(16u, shader.PushBytes);
            }
        }
    }

    [Fact]
    public void PinnedValidatorGatesDrawParameterBuiltins()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("DrawParametersShaderFixture")!);
        var words = Regex.Matches(source.ReadToEnd(), @"0x([\da-fA-F]{8})u")
            .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
        var bytes = MemoryMarshal.AsBytes(words.AsSpan());
        Assert.Equal(-8, validator!.Check(bytes, true, false, false, ShaderTarget.Vulkan10, false, out _));
        Assert.Equal(0, validator.Check(bytes, true, false, false, ShaderTarget.Vulkan10, false, out var shader, drawParameters: true));
        Assert.True(shader!.Multiview);
        Assert.False(shader.RequiresInstanceZero);
    }

    [Fact]
    public void PinnedValidatorGatesNativeLayerAndViewportOutput()
    {
        string? path = Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment);
        if (string.IsNullOrEmpty(path)) return;
        using var validator = DirectVulkanShaderValidator.TryLoad(path, NullLogger.Instance);
        Assert.NotNull(validator);
        using var source = new StreamReader(typeof(DirectVulkanShaderTargetTests).Assembly.GetManifestResourceStream("LayerShaderFixture")!);
        var words = Regex.Matches(source.ReadToEnd(), @"0x([\da-fA-F]{8})u")
            .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
        var bytes = MemoryMarshal.AsBytes(words.AsSpan());
        Assert.Equal(-8, validator!.Check(bytes, false, false, false, ShaderTarget.Vulkan10, false, out _));
        Assert.Equal(0, validator.Check(bytes, false, false, false, ShaderTarget.Vulkan10, false, out var shader, shaderViewportIndexLayer: true));
        Assert.Equal(3u, shader!.LayerIndex);
        Assert.True(shader.WritesViewportIndex);
    }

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
        Assert.Equal(5, modules.Count);
        foreach (Match module in modules)
        {
            var words = Regex.Matches(module.Groups[2].Value, @"0x([\da-fA-F]{8})u")
                .Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
            var bytes = MemoryMarshal.AsBytes(words.AsSpan());
            bool subgroup = module.Groups[1].Value.StartsWith("subgroup_", StringComparison.Ordinal);
            Assert.Equal(-8, validator!.Check(bytes, false, false, true, ShaderTarget.Vulkan10, true, out _));
            Assert.Equal(subgroup ? -8 : 0, validator.Check(bytes, false, false, false, ShaderTarget.Vulkan11, false, out _));
            Assert.Equal(0, validator.Check(bytes, false, false, false, ShaderTarget.Vulkan11, true, out var shader));
            Assert.NotNull(shader);
            Assert.Single(shader!.Storages);
            Assert.Equal(2u, shader!.Storages[0].Address.Binding);
            if (module.Groups[1].Value == "subgroup_basic_compute")
                Assert.Equal(new DirectVulkanShaderValidator.StorageAccess[] {
                    new(0, 16, true, true), new(16, 16, false, true)
                }, shader.Storages[0].Accesses);
        }
    }
}
#endif
