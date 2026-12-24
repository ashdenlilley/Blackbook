# Blackbook on Linux

`blackbook` is a command line tool for the Legion Pro 7i Gen 8 (16IRX8H), with a window on top of it. It uses only mainline kernel drivers and no kernel module of its own. A small [background service](#background-service) can switch the power mode and load saved tuning. It has been tested against a simulated `/sys`, not yet on the laptop itself; [legion-handoff.md](legion-handoff.md) lists what to check there.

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
- `/usr/share/polkit-1/actions/local.blackbook.policy` for the password prompt;
- `/etc/systemd/system/blackbook-service.service`, the [background service](#background-service), and `blackbook-sleep.service`, which tells it about sleep, with links in `multi-user.target.wants` and `sleep.target.wants` next to them.

The service is enabled and started at once. These appear while you use it, and an update keeps them:

- `/etc/blackbook/auto.conf` and `tuning.conf` with your settings, only if you save some;
- `/etc/modules-load.d/blackbook.conf`, only while a CPU voltage is saved;
- `/var/lib/blackbook/` for the crash protection, and `/run/blackbook/` for the state since the boot.

To remove all these files, run `sudo blackbook reset` if you want the normal power settings back, then `sudo /opt/blackbook/uninstall.sh`. Your measurements stay.

## Check the setup

`blackbook doctor` shows what the laptop still needs, one line each: `ok`, `missing` or `not needed`, and what to do. It changes nothing. It exits with 0 when power modes, limits and charging can be used, and with 1 otherwise. A missing NVIDIA driver, `msr` module or `pkexec`, or a kernel lockdown, only affects the features that the line names.

## Window

Open *Blackbook* from the applications menu, or run `/opt/blackbook/blackbook-app`. It follows the dark or light setting of the desktop.

- It runs as you, never as root. Each change, except for variable refresh rate, runs the installed `blackbook` through `pkexec`, which asks for your password and shows the exact command. The password dialog belongs to the desktop; KDE Plasma and GNOME bring their own. In your own local session the system may remember the password for a few minutes. Only commands that change settings can run this way.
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
- `reset` does not change charging or the CPU voltage; that has `cpu-voltage reset`. [Saved tuning](#saved-tuning) comes back at the next start, unless you also run `sudo blackbook tuning off`.
- power-profiles-daemon or TuneD may change the power mode as well.

## Background service

`blackbook-service.service` is a small systemd service that starts at each boot, before anyone logs in, and restarts itself if it ends or hangs. It does two things, both off until you turn them on: [automatic modes](#automatic-modes-for-battery-and-mains) and [saved tuning](#saved-tuning). Without settings it changes nothing.

```bash
blackbook service                                   # does it run, what is saved, was something skipped
journalctl -u blackbook-service                     # what it did
sudo systemctl disable --now blackbook-service      # turn it off; an update respects that
```

- It waits for messages from the kernel and for changes of its settings, and reads nothing in intervals. It uses 30 to 50 MB of memory, most of it program files that Linux can drop when it needs the space.
- It runs as root in a sandbox: no network, no home directories, and only the device files of the CPU registers and the NVIDIA driver. No program can send it commands. The commands and the window change its settings files, which needs root, and it notices at once.
- When it stops or crashes, the hardware stays as it is.

## Automatic modes for battery and mains

```bash
blackbook auto                                      # show the state
sudo blackbook auto on                              # low-power on battery, performance on mains
sudo blackbook auto on battery=balanced mains=max-power
sudo blackbook auto off
```

This is off until you turn it on, here or on the *Power* page of the window. The background service then sets the mode now, at each startup, and when the charger is connected or removed, also while the laptop slept. `max-power` is only used when you name it. Before Linux 6.19, `performance` can be the Extreme mode; where `balanced-performance` exists without `max-power`, that is the default for mains.

- A mode that you choose yourself, with Fn+Q, the window or `blackbook mode`, stays until the charger is really connected or removed, or until the next startup. Sleep alone does not change it.
- `custom` can be used for battery or mains once [limits are saved](#saved-tuning). A `custom` mode that you set yourself is left alone when another mode is due, because the firmware would drop its limits; the log says so.
- The mode follows after 2 seconds without another change, so that a loose plug does not switch it back and forth. It takes 10 seconds when the battery is charging but no adapter is reported, because the battery can be late to notice.
- USB-C power counts as mains, also from a weak charger. If the kernel does not say where the power comes from, the mode is left alone.
- During `blackbook run` a change of the charger still switches the mode. The mode for the new power source then stays when the command ends.
- `sudo blackbook reset` does not turn this off.

### Kubuntu and other power tools

Choose the modes in one place only. On Kubuntu 26.10 that is simple: keep power-profiles-daemon, which Kubuntu installs, choose the modes in Blackbook, and leave the power profile in *System Settings > Power Management* at *Leave unchanged* for AC, battery and low battery, which is the default.

- power-profiles-daemon always starts after Blackbook's service and then sets the profile that it saved. The service notices this and sets its own mode once more. After that power-profiles-daemon only acts when you or a program choose a profile, for example in the battery menu of the panel; that counts as a choice by hand.
- If you set a power profile for AC or battery in KDE as well, KDE sets it at each change of the charger and may win. Blackbook does not turn other tools off; `blackbook doctor` names those that run.
- TuneD's `tuned-ppd`, the default on Fedora's desktops, sets its own profile again when the charger changes. `battery_detection=false` in `/etc/tuned/ppd.conf` stops that.

## Saved tuning

```bash
blackbook tuning                                    # what is saved, and whether it is active
sudo blackbook tuning save                          # everything that is active now; or name limits, gpu, cpu-voltage
sudo blackbook tuning off                           # forget it; or name limits, gpu, cpu-voltage
sudo blackbook tuning load                          # load it now, also after it was skipped
```

Nothing is saved until you do this, here or on the *Startup* page of the window. **Save only values that have proved stable for some days.** The service then loads them at each boot and after sleep. Every value is checked again against what the hardware reports, and read back. A value that is no longer accepted is skipped and logged, never adjusted. A saved file that Blackbook did not write exactly like this is not used at all.

How it works together with the power mode:

1. Limits belong to the `custom` mode. The service sets that mode and the limits together, or neither.
2. With automatic modes, the limits are active whenever `custom` is due: `sudo blackbook auto on mains=custom`. Without `custom` there, saved limits are not used.
3. Without automatic modes, the service sets `custom` with the limits once at each boot.
4. The limits return after sleep if they were active before. If you choose another mode, they stay off until `custom` is due again.
5. GPU and CPU voltage do not depend on the mode.
6. What you change by hand (`limits`, `gpu`, `cpu-voltage`, `reset`) is left alone until the next boot. `tuning save` makes it permanent.

The GPU is never woken for this. If it sleeps, its values are loaded about 2 seconds after a program starts to use it, and checked again, at most every 30 seconds, when another program opens it. So a program may run for a moment without the values. When the driver forgets them while a program keeps the GPU open, nobody reports that, and they return with the next program. A clock cap cannot be read back at all. The CPU voltage is lowered in steps of at most 30 mV.

### After a freeze

If the laptop freezes or loses its power while saved tuning is active, **the next start skips all of it once**, and the start after that loads it again. The automatic modes keep working; `balanced` replaces `custom` meanwhile. `blackbook service`, the window and the log say so. `sudo blackbook tuning load` loads it at once.

- This also covers a freeze hours later that you end with the power button. The service keeps a note on the disk for as long as tuning is active, and removes it at a normal shutdown and before sleep. So an empty battery during sleep is no freeze. A battery that runs empty while you work, or a freeze with another cause, looks the same and costs one start without tuning.
- A freeze while the laptop goes to sleep or wakes up is only noticed once the service has loaded the values again.
- If the service itself crashes, nothing is skipped. If it crashes three times shortly after loading, it stops loading until the next boot.
- If the laptop freezes at every other start, start it without tuning: press Esc while it starts to open the GRUB menu, press `e`, add `blackbook.safe=1` to the end of the line that begins with `linux`, and press Ctrl+X. Then run `sudo blackbook tuning off`.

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
- With [automatic modes](#automatic-modes-for-battery-and-mains), the mode is not set back when the charger was connected or removed meanwhile.
- After a power loss, a crash of the system or a killed helper, nothing restores the mode. Check `blackbook status`.
- `--dry-run` before the `--` shows what would happen. Everything after the `--` belongs to the command.
- The exit code is 1 when Blackbook refuses, 127 when the command is not found and 126 when it cannot be started.

## Variable refresh rate

```bash
blackbook vrr                   # show support, policy and refresh rate
blackbook vrr automatic         # or always, or never
```

This is for the built-in screen in KDE Plasma on Wayland, which Kubuntu uses. Run it without `sudo`; the *Power* page of the window has the same choice and needs no password. It changes only this policy, never the refresh rate, the resolution or another screen, and KWin keeps it after a restart. It is *Adaptive sync* in the display settings of Plasma.

| Policy | When the rate varies |
| --- | --- |
| `never` | Not at all. KWin starts with this for a new screen. |
| `automatic` | Only while the active window is full screen, such as a game or a video. A KWin window rule for *Adaptive sync* can add or exclude an application. |
| `always` | On the desktop too. |

`not supported` means that KWin does not see the capability. It cannot tell whether the screen or its driver is the reason. `blackbook vrr` also says when the screen runs below its highest rate, and which GPU drives it.

### What it does for the battery

**Do not count on longer battery life.** `automatic` saves nothing on an idle desktop, because the desktop is not a full-screen window. Use it for smoother games. `always` can save a little, or nothing, or cost some, and only measuring shows which:

- With every policy, KWin draws nothing while nothing on the screen changes. Variable refresh rate can only save power in the screen and in sending the same picture to it again and again.
- With `always`, an unchanged picture is repeated at the lowest rate that the screen supports instead of 240 times a second. Moving the pointer, an animation or a video raises the rate again. The settings still show 240 Hz.
- When the Intel GPU drives the screen, its Linux driver (as of Linux 7.3) has two power savers of its own for a picture that does not change: panel self refresh, and a lower rate after a second. It turns both off while variable refresh rate is on. If this screen supports one of them, `always` can use more power than `never`.
- When the NVIDIA GPU drives the screen, that GPU has to stay awake. That usually matters far more than the refresh rate, so set the graphics mode to hybrid for battery use. NVIDIA does not document what its driver saves with variable refresh rate.
- The brightness of the backlight is not affected.

To measure it, follow the rules of [Measure battery drain](#measure-battery-drain). Use an idle desktop, do not touch the mouse, and keep 240 Hz. Repeat each policy, alternating:

```bash
blackbook vrr never  && blackbook measure --label "vrr never"  --minutes 15
blackbook vrr always && blackbook measure --label "vrr always" --minutes 15
blackbook compare "vrr never" "vrr always"
```

Keep `always` only if it wins clearly in every pair and the screen does not flicker. Otherwise use `automatic`, or `never` if you play no games.

### Flicker

- The brightness of a screen can change slightly with its rate, which shows as flicker when the rate jumps. The [kernel](https://docs.kernel.org/gpu/drm-kms.html#variable-refresh-properties) and [KWin's developers](https://bugs.kde.org/show_bug.cgi?id=477016) describe this. `always` makes it more likely, because a desktop has no steady rate.
- On [a laptop with the same processor, an RTX 4060 and a 240 Hz screen](https://bugs.kde.org/show_bug.cgi?id=509302), the built-in screen blinked in some full-screen programs with NVIDIA driver 570 until adaptive sync was turned off. KWin's developers blame the driver. Newer drivers may behave differently.
- If the screen flickers or goes black, run `blackbook vrr never`.

## Fans

`status` shows the fan speeds and whether the firmware offers manual control. Blackbook does not change them yet. The driver takes one target speed per fan, not a curve, and [on a Legion Pro 7 Gen 10](https://github.com/Sl-Sanda-Ru/linux-legion) the fans did not return to automatic after a manual speed until the laptop was fully drained of power. Whether the Gen 8 does the same has to be tested first. The power mode still changes how the fans behave.

## Overclock or undervolt the GPU

```bash
sudo blackbook gpu core=150 memory=1000             # overclock
sudo blackbook gpu core=150 max-clock=1800          # undervolt
sudo blackbook gpu reset
```

The values are examples of the syntax, not advice. A change is active for 30 seconds. Type `keep` to keep it; any other answer, closing the terminal or no answer undoes it, and the exit code is then 1. A restart ends it, unless you [save it](#saved-tuning).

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
sudo modprobe msr                 # once after each start, unless a voltage is saved
sudo blackbook cpu-voltage      # offsets and locks; add --json for scripts
sudo blackbook cpu-voltage -30  # core and cache together
sudo blackbook cpu-voltage reset
```

- A new offset is undone after 30 seconds unless you type `keep`. `reset` sets both offsets to 0 at once.
- The lowest offset is -100 mV, and each step can go at most 30 mV lower. Test each step before the next one.
- A restart clears it, and sleep may clear it too, unless you [save it](#saved-tuning). Check with `sudo blackbook cpu-voltage` after waking up.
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

## Time a command

Compares how long the same work takes on Linux and Windows, and how hot the CPU gets. Both systems have the same two commands: `blackbook` on Linux, `llt` in the installation folder on Windows. The app does not have to run.

```bash
blackbook time --label "linux" --prepare "cargo clean" -- cargo build --release --locked
blackbook compare-times "linux" "windows" --file linux.jsonl --file windows.jsonl
```

- `time` runs what follows the `--` 3 times, or `--runs` times, and then shows the median and the spread. The median is not moved by one slow run, such as a first one that still had to load files from the disk.
- `--prepare` runs before each run and is not timed. It goes to a shell: `sh` on Linux, `cmd` on Windows. The command after the `--` runs without a shell; on Windows, start scripts such as `npm` with `cmd /c npm run build`.
- The command runs as you. On Linux `time` refuses to run as root. To use a power mode meanwhile: `blackbook run -- blackbook time --label … -- <command>`.
- The output of the command is read but not shown, because drawing it takes time that differs between terminals. The command gets no input. If a run or a preparation fails, everything stops, the end of its output is shown and nothing is saved.
- The time ends when the command itself ends. A build server that it leaves behind is not waited for.
- Ctrl+C stops the test. Complete runs are kept and marked as partial.
- The CPU temperature is read every 2 seconds. The average and the maximum need a command that takes longer than that, and a short peak in between is missed. `CPU at starts` shows whether each run began equally warm.
- The power source and mode are read at the start and end of each run and every 10 seconds. A change is reported.
- Each test adds one line to `blackbook-times.jsonl` in your home directory, or to `--file`. Copy the files to one system to compare. `compare-times` shows every test that has one of the labels, and warns when the commands, preparations, power sources, power modes or sensors differ.

### Temperature on Windows

`llt` asks the Lenovo firmware for the CPU temperature and the power mode, as the app does. Windows usually only allows that with administrator rights. Without them, both are shown as not available or unknown; the times are still right. To get them, open a terminal with *Run as administrator* and run `llt time` there. **The command that you time then has administrator rights too**, so only do this with a project that you trust.

Windows also has thermal zone counters that need no such rights. They are left out on purpose: they show zones that the firmware defines, not necessarily the CPU.

The two sensors are not the same. Linux reads the [package sensor in the CPU](https://docs.kernel.org/hwmon/coretemp.html); the firmware on Windows reports its own value, and how it is measured and smoothed is not documented. Compare the times first, and only trust a clear difference in temperature, above all in the average.

### A fair comparison

Keep everything the same except the system:

- the same commit, the same lock file and the same compiler version, with the same options. Download the dependencies before the test;
- the same internal disk. NTFS and ext4 or btrfs behave differently with many small files, which is part of the result. Never build on the partition of the other system, on a USB disk, or in WSL;
- plugged in with the original charger, in the same power mode: quiet is `low-power`, balance is `balanced`. The names of the higher modes depend on the kernel, see [Kernel versions](#kernel-versions);
- the same CPU voltage, power limits and room temperature, and the laptop in the same place;
- nothing else running: updates, indexing, cloud sync, browsers. Wait a few minutes after a start, and turn automatic sleep off;
- let the laptop cool down for 10 minutes between tests, until `CPU at starts` begins at the same value.

Antivirus counts on Windows. Microsoft Defender checks files as a build opens them. Test it the way you would really work, and write that in the label. Microsoft recommends a [Dev Drive](https://learn.microsoft.com/en-us/defender-endpoint/microsoft-defender-endpoint-antivirus-performance-mode), where these checks run later, over excluding folders.

An example that is the same on both, with [Rust](https://rustup.rs) installed (on Windows with the Visual Studio build tools):

```bash
rustup toolchain install 1.90.0 --profile minimal
git clone --depth 1 --branch 14.1.1 https://github.com/BurntSushi/ripgrep
cd ripgrep
cargo +1.90.0 fetch --locked
blackbook time --label "linux" --runs 5 --prepare "cargo +1.90.0 clean" -- cargo +1.90.0 build --release --locked
```

On Windows the last line starts with `llt` and has another label. This project builds quickly; your own project tells more, and a build of several minutes shows the heat better. The linker and system libraries still differ, because each system builds a program for itself. A difference smaller than the spread means nothing.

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
