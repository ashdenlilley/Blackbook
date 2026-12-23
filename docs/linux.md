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

## Kernel versions

| Feature | Driver | Linux |
| --- | --- | --- |
| Power modes | [`lenovo-wmi-gamezone`](https://docs.kernel.org/wmi/devices/lenovo-wmi-gamezone.html) | 6.17 |
| Limits `ppt_pl1_spl`, `ppt_pl2_sppt`, `ppt_pl3_fppt` | [`lenovo-wmi-other`](https://docs.kernel.org/wmi/devices/lenovo-wmi-other.html) | 6.17 |
| More `ppt_*` limits | `lenovo-wmi-other` | 7.2 |
| Conservation mode | `ideapad_laptop` (`conservation_mode`) | 4.14 |
| Charge types `Standard`, `Long_Life` | `ideapad_laptop` ([`charge_types`](https://github.com/torvalds/linux/blob/master/Documentation/ABI/testing/sysfs-class-power)) | 6.17 |
| Charge type `Fast`, where the firmware supports it | `ideapad_laptop` | 6.19 |

Use Linux 6.19 or newer if you can. On 6.17 and 6.18, laptops whose firmware has an Extreme mode show it as `performance` and the normal performance mode as `balanced-performance`; from 6.19 they are `max-power` and `performance`.

The distribution must also enable the drivers (`CONFIG_LENOVO_WMI_GAMEZONE`, `CONFIG_LENOVO_WMI_TUNING`, `CONFIG_IDEAPAD_LAPTOP`).
