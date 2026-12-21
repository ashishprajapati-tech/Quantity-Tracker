# Architecture

> The app is desktop only. The network mode (central server and web UI) was removed in version 1.2.

## Layers

```
┌───────────────────────────── QuantityTracker.Desktop (WPF, MVVM) ─────────────────────────────┐
│ MainWindow · Dashboard · Device Monitor · History · Operators · Reports · Device Configuration │
│ Diagnostics · Settings · Simulation        (CommunityToolkit.Mvvm, MS DI, Serilog)             │
└───────────────┬───────────────────────────────────────────────────────────────┬───────────────┘
                │ AppEvents (submission created/processed, devices changed,     │ commands
                │ buffer changed, notices) marshalled to the UI thread          │
┌───────────────▼──────────────────────── QuantityTracker.Core ─────────────────▼───────────────┐
│ InputPipeline ── single consumer of a Channel<Key | DeviceChange | Reconcile>                  │
│   ├─ DeviceMappingService  (registrations ⇄ connected physical devices, via DeviceMatcher)    │
│   ├─ InputBufferManager    (per-device buffer, autorepeat, validation, in-flight/unsaved)     │
│   └─ SubmissionService     (persist → confirm; idempotent by SubmissionGuid)                   │
│ IKeyboardInputSource / IDeviceDiscoveryService ← implemented by DeviceInput or Simulation      │
└───────────────┬──────────────────────────────────────────────────────┬────────────────────────┘
                │ repositories                                          │ input + discovery
┌───────────────▼────────── Infrastructure ──────────┐   ┌─────────────▼──── DeviceInput ────────┐
│ EF Core + SQLite (WAL, synchronous=FULL)            │   │ RawInputService: dedicated thread,    │
│ DbWriteQueue: one serialized writer, FIFO           │   │   hidden window, WM_INPUT,            │
│ Repositories · Reports · CSV · Backup · Retention   │   │   WM_INPUT_DEVICE_CHANGE              │
└─────────────────────────────────────────────────────┘   │ DeviceDiscoveryService + CfgMgr32     │
                                                          │   UsbTopologyResolver                 │
                                                          └───────────────────────────────────────┘
```

`Core` has no Windows dependencies and holds all the decision logic, which is why most behaviour can be unit-tested and the simulator can reuse it unchanged.

## Input capture (DeviceInput)

- `RawInputService` starts an STA-less background thread. The thread creates a hidden `WS_POPUP` top-level window and calls `RegisterRawInputDevices` for usage page 0x01 / usage 0x06 (keyboard), with `RIDEV_INPUTSINK` (receive input while in the background) and `RIDEV_DEVNOTIFY` (arrival and removal messages).
  - The window is a real top-level window, not `HWND_MESSAGE`, because message-only windows do not receive `WM_INPUT` in the background on all Windows versions.
- `RIDEV_NOLEGACY` is **deliberately not used**. The app observes keystrokes and never swallows them, so other applications keep working, and an app crash can never leave the keyboard dead.
- On each `WM_INPUT`, `GetRawInputData` returns the `hDevice`, MakeCode (scan code), E0/E1 flags, the VKey and key up/down. The thread pushes these events into the pipeline channel and does no other work.
- Injected input (`hDevice == 0`) is ignored.
- `WM_INPUT_DEVICE_CHANGE` triggers a reconcile. A periodic reconcile (every 10 s) also covers missed notifications.

## Device identity strategy

Windows Raw Input handles are **not stable**: they change on every reconnect and reboot. VID/PID is **not unique**: identical numpads are the norm. Many numpads have **no serial number**. A virtual COM port does not exist for HID keyboards. The identity is therefore built from the PnP tree:

