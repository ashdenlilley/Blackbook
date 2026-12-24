# Handoff: finishing Blackbook on the Legion

For whoever continues this on the laptop itself. Nothing in `LenovoLegionToolkit.Linux*` has run on a Legion yet: everything was tested against a simulated `/sys`, GPU and CPU. How to use it is in [linux.md](linux.md).

## Ground rules

- The branch is `master` of `https://github.com/ashdenlilley/Blackbook`. Pull requests go to this fork only, never to the original project.
- Save open work before every tuning step, and start in the balanced mode.
- **Do not write `fan*_target`, by hand or in code, before the fan test below is agreed with the owner.** On a Legion Pro 7 Gen 10, [another project](https://github.com/Sl-Sanda-Ru/linux-legion) reports that the fans never return to automatic after one manual speed, that writing 0 stops them, and that a new power mode, sleep or restart does not help. Its way out: shut down, unplug the charger, hold the power button for 30 seconds, start again. Whether the Gen 8 does the same is unknown.
- Never write `dgpu_enable` or `gpu_mode` of `lenovo-wmi-other`.
- **Saved tuning stays off until steps 3, 5 and 6 have passed**: no `blackbook tuning save` before that. The rest of the background service is safe to use from the start.
- Refuse rather than guess: a value goes to the hardware only inside a range that the hardware reports, and is read back.

## Build and test

```bash
dotnet test LenovoLegionToolkit.Linux.Tests -c Release   # also needs no Legion
./packaging/linux/package.sh 0.0.1 && sudo build/linux/blackbook-linux-0.0.1/install.sh
```

The projects target .NET 9. With only a newer SDK, set `DOTNET_ROLL_FORWARD=Major` for the tests.

## Steps that need the laptop, in this order

1. **Read only.** Save `blackbook doctor`, `blackbook status --json` and `sudo blackbook cpu-voltage --json`. The last one needs `sudo modprobe msr`. Check the model (16IRX8H is assumed), which limits and fans appear, and whether the numbers match what the BIOS or Windows shows.
2. **Power mode.** Switch through all modes, in the window and in the terminal. Check that the power button light follows, and that `blackbook reset` ends in balanced. Then try `blackbook run -- sleep 5`, also with Ctrl+C and by closing the terminal.
3. **Limits.** In custom, lower `ppt_pl1_spl` by one step. Check that it reads back and that a load respects it. This also shows whether the unit is watts.
4. **Charging.** Turn conservation on and off.
5. **GPU.** With a program running on the NVIDIA GPU, try `sudo blackbook gpu core=15`, once without an answer and once with `keep`. Check with `nvidia-smi` that the clock really moves: some drivers accept an offset without using it. Find out whether kept values survive the GPU falling asleep. Then close everything that uses the GPU, wait a minute and run `sudo blackbook gpu users` twice: it should say asleep both times. If it does not sleep, note what it lists, with and without an external display.
6. **CPU voltage.** Only if step 1 lists no problems: `sudo blackbook cpu-voltage -10`, without an answer first. Check that it reads back, that the undo restores it, and what sleep does to it. If it is locked, look for a setting for undervolt protection in the BIOS. Do not downgrade the BIOS for it without asking the owner.
7. **Window.** Check the password prompt, whether it asks again within a few minutes, dark and light, and that closing the window during a trial undoes it.
8. **Sleep and wake,** then compare `status` with the one from before.
   Then `sudo blackbook auto on`: remove and connect the charger, choose another mode with Fn+Q and check that it stays for some minutes, change the charger during sleep, and restart. Follow it with `journalctl -fu blackbook-service`. Repeat with a USB-C charger under a heavy load, and save `grep . /sys/class/power_supply/*/{type,scope,online,status}` for battery, charger and USB-C: if no adapter is `online` with USB-C, the mode may switch back and forth. Also check whether a mode chosen by hand survives sleep and hibernation by itself. On Fedora, look for SELinux denials.
   **Background service.** Before turning anything on: `blackbook service` after a restart, and `systemd-analyze blame | grep blackbook`. With `auto on`, restart and check in the log that the mode of power-profiles-daemon was corrected, and that KDE's power profile is at *Leave unchanged*. Then use the battery menu of the panel once: that choice must stay.
   **Saved tuning, only after steps 3, 5 and 6,** one kind at a time, with values that ran for some days:
   - `sudo blackbook tuning save limits`, restart, sleep and wake. The log must show the limits each time. Note whether the firmware keeps `custom` and its limits over a restart and over sleep.
   - `sudo blackbook tuning save gpu`, restart. `blackbook tuning` says *waiting* until a program uses the GPU, then *loaded*; compare with `nvidia-smi`. If the log says that the driver or its library refuses, the sandbox of the service blocks something: find it with `systemctl edit blackbook-service` (`DevicePolicy=auto` and `SystemCallFilter=` first). Check that `gpu users` still says asleep some minutes after the last program, and that the log is not full of checks.
   - `sudo blackbook tuning save cpu-voltage`, restart, sleep and wake, then `sudo blackbook cpu-voltage`.
   - With harmless saved values, hold the power button until the laptop is off. The next start must skip them and say so in the window, the one after that must load them. Do the same with a normal shutdown: nothing may be skipped. Try `blackbook.safe=1` once.
9. **Battery.** `blackbook measure` on Linux and `llt measure` on Windows, following the rules in linux.md.
   **Compile time.** Run the example under "Time a command" in linux.md on both systems. On Linux, compare the temperature with `sensors`. On Windows, run `llt time` once in a normal and once in an administrator terminal: the first should say why there is no temperature, the second should show the value and the power mode that the app shows. If a normal terminal shows them as well, correct linux.md. Try Ctrl+C on both.
   **Variable refresh rate.** In Kubuntu, run `blackbook vrr` in hybrid mode and, if the BIOS offers it, with only the NVIDIA GPU. Save the output: is it supported, and does it name the right GPU? Set each policy and check that the display settings of Plasma agree, that 240 Hz, scale and an external screen stay as they were, and that the policy survives a restart. Look for flicker for some minutes with `always`, on the desktop and in a full-screen video. With the Intel GPU, save `sudo bash -c 'tail -n +1 /sys/kernel/debug/dri/*/eDP-1/i915_{psr_status,drrs_type}'` for `never` and `always` on an idle desktop: it shows whether the screen has panel self refresh or an automatic lower rate, which `always` turns off. Then measure as linux.md describes, and write the result there.
10. **Fans, last and with the owner present.** First see in step 1 whether `target` exists at all. Agree on the way out above before the first write.

## Not built

- Fan control: waits for step 10. The driver takes one speed per fan, not a curve, so a curve would have to run in the background service and fail safe. The other route is [LenovoLegionLinux](https://github.com/johnfanv2/LenovoLegionLinux), a separate kernel module that writes the firmware's own curve and lists the 16IRX8H with BIOS KWCN54WW. Compare both first. Its code is GPL-2.0, so call it rather than copy it, and Secure Boot only loads it when it is signed.
- Different limits, GPU or CPU voltage for battery and mains: one set is saved, and only the limits follow the mode. `/etc/blackbook/auto.conf` has a section for each power source where they could go.
- The E-core voltage of the CPU: left alone.

## Known doubts to settle

- `blackbook vrr` was tested with KWin 6.7.5 and kscreen-doctor from Kubuntu 26.10 on virtual screens. KWin's virtual screens do not offer variable refresh rate, so KWin was patched to claim it. No real panel, driver or varying rate was involved.
- NVML cannot report a clock cap. Blackbook remembers its own in `/run/blackbook/gpu-max-clock`.
- That a memory offset counts double comes from users, not from NVIDIA.
- Writing the CPU voltage through the first CPU is assumed to reach all cores.
- Bit 20 of register 0x194 as the overclocking lock comes from older CPUs. The read back decides.
- `llt time` reads the CPU temperature with firmware feature 0x05040000, as the app does. That Windows refuses this without administrator rights is experience, not documented by Microsoft for these classes.
