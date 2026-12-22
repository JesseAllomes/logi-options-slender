# Live check: one sitting

Clears every check that needs your hands. Do the steps in order: later steps rely on earlier ones.

- Say "ready" before each block. Nothing is timed unless the step says so.
- After each step say what you saw. The lead reads the log or the status file for the rest.
- **WRITES** marks a step that changes a setting or light on a device, or makes it beep. Say yes to that step before doing it. The test calls also buzz the mouse, as any call does.
- Log: `%LOCALAPPDATA%\Slender\logs\slender.log`. Status: `%LOCALAPPDATA%\Slender\status.json`.

You need: the mouse, the keyboard, the headset on its base, the earbuds in their case, and a second phone that can call you.

## 0. Before you start (no devices touched)

1. **Close Logi Options+ and Yealink USB Connect if either is open.**
   - See: Settings shows no "Logi Options+ is running" bar.
   - Lead reads: status `optionsPlusRunning: false`; no log line `is running; not opening the headset`. If either is running, stop here: every result below would be wrong.
2. **Open Edge, go to `edge://extensions`, and look for "Slender 3CX ringer".**
   - See: it is there and switched on. If it is missing, press **Set up** on the 3CX tab, then **Load unpacked** and pick the folder Slender opens. Reload the 3CX page afterwards.
   - Lead reads: nothing proves this step in the log; what you see in Edge is the check. (`3cx ringer host copy:` is written only when Slender starts, and says nothing about Edge.)
   - Why first: the ringer was set up on 28 October, but Slender has never recorded a ring.

## 1. Pictures (closes m60)

3. **Open Settings and click each tile on the left once.**
   - See: the right photo on each page, with dots and lines on the right buttons. No flicker.
   - Lead reads: nothing. Your eyes only.

## 2. Phone calls (closes m49, m57, m62, m63)

4. **On the 3CX tab, set "Buzz the mouse when a call rings" to "The headset base rings".** Check "Answer with" is Forward, "Reject with" is Back, and a ring sound is chosen.
   - See: the choices stay as you set them.
   - Lead reads: `ringSource`, `ringAnswerButton`, `ringRejectButton`, `ringSound` in the config.
5. **Ring yourself from the second phone. Let it ring twice, then press Forward on the mouse.**
   - See: the mouse buzzes, the ring sound plays, and the call is answered. Hang up.
   - Lead reads: status `lastRingSource: "base"` with the time of the call; log `3CX answer clicked`. The log has no line for the ring itself.
   - If the mouse buzzes but the call is not answered, the base ring works and the fault is in the Edge extension, which does the answering. Log line `3CX answer control not found on the page`: it heard the ring but found no Answer button. No `3CX answer` line at all: it did not hear the ring, or it heard it but could not reach Slender. Either way, carry on to step 6, which tests it alone.
6. **Change the setting to "3CX rings in Edge". Ring again, let it ring twice, then press Back.**
   - See: the mouse buzzes, the ring sound plays and stops, and the call is rejected.
   - Lead reads: status `lastRingSource: "headset"` or `"notification"`; log `3CX reject clicked`. `control not found on the page` means the extension heard the ring but could not find the button.
7. **WRITES to the base.** Needed to close m63; if you skip it, m63 stays open. Set "Ring volume: PC calls" to 0, set the choice back to "The headset base rings", and ring once more. Then put the volume back.
   - See: the base is silent and the mouse still buzzes.
   - Lead reads: log `Yealink: set voice.ringtone.usb_ring_volume=0`, then the old value; status `lastRingSignal` has a new time.

## 3. Headset mute (closes m54)

8. **WRITES to the headset (its mute light).** On the Headset page, check "Headset lights" is on, then turn on "Mute syncs Windows microphone". Press the mute button on the headset, wait a second, press it again.
   - See: the Windows microphone mutes and unmutes, and the headset's mute light follows it.
   - Lead reads: `muteSync: true` and `ledWrites: true` in the config, and no `microphone toggle failed`, `microphone mute sync unavailable` or `LED write failed` in the log. A good mute writes no log line.
   - After: leave it on or turn it off, whichever you prefer.

## 4. Earbuds (closes m66 and the two review findings, r90 and r102)

9. **Put both earbuds in your ears and open the Buds page.** Nothing is sent to change them. Do not press "Find my earbuds" while they are in.
   - See: "In ear" under both.
   - Lead reads: status `placementLeft` and `placementRight` are `wearing`. That proves the loud "Find my earbuds" beep is blocked while you wear them (the block itself is covered by tests, so there is no need to press it). If only one side says `wearing`, or a value is missing, the beep is still blocked but the reading is wrong. If both show something else, it is not blocked. In either case do not press Find, and it gets fixed first.

## 5. Excel add-in (optional: it is off, and only needed if you want it)

10. **Close Excel. Turn on General, "Excel add-in". Open a scratch workbook with a small table, click inside it, and press a button set to "Next table style".** This changes one Windows setting for you only; turning the switch off undoes it.
    - See: the table changes style, with no pause and no error from Excel. This action works only through the add-in; "Next sheet" would also work without it and prove nothing.
    - Lead reads: no log line `needs the Slender Excel add-in, which did not answer`, and no Excel fault or hang in the Windows Application log since the step.

## 6. Settings sync (closes m14; needs a setup only you can do)

11. **Do the one-time setup in [sync.md](sync.md), steps 1 to 8.**
    - See: Settings, General, Sync shows your account.
    - Lead reads: nothing in the log. The first sync runs in the Settings window, which shows its result there and logs nothing.
12. **On the 3CX tab, pick a different ring sound. Wait ten seconds, then press Sync now.** This changes a Slender setting only, nothing on a device.
    - See: "Settings are in sync."
    - Lead reads: log `Sync: Settings saved to OneDrive.` from the tray. If Sync now got there first, the page says it was saved and the log stays quiet; both are a pass.
    - After: pick your old ring sound again.

## Not in this sitting

- **m7 (Options+ gone for good):** needs a week with it off, not a step. The lead checks that its service is still disabled and that Excel has had no new faults.