1. Raw Input device name (`\\?\HID#VID_xxxx&PID_yyyy#...#{guid}`) → `CM_Get_Device_Interface_PropertyW(DEVPKEY_Device_InstanceId)` → HID interface instance ID.
2. `CM_Locate_DevNode` → `CM_Get_Parent` walk up to the first `USB\` node that is not an interface (`&MI_xx`). That node is the **physical USB device**.
3. From the physical device, read:
   - `DEVPKEY_Device_LocationPaths`, e.g. `PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(2)#USB(3)`: the physical port chain, stable across reconnects.
   - `LocationInfo`, `HardwareIds`, `ContainerId` and the bus-reported description.
   - The parent hub.
   - The **serial number**: the last instance-ID segment, *only* if it contains no `&`. Windows generates instance IDs containing `&` when a device has no serial, and those must never be treated as serials.
4. Interfaces sharing one physical device (composite keypads that expose several HID keyboard collections) are grouped into one `PhysicalDevice`. Input from any of its interfaces counts as the same numpad.

### Binding modes

| Mode | Matches on | When to use |
|---|---|---|
| **UsbPort** (default if a location path exists) | location path + same model (VID/PID); serial must not contradict | Identical serial-less numpads. Port = workstation. |
| **DeviceSerial** (offered only if a real serial exists) | serial + model, on any port | Keypads with serials that get moved around. |
| **PnpInstance** (fallback) | USB/HID instance ID or Raw Input name | No location path available (rare). |

### Matching rules (`DeviceMatcher`, pure function)

Each (registration, connected device) pair is evaluated as **Strong**, **Confirm** or **None**. A device is **Matched**, and its input routed, only when:

- exactly one registration has a Strong match on that device, **and**
- that registration has a Strong match on no other connected device.

Everything else is held:

| Situation | Result |
|---|---|
| Same port, new handle (reconnect, reboot) | Matched |
| Serial-bound keypad on another port | Matched ("moved", logged) |
| Port-bound keypad with a serial, seen on another port | **Needs confirmation** |
| Serial-less keypad on a new port, with exactly one free registration of that model and exactly one unknown unit | **Needs confirmation** (suggested candidate) |
| Serial-less keypad on a new port, any other case | Unregistered |
| Different unit, same model, in the registered port | Matched as a replacement if *auto-accept same-port replacement* is on (the default), otherwise Needs confirmation. Also Needs confirmation if the original unit is plugged in elsewhere. |
| Different model in a registered port | Needs confirmation |
| Two registrations claim one device, or one registration claims two devices | **Conflict**: neither routes |
| Retired registrations | ignored |

Input from a device that is not Matched is **never recorded**. The operator-facing notice says why, and the admin sees the device in Device Configuration with a reason. Confirming (or *Re-bind by keypress*) copies the new hardware identity onto the registration and writes a `DeviceEvent` audit row.

## Input buffering and validation (`InputBufferManager`)

- **Per-device state:** text buffer, keys currently down, in-flight saves and the unsaved list. Each device has its own lock, so devices never interfere.
- **Key classification** is by **scan code**: numpad digits are the same codes whether NumLock is on or off. VKey is used as a fallback. `0`–`9` append; Enter or numpad Enter submits; Backspace deletes; Esc or numpad Delete (E0) clears; `.`, `-`, `+`, `*`, `/` are kept so they can be rejected explicitly.
- **Autorepeat:** a key-down for a key that is already down is ignored. A key held for more than 2 s without a key-up is treated as stale, so a lost key-up cannot block the key.
- **On Enter**, `QuantityValidator` rejects:
  - empty input, zero (unless allowed), decimals, negatives and non-numeric input;
  - values that overflow `int`, or exceed *Max quantity* (default 9999).
  Leading zeros are accepted. A rejection clears the buffer and posts a visible notice.
- **A valid Enter** creates a `SubmissionGuid` and the timestamp, clears the buffer (the operator can type the next value immediately) and starts the save. Several saves per device can be in flight.

## Persistence and reliability

