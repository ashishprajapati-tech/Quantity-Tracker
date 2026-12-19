# Android USB OTG numpad: manual test checklist

**Status: not executed.** No Android device or OTG numpad was available during development. The operator page's keyboard handling
was tested in desktop Edge (Playwright): `Enter`, `NumpadEnter`, a held Enter, NumLock-off numpad codes, and no page reload.
That covers the code path, but Android keyboard event delivery depends on the device, Android version, Chrome version and
keypad firmware. Run this checklist **once per device model and numpad model** before go-live, and keep the signed copy.

## Equipment and record

| Item | Value |
|---|---|
| Device make / model | |
| Android version / security patch | |
| Chrome version (`chrome://version`) | |
| OTG adapter (type, powered/unpowered) | |
| Numpad make / model (VID:PID if known) | |
| Server address / build version | |
| Tester / date | |

Preparation:
- Install the CA certificate and open the operator page as described in [HOSTING_GUIDE.md §4](HOSTING_GUIDE.md).
- Use the **simulation server** for this test (`--simulation`, operators `001`–`050`, PIN `9` + 5 digits) or a test operator.
- Have the admin console open on a PC so you can watch the live queue.

## A. Connection and detection

| # | Step | Expected | Pass/Fail | Notes |
|---|---|---|---|---|
| A1 | Plug the numpad in via the OTG adapter with the page open | Nothing is typed and no dialog appears. Some devices show a "USB device connected" notice, which is acceptable. | | |
| A2 | Tap the quantity field. Tick **External keypad connected** | The on-screen keyboard does not appear (or closes). The field keeps its blinking cursor. | | |
| A3 | Unplug and replug the numpad | The page keeps working with no reload. Focus may need one tap. | | |
| A4 | Numpad with its own battery or power LED: check the LED | Powered. If it is not, use a powered OTG hub (some phones supply too little current). | | |

## B. Digits and NumLock

| # | Step | Expected | Pass/Fail | Notes |
|---|---|---|---|---|
| B1 | NumLock **on**: type `1234567890` | Exactly `1234567890` appears in the field. | | |
| B2 | Clear with **Esc** (or Backspace) | The field empties. | | |
| B3 | NumLock **off**: type `123` | `123` appears. The page maps numpad keys to digits even when the keypad reports End/Down/PgDn. **If arrows or cursor jumps appear instead, record it**: this device does not report the numpad `code`. | | |
| B4 | Type `1.5` (numpad `.`), Enter; then `-3`, Enter; then `/` or `*`, Enter | Refused locally: "Whole numbers only (no decimals).", "Negative quantities are not allowed.", "Numbers only.". Nothing reaches the queue. | | |
| B5 | Hold a digit key for 2 s | Auto-repeat digits are acceptable. The entry is validated on Enter, and an over-maximum value is refused. | | |

## C. Enter and submission

| # | Step | Expected | Pass/Fail | Notes |
|---|---|---|---|---|
| C1 | Type `25`, press the numpad **Enter** | The status shows **Submitting** → **✓ Confirmed #N · quantity 25**. The field clears and keeps focus. The admin console shows #N within a second. | | |
| C2 | Type `25` again, press Enter | A **new** confirmation #N+1. The admin console shows two separate rows of 25. | | |
| C3 | Hold **Enter** for 2 s after typing `7` | Exactly **one** entry (7). | | |
| C4 | Press Enter on an empty field | "Enter a quantity." Nothing is sent. | | |
| C5 | Type `5` and press Enter **10 times quickly** (5, Enter, 5, Enter, …) | 10 confirmations with consecutive numbers, all visible in the admin queue in order. None lost, none doubled. | | |
| C6 | After C1–C5, check that the page has **not reloaded** (the recent list still shows earlier entries) | The recent list and today's totals are correct. | | |
| C7 | Also press the main keyboard's Enter (if the numpad has none, use an on-screen keyboard) | It behaves like C1. | | |

## D. Network resilience (with the numpad)

| # | Step | Expected | Pass/Fail | Notes |
|---|---|---|---|---|
| D1 | Turn Wi-Fi off. Type `40`, press Enter | The status shows **Awaiting confirmation — 40 is NOT yet accepted**. The badge shows **Connection lost**. The entry is listed under *Not yet accepted by the server*. | | |
| D2 | Type `41`, press Enter, still offline | (Offline buffering off, the default.) "…this value was NOT sent". `41` stays in the field. | | |
| D3 | Turn Wi-Fi on | Within about 15 s: **✓ Confirmed #N · quantity 40**. Exactly one 40 appears in the admin queue. | | |
| D4 | Wi-Fi off, submit `9`, then **pull down to refresh** or close and reopen Chrome, then Wi-Fi on | After reopening, the same operator is still logged in. `9` is shown as not yet accepted and is then confirmed **once**. | | |
| D5 | Lock the screen for 5 minutes, then unlock | The session is still active (no login screen). The badge returns to **Connected**. Typing works at once. | | |
| D6 | Walk to the edge of Wi-Fi coverage while submitting | No duplicates and no silent losses. Every entry ends either **Confirmed** or visibly **not yet accepted**. | | |

## E. Session rules on the device

| # | Step | Expected | Pass/Fail | Notes |
|---|---|---|---|---|
| E1 | Log the same operator in on a second phone | The second phone shows exactly *"Operator already logged in on another device. Contact the administrator to release the session."* | | |
| E2 | Admin: **Force logout** this operator | The phone returns to the login screen at its next request (within one heartbeat, ≤ 20 s). | | |
| E3 | Admin: **Reset PIN** | The old PIN fails, and the new PIN works. | | |

## F. Ergonomics

| # | Check | Pass/Fail | Notes |
|---|---|---|---|
| F1 | The quantity and status text are readable at arm's length in plant lighting. | | |
| F2 | The on-screen keyboard stays hidden for the whole test with *External keypad connected* ticked. | | |
| F3 | The screen does not turn off during a normal pause between entries (screen timeout setting). | | |

## Known device-dependent risks (to watch for)

- **No `NumpadEnter` code.** Some keypad firmwares send Enter as `Enter`/keyCode 13. Both are handled. Some soft keyboards and old WebViews report keys as IME composition (`keyCode 229`, `isComposing`). The page ignores composition keydowns, but the form's submit event still sends the entry (the Send key / button). If a hardware Enter does nothing on a device, record it and use Chrome rather than an in-app browser.
- **NumLock state.** Android may start the keypad with NumLock off. Digits still work (B3). Navigation side effects suggest the device reports no `code`.
- **Power.** Unpowered OTG on some phones cannot drive keypads with LEDs or hubs. Use a powered OTG hub.
- **Focus after unplugging or screen lock.** One tap on the page restores focus. Tapping empty space never steals focus from buttons.

## Sign-off

| Device model | Numpad model | Result (all pass / exceptions) | Tester | Date |
|---|---|---|---|---|
| | | | | |
