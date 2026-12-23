# Blackbook on Linux

`blackbook` is a command line tool for the Legion Pro 7i Gen 8 (16IRX8H). It uses only mainline kernel drivers: no kernel module, daemon or GUI. It has been tested against a simulated `/sys`, not yet on the laptop itself.

## Run it

Download the `blackbook-linux-…` artifact from the *Blackbook Linux* workflow, unzip it, then:

```bash
chmod +x blackbook          # the zip does not keep the executable bit
./blackbook status          # add --json for scripts
sudo ./blackbook mode custom
sudo ./blackbook limits ppt_pl1_spl=<value> ppt_pl2_sppt=<value>
sudo ./blackbook conservation on
sudo ./blackbook reset      # firmware default limits, then balanced
```

Add `--dry-run` to see what a command would change. `status` lists the values your firmware accepts, and says so when the kernel does not expose something.

- Limits can only be changed in the `custom` mode. The firmware drops them when you switch to another mode.
- Every requested limit is checked before the first write. If a write fails or does not read back, the previous values are restored.
- Limits are printed as the driver reports them; the kernel does not document their unit.
- `reset` does not change charging.
- power-profiles-daemon or TuneD may change the power mode as well.

## Fans

`status` shows the fan speeds and whether the firmware offers manual control. Blackbook does not change them yet. The driver takes one target speed per fan, not a curve, and [on a Legion Pro 7 Gen 10](https://github.com/Sl-Sanda-Ru/linux-legion) the fans did not return to automatic after a manual speed until the laptop was fully drained of power. Whether the Gen 8 does the same has to be tested first. The power mode still changes how the fans behave.

## Measure battery drain

The same two commands exist on both systems: `blackbook` on Linux, `llt` in the installation folder on Windows. They need no root, and on Windows the app does not have to run.

```bash
./blackbook measure --label "linux balanced" --minutes 15
./blackbook compare "linux balanced" "windows balanced" --file linux.jsonl --file windows.jsonl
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

## Kernel versions

| Feature | Driver | Linux |
| --- | --- | --- |
| Power modes | [`lenovo-wmi-gamezone`](https://docs.kernel.org/wmi/devices/lenovo-wmi-gamezone.html) | 6.17 |
| Limits `ppt_pl1_spl`, `ppt_pl2_sppt`, `ppt_pl3_fppt` | [`lenovo-wmi-other`](https://docs.kernel.org/wmi/devices/lenovo-wmi-other.html) | 6.17 |
| More `ppt_*` limits | `lenovo-wmi-other` | 7.2 |
| Fan speeds | `lenovo-wmi-other` | 7.0 |
| Conservation mode | `ideapad_laptop` (`conservation_mode`) | 4.14 |
| Charge types `Standard`, `Long_Life` | `ideapad_laptop` ([`charge_types`](https://github.com/torvalds/linux/blob/master/Documentation/ABI/testing/sysfs-class-power)) | 6.17 |
| Charge type `Fast`, where the firmware supports it | `ideapad_laptop` | 6.19 |

Use Linux 6.19 or newer if you can. On 6.17 and 6.18, laptops whose firmware has an Extreme mode show it as `performance` and the normal performance mode as `balanced-performance`; from 6.19 they are `max-power` and `performance`.

The distribution must also enable the drivers (`CONFIG_LENOVO_WMI_GAMEZONE`, `CONFIG_LENOVO_WMI_TUNING`, `CONFIG_IDEAPAD_LAPTOP`).