| Rule from the spec | Implementation |
|---|---|
| Never silently lose a valid submission | A failed save goes back into the device buffer (if empty) or into the device's *Unsaved* list. The pipeline retries unsaved entries every 10 s. The device card and the dashboard show "N entries NOT yet saved". Closing the app with unsaved entries asks for confirmation. |
| Don't clear the buffer on database failure | The buffer is restored with the original text, GUID and timestamp. |
| No duplicates on retry | `SubmissionGuid` is unique in the database, and `CreateAsync` is idempotent: a retry after "commit succeeded but the caller saw an error" returns the existing row. |
| Persist before confirming in the UI | `SubmissionCreated` is raised only after the commit. |
| Serialized writes | `DbWriteQueue` has one writer task. Every write (submissions, trade submit, registrations, settings, events, backup) goes through it in FIFO order. Reads use separate contexts (WAL). |
| UTC storage | All timestamps are stored in UTC through a value converter, and displayed in local time. |
| Historical attribution | `Submission` stores the operator ID plus name, code, room, logical device ID and hub/port **snapshots**. `DeviceAssignment` keeps the full assignment history. |
| Submit keeps history | Submit sets the trade's *Pending* entries to `Status = Done` (shown as "Accepted") with `ProcessedAtUtc` / `ProcessedBy` and a `SubmissionAuditEvent` each. Nothing is deleted. `Rejected` exists only in records from older versions. |
| Trades | `Trades` table: `Open` → `Submitted`. A unique filtered index `UX_Trades_OneOpen` (`Status = 'Open'`) makes "one open trade" a database rule. `SubmissionRepository.CreateAsync` gets the open trade inside the insert transaction (`TradeLifecycle.GetOrOpenAsync` opens one if there is none) and sets `Submission.TradeId`. `TradeService.SubmitAsync` runs in one write transaction: refuse if the trade is not open (returns null: a double click) or has no entries, set `SubmittedAtUtc` / `SubmittedBy`, accept its entries, write an `AuditLog` row, open the next trade. Entries are serialized with Submit by the write queue, so each belongs to exactly one trade. |
| Trade names | `TradeNames` (Core) formats a name from Settings → Trade naming (`TradeNaming`, JSON): a pattern with `{n}` / `{n:d}` and date tokens, or a fixed list (then repeat with `-2`, `-3` or continue with `Trade N`). Each trade stores its position (`NameIndex`) and a hash of the rule (`NamingKey`). The next position is the last trade's + 1, or 0 when the rule changed or the daily reset applies. |
| Crash safety | SQLite WAL + `synchronous=FULL`; `busy_timeout`. Backups use the SQLite online-backup API, run in the write queue. A restore is staged and applied at the next start, before the database is opened. |

## Simulation mode

`SimulatedKeyboardSource` implements both `IKeyboardInputSource` and `IDeviceDiscoveryService`. It hands out new handles on every (re)connect and synthesises realistic `HardwareIdentity` values: location paths like real hub ports, the same VID/PID for all units, and no serial unless one is assigned. It emits the same key events, with scan codes and up/down transitions. `SimulationService` seeds 15 operators and numpads, and runs concurrent bursts in which every numpad types random quantities with interleaved key events on parallel tasks; it then verifies the database totals. Simulation uses its own database file and its own single-instance mutex, and shows a permanent purple banner.

## Raw Input background-capture limitations

- Input is not delivered while the **secure desktop** is active (UAC consent, lock screen, Ctrl+Alt+Del).
- **UIPI:** when an elevated window has focus, a non-elevated app may not receive its keyboard input. Do not run other admin tools in the foreground during shifts, or run this app elevated (not recommended).
- **Remote Desktop:** RDP keyboard input arrives as injected input with no device handle, so it is ignored.
- `RIDEV_INPUTSINK` delivers input only while the app's window exists in the same session. The app must be running in the operator console session.
- Keystrokes still reach the foreground app, because nothing is blocked.

## Data model (SQLite)

`Operators`, `Devices` (identity fields, binding mode, labels, assigned operator, retired flag), `Submissions` (quantity, status, GUID, snapshots, timestamps, source), `DeviceAssignments`, `DeviceEvents` (connect, disconnect, register, confirm, conflict...), `AuditEntries`, `AppSettings`. Enums are stored as strings. Unique indexes cover employee codes and submission GUIDs. Filtered unique indexes over non-retired devices cover logical device IDs, USB location paths and assigned operators (one active numpad per operator). The schema is managed by EF Core migrations, which are applied on startup.
