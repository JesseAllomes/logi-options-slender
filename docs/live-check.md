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
   - Then: in `edge://extensions` press **Reload** on "Slender 3CX ringer" and reload the 3CX tab. The 3CX tab in Settings should say "Edge extension: last seen ... (version 1.2.0)". "Not seen yet" means Edge did not load it, or it could not reach Slender.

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

## 7. Firmware update (your first real try; its own sitting)

This is a live check of a real firmware tool: it changes what is inside the mouse and the keyboard. **Charge both devices first** (put fresh batteries in the keyboard if it is low) and leave the PC plugged in. Don't start near the time your PC installs its nightly updates: an update of Options+ in the middle would disturb the firmware update. Keep about half an hour free.

13. **Open Settings, General, and look at Firmware.**
    - See: a version for the mouse and the keyboard, a Release notes row and an Update firmware row. No bar at the top.
    - Lead reads: status `firmware`, `firmwareReadAt` and `firmwareSince` for both devices.
    - Also turn on "Check Logitech's page for new firmware". See: "First look within the hour." Within about an hour it says what Logitech's page lists, or "Couldn't check". Turn it off afterwards if you don't want it.
14. **Press "Update firmware". Answer Yes to the Windows admin prompt.** If Options+ is not installed, this installs it first and takes a few minutes; carrying on accepts Logitech's licence.
    - See: Options+ opens, Settings shows step "Update" with "Slender has let go", and a bar "Firmware update not finished" is at the top. The mouse and keyboard still work as plain Windows devices.
    - Lead reads: `%LOCALAPPDATA%\Slender\firmware-update.json` is there; status `pausedForOptionsPlus: true`.
15. **WRITES to the mouse and the keyboard. In Options+, update one device at a time, and keep the other one connected.** A device can stop answering for a few minutes: wait. Don't switch it off, unplug its receiver or restart the PC. If Options+ offers no update, say so and go on.
    - See: Options+ says each update has finished.
    - Lead reads: nothing until the next step.
16. **Press "I've finished", answer Yes, then answer the admin prompt.**
    - See: step "Check", with each version before and after, or "No change". "Move the mouse" or "Press a key" means that device has not answered yet: do so.
    - Lead reads: status `firmwareReadAt` is later than the click for both; no Options+ process is left.
17. **Choose "Keep it, switched off" or "Remove Logi Options+".** If you remove it, answer Logitech's window, then press "Remove Logi Plugin Service" if it is offered, then "Done". Say what the uninstaller showed.
    - See: the bar goes. The mouse and keyboard do what you set in Slender again: try a mouse button and an Fn key.
    - Lead reads: `firmware-update.json` is gone; status `pausedForOptionsPlus: false`.

**If it goes wrong**

- The mouse and keyboard keep working as plain Windows devices while Slender has let go of them.
- Press **Undo**, on the bar or on the page. While an update may be running it asks first. It puts Options+ back as it was: switched off, or removed if it was not there before.
- If Logi Options+ will not go away, remove it in Windows Settings, Apps.
- If a screen or Logitech's installer is stuck and no device is in the middle of an update, restart the PC and open Settings, General again: it carries on from where it was. "Stop following this update", where it is offered, only drops Slender's note; it starts, ends and removes nothing.

## If 1.1.66 has to go: the way back to 1.1.65

Use this when Slender does not start, its Settings window does not open, or the mouse or keyboard misbehaves after the update. A Slender that does not start cannot update itself, so this is done by hand.

1. Don't start this in the middle of a firmware update. If Settings opens and shows "Firmware update not finished", finish it or press **Undo** first.
2. Open https://github.com/JesseAllomes/logi-options-slender/releases/tag/v1.1.65 and download `SlenderApp-win-Setup.exe`. The lead also keeps a copy beside the repo, in the folder `way-back-1.1.65`.
3. Quit Slender from the tray menu if it is there, then run that setup and accept the older version if it asks. No admin rights are needed. Your settings stay: both versions use the same files.
4. If 1.1.65 has the same trouble, do steps 2 and 3 again with 1.1.64: https://github.com/JesseAllomes/logi-options-slender/releases/tag/v1.1.64 (copy in `way-back-1.1.64`). It reads the same settings, and so does 1.1.63 (copy in `way-back-1.1.63`). The one before that, 1.1.62 (copy in `way-back-1.1.62`), does too; it ignores the files that came with 1.1.63 (`config.last-good.json`, `config.restored` and `firmware-page.json`).
5. The older version finds 1.1.66 again and would install it the next time it exits. So the lead's next step is a 1.1.67 made from the tag of the version that works, which then reaches every copy by itself.

## Not in this sitting

- **m7 (Options+ gone for good):** needs a week with it off, not a step. The lead checks that its service is still disabled and that Excel has had no new faults.
