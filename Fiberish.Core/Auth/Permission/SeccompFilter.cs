using System.Buffers.Binary;

namespace Fiberish.Auth.Permission;

/// <summary>Immutable, verified classic BPF operating only on Linux seccomp_data.</summary>
internal sealed class SeccompFilter
{
    internal const uint KillProcess = 0x80000000, KillThread = 0, Trap = 0x00030000,
        Errno = 0x00050000, UserNotif = 0x7fc00000, Trace = 0x7ff00000,
        Log = 0x7ffc0000, Allow = 0x7fff0000, ActionMask = 0xffff0000;
    internal const uint AuditArchI386 = 0x40000003, AuditArchAarch64 = 0xc00000b7;
    private readonly record struct Instruction(ushort Code, byte Jt, byte Jf, uint K);
    private readonly Instruction[] _instructions;
    internal SeccompFilter? Previous { get; }
    internal int PathLength { get; }

    private SeccompFilter(Instruction[] instructions, SeccompFilter? previous)
    {
        _instructions = instructions;
        Previous = previous;
        PathLength = instructions.Length + (previous == null ? 0 : previous.PathLength + 4);
    }

    internal static SeccompFilter? Verify(ReadOnlySpan<byte> bytes, SeccompFilter? previous)
    {
        int count = bytes.Length / 8;
        if (bytes.Length % 8 != 0 || count is < 1 or > 4096) return null;
        var instructions = new Instruction[count];
        // Forward-only control flow: propagate definitely initialized scratch slots.
        var incoming = new int[count];
        Array.Fill(incoming, -1);
        incoming[0] = 0;
        for (int i = 0; i < count; i++)
        {
            var raw = bytes.Slice(i * 8, 8);
            var insn = new Instruction(BinaryPrimitives.ReadUInt16LittleEndian(raw), raw[2], raw[3],
                BinaryPrimitives.ReadUInt32LittleEndian(raw[4..]));
            instructions[i] = insn;
            var (code, jt, jf, k) = insn;
            int mask = incoming[i];
            bool IsTarget(uint skip) => skip < (uint)(count - i - 1);
            void Visit(int target)
            {
                if (mask < 0) return;
                incoming[target] = incoming[target] < 0 ? mask : incoming[target] & mask;
            }

            switch (code)
            {
                case 0x06: case 0x16: // RET K/A
                    continue;
                case 0x05: // JA
                    if (!IsTarget(k)) return null;
                    Visit(i + 1 + (int)k);
                    continue;
                case 0x15: case 0x1d: case 0x25: case 0x2d:
                case 0x35: case 0x3d: case 0x45: case 0x4d:
                    if (!IsTarget(jt) || !IsTarget(jf)) return null;
                    Visit(i + 1 + jt);
                    Visit(i + 1 + jf);
                    continue;
                case 0x20: // LD W ABS (seccomp_data)
                    if (k > 60 || (k & 3) != 0) return null;
                    break;
                case 0x60: case 0x61: // LD/LDX MEM
                    if (k >= 16 || (mask >= 0 && (mask & (1 << (int)k)) == 0)) return null;
                    break;
                case 0x02: case 0x03: // ST/STX
                    if (k >= 16) return null;
                    if (mask >= 0) mask |= 1 << (int)k;
                    break;
                case 0x34: case 0x94: // DIV/MOD K
                    if (k == 0) return null;
                    break;
                case 0x64: case 0x74: // LSH/RSH K
                    if (k >= 32) return null;
                    break;
                case 0x00: case 0x01: case 0x80: case 0x81: // IMM/LEN
                case 0x04: case 0x0c: case 0x14: case 0x1c:
                case 0x24: case 0x2c: case 0x3c: case 0x44: case 0x4c:
                case 0x54: case 0x5c: case 0x6c: case 0x7c: case 0x84:
                case 0x9c: case 0xa4: case 0xac: case 0x07: case 0x87:
                    break;
                default:
                    return null; // No packet loads, extensions, or unvalidated operations.
            }
            if (i == count - 1) return null;
            Visit(i + 1);
        }
        return new SeccompFilter(instructions, previous);
    }

    internal byte[] CaptureBytes()
    {
        var bytes = new byte[_instructions.Length * 8];
        for (int i = 0; i < _instructions.Length; i++)
        {
            var insn = _instructions[i];
            var raw = bytes.AsSpan(i * 8, 8);
            BinaryPrimitives.WriteUInt16LittleEndian(raw, insn.Code);
            raw[2] = insn.Jt; raw[3] = insn.Jf;
            BinaryPrimitives.WriteUInt32LittleEndian(raw[4..], insn.K);
        }
        return bytes;
    }

