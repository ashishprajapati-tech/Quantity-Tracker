# Manual hardware test plan

Run this on the **production PC** with the **real USB hubs and numpads** before go-live, and again after any change to hubs, cabling, the PC or Windows. The automated tests use simulated input. They cannot prove the behaviour of real USB hardware, drivers or hubs.

> Status: **not yet executed.** No result below may be marked PASS unless the step was actually performed on physical hardware.

**Record for this run**

| Item | Value |
|---|---|
| Date / tester | |
| PC model, Windows version and build | |
| App version (Settings / title bar) | |
| Hubs (make/model, powered?, how cascaded, which PC ports) | |
| Numpads (make/model, VID:PID, do they report a serial? see Diagnostics) | |

Use **Diagnostics → Copy device table** at the start and end of the run, and attach both copies to the record.

Use a trial data folder for the destructive tests, so production data stays clean:
`QuantityTracker.exe --data-dir C:\QtHwTest`

---

## A. Setup and identification

| # | Steps | Expected | Result |
|---|---|---|---|
| A1 | Start the app with all numpads connected. Open Diagnostics. | Capture status is green "Capturing · Windows Raw Input". Every numpad appears as its own row, with a USB location path. The built-in/office keyboard is listed as Unregistered. | |
| A2 | Compare the location paths of all numpads. | All are different. If two are identical, stop: the hub hides its topology, and that hardware is not suitable for port binding. | |
| A3 | Check the Serial column for the numpad model. | Note whether a real serial is present. If none, port binding is required. | |
| A4 | Device Configuration → Add numpad → press a key on numpad #1. | The form shows numpad #1's location (it matches the cable/port you pressed on). | |
| A5 | Register all 12–15 numpads with operators, rooms, and hub/port labels matching the physical labels. | Device Monitor shows N of N connected. | |
| A6 | Test each numpad (Test button) and press keys on it, then on a *different* numpad. | Only the selected numpad's keys appear in the test log. | |

## B. Entry and attribution

A trade is always open: entries go to it. The Live trade screen shows it.

| # | Steps | Expected | Result |
|---|---|---|---|
| B1 | On numpad 1 type `25` Enter. | One Pending row: Operator 1, the correct room, USB-01, the correct hub/port, qty 25, the current time. | |
| B2 | Repeat B1 on every numpad, with a distinct value per numpad. | Each row is attributed to the right operator. Write down any mismatch: it is a severity-1 defect. | |
| B3 | Two people type simultaneously on numpads 1 and 2, interleaving keys (e.g. 1-1-1 and 2-2-2, Enter). | Two rows, 111 for operator 1 and 222 for operator 2. No mixed digits. | |
| B4 | All operators type 10 entries each as fast as possible, at the same time; everyone records what they entered on paper. | Row count and per-operator totals (Reports → Operator-wise, Today) match the paper totals exactly. | |
| B5 | Type `7`, Enter, `7`, Enter on one numpad. | Two separate rows of 7. | |
| B6 | Hold `5` for 3 seconds, then Enter. | Exactly one `5` (autorepeat ignored), and one row. | |
| B7 | Hold Enter after typing `3`. | Exactly one row. | |
| B8 | Type `123`, Backspace, Enter. | A row with 12. | |
| B9 | Type `456`, Esc (or the numpad Del key), `9`, Enter. | A row with 9. | |
| B10 | Toggle NumLock **off** and type `42` Enter on the numpad. | A row with 42 (the app reads the physical numpad keys regardless of NumLock). | |
| B11 | Enter with nothing typed; `0` Enter; `1.5` Enter; `-3` Enter; `99999` Enter (max 9999). | No rows. A visible rejection notice for each, on the device card and in Live activity. | |
| B12 | While typing on numpads, use the office keyboard in another program (e.g. Notepad). | No rows from the office keyboard. Notepad works normally. | |
| B13 | Minimise the app, focus another program, and type `11` Enter on a numpad. | A row is recorded while the app is in the background. (The digits also appear in the focused program; this is expected.) | |

## C. Dashboard and processing

