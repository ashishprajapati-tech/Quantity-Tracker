# Quantity Control Center: multi-USB numpad quantity tracking

A native Windows desktop application (WPF, .NET 10). 12–15 operators share one PC, and each has a dedicated USB numeric keypad. Every keystroke is attributed to the physical numpad that produced it. An operator types a quantity and presses **Enter**, and the application records the quantity against that operator in the open **trade**, with a timestamp and the status **Pending**. A trade is always open. The person running the trade watches the live screen and presses one big **Submit** button to end it: its entries become **Accepted**, the submit time (to the microsecond, 6 decimal places) and the Windows user are recorded, and the next trade opens automatically.

It runs on Windows only: there is no browser, Electron or web view. Input is captured with the Win32 **Raw Input** API, so the app keeps recording while it is in the background, and it identifies each keypad by its physical USB port (or its serial number, when the device has one).

| Dashboard (light) | Dashboard (dark) |
|---|---|
| ![](docs/screenshots/dashboard-light.png) | ![](docs/screenshots/dashboard-dark.png) |

More screenshots are in [docs/screenshots](docs/screenshots). They were captured from the real application running in Simulation mode.

### The trade flow (version 1.2)

- **A trade is always open.** Nobody creates or starts trades. When the app starts, and every time a trade is submitted, a new
  trade opens and every numpad entry goes to it.
- **The Live trade screen** (first page) has three columns:
  - left: the total quantity of each operator / numpad active in this trade;
  - middle: the live queue of entries (read-only);
  - right: the trade's total and one big **Submit** button.
- **Submit** needs no confirmation. It is disabled while the trade has no entries. In one database transaction it:
  1. accepts every entry of the trade;
  2. records the submit time to the microsecond and the Windows user;
  3. opens the next trade.

  A second click does nothing. An entry that arrives during the submit goes to the next trade.
- **Trade names** come from **Settings → Trade naming**:
  - a pattern with a counter, for example `T-{yy}{MM}{dd}-{n:2}` gives `T-261221-01`, `T-261221-02`;
  - or a fixed list of names used in order. When the list runs out it either starts again with a number (`Lot A-2`) or
    continues with `Trade 6`, `Trade 7`.

  Both can start again every day. Every trade also has a running number (`#`). A new rule applies from the next trade.
- **Trade report** page:
  - every trade with its open and submit times (to the microsecond), who submitted it, entries and quantity;
  - filters: date range, trade name or #, operator, numpad, submitted by;
  - select a trade to see its entries;
  - export trades or entries to CSV.
- **Stats** page: today's figures (trades, entries, quantity, average per trade), connected numpads and the activity log.
- The side menu collapses to icons (☰). The choice is remembered.
- There is no Accept or Reject per entry any more. Old records keep their status; `Done` is shown as **Accepted**.

The network mode (central server, web operator page and admin console) was removed in version 1.2. The app is desktop only.

---

## 1. Project structure

```
QuantityTracker.slnx
Directory.Build.props        shared build settings, version
nuget.config                 package source (nuget.org)
dotnet-tools.json            dotnet-ef (migrations)
src/
  QuantityTracker.Core/            domain: entities, input buffering & validation, device matching,
                                   submission/mapping services, input pipeline, simulation (no Windows APIs)
  QuantityTracker.Infrastructure/  SQLite + EF Core (migrations, WAL, serialized write queue),
                                   repositories, reports, CSV export, backup/restore, retention
  QuantityTracker.DeviceInput/     Win32 interop: Raw Input listener thread, device enumeration,
                                   CfgMgr32 USB topology (location paths, parent hub, serial)
  QuantityTracker.Desktop/         WPF app (MVVM): live trade, stats, trade report, history, reports, operators,
                                   device monitor, admin device configuration, diagnostics, settings, simulation
tests/
  QuantityTracker.Tests/           xUnit: unit, pipeline integration (real SQLite), trades, migration, Windows interop smoke
build/publish.ps1                  test + self-contained publish (+ installer)
installer/QuantityTracker.iss      Inno Setup 6 installer script
docs/ARCHITECTURE.md               design, device identity strategy, reliability rules, Raw Input limits
docs/HARDWARE_TEST_PLAN.md         manual test checklist for the physical installation
docs/RELEASE.md                    release, upgrade, rollback
```

## 2. Architecture summary

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the full design. In short:

