using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.VFS;
using static Podish.Core.Graphics.GlesOp;
using static Podish.Core.Graphics.GlToken;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class AngleDevice
{
    private const uint FramebufferTarget = GL_FRAMEBUFFER, RenderbufferTarget = GL_RENDERBUFFER, ColorAttachment = GL_COLOR_ATTACHMENT0;
    private const uint DrawFramebuffer = GL_DRAW_FRAMEBUFFER, DrawFramebufferBinding = GL_FRAMEBUFFER_BINDING;
    private const uint TextureObject = GL_TEXTURE;
    private Session? _managedOwner;

    private readonly record struct ImageAttachment(uint Type, uint Name, KmsEglOutput.TextureBo Buffer,
        ImageTexture? Texture = null);

    private sealed class ManagedFramebufferState(KmsEglOutput output) : ExternalProgramState, IDisposable
    {
        internal readonly Dictionary<uint, KmsEglOutput.TextureBo> Renderbuffers = [];
        internal readonly Dictionary<uint, ImageAttachment> Framebuffers = [];
        internal readonly Dictionary<uint, uint> TextureAttachments = [];
        internal readonly Dictionary<uint, ImageTexture> Textures = [];
        internal readonly Dictionary<uint, uint> TextureUnits = [];
        internal readonly Dictionary<uint, ExternalTexture> ExternalTextures = [];
        internal readonly Dictionary<uint, uint> ExternalTextureUnits = [];
        internal readonly ExternalTexture DefaultExternalTexture = new();
        internal uint EmptyExternalTexture;

        public void Dispose()
        {
            var external = ExternalTextures.Values.Append(DefaultExternalTexture);
            output.ReleaseImageSamplers(Textures.Values.Select(texture => texture.Sampler)
                .Concat(external.Select(texture => texture.Sampler).Where(sampler => sampler != 0)).ToArray());
            foreach (var texture in Textures.Values) texture.Buffer.Release();
            foreach (var texture in external) texture.Buffer?.Release();
            foreach (var image in Renderbuffers.Values) image.Release();
            foreach (var attachment in Framebuffers.Values) attachment.Buffer.Release();
        }

        internal void Detach(uint framebuffer)
        {
            if (Framebuffers.Remove(framebuffer, out var attachment)) attachment.Buffer.Release();
        }

        internal void RemoveRenderbuffer(uint name)
        {
            if (Renderbuffers.Remove(name, out var image)) image.Release();
        }

        internal void RemoveTexture(uint name)
        {
            if (!Textures.Remove(name, out var texture)) return;
            output.DeleteImageSampler(texture.Sampler);
            texture.Buffer.Release();
        }
    }

    internal DrmScanoutBuffer? AllocateTextureBo(uint width, uint height, uint format) =>
        _kms?.AllocateTexture(width, height, format);

    private int ImportImage(Session session, FiberTask task, GlesArgs args)
    {
        if (session != _managedOwner) return -EGL_BAD_MATCH;
        if (session.Images.Count >= MaxObjects) return -EGL_BAD_ALLOC;
        var file = task.Process.Syscalls.GetFD((int)args[0], task);
        if (DrmCardInode.GetGpuPrimeBuffer(file, args[1], args[2], args[3], args[4])
                is not KmsEglOutput.TextureBo buffer || buffer.Owner != _kms)
            return -EGL_BAD_PARAMETER;
        var id = session.NextId++;
        buffer.Retain();
        session.Images.Add(id, buffer);
        return (int)id;
    }

    private static int DestroyImage(Session session, uint image)
    {
        if (!session.Images.Remove(image, out var buffer)) return -EGL_BAD_PARAMETER;
        buffer.Release();
        return 0;
    }

    private int BindImageRenderbuffer(Session session, FiberTask task, uint target, uint image)
    {
        if (!session.Bindings.TryGetValue(task, out var binding) || !Bind(session, binding))
            return 0;
        var context = session.Contexts[binding.Context];
        if (target != RenderbufferTarget) return Flag(context, InvalidEnum);
        if (context.Managed is not { } state || !session.Images.TryGetValue(image, out var buffer))
            return Flag(context, InvalidValue);

        var name = (uint)GetInteger(GL_RENDERBUFFER_BINDING);
        if (name == 0 || state.Framebuffers.Values.Any(item => item.Type == RenderbufferTarget && item.Name == name))
            return Flag(context, InvalidOperation);
        buffer.Retain();
        state.RemoveRenderbuffer(name);
        state.Renderbuffers.Add(name, buffer);
        return 0;
    }

    private bool DispatchManagedGl(Context context, uint op, GlesArgs a, GuestMemory guest, out int value)
    {
        var state = context.Managed!;
        value = 0;
        switch (op)
        {
            case GlBindSampler:
                if (!_kms!.OwnsSampler(a[1])) return false;
                value = Flag(context, InvalidOperation);
                return true;
            case GlIsSampler:
                return _kms!.OwnsSampler(a[0]);
            case GlSamplerParameterf or GlSamplerParameterfv or GlSamplerParameteri or GlSamplerParameteriv or
                 GlGetSamplerParameterfv or GlGetSamplerParameteriv:
                if (!_kms!.OwnsSampler(a[0])) return false;
                value = Flag(context, InvalidOperation);
                return true;
            case GlDeleteSamplers:
                var names = guest.Input(a.Pointer(1), Count(a[0], 4))!;
                var samplers = MemoryMarshal.Cast<byte, uint>(names.AsSpan(0, (int)a[0] * 4));
                for (var i = 0; i < samplers.Length; i++)
                    if (_kms!.OwnsSampler(samplers[i])) samplers[i] = 0;
                fixed (uint* ptr = samplers)
                    ((delegate* unmanaged[Cdecl]<int, uint*, void>)Gl("glDeleteSamplers"))(samplers.Length, ptr);
                return true;
            case GlFinish:
            case GlFlush:
                if (state.Framebuffers.TryGetValue((uint)GetInteger(GL_FRAMEBUFFER_BINDING), out var target))
                    target.Buffer.Submit();
                return false;
            case GlFramebufferRenderbuffer:
                if (a[1] != ColorAttachment || a[2] != RenderbufferTarget)
                    return false;
                var framebuffer = GuestFramebuffer(context, a[0]);
                if (framebuffer == 0) return false;
                if (!state.Renderbuffers.TryGetValue(a[3], out var image))
                    return UpdateFramebufferAttachment(context, op, a, guest, framebuffer, out value);
                SetImageAttachment(state, framebuffer, new ImageAttachment(RenderbufferTarget, a[3], image), a[0]);
                return true;
            case GlFramebufferTexture2D:
                if (a[2] == TextureExternal)
                {
                    value = Flag(context, InvalidEnum);
                    return true;
                }
                if (state.ExternalTextures.ContainsKey(a[3]) || (a[3] != 0 && a[3] == state.EmptyExternalTexture))
                {
                    value = Flag(context, InvalidOperation);
                    return true;
                }
                if (_kms!.OwnsTexture(a[3]))
                {
                    value = Flag(context, InvalidOperation);
                    return true;
                }
                if (state.Textures.TryGetValue(a[3], out var texture))
                {
                    if (a[1] != ColorAttachment || a[2] != Texture2D || a[4] != 0)
                    {
                        value = Flag(context, InvalidOperation);
                        return true;
                    }
                    var framebufferName = GuestFramebuffer(context, a[0]);
                    if (framebufferName == 0)
                    {
                        value = Flag(context, InvalidOperation);
                        return true;
                    }
                    SetImageAttachment(state, framebufferName,
                        new ImageAttachment(TextureObject, a[3], texture.Buffer, texture), a[0]);
                    return true;
                }
                if (a[1] == ColorAttachment)
                    return UpdateFramebufferAttachment(context, op, a, guest, GuestFramebuffer(context, a[0]), out value);
                return false;
            case GlFramebufferTextureLayer:
                if (_kms!.OwnsTexture(a[2]) || state.ExternalTextures.ContainsKey(a[2]))
                {
                    value = Flag(context, InvalidOperation);
                    return true;
                }
                if (a[1] == ColorAttachment)
                    return UpdateFramebufferAttachment(context, op, a, guest, GuestFramebuffer(context, a[0]), out value);
                return false;
            case GlDeleteFramebuffers:
                value = DispatchGl(context, op, a, guest);
                foreach (uint name in MemoryMarshal.Cast<byte, uint>(guest.Input(a.Pointer(1), Count(a[0], 4))))
                {
                    state.Detach(name);
                    state.TextureAttachments.Remove(name);
                }
                return true;
            case GlDeleteRenderbuffers:
                var currentFramebuffer = (uint)GetInteger(GL_FRAMEBUFFER_BINDING);
                foreach (uint name in MemoryMarshal.Cast<byte, uint>(guest.Input(a.Pointer(1), Count(a[0], 4))))
                {
                    if (state.Framebuffers.TryGetValue(currentFramebuffer, out var entry) &&
                        entry.Type == RenderbufferTarget && entry.Name == name)
                    {
                        AttachTexture(0);
                        state.Detach(currentFramebuffer);
                    }
                    state.RemoveRenderbuffer(name);
                }
                return false;
            case GlGetFramebufferAttachmentParameteriv:
                if (a[1] != ColorAttachment ||
                    !state.Framebuffers.TryGetValue(GuestFramebuffer(context, a[0]), out var attachment))
                    return false;
                uint result;
                switch (a[2])
                {
                    case GL_FRAMEBUFFER_ATTACHMENT_OBJECT_TYPE: result = attachment.Type; break;
                    case GL_FRAMEBUFFER_ATTACHMENT_OBJECT_NAME: result = attachment.Name; break;
                    case GL_FRAMEBUFFER_ATTACHMENT_TEXTURE_LEVEL or GL_FRAMEBUFFER_ATTACHMENT_TEXTURE_CUBE_MAP_FACE when attachment.Type == TextureObject: result = 0; break;
                    default: return false;
                }
                guest.Write(a.Pointer(3), MemoryMarshal.AsBytes(new ReadOnlySpan<uint>(in result)));
                return true;
            case GlGetRenderbufferParameteriv:
                if (a[0] != RenderbufferTarget ||
                    !state.Renderbuffers.TryGetValue((uint)GetInteger(GL_RENDERBUFFER_BINDING), out var renderbuffer))
                    return false;
                var parameter = a[1] switch
                {
                    GL_RENDERBUFFER_WIDTH => renderbuffer.Width, GL_RENDERBUFFER_HEIGHT => renderbuffer.Height, GL_RENDERBUFFER_INTERNAL_FORMAT => (uint)GL_RGBA8,
                    GL_RENDERBUFFER_RED_SIZE or GL_RENDERBUFFER_GREEN_SIZE or GL_RENDERBUFFER_BLUE_SIZE or GL_RENDERBUFFER_ALPHA_SIZE => 8u,
                    _ => 0u,
                };
                guest.Write(a.Pointer(2), MemoryMarshal.AsBytes(new ReadOnlySpan<uint>(in parameter)));
                return true;
            case GlRenderbufferStorage:
                if (a[0] != RenderbufferTarget) return false;
                var renderbufferName = (uint)GetInteger(GL_RENDERBUFFER_BINDING);
                if (state.Framebuffers.Values.Any(item => item.Type == RenderbufferTarget && item.Name == renderbufferName))
                {
                    value = Flag(context, InvalidOperation);
                    return true;
                }
                state.RemoveRenderbuffer(renderbufferName);
                return false;
            default:
                return DispatchExternalProgramGl(context, op, a, guest, out value) ||
                       DispatchExternalTextureGl(context, op, a, guest, out value) ||
                       DispatchImageTextureGl(context, op, a, guest, out value);
        }
    }

    private uint GuestFramebuffer(Context context, uint target) => target switch
    {
        FramebufferTarget => (uint)GetInteger(DrawFramebufferBinding),
        DrawFramebuffer when context.Version >= 3 => (uint)GetInteger(DrawFramebufferBinding),
        ReadFramebuffer when context.Version >= 3 => (uint)GetInteger(ReadFramebufferBinding),
        _ => 0,
    };

    private void SetImageAttachment(ManagedFramebufferState state, uint framebuffer, ImageAttachment attachment,
        uint target = DrawFramebuffer)
    {
        attachment.Buffer.Retain();
        AttachTexture(attachment.Buffer.Texture, target);
        state.Detach(framebuffer);
        state.TextureAttachments.Remove(framebuffer);
        state.Framebuffers.Add(framebuffer, attachment);
    }

    private bool UpdateFramebufferAttachment(Context context, uint op, GlesArgs args, GuestMemory guest,
        uint framebuffer, out int value)
    {
        value = 0;
        if (framebuffer == 0) return false;

        value = DispatchGl(context, op, args, guest);
        var query = (delegate* unmanaged[Cdecl]<uint, uint, uint, int*, void>)Gl("glGetFramebufferAttachmentParameteriv");
        int type = 0, name = 0, level = 0;
        query(args[0], ColorAttachment, GL_FRAMEBUFFER_ATTACHMENT_OBJECT_TYPE, &type);
        if (type == TextureObject) query(args[0], ColorAttachment, GL_FRAMEBUFFER_ATTACHMENT_OBJECT_NAME, &name);
        var state = context.Managed!;
        if (state.Framebuffers.TryGetValue(framebuffer, out var before) && (uint)name == before.Buffer.Texture)
            return true;

        state.Detach(framebuffer);
        state.TextureAttachments.Remove(framebuffer);
        if (op != GlFramebufferTextureLayer && type == TextureObject && name != 0 && !_kms!.OwnsTexture((uint)name))
        {
            query(args[0], ColorAttachment, GL_FRAMEBUFFER_ATTACHMENT_TEXTURE_LEVEL, &level);
            if (level == 0) state.TextureAttachments[framebuffer] = (uint)name;
        }
        return true;
    }

    private void AttachTexture(uint texture, uint target = DrawFramebuffer) =>
        ((delegate* unmanaged[Cdecl]<uint, uint, uint, uint, int, void>)Gl("glFramebufferTexture2D"))
        (target, ColorAttachment, GL_TEXTURE_2D, texture, 0);
}