    // Admission proof for the Android strict identity profile. Recognize
    // the entire exact Bionic setresuid/setresgid range policy, not merely
    // a filter count or sample evaluation. Other cBPF programs still execute
    // normally, but cannot certify delegated identity authority.
    internal bool TryGetBoundedIdentityRange(uint architecture, out uint minimum, out uint maximum)
    {
        minimum = maximum = 0;
        if (_instructions.Length == 32 &&
            _instructions[0] == new Instruction(0x20, 0, 0, 4) &&
            _instructions[1] == new Instruction(0x15, 1, 0, architecture) &&
            _instructions[2] == new Instruction(0x06, 0, 0, Trap))
        {
            return architecture switch
            {
                AuditArchAarch64 => MatchIdentityBlock(3, 147, 149, out minimum, out maximum),
                AuditArchI386 => MatchIdentityBlock(3, 208, 210, out minimum, out maximum),
                _ => false
            };
        }

        // Android 13 Bionic generates an AArch64/ARM dual-architecture
        // program even in the arm64-only product. Check both complete arms.
        if (architecture != AuditArchAarch64 || _instructions.Length != 62 ||
            _instructions[0] != new Instruction(0x20, 0, 0, 4) ||
            _instructions[1] != new Instruction(0x15, 2, 0, AuditArchAarch64) ||
            _instructions[2] != new Instruction(0x15, 30, 0, 0x40000028) ||
            _instructions[3] != new Instruction(0x06, 0, 0, Trap))
            return false;
        return MatchIdentityBlock(4, 147, 149, out minimum, out maximum) &&
               MatchIdentityBlock(33, 208, 210, out var armMin, out var armMax) &&
               armMin == minimum && armMax == maximum;
    }

    private bool MatchIdentityBlock(int offset, uint setUid, uint setGid,
        out uint minimum, out uint maximum)
    {
        minimum = _instructions[offset + 3].K;
        uint upperExclusive = _instructions[offset + 4].K;
        maximum = upperExclusive == 0 ? 0 : upperExclusive - 1;
        if (minimum == 0 || maximum < minimum || maximum > int.MaxValue) return false;

        foreach (uint syscall in new[] { setUid, setGid })
        {
            if (_instructions[offset++] != new Instruction(0x20, 0, 0, 0) ||
                _instructions[offset++] != new Instruction(0x15, 0, 12, syscall))
                return false;
            for (uint arg = 0; arg < 3; arg++)
            {
                if (_instructions[offset++] != new Instruction(0x20, 0, 0, 16 + 8 * arg) ||
                    _instructions[offset++] != new Instruction(0x35, 0, 1, minimum) ||
                    _instructions[offset++] != new Instruction(0x35, 0, 1, upperExclusive) ||
                    _instructions[offset++] != new Instruction(0x06, 0, 0, Trap))
                    return false;
            }
        }
        return _instructions[offset] == new Instruction(0x06, 0, 0, Allow);
    }

    internal uint Evaluate(uint number, uint arch, ulong pc, ReadOnlySpan<ulong> args)
    {
        Span<byte> data = stackalloc byte[64];
        data.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(data, number);
        BinaryPrimitives.WriteUInt32LittleEndian(data[4..], arch);
        BinaryPrimitives.WriteUInt64LittleEndian(data[8..], pc);
        for (int i = 0; i < 6; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(data[(16 + 8 * i)..], args[i]);

        uint result = Allow;
        for (SeccompFilter? filter = this; filter != null; filter = filter.Previous)
        {
            uint candidate = filter.Run(data);
            // Unknown actions have KILL_PROCESS semantics, not ALLOW semantics.
            if (Rank(candidate) == 0) candidate = KillProcess;
            if (Rank(candidate) < Rank(result)) result = candidate;
        }
        return result;
    }

    private static int Rank(uint result) => (result & ActionMask) switch
    {
        KillProcess => 0, KillThread => 1, Trap => 2, Errno => 3,
        UserNotif => 4, Trace => 5, Log => 6, Allow => 7, _ => 0
    };

    private uint Run(ReadOnlySpan<byte> data)
    {
        uint a = 0, x = 0;
        Span<uint> scratch = stackalloc uint[16];
        scratch.Clear();
        for (int pc = 0; pc < _instructions.Length; pc++)
        {
            var (code, jt, jf, k) = _instructions[pc];
            uint operand = (code & 8) != 0 ? x : k;
            unchecked
            {
                switch (code)
                {
                    case 0x06: return k;
                    case 0x16: return a;
                    case 0x00: a = k; break;
                    case 0x01: x = k; break;
                    case 0x20: a = BinaryPrimitives.ReadUInt32LittleEndian(data[(int)k..]); break;
                    case 0x60: a = scratch[(int)k]; break;
                    case 0x61: x = scratch[(int)k]; break;
                    case 0x80: a = (uint)data.Length; break;
                    case 0x81: x = (uint)data.Length; break;
                    case 0x02: scratch[(int)k] = a; break;
                    case 0x03: scratch[(int)k] = x; break;
                    case 0x07: x = a; break;
                    case 0x87: a = x; break;
                    case 0x04: case 0x0c: a += operand; break;
                    case 0x14: case 0x1c: a -= operand; break;
                    case 0x24: case 0x2c: a *= operand; break;
                    case 0x34: case 0x3c: if (operand == 0) return 0; a /= operand; break;
                    case 0x94: case 0x9c: if (operand == 0) return 0; a %= operand; break;
                    case 0x44: case 0x4c: a |= operand; break;
                    case 0x54: case 0x5c: a &= operand; break;
                    case 0x64: case 0x6c: a <<= (int)operand; break;
                    case 0x74: case 0x7c: a >>= (int)operand; break;
                    case 0x84: a = 0 - a; break;
                    case 0xa4: case 0xac: a ^= operand; break;
                    case 0x05: pc += (int)k; break;
                    case 0x15: case 0x1d: pc += a == operand ? jt : jf; break;
                    case 0x25: case 0x2d: pc += a > operand ? jt : jf; break;
                    case 0x35: case 0x3d: pc += a >= operand ? jt : jf; break;
                    case 0x45: case 0x4d: pc += (a & operand) != 0 ? jt : jf; break;
                    default: return KillProcess;
                }
            }
        }
        return KillProcess;
    }
}
