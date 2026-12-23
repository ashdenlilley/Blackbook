using System;
using System.IO;
using System.Threading;

namespace LenovoLegionToolkit.Linux;

/// <summary>
/// What the CPU holds for one voltage plane: a signed offset in 1/1024 V in bits 31:21, and in bit 20 whether a fixed
/// voltage is used instead. The meaning of the other bits is not known for every CPU, so they are carried along unchanged.
/// </summary>
public readonly record struct VoltageSetting(uint Raw)
{
    private const int OffsetShift = 21;
    private const uint OffsetMask = 0xFFE00000;

    public int Millivolts => (int)Math.Round(((int)Raw >> OffsetShift) / 1.024);
    public bool IsFixed => (Raw & (1u << 20)) != 0;

    public VoltageSetting WithOffset(int millivolts) =>
        new((Raw & ~OffsetMask) | ((uint)(int)Math.Round(millivolts * 1.024) << OffsetShift));

    public override string ToString() => IsFixed ? "a fixed voltage" : $"{Millivolts} mV";
}

/// <summary>
/// The overclocking mailbox: a command goes into the register, the answer comes out of it. Intel does not document it;
/// the format is the one used by the "undervolt" package and the kernel's intel_turbo_max_3 driver.
/// </summary>
public sealed class VoltageMailbox(IMsr msr)
{
    private const uint Register = 0x150;
    private const uint ReadVoltage = 0x10;
    private const uint WriteVoltage = 0x11;
    private const ulong Busy = 1UL << 63;

    public VoltageSetting Read(int plane)
    {
        var answer = Execute(plane, ReadVoltage, 0);
        if ((byte)(answer >> 32) is not 0 and var code)
            throw new IOException($"the CPU answers with error 0x{code:X2}");
        if (((answer >> 40) & 7) is not 0 and var answered && answered != (ulong)plane)
            throw new IOException("another program is changing the CPU voltage");

        return new((uint)answer);
    }

    /// <summary>Success means nothing yet: a locked CPU may ignore the request, which only a read shows.</summary>
    public void Write(int plane, VoltageSetting setting) => Execute(plane, WriteVoltage, setting.Raw);

    private ulong Execute(int plane, uint command, uint data)
    {
        msr.Write(Register, Busy | ((ulong)plane << 40) | ((ulong)command << 32) | data);

        for (var attempt = 0; attempt < 10; attempt++)
        {
            var answer = msr.Read(Register);
            if ((answer & Busy) == 0)
                return answer;
            Thread.Sleep(1);
        }

        throw new IOException("the CPU does not answer");
    }
}
