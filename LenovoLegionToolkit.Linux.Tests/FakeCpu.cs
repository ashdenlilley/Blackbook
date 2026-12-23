using System;
using System.Collections.Generic;
using System.IO;

namespace LenovoLegionToolkit.Linux.Tests;

/// <summary>
/// The registers of a CPU. It takes the mailbox commands apart byte by byte instead of sharing constants with the code
/// under test. Offsets are in the CPU's own unit, 1/1024 V.
/// </summary>
public sealed class FakeCpu : IMsr
{
    private readonly Dictionary<int, int> _planes = new() { [0] = 0, [2] = 0 };
    private byte[] _answer = new byte[8];
    private int _busyReads;

    public Dictionary<uint, ulong> Registers { get; } = new() { [0x10A] = 1 << 23, [0x194] = 0, [0x195] = 0 };

    public bool Exists { get; set; } = true;

    /// <summary>Every mailbox command, as written.</summary>
    public List<ulong> Commands { get; } = [];

    /// <summary>Accepted offsets, as "plane=offset".</summary>
    public List<string> Writes { get; } = [];

    /// <summary>Returns true to swallow a write (plane, offset), or throws to fail it.</summary>
    public Func<int, int, bool> Intercept { get; set; } = (_, _) => false;

    public byte ErrorCode { get; set; }
    public Exception? Failure { get; set; }

    public int Offset(int plane) => _planes[plane] >> 21;
    public int Raw(int plane) => _planes[plane];
    public void Put(int plane, int offset, int lowBits = 0) => _planes[plane] = offset * 2097152 + lowBits;

    public ulong Read(uint register)
    {
        if (Failure is not null)
            throw Failure;
        if (register != 0x150)
            return Registers.TryGetValue(register, out var value) ? value : throw new IOException("Input/output error");

        return _busyReads-- > 0 ? 0x80000000_00000000 : BitConverter.ToUInt64(_answer);
    }

    public void Write(uint register, ulong value)
    {
        if (register != 0x150)
            throw new InvalidOperationException($"Unexpected write to 0x{register:X}");

        Commands.Add(value);
        var command = BitConverter.GetBytes(value);
        if (command[7] != 0x80 || command[6] != 0 || !_planes.ContainsKey(command[5]))
            throw new InvalidOperationException($"Malformed command 0x{value:X}");

        var plane = (int)command[5];
        var data = BitConverter.ToInt32(command);
        switch (command[4])
        {
            case 0x10 when data == 0:
                break;
            case 0x11:
                if (Intercept(plane, data >> 21))
                    break;
                _planes[plane] = data;
                Writes.Add($"{plane}={data >> 21}");
                break;
            default:
                throw new InvalidOperationException($"Malformed command 0x{value:X}");
        }

        _answer = [.. BitConverter.GetBytes(_planes[plane]), ErrorCode, (byte)plane, 0, 0];
        _busyReads = 1;
    }
}
