using System.Text;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class ExternalImageShaderTests
{
    private const string Extension = "#extension GL_OES_EGL_image_external : require";
    private const string Precision = """
        #ifdef GL_FRAGMENT_PRECISION_HIGH
        precision highp float;
        #else
        precision mediump float;
        #endif
        """;

    [Fact]
    public void Rewrite_PreservesFragmentPrecisionConditional()
    {
        var source = Encoding.UTF8.GetBytes($$"""
            {{Extension}}
            {{Precision}}
            varying vec2 v_texcoord;
            uniform samplerExternalOES texture0;
            void main() { gl_FragColor = texture2D(texture0, v_texcoord); }
            """);

        Assert.True(ExternalImageShader.TryRewrite(source, out var rewritten, out var uniforms));
        Assert.Equal(new[] { "texture0" }, uniforms);
        Assert.NotNull(rewritten);
        Assert.Equal(source.Length, rewritten.Length);
        var text = Encoding.UTF8.GetString(rewritten);
        Assert.Contains(Precision, text);
        Assert.Contains("uniform lowp sampler2D", text);
        Assert.DoesNotContain(Extension, text);
        Assert.DoesNotContain("samplerExternalOES", text);
    }

    [Fact]
    public void Rewrite_PreservesIndependentSamplerPrecisionDefaults()
    {
        var source = Encoding.UTF8.GetBytes(Extension + "\n" + """
            precision highp sampler2D;
            precision /* keep */ mediump samplerExternalOES;
            uniform samplerExternalOES first;
            uniform lowp samplerExternalOES explicitValue;
            precision highp samplerExternalOES;
            uniform samplerExternalOES second;
            uniform sampler2D ordinary;
            """);

        Assert.True(ExternalImageShader.TryRewrite(source, out var rewritten, out var uniforms));
        var text = Encoding.UTF8.GetString(rewritten!);
        Assert.Equal(source.Length, rewritten!.Length);
        Assert.Contains("precision highp sampler2D;", text);
        Assert.Contains("/* keep */", text);
        Assert.Contains("uniform mediump sampler2D", text);
        Assert.Contains("uniform lowp sampler2D", text);
        Assert.Contains("uniform highp sampler2D", text);
        Assert.Contains("uniform sampler2D ordinary;", text);
        Assert.DoesNotContain("samplerExternalOES", text);
        Assert.Equal(new[] { "explicitValue", "first", "second" }, uniforms!.Order());
    }

    [Fact]
    public void Rewrite_UsesExternalDefaultWhenSampler2DDefaultDiffers()
    {
        var source = Encoding.UTF8.GetBytes(Extension + "\nprecision highp sampler2D;\nuniform samplerExternalOES image;");
        Assert.True(ExternalImageShader.TryRewrite(source, out var rewritten, out _));
        Assert.Contains("uniform lowp sampler2D", Encoding.UTF8.GetString(rewritten!));
    }

    [Theory]
    [InlineData("precision mediump samplerExternalOES")]
    [InlineData("void f() { precision mediump samplerExternalOES; }")]
    public void Rewrite_RejectsUnsupportedExternalPrecision(string declaration)
    {
        var source = Encoding.UTF8.GetBytes(Extension + "\n" + declaration + "\nuniform samplerExternalOES image;");
        Assert.False(ExternalImageShader.TryRewrite(source, out _, out _));
    }

    [Theory]
    [InlineData("uniform samplerExternalOES branch_texture;")]
    [InlineData("#define samplerExternalOES sampler2D")]
    public void Rewrite_LeavesBranchesThatCanAffectUniformsAlone(string branch)
    {
        var source = Encoding.UTF8.GetBytes(Extension + "\n" +
            Precision.Replace("#else\n", "#else\n" + branch + "\n", StringComparison.Ordinal) +
            "\nuniform samplerExternalOES texture0;");

        Assert.False(ExternalImageShader.TryRewrite(source, out var rewritten, out var uniforms));
        Assert.Null(rewritten);
        Assert.Null(uniforms);
    }
}
