using System.Collections.Generic;

namespace LenovoLegionToolkit.Linux.App;

/// <summary>What the window knows about the laptop. It only reads, as the user; every change is a command.</summary>
public class Backend
{
    private readonly Sysfs _sysfs;

    public Backend() : this(new Sysfs()) { }

    protected Backend(Sysfs sysfs) => _sysfs = sysfs;

    /// <summary>Why nothing can be changed, or null.</summary>
    public virtual string? ChangesUnavailable => Elevated.Unavailable;

    /// <summary>Runs every few seconds, so it must not open the GPU, which would then never sleep.</summary>
    public virtual Status ReadStatus() => Status.Read(_sysfs, openGpu: null);

    public ServiceState ReadService() => ServiceState.Read(_sysfs);

    public AutoState ReadAuto() => AutoMode.Read(_sysfs);

    public virtual IReadOnlyList<Check> ReadChecks() => Doctor.Read(_sysfs);

    /// <summary>In a process of its own, because one that has opened the GPU keeps it awake until it ends.</summary>
    public virtual CommandRun ReadFullStatus() => CommandRun.Start(Elevated.Read(["status", "--json"]), isTrial: false);

    /// <summary>Safe in this process: it opens neither the GPU nor its driver library.</summary>
    public virtual GpuUsers ReadGpuUsers() => GpuUsers.Read(_sysfs);

    public virtual VrrReading ReadVrr() => new Vrr().Read(_sysfs);

    /// <summary>For settings that belong to the user's own session, and so need no password.</summary>
    public virtual CommandRun ChangeAsUser(IReadOnlyList<string> args) => CommandRun.Start(Elevated.Read(args), isTrial: false);

    public virtual CommandRun Change(IReadOnlyList<string> args, bool isTrial) => CommandRun.Start(Elevated.Change(args), isTrial);
}
