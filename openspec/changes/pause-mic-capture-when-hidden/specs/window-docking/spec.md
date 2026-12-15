## ADDED Requirements

### Requirement: Focused Docked Window Metering

The system SHALL capture for meters only while the docked window is focused
and the session is safe.

#### Scenario: Minimize or deactivate
- **WHEN** the docked window is minimized or loses focus
- **THEN** its metering demand MUST stop

#### Scenario: Restore without focus
- **WHEN** a docked window is restored but is not focused
- **THEN** it MUST NOT start capture

#### Scenario: Focus restored
- **WHEN** the docked window is focused and the session is safe
- **THEN** its microphone meters MUST resume
