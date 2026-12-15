## ADDED Requirements

### Requirement: Focus-Scoped Automatic Capture

The system SHALL automatically open capture streams for available active input
devices, including idle microphones, only while a metering window is focused
and the session and display are safe. Captured audio SHALL NOT be saved or played.

#### Scenario: Focused window
- **WHEN** a metering window is focused and the session is safe
- **THEN** all available active microphone meters MUST update from capture streams

#### Scenario: Focus or safety lost
- **WHEN** the metering window loses focus, minimizes, or closes, the session locks,
  the display turns off, the computer suspends, or the application exits
- **THEN** capture streams MUST stop and be disposed
- **AND** they MUST resume only when a metering window is focused and the session is safe

#### Scenario: Input removal or capture failure
- **WHEN** an input is removed or its capture fails
- **THEN** its stream MUST be disposed
- **AND** a capture failure MUST be reported to the user

#### Scenario: Idle tray
- **WHEN** no metering window is focused
- **THEN** no microphone capture stream MUST be active