- **Capture.** A dedicated thread owns a hidden window registered for keyboard Raw Input with `RIDEV_INPUTSINK | RIDEV_DEVNOTIFY`. Every `WM_INPUT` carries the device handle. `RIDEV_NOLEGACY` is **not** used, so other applications keep working normally.
- **Identification.** Each Raw Input handle is resolved through CfgMgr32 to its USB device node: location path (physical port), parent hub, VID/PID, serial number and composite interfaces. The pure `DeviceMatcher` maps physical devices to registrations. It never routes input unless exactly one registration claims a device and that registration is claimed by exactly one device. Anything ambiguous, moved or new is held as **Needs confirmation**, **Conflict** or **Unregistered**, and records nothing.
- **Buffering.** One buffer per device, keyed by scan code, so the result is the same whether NumLock is on or off. It handles autorepeat suppression, Backspace and Esc. Validation runs on Enter.
- **Persistence.** A single serialized writer to SQLite (WAL, `synchronous=FULL`). Each entry carries a submission GUID, so a retry can never create a duplicate. The UI confirms an entry only after the database commit. If a save fails, the value is kept and retried automatically; it is never silently dropped.
- **Trades.** At most one trade is open (a unique filtered index guarantees it). Each entry is stamped with the open trade inside its write transaction, and Submit runs in one transaction through the same serialized writer, so every entry belongs to exactly one trade.
- **Attribution.** Every submission stores snapshots of the operator, room, device and hub/port. Reassigning a numpad later never rewrites history.
- **Simulation mode** (`--simulation`). Virtual numpads produce the same events and go through the same pipeline, matcher and database code, in a **separate** database.

## 3. Build and run

