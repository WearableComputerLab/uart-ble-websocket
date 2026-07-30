# Line Console

A serial terminal in a scene: scan for devices, connect to the nearest one, type
a line, watch what comes back.

## Set it up

1. Start the bridge with no target, so the sample can pick the device:

   ```bash
   .venv/Scripts/uart-ble-ws
   ```

2. Add `LineConsoleSample` to an empty GameObject.
3. Optionally wire the UI fields — two `Text` objects (transcript and status), an
   `InputField`, and a `Button`. With none of them set, everything still works
   and shows up in the Console.
4. Press Play, click the Scan button, and type.

Uses uGUI (`com.unity.ugui`), which ships with Unity by default.

## What to look at

- `StartAsync` connects to the bridge and keeps retrying with backoff.
- `ScanAsync` → `ConnectDeviceAsync` → `WaitForDeviceAsync` is the full
  connection dance. The middle call returns when the request is *accepted*; the
  last one waits for the device to actually be there.
- `TrySendLine` returns false instead of throwing when the link is down, which
  is what you want on a UI callback.
- `LineReceived` fires on the main thread, so writing straight to a `Text` is
  fine.
