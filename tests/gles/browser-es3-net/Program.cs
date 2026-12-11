using System.Buffers.Binary;
using Podish.Browser;

static void Check(bool condition, string description)
{
    if (!condition) throw new Exception(description);
    Console.WriteLine("PASS " + description);
}
var syncs = new BrowserGlesWire.SyncTokens();
var first = syncs.Add(1, 99);
var other = syncs.Add(2, 99);
Check(first > 0 && other > 0 && first != other, "opaque sync tokens unique across share groups");
Check(syncs.TryResolve(1, (ulong)first, out uint native) && native == 99, "sync resolves in owner group");
Check(!syncs.TryResolve(2, (ulong)first, out _), "foreign group token rejected even with overlapping native ID");
Check(!syncs.TryResolve(1, ((ulong)1 << 32) | (uint)first, out _), "64-bit token not truncated");
Check(!syncs.TryResolve(1, 0, out _), "null token");
syncs.Remove(first);
Check(!syncs.TryResolve(1, (ulong)first, out _), "deleted sync rejected");
var again = syncs.Add(1, 99);
Check(again != first && again != other, "deleted token not reused");
syncs.ReleaseGroup(1);
Check(!syncs.TryResolve(1, (ulong)again, out _) && syncs.TryResolve(2, (ulong)other, out _),
    "last shared context releases only its group");
Check(syncs.Add(3, 0) == 0, "native null does not allocate a guest token");

var payload = BrowserGlesWire.PackNames(["a\0"u8.ToArray(),"long\0"u8.ToArray()], 4096)!;
Check(payload.Length == 23 && payload.AsSpan(0,8).SequenceEqual(new byte[8]), "string indices output reserved");
Check(BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(8)) == 16 &&
    BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(12)) == 18 &&
    payload.AsSpan(16).SequenceEqual("a\0long\0"u8), "string table relative offsets and NUL termination");
Check(BrowserGlesWire.PackNames(["bad"u8.ToArray()], 4096) == null, "unterminated name rejected");
Check(BrowserGlesWire.PackNames(["long\0"u8.ToArray()], 12) == null, "name payload transfer bounded");
Check(BrowserGlesWire.PackNames([], 4096)!.Length == 0, "zero names payload");

Check(BrowserGlesWire.PixelBytes(3,2,2,4,8,5,1,2,4,1) == 260,
    "volume byte span with alignment, row length, skips, image height");
Check(BrowserGlesWire.PixelBytes(2,2,2,4,4,0,0,0,0,0) == 32, "tight volume byte span");
Check(BrowserGlesWire.PixelBytes(0,2,2,4,4,0,0,0,0,0) == 0, "empty volume");
Check(BrowserGlesWire.PixelBytes(2,2,2,4,4,0,-1,0,0,0) < 0, "negative unpack skip rejected");
Check(BrowserGlesWire.PixelBytes(8192,8192,8192,16,8,int.MaxValue,int.MaxValue,int.MaxValue,int.MaxValue,int.MaxValue) < 0,
    "unpack calculation overflow rejected");
Check(BrowserGlesWire.PixelBytes(2160,2400,1,4,1,0,0,0,0,0) == 20736000,
    "wallpaper-size tight RGBA8 upload span");
Check(BrowserGlesWire.PixelBytes(4096,4096,1,4,8,0,0,0,0,0) == 64L * 1024 * 1024,
    "4096 square RGBA8 exactly 64 MiB");
Check(BrowserGlesWire.PixelBytes(4096,4096,1,4,1,4097,0,1,0,0) == 64L * 1024 * 1024 + 16384,
    "extra row length and pixel skip increase the actual upload span");
Check(BrowserGlesWire.PixelBytes(4096,4096,1,4,1,0,1,0,0,0) == 64L * 1024 * 1024 + 16384,
    "skipped row increases the actual upload span");
Check(BrowserGlesWire.PixelBytes(2,2,1,4,8,5,1,1,0,0) == 60,
    "small padded 2D upload span");
Check(BrowserGlesWire.PixelBytes(4096,4096,1,8,8,0,0,0,0,0) == 128L * 1024 * 1024,
    "RGBA16F exceeds the proposed 64 MiB CPU upload bound");
Check(BrowserGlesWire.AstcBytes(0x93b0,4096,4096,1) == 16L * 1024 * 1024, "ASTC 4x4 4096 square");
Check(BrowserGlesWire.AstcBytes(0x93d7,4096,4096,1) == 4L * 1024 * 1024, "sRGB ASTC 8x8 4096 square");
Check(BrowserGlesWire.AstcBytes(0x93b1,14,9,3) == 3*3*3*16, "ASTC 5x4 NPOT array");
Check(BrowserGlesWire.AstcBytes(0x93bd,1,1,1) == 16, "ASTC tiny mip");
Check(BrowserGlesWire.AstcBytes(0x93b0,0,1,1) == 0, "ASTC empty");
Check(BrowserGlesWire.AstcBytes(0x93b0,-1,0,1) < 0, "ASTC negative dimension");
Check(BrowserGlesWire.AstcBytes(0x93b0,int.MaxValue,int.MaxValue,int.MaxValue) < 0, "ASTC overflow");
Check(BrowserGlesWire.AstcBytes(0x9274,4,4,1) < 0, "non ASTC enum");
Console.WriteLine("EXIT 0");