Prerequisites: Windows 10 1809+ or Windows 11 (x64) and the [.NET 10 SDK](https://dotnet.microsoft.com/download). Visual Studio 2026 or VS Code is optional.

```powershell
dotnet build QuantityTracker.slnx
dotnet test  tests/QuantityTracker.Tests

# run (production mode: real Raw Input)
dotnet run --project src/QuantityTracker.Desktop

# run in simulation mode (virtual numpads, separate database)
dotnet run --project src/QuantityTracker.Desktop -- --simulation

# use a different data folder (e.g. for a trial)
dotnet run --project src/QuantityTracker.Desktop -- --data-dir D:\QtTrial
```

**Command-line options**

| Option | Effect |
|---|---|
| `--simulation` | Simulation mode: virtual numpads, database `quantitytracker.simulation.db`, purple banner. |
| `--data-dir <path>` | Data root override. The environment variable `QUANTITYTRACKER_DATA_DIR` does the same. |

**Data locations** (default root `%LOCALAPPDATA%\QuantityTracker`)

| Folder | Contents |
|---|---|
| `Data\quantitytracker.db` | Production database (SQLite, WAL) |
| `Data\quantitytracker.simulation.db` | Simulation database |
| `Logs\` | Daily rolling logs (60 days), separate files per mode |
| `Backups\` | Database backups (default location) |
| `Exports\` | CSV exports (default location) |

Production and simulation each allow one running instance at a time. The two modes can run side by side.

**Database migrations.** The app applies migrations on startup. To add a new migration:
```powershell
dotnet tool restore
dotnet ef migrations add <Name> -p src/QuantityTracker.Infrastructure -s src/QuantityTracker.Infrastructure -o Data/Migrations
```

## 4. Registering the numpads (one-time setup)

Do this on the production PC, with the hubs and numpads cabled the way they will stay.

1. **Label the hardware.** Put a label on each hub (e.g. "Hub 1") and on each hub port (1–8). Physical labels make later troubleshooting much easier.
2. **Create the operators.** Go to **Operators → + Add operator**, and enter the employee code, name and room for each operator.
3. **Register each numpad.** Go to **Device Configuration → + Add numpad (press a key)** and press any key **on the numpad you are registering**. The app identifies the exact device that sent the keystroke and opens a form showing its USB location path, VID:PID and serial number. Fill in:
   - **Device ID**, for example `USB-01` (suggested automatically).
   - **Operator** and **Room**.
   - **Hub label / Port label**: what is written on the physical hub and port.
   - **Binding**:
     - **USB port** (default when Windows reports a location): the mapping belongs to the port. A replacement keypad of the same model in that port keeps working.
     - **Serial number** (offered only when the keypad reports a real serial): the mapping follows the keypad to any port.
     - **PnP instance**: a fallback for when neither of the above is available.
4. **Test it.** Select the row and click **Test**, then press keys on the numpad. Each keystroke appears in the test log with the device that produced it. Pressing keys on a *different* numpad must not show up.
5. Repeat for every numpad. When you finish, **Device Monitor** shows all of them as **Connected**.

**Later changes**

- *Numpad moved to another port.* A serial-bound keypad keeps working. A port-bound keypad shows **Needs confirmation** and records nothing until you select it under *Connected keyboard devices* and click **Confirm mapping**. For keypads without serial numbers, the app suggests a candidate only when the match is unambiguous (one unknown unit and one free registration of the same model).
- *Numpad replaced* (same model, same port). The mapping is restored automatically, if the setting is enabled under **Settings → Device mapping**. A different model always needs confirmation.
- *Re-bind by keypress.* Use this to point an existing registration (with its operator and history) at a different physical keypad.
- *Remove.* This retires the registration. Its historical submissions are kept.
- *Operator reassignment.* Assign the numpad to another operator under **Operators** or **Device Configuration**. Past entries keep the original operator.

**Diagnostics** shows every keyboard interface Windows reports, how each one was resolved (instance ID, USB location path, parent hub, serial) and why it was or was not mapped. **Copy device table** puts this information on the clipboard for support.

## 5. Automated test results

Command: `dotnet test tests/QuantityTracker.Tests`. Last run on the development machine (Windows 11 Pro, .NET SDK 10.0.405) on 21-Dec-2026 (version 1.2.0):

```
Passed!  - Failed: 0, Passed: 79, Skipped: 0, Total: 79
```

| Spec scenario | Test(s) |
|---|---|
| 1 two devices interleaved | `InputBufferTests.Two_devices_typing_interleaved_do_not_mix_digits` |
| 2 15 devices concurrently | `InputBufferTests.Fifteen_devices_interleaved_digit_by_digit`, `PipelineIntegrationTests.Fifteen_devices_typing_concurrently_record_exact_totals`, `DataIntegrationTests.Simulation_service_seed_and_concurrent_burst_verify_totals` |
| 3 multiple Enters, independent records | `InputBufferTests.Each_enter_is_a_separate_submission_and_same_value_can_repeat`, `PipelineIntegrationTests.Multiple_enters_create_independent_records` |
| 4 held keys / autorepeat | `InputBufferTests.Held_key_autorepeat_produces_one_digit_and_held_enter_one_submission`, `...Lost_key_up_does_not_block_the_key_forever` |
| 5 Backspace / Esc | `InputBufferTests.Backspace_and_clear` |
| 6 invalid input (empty, 0, decimal, negative, non-numeric, overflow, above max) | `InputBufferTests.Invalid_input_is_rejected_and_buffer_cleared` (8 cases), `...Leading_zeros_are_accepted_and_zero_allowed_when_configured` |
| 7 valid entry → one Pending record with attribution | `PipelineIntegrationTests.Valid_entry_creates_one_record_with_full_attribution` |
| 8 database failure | `PipelineIntegrationTests.Database_failure_keeps_value_on_device_and_retry_saves_exactly_once`, `...Commit_then_reported_failure_retry_does_not_duplicate`, `InputBufferTests.Failed_save_*`, `...Next_entry_while_previous_save_is_in_flight_is_not_lost` |
| 9 disconnect while typing | `PipelineIntegrationTests.Disconnect_while_typing_discards_partial_input_and_shows_disconnected`, `InputBufferTests.Disconnect_never_discards_a_restored_unsaved_value` |
| 10 reconnect to same port | `DeviceMatcherTests.Reconnect_to_same_port_with_new_handle_restores_mapping`, `PipelineIntegrationTests.Reconnect_to_same_port_restores_operator_mapping` |
| 11 moved to a different port | `DeviceMatcherTests.Port_bound_device_moved_*`, `...Serial_bound_device_follows_*`, `...Serial_less_*`, `PipelineIntegrationTests.Port_bound_device_moved_to_another_port_is_held_until_admin_confirms`, `...Serial_bound_device_moved_to_another_port_keeps_working` |
| 12 identical VID/PID, no serial | `DeviceMatcherTests.Identical_vid_pid_without_serial_are_distinguished_by_port`, `PipelineIntegrationTests.Identical_model_numpads_without_serials_are_attributed_correctly` |
| 13 reassignment keeps history | `DataIntegrationTests.Operator_reassignment_keeps_historical_attribution` |
| 14 Submit accepts and keeps history | `DataIntegrationTests.Submit_accepts_the_entries_but_keeps_history_and_a_second_click_does_nothing` |
| 15 totals / reports | `DataIntegrationTests.Totals_and_reports_distinguish_submitted_and_processed_quantity` |
| trades | `TradeTests.*`: entries go to the auto-opened trade; Submit accepts every entry, records time and user, opens the next trade; empty and double Submit; pattern, list (repeat / numbers) and daily-reset naming; invalid patterns; trade report filters and CSV |
| upgrade | `MigrationTests.Legacy_trades_are_converted_and_no_entry_is_lost` (Draft / Running / Closed trades of version 1.1) |
| 16 restart persistence | `DataIntegrationTests.Mappings_settings_and_records_survive_restart`, `...Device_is_disconnected_after_restart_when_not_plugged_in` |
| also covered | conflicts / duplicates, unregistered keyboards never record, device without operator, composite devices, CSV formula-injection guard, Windows Raw Input register/stop smoke test |

**Also verified in the running application (Simulation mode)**, driven through UI Automation:

- 15 virtual numpads seeded.
- **Concurrent burst passed: 150 interleaved entries; expected quantity 75,159, recorded 75,159 in 150 records.**
- A numpad moved to another port showed **Needs confirmation**, and its keystrokes were refused with a visible notice; the totals were unchanged.
- Light/dark theme switching works.

The published self-contained build also started in production mode and enumerated this PC's keyboards via Raw Input, all correctly *Unregistered*.

> **Hardware tests have NOT been executed.** The tests above use the simulated input source and a real SQLite database. The interop smoke tests only prove that Raw Input registration and device enumeration work on a Windows PC; no physical USB numpads were attached. Run [docs/HARDWARE_TEST_PLAN.md](docs/HARDWARE_TEST_PLAN.md) on the target PC with the real hubs and numpads before going live.

## 6. Hardware test checklist

See [docs/HARDWARE_TEST_PLAN.md](docs/HARDWARE_TEST_PLAN.md).

## 7. Known limitations

- **Windows input rules apply.** Raw Input is not delivered while the secure desktop is shown (UAC prompt, lock screen, Ctrl+Alt+Del). Keystrokes are therefore lost while the PC is locked, so keep the station unlocked during shifts or use a kiosk account. Input may also be withheld while an **elevated** (administrator) window is in the foreground and this app is not elevated (UIPI).
- **Numpad keystrokes also reach the focused application.** This is deliberate: `RIDEV_NOLEGACY` is not used, and no keyboard hook or driver blocks input. If digits must not appear elsewhere, leave this app (or an empty window) in the foreground. Blocking input would require a filter driver, which is out of scope by design.
- **Software-generated input is ignored.** Injected input (SendInput, on-screen keyboard, remote-desktop keyboard redirection) carries no device handle. Over RDP the numpads are not individually identifiable.
- **Moving a port-bound numpad needs an admin.** If keypads have no serial numbers (most cheap numpads), moving one to another port or hub requires confirmation. This is intentional, to prevent misattribution. Keeping cables in place, with labelled ports, avoids it.
- **Location paths depend on the USB topology.** Changing hub cascading, switching the PC's USB controller (for example moving the hub from the front to the back panel) or some BIOS/driver updates can change every location path. All port-bound keypads then show *Needs confirmation* until each is confirmed (or re-bound by keypress).
- **Bluetooth and wireless-receiver keypads** report the receiver's port. Several keypads sharing one receiver cannot be told apart. Use wired USB numpads.
- **Partial input is discarded on disconnect.** Digits typed but not yet entered are lost if a numpad is unplugged; the device card shows this. Entered values are never lost: if a save fails, the value is retried until it is written.
- **Data is stored per user.** The default data folder is per Windows user (`%LOCALAPPDATA%`). If several Windows accounts will run the app, set `QUANTITYTRACKER_DATA_DIR` machine-wide (e.g. `C:\ProgramData\QuantityTracker`, with Users granted modify rights).
- **Single station (USB mode).** In USB-numpad mode, SQLite lives on one PC. Backups are manual (Settings → Back up now) unless you schedule them; copy the `Backups` folder off the PC regularly. Only one PC records entries.
- **Simple supervisor model.** The "submitted by" and "accepted by" fields record the Windows user name. There is no separate login or role system inside the app, so protect admin functions with Windows account controls.

## 8. Publishing and installer

```powershell
# tests + self-contained win-x64 publish to artifacts\publish\win-x64
./build/publish.ps1

# also build the installer (requires Inno Setup 6: https://jrsoftware.org/isdl.php)
./build/publish.ps1 -Installer      # -> artifacts\installer\QuantityTracker-Setup-<version>-x64.exe
```

- The publish output is **self-contained**: the target PC does not need .NET installed. ReadyToRun is enabled. Add `-SingleFile` for a single-file executable.
- The installer installs to `Program Files\QuantityTracker` (per-machine, admin), and can create Start-menu, desktop and *Simulation mode* shortcuts. No mutable data is written under Program Files. Uninstalling removes the app and its auto-start entry but **keeps the database**.
- Without Inno Setup, you can copy `artifacts\publish\win-x64` to the target PC and run `QuantityTracker.exe`.
- **Upgrades:** run the new installer. The database is migrated automatically on first start; take a backup first (Settings → Back up now). The upgrade to 1.2 cannot be undone by installing 1.1 again: restore the backup instead.
- **Auto-start:** enable it under Settings → *Start automatically when I sign in to Windows* (per-user `HKCU\...\Run`).
- The version is set in `Directory.Build.props`.
- The executable and installer are unsigned. Sign them with your code-signing certificate (`signtool`) if your policy requires it.
