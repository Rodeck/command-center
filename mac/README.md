# Mac side: switch back to the PC

The Gigabyte KVM button does not reliably return to the PC (it falls back to the
Mac's USB-C signal). This script:

1. sends a Wake-on-LAN packet, in case the PC is asleep;
2. switches the monitors to DisplayPort over DDC/CI;
3. calls Command Center on the PC (`POST /monitors/pc`), which turns the PC
   screens on. Without this, the screens stay black when Windows turned them off
   while the Mac had the monitors.

Set `PC_HOST` and `PC_MAC` to your PC's address and network card. Fill in `PC_TOKEN` from `remoteControl.token` in the PC's
`%APPDATA%\CommandCenter\settings.json`.

## Setup (Apple Silicon Mac)

1. Install m1ddc:

   ```bash
   brew install m1ddc wakeonlan
   ```

2. Check that both monitors are visible:

   ```bash
   m1ddc display list
   ```

   You should see lines with `M28U` and `P2423DE`. If the names differ, edit
   `TARGETS` in `switch-to-pc.sh`.

3. Copy the script and test it:

   ```bash
   mkdir -p ~/bin
   cp switch-to-pc.sh ~/bin/ && chmod +x ~/bin/switch-to-pc.sh
   ~/bin/switch-to-pc.sh
   ```

4. Bind a keyboard shortcut:
   - Open **Shortcuts** → New Shortcut → add **Run Shell Script**.
   - Script: `~/bin/switch-to-pc.sh`
   - In the shortcut's details, use **Add Keyboard Shortcut**, e.g. `⌃⌥P`
     (the same keys as Ctrl+Alt+P on the PC).
   - On first run, macOS may ask to allow Shortcuts to run scripts.

## Known limits

- DDC over HDMI does not work on the built-in HDMI port of the M1 Mac mini
  (an m1ddc limitation). If the Dell does not switch, that is the likely cause.
  The PC app still moves the Dell back once it sees the Gigabyte on the PC.
- The PC IP (`PC_HOST`) should be fixed: reserve it in the router's DHCP settings.
- Wake-on-LAN must be on in the PC's network card settings (and in the BIOS).
