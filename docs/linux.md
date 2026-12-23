# Blackbook on Linux

`blackbook` is a command line tool for the Legion Pro 7i Gen 8 (16IRX8H), with a window on top of it. It uses only mainline kernel drivers: no kernel module and no daemon. It has been tested against a simulated `/sys`, not yet on the laptop itself; [legion-handoff.md](legion-handoff.md) lists what to check there.

## Install

Download the `blackbook-linux-…` artifact from the *Blackbook Linux* workflow, unzip it, then:

```bash
tar -xzf blackbook-linux-*.tar.gz
cd blackbook-linux-*/
sudo ./install.sh
```

Run the same steps again to update. It needs 64-bit Linux on x86_64 and installs no packages; it says so when `pkexec`, which the window needs, is missing. These files are added:

- `/opt/blackbook/` with both programs, owned by root;
- `/usr/local/bin/blackbook`, a link to the command line tool;
- `/usr/local/share/applications/blackbook.desktop` for the applications menu;
- `/usr/share/polkit-1/actions/local.blackbook.policy` for the password prompt.

To remove exactly these files, run `sudo blackbook reset` if you want the normal power settings back, then `sudo /opt/blackbook/uninstall.sh`. Your measurements stay.

## Check the setup

`blackbook doctor` shows what the laptop still needs, one line each: `ok`, `missing` or `not needed`, and what to do. It changes nothing. It exits with 0 when power modes, limits and charging can be used, and with 1 otherwise. A missing NVIDIA driver, `msr` module or `pkexec`, or a kernel lockdown, only affects the features that the line names.

## Window

Open *Blackbook* from the applications menu, or run `/opt/blackbook/blackbook-app`. It follows the dark or light setting of the desktop.

- It runs as you, never as root. Each change runs the installed `blackbook` through `pkexec`, which asks for your password and shows the exact command. In your own local session the system may remember the password for a few minutes. Only commands that change settings can run this way.
- It shows values that were read back from the laptop. A value that you moved but did not apply is marked *Not applied*.
- GPU and CPU voltage changes are tried for 30 seconds. Unless you choose *Keep*, they are undone, also when the window closes or crashes.
- The status is read every 3 seconds, but not while minimised. The GPU is read only when you open its page, ask for it or change it, so that it can sleep. The list of programs that use it is read without waking it. Reading the CPU voltage needs your password.

## Command line

```bash
blackbook status            # add --json for scripts
sudo blackbook mode custom
blackbook run -- make -j32  # performance mode while the command runs
sudo blackbook limits ppt_pl1_spl=<value> ppt_pl2_sppt=<value>
sudo blackbook conservation on
sudo blackbook reset        # firmware default limits, then balanced, then GPU defaults
```

Add `--dry-run` to see what a command would change. `status` lists the values your firmware accepts, and says so when the kernel does not expose something.

- Limits can only be changed in the `custom` mode. The firmware drops them when you switch to another mode.
- Every requested limit is checked before the first write. If a write fails or does not read back, the previous values are restored.
- Limits are printed as the driver reports them; the kernel does not document their unit.
- `reset` does not change charging or the CPU voltage; that has `cpu-voltage reset`.
- power-profiles-daemon or TuneD may change the power mode as well.

## A power mode for one command

```bash
blackbook run -- cargo build --release
blackbook run --mode max-power -- make -j32
```

This sets the `performance` mode, or the one you name, runs the command and sets the previous mode again. `max-power` is only used when you name it.

- Start it without `sudo`; it refuses to run as root. The command runs as you, in the same terminal and folder, and its exit code is passed on. Only the installed `/opt/blackbook/blackbook` runs as root, through `sudo`, or through `pkexec` when there is no terminal. It is refused when anyone but root could replace it.
- The password is needed once, at the start. A small root helper then waits and restores the mode when the command ends or fails, when `blackbook` is killed, or when the terminal closes. If `blackbook` itself is killed with `kill -9`, the command may go on in the restored mode.
- If the mode cannot be set, the command does not run. If it is already set, the command just runs and nothing is restored.
- If something else changed the mode meanwhile, such as Fn+Q, it is left alone.
- It refuses to leave the `custom` mode, because the firmware would drop your limits. Choose another mode first, or add `--mode custom`.
- When two of these overlap, the first one to start restores the mode when it ends, also while the other still runs.
- After a power loss, a crash of the system or a killed helper, nothing restores the mode. Check `blackbook status`.
- `--dry-run` before the `--` shows what would happen. Everything after the `--` belongs to the command.
- The exit code is 1 when Blackbook refuses, 127 when the command is not found and 126 when it cannot be started.

## Fans

