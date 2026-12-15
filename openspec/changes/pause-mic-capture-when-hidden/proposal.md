# Change: Focus-scoped microphone capture

## Why
Meters need to show all active inputs, including idle microphones, without holding
microphones open while the application is in the tray or a window is inactive.

## What Changes
- Automatically capture each available active microphone only while a metering
  window is focused and the session and display are safe.
- Stop and dispose captures on focus loss, minimize, close, lock, display-off,
  suspend, device removal, or exit; resume only when eligible.
- Remove the explicit Test/Stop control. Never save or play captured audio.
- Retain notification-based device, volume, mute and default-role tracking.

## Impact
- Affected specs: `input-metering`, `window-docking`
- Affected code: audio services, microphone view models and window lifecycle.
