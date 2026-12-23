using System;
using System.Buffers.Binary;
using System.IO;

namespace LenovoLegionToolkit.Linux;

/// <summary>Registers of the first CPU. Both methods throw <see cref="IOException"/> when the CPU rejects the access.</summary>
public interface IMsr
{
    bool Exists { get; }
    ulong Read(uint register);
    void Write(uint register, ulong value);
}

/// <summary>The kernel's msr driver: the file offset is the register number, and each access is 8 bytes.</summary>
public sealed class MsrDevice(string path) : IMsr
{
    public bool Exists => File.Exists(path);

    public ulong Read(uint register)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        return RandomAccess.Read(file, bytes, register) == bytes.Length
            ? BinaryPrimitives.ReadUInt64LittleEndian(bytes)
            : throw new IOException("the register read was cut short");
    }

    public void Write(uint register, ulong value)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        RandomAccess.Write(file, bytes, register);
    }
}

public partial class Sysfs
{
    /// <summary>One CPU is enough: the voltage offsets are shared by the whole package.</summary>
    public virtual IMsr Msr => new MsrDevice(Path.Combine(root, "dev/cpu/0/msr"));
}