`status` shows the fan speeds and whether the firmware offers manual control. Blackbook does not change them yet. The driver takes one target speed per fan, not a curve, and [on a Legion Pro 7 Gen 10](https://github.com/Sl-Sanda-Ru/linux-legion) the fans did not return to automatic after a manual speed until the laptop was fully drained of power. Whether the Gen 8 does the same has to be tested first. The power mode still changes how the fans behave.

## Overclock or undervolt the GPU

```bash
sudo blackbook gpu core=150 memory=1000             # overclock
sudo blackbook gpu core=150 max-clock=1800          # undervolt
sudo blackbook gpu reset
```

The values are examples of the syntax, not advice. A change is active for 30 seconds. Type `keep` to keep it; any other answer, closing the terminal or no answer undoes it, and the exit code is then 1. Nothing is saved or applied at startup.

- `core` and `memory` are offsets in MHz to the clocks the GPU would choose itself. The driver reports the allowed range; `status` shows it.
- `memory` counts double: `memory=1000` raises the memory clock by about 500 MHz, because the driver counts the transfer rate. That is the experience of users of other tools; NVIDIA does not document it.
- `max-clock` caps the core clock at one of the clocks the driver supports; `off` removes the cap. Linux has no direct voltage control. With a positive `core` offset, each clock runs at the voltage of a lower one, and the cap keeps the GPU away from the high clocks where that is unstable.
- The driver cannot report the cap. `blackbook` remembers the last one it set until the next boot and shows it as unconfirmed. Undo goes back to that cap, or to no cap if there is none. A cap set by another tool, such as `nvidia-smi -lgc`, is unknown: undo and `reset` do not bring it back.
- The driver forgets all of this at a restart, and possibly earlier: when no program uses the GPU, it may unload its state unless `nvidia-persistenced` runs.
- `status` does not wake a sleeping GPU. The `gpu` commands and `reset` do.

## See what keeps the GPU awake

```bash
sudo blackbook gpu users            # add --json for scripts
```

It lists the programs that have the NVIDIA GPU open, and says whether the GPU sleeps, without waking it. The GPU page of the window shows the same list. It changes nothing.

- Without `sudo` it cannot look into programs of other users. It then says how many it could not check.
- `NVIDIA driver (nvidia0)` is used by 3D, CUDA and tools such as `nvidia-smi`; `display (card1)` and `rendering (renderD129)` by the desktop and by apps that draw with this GPU.
- Having the GPU open is not proof that it is kept awake. The driver can let an idle GPU sleep while programs have it open; this is its default on laptops with this generation of GPU.
- Programs that have only `nvidiactl`, `nvidia-uvm` or `nvidia-modeset` open are named separately. These files belong to the driver, not to the GPU; in the source of driver 580, opening `nvidiactl` or `nvidia-uvm` does not hold the GPU awake.
- A display on a port that is wired to the NVIDIA GPU can keep it awake without any program. A connected display is listed as the driver saw it last.
- It refuses when there is more than one NVIDIA GPU, because telling them apart would wake them.

### GPU never sleeps

When `power/control` is `on`, Linux may never let the GPU sleep. That is the kernel's default for PCI devices until something sets it to `auto`. Blackbook does not change it. First check for your distribution's NVIDIA package: Ubuntu's `nvidia-kernel-common-…` already contains this rule. Otherwise create `/etc/udev/rules.d/80-nvidia-pm.rules` with the rule from [NVIDIA's documentation](https://download.nvidia.com/XFree86/Linux-x86_64/575.64/README/dynamicpowermanagement.html), then restart:

```
ACTION=="bind", SUBSYSTEM=="pci", ATTR{vendor}=="0x10de", ATTR{class}=="0x03[0-9]*", TEST=="power/control", ATTR{power/control}="auto"
```

If the driver option `NVreg_DynamicPowerManagement` is reported as 0, look for it in `/etc/modprobe.d/` and remove it, so that the driver uses its default again. A power tool such as TLP may also set `power/control`.

## Lower the CPU voltage

This lowers heat and power use, if the BIOS allows it. It works only on the i9-13900HX.

> **An offset that is too low can freeze the laptop and lose unsaved work.** Save everything first. Errors can also appear hours after the 30 seconds, under a light load as well, and can silently damage data. If anything crashes, go back to a higher offset.

```bash
sudo modprobe msr                 # once after each start
sudo blackbook cpu-voltage      # offsets and locks; add --json for scripts
sudo blackbook cpu-voltage -30  # core and cache together
sudo blackbook cpu-voltage reset
```

- A new offset is undone after 30 seconds unless you type `keep`. `reset` sets both offsets to 0 at once.
- The lowest offset is -100 mV, and each step can go at most 30 mV lower. Test each step before the next one.
- Nothing is saved or applied at startup, and a restart clears it. Sleep may clear it too: other tools set it again after each suspend or hibernation. Check with `sudo blackbook cpu-voltage` after waking up.
- It names the overclocking lock, undervolt protection, kernel lockdown (usually from Secure Boot), `msr.allow_writes=off` and a missing `msr` module. `unknown` does not mean unlocked. If an offset does not read back, the previous one is restored.
- Intel does not document these CPU registers completely. The kernel logs a warning and marks itself as tainted when a program writes to them, which is expected; showing the offsets does this too, also with `--dry-run`.
- Core and cache share one supply that follows the higher request, so both get the same offset. The offset applies to the whole CPU. The separate cache of the efficiency cores is left alone, which may limit the effect.
- Do not run another undervolting tool at the same time.

## Measure battery drain

The same two commands exist on both systems: `blackbook` on Linux, `llt` in the installation folder on Windows. They need no root, and on Windows the app does not have to run.

```bash
blackbook measure --label "linux balanced" --minutes 15
blackbook compare "linux balanced" "windows balanced" --file linux.jsonl --file windows.jsonl
```

Each run adds one line to `blackbook-measurements.jsonl` in your home directory, or to `--file`. The format is the same on both systems, so copy the files to one of them to compare. `compare` shows every run that has one of the labels.

For a fair comparison, keep everything the same except the one thing you compare:

- the same screen brightness, refresh rate, keyboard light, Wi-Fi and Bluetooth, and nothing plugged in;
- the same workload, such as an idle desktop or the same local video, started before the measurement;
- the same graphics mode: a discrete GPU that stays awake hides every other difference;
- a similar charge range, such as 80% to 60%; `compare` shows the range of each run;
- unplugged for a few minutes before the start, with automatic sleep and screen-off disabled.

Repeat each run at least twice. A difference smaller than that between two equal runs means nothing.

How to read the result:

- The battery is read every 10 seconds. Unusable or zero readings and time asleep are counted and left out, never filled in. A clock that jumps forward looks like sleep and is left out as well.
- `Capacity check` is the average drain according to the remaining capacity. `DISAGREES` means it is more than 10% off: do not trust that run. `not possible` means the capacity is not reported or changed too little; measure for longer.
- `Would last` is the full capacity that the battery reports now, not its design capacity, divided by the average drain.
- Connecting AC ends the run without a result. Ctrl+C keeps what was measured and marks the run as partial.

## Limits of the GPU

`limits` also covers `gpu_nv_ctgp` (configurable total graphics power), `gpu_nv_ppab` (dynamic boost), `gpu_nv_bpl` (base power limit), `gpu_nv_cpu_boost` (GPU to CPU dynamic boost), `gpu_nv_ac_offset` (total processing power offset on AC), `gpu_temp` and `cpu_temp` (thermal limits), as far as the firmware offers them. `dgpu_enable` and `gpu_mode` are left out on purpose: they are switches, not limits, and `dgpu_enable` can take the GPU away from the running system.

## Kernel versions

| Feature | Driver | Linux |
| --- | --- | --- |
| Power modes | [`lenovo-wmi-gamezone`](https://docs.kernel.org/wmi/devices/lenovo-wmi-gamezone.html) | 6.17 |
| Limits `ppt_pl1_spl`, `ppt_pl2_sppt`, `ppt_pl3_fppt` | [`lenovo-wmi-other`](https://docs.kernel.org/wmi/devices/lenovo-wmi-other.html) | 6.17 |
| Fan speeds | `lenovo-wmi-other` | 7.0 |
| More `ppt_*` limits, `cpu_temp`, `gpu_temp` and `gpu_nv_*` | `lenovo-wmi-other` | 7.2 |
| Conservation mode | `ideapad_laptop` (`conservation_mode`) | 4.14 |
| Charge types `Standard`, `Long_Life` | `ideapad_laptop` ([`charge_types`](https://github.com/torvalds/linux/blob/master/Documentation/ABI/testing/sysfs-class-power)) | 6.17 |
| Charge type `Fast`, where the firmware supports it | `ideapad_laptop` | 6.19 |

Use Linux 6.19 or newer if you can. On 6.17 and 6.18, laptops whose firmware has an Extreme mode show it as `performance` and the normal performance mode as `balanced-performance`; from 6.19 they are `max-power` and `performance`.

GPU tuning needs the NVIDIA driver with its `libnvidia-ml` library, version 555 or newer for the offsets. Prefer 570 or newer: users report that older ones always read an offset back as 0, and then a change is refused.

The distribution must also enable the drivers (`CONFIG_LENOVO_WMI_GAMEZONE`, `CONFIG_LENOVO_WMI_TUNING`, `CONFIG_IDEAPAD_LAPTOP`).