| # | Steps | Expected | Result |
|---|---|---|---|
| C1 | Watch the Live trade screen during B4. | New rows appear at the top of the queue at once. The operator totals (left) and the trade total (right) update. Only operators who typed in this trade are listed. | |
| C2 | Press **Submit** once. Then double-click it quickly on the next trade (after one entry). | No question is asked. The queue empties, a new trade opens with the next name, and "Last submitted" shows the trade, its total and the time. A double click submits once. **Submit** is greyed out while the new trade has no entries. | |
| C2a | Press **Submit** while a numpad sends an entry. | The entry is in exactly one trade: either the submitted one or the new one. No entry is lost or counted twice. | |
| C2b | Trade report: filter by today, by trade name, by operator, by numpad and by *Submitted by*. Click a trade. | The submit time is shown to the microsecond (6 decimal places) with your Windows user. The entries list shows that trade's entries. Totals match the Live trade screen at the time of Submit. | |
| C2c | Settings → Trade naming: switch to a fixed list (3 names) with "start again with a number", save, then submit 4 trades. | The preview shows the next names. The open trade keeps its name; the next trades use the list, then `<first name>-2`. | |
| C3 | History, with the Pending / Accepted filter and the trade filter. | Submitted trades' rows are Accepted, with the accept time and user, and the trade. The open trade's rows are Pending. | |
| C4 | Filter by operator, room, device and date range; search for a quantity. | The lists filter correctly. | |
| C5 | Reports: operator-, device-, room- and date-wise, plus the daily summary. Export CSV and open it in Excel. | Totals equal the dashboard totals. The CSV opens, with no formula execution. | |

## D. Connection changes

| # | Steps | Expected | Result |
|---|---|---|---|
| D1 | Type `12` (no Enter) on numpad 3, then unplug it. | Device Monitor shows Disconnected within a few seconds, and a notice that the partial input was discarded. No row created. | |
| D2 | Plug numpad 3 back into the **same port**; type `5` Enter. | Connected again as USB-03, same operator. The row is attributed correctly. | |
| D3 | Unplug numpad 4 and plug it into a **different, unused port**; type `6` Enter. | If the numpad has no serial: *Needs confirmation* (or Unregistered), **no row**, and a notice. If serial-bound: Connected, row recorded, move logged. | |
| D4 | For D3 (port-bound): Device Configuration → select it → Confirm mapping. Type `6` Enter. | Now Connected as USB-04, with the new location. The row is attributed to operator 4. Event log shows the confirmation. | |
| D5 | **Swap** two numpads between their ports (numpad 5 ↔ numpad 6). | Port-bound: each port keeps its operator (the operator is tied to the desk/port). Write down whether that is what the business wants. | |
| D6 | Replace a numpad with a spare of the same model in the same port. | Restored automatically as the same device ID (if auto-accept is on), and the event is logged. A different model → Needs confirmation. | |
| D7 | Unplug a whole hub, then reconnect it. | Its numpads go Disconnected, then Connected again, each with its original mapping. | |
| D8 | Plug in an unknown USB keyboard. | It is listed as Unregistered and its keys create no rows. | |
| D9 | Sleep/hibernate the PC, wake it, then test each numpad. | All are Connected; entries are recorded. | |
| D10 | Reboot the PC (with auto-start enabled), sign in, and test each numpad. | The app starts, every mapping is restored, and entries are recorded. | |

## E. Failure handling and persistence

| # | Steps | Expected | Result |
|---|---|---|---|
| E1 | Lock the workstation (Win+L) and type on a numpad; unlock. | Nothing is recorded while locked (a Windows limitation). After unlocking, entries work again. Train operators on this. | |
| E2 | Open an elevated program (e.g. an admin console) in the foreground and type `8` Enter on a numpad. | Record whether the entry arrives (UIPI may block it). | |
| E3 | Close the app while an operator is typing; restart it. | The app warns about unsaved entries (if any). After restart, all saved rows, mappings and settings are present. | |
| E4 | Kill the process from Task Manager after 5 entries; restart. | All 5 rows are present (each was committed before being confirmed). | |
| E5 | Settings → Back up now; Restore from that backup. | The backup file is created; the app restarts with the restored data. | |
| E6 | Run for a full shift (or at least 2 h) with real use. Then check the log folder for errors and memory use in Task Manager. | No errors; memory is stable. | |

## Sign-off

| Role | Name | Date | Signature |
|---|---|---|---|
| Tester | | | |
| Supervisor | | | |
| IT | | | |
