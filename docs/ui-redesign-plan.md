# UI redesign plan: the wire

**Draft, on hold.** The redesign comes last, after every other milestone. Until then the app keeps its current look.
Nothing here is in the app, and nothing gets built until you approve it.
[ui-redesign/prototype-draft.html](ui-redesign/prototype-draft.html) is unfinished and has never been run.

**The idea in one line:** a copper wire runs from the device, through the button you picked, to the action. When you choose, a pulse runs down it, and the end only turns green when Slender confirms the change is live.

**What stays:** graphite and copper, the four device photos, the fonts, per-app buttons, the light tray.
**What changes:** the hidden steps. You see the whole job on one screen, and you see it work.

## 1. What is wrong today

Counted from the code, with the window open on the right device and app.

| Job | Clicks today | What gets in the way |
|---|---|---|
| Change a button | 3 | Click the button, find the right tab out of 7, click the action. The choices are hidden until you guess the tab. |
| Give a button a shortcut | 2, then Enter | Nothing is saved until Enter or Save. |
| Same action in a second app | 4 | You start again from the button. |
| See that it worked | Not possible | The label changes as soon as you click, even if the tray is closed or the mouse is asleep. |
| Set up what a call does | 11 | Four drop-down lists on the fifth Settings tab, then a Play button. |
| Change a headset setting | 3 | Open the page, open a list, pick. |

- **The biggest gap is proof.** A change is saved after 0.3 s and the tray picks it up about 0.2 s later, but nothing on screen says so.
- Buttons, keys, calls and headset settings each work differently.
- The window redraws whole areas instead of moving things, so it is easy to lose your place.

## 2. The new workflow

Every job reads left to right: **device, button, action, live**. A sentence at the top says it in words, for example "Forward on the MX Master 4 opens the next tab in Edge".

| Job | End result | Steps you take | What runs by itself | Clicks before, after |
|---|---|---|---|---|
| Change a button | The button does the new thing | Click the button, click the action | Save, send to the device, confirm | 3, **2** |
| Give it a shortcut | The keys are on the button | Click the button, click Record, press the keys | Saves when you let go | 2 and Enter, **2** |
| Same action in a second app | Both apps match | Click the app, click the action | The button stays picked | 4, **2** |
| See that it worked | A green "Live" at the end of the wire | None. Press the real button to watch the wire light up | The tray reports back | none, **0** |
| Set up what a call does | Mouse buzzes, sound plays, two buttons answer and reject | Open Calls, pick one choice in each of 4 rows | The sound plays as you pick it | 11, **5** |
| Change a headset setting | The base has the new value | Open the headset, click the value | Written, then read back | 3, **2** |

**The one next action** is always the part that glows: first the dots on the device, then the action list, then "press it to try".

- **One list, no tabs.** All actions sit in one list on the right, grouped, with a search box. Type "tab" and it narrows as you type.
- **Undo, not confirm.** Every change can be undone with one click. Only the few settings that restart the base or can get loud still ask first.

## 3. Always up to date

No refresh button anywhere.

- **Live values arrive by push.** The tray tells the window when something changes, as it does now. The window checks only whether the tray and Options+ are running, every 30 seconds and when you return to it.
- **Age is shown.** Battery reads "62%, 4 min ago". After 15 minutes without news it goes grey. No reading shows a dash, never 0%.
- **Failure is shown where it happened.** The wire breaks at the part that failed, with one line saying what to do.
- **New in the tray:** it reports the number of the last change it applied, and whether the device accepted it. Today it reports neither, so this comes first.

| What you see | What it means |
|---|---|
| Copper wire, "Saving" | The change is on its way |
| Green end, "Live on your mouse" | The tray applied it and the device accepted it |
| Dashed wire, "Saved. Starts when the mouse wakes" | Saved, but the device is asleep |
| Dashed wire, "Saved. Slender isn't running" | Saved, with a Start Slender button |
| Broken wire, "Not saved. Your old action still works" | The save failed, and the screen shows the old action again |
| Dashed wire, "Saved, not confirmed yet" | No answer after 3 seconds |

## 4. Motion map

Each animation answers a question. All of them run once and stop. With Windows animations off, the end state appears at once with a still outline for 1.2 seconds.

| Animation | What it tells you | Starts when | Time | Reduced motion | Cost |
|---|---|---|---|---|---|
| Device flies from the shelf to the centre | Same device, bigger | You pick a device | 0.45 s | Swaps at once | One moving picture |
| Dots appear, wires draw outward | These are the buttons, and this is what each one does | A device arrives | 0.5 s | Shown at once | One draw per wire, then none |
| Main wire draws to the action list | What you pick next belongs to this button | You pick a button | 0.35 s | Shown at once | One wire |
| Action flies along the wire to the button | Your choice is now on that button | You pick an action | 0.5 s | Label swaps, outline | One moving label |
| Pulse to the end, then green | Sent, then confirmed | The tray confirms | 0.6 s, longer if the wait is longer | "Live" appears | One short segment |
| Pulse from the button | Slender felt that press | You press the real button | 0.5 s | Button outline | One short segment, only while the window is open |
| Labels tip over like dominoes | Same buttons, different app | You switch app | Under 0.9 s in all | Labels swap | Up to 11 labels on the mouse. Over 25, no motion |
| Wire breaks with a small shake | Something needs you, here | A save or device fails | 0.4 s | Break shown still | One wire |
| Wire fills in steps | How much has loaded, and what is loading now | Opening takes over 0.3 s | As long as the load | Same bar, no glow | One bar |
| Battery edge glows | Charging | On the charger, page in view | One 2.4 s breath each time the level changes | Still bolt | None between changes |

- **You never wait for it.** Clicks work from the first frame, and a new click cuts the old motion short.
- **Typing and searching never animate.**

## 5. Memory and CPU

The tray stays tiny. All rich motion lives in the Settings window, which gives everything back when it closes.

| | Measured | Limit for this work |
|---|---|---|
| Tray memory (private) | 21.9 MB on 22 Dec, version 1.1.60, four days running, all devices away. It was 12.1 MB for 1.1.36 in October | No more than 0.5 MB on top. Finding where the extra 10 MB went is a job of its own |
| Tray working set | 54.2 MB, same reading | No increase |
| Tray CPU | About 0.2% of one core, same reading | No increase, no new timers |
| Settings memory | 107 MB committed when idle (test, 15 October), 219 MB in real use (16 October) | No more than 15 MB above a fresh reading taken before work starts |
| Settings CPU when nothing moves | Not measured | Under 0.5% of one core, with no animation running |
| Settings CPU during motion | Not measured | Under 10% of one core |

How it is held:

- Motion runs in the Windows compositor (moving, fading, and a lit segment sliding along a path), not in app code each frame.
- Nothing loops. A test hook reports how many animations are running, and the check fails if any are left 2 seconds after the last change.
- One device photo is loaded at a time, at the size shown. The shelf uses small copies.
- Leaving a page drops its wires, and minimising stops everything.
- The tray gains two small values in its status file. It sends button presses to the window only while the window is open.
- Every build step records tray and Settings memory before and after. Over the limit means it does not ship.

## 6. Accuracy

- **Green means confirmed.** "Live" needs the tray's answer for that exact change. A file save alone never turns it green.
- **Late answers are ignored.** An answer for an older change cannot mark a newer one as live.
- **Locked while unknown.** Until the first status arrives, buttons show their saved action and "Checking", and device settings cannot be changed.
- **Device settings are read back.** The new value shows as "Setting" until the device returns it. If it returns something else, that is what you see.
- **Errors say three things:** what failed, what still works, what to do next.
- **Preview data never counts as real.** The "press it" light comes only from a real press.

## 7. Build order

Each step ships alone, can be rolled back to the release before it, and needs only a quick look from you.

1. **Proof.** The tray reports applied changes, and the current screen shows Saving, Live, Waiting or Failed. Fresh memory readings come first.
2. **One list.** The docked action list with search replaces the tabs. Record saves by itself. Undo arrives.
3. **The wire.** Wires, pulse, the sentence at the top, and the loading wire.
4. **Real presses.** Press a button and see its wire light up.
5. **Switching.** The device flight, and the domino flip between apps.
6. **Calls and headset.** Both use the same left-to-right layout, with values set in one click.
7. **Light mode and tidy-up.** Light follows Windows. Old picker and unused code removed. Final readings.

## Where the ideas came from

**Your other builds.** I read their design notes, not the running apps. The best version of each idea:

- **A machine monitor:** device outlines that fill with charge. Kept as the battery on each shelf device. Left out: tiles you can rearrange, because this screen has one job.
- **A desk-key gauge:** the energy sits only at the moving edge of the bar. Kept for charging and the pulse. Left out: the constant flame, because it never rests.
- **A matching tool:** decide on the spot, press again to undo, and a line draws between the two things that belong together. That line became the wire.
- **A work queue tool:** the job shown as a track of steps, and views that shuffle into place. Kept as the left-to-right flow and the domino flip. Left out: cube, portal and warp page turns, which are too loud for a settings window.
- **A year-in-review story:** one object stays on screen and changes with each card. Kept: the device photo never leaves.
- **A roster-style list:** the tiles are the filter. Kept: the app tiles choose what you see.
- **The shared loading strip:** done, left and the current step. Kept, drawn as a filling wire.
- **Slender itself:** copper dots on real photos, and the thumb wheel preview that only moves with the real wheel. That preview is the model for step 4.

**From the web.** Ideas only, no code or artwork.

- [React Flow, animating edges](https://reactflow.dev/examples/edges/animating-edges): something travels along the line between two boxes. It makes "this goes there" obvious, which is the pulse.
- [Magic UI, Animated Beam](https://magicui.design/docs/components/animated-beam): light joins two elements and stays still when motion is reduced. It is the model for the reduced-motion wire.
- [Power Flow Card Plus](https://github.com/flixlix/power-flow-card-plus): a home energy display that can hide lines with nothing flowing and can move its dots off the main thread. Hence no idle motion, and compositor only.
- [Raycast, search bar](https://manual.raycast.com/search-bar): one box finds anything, forgives typing, and puts what you use most first. That is the action list.
- [Motion, layout animations](https://motion.dev/docs/react-layout-animations): a thing moves from its old place to its new one instead of vanishing. Used for the action landing on its button.
- [Windows, connected animation](https://learn.microsoft.com/en-us/windows/apps/develop/motion/connected-animation): the built-in way to carry a picture between two views. Used for the device flight.
- [Linear, redesign notes](https://linear.app/now/how-we-redesigned-the-linear-ui): less noise around the work, stronger order, tighter alignment. The frame stays quiet so the wire can speak.

**Other layouts I weighed:** a fill-in-the-blanks sentence as the whole screen (clear, but it hides the device), and the all-apps grid as the home page (fast for experts, no story for anyone else). The sentence survives as the line at the top. The grid stays as Compare apps.

## What approval changes

The locked design says: dark only, three animations, no animation on the dots, a pop-up picker, and apps down the right side. This plan replaces those five rules. Everything else in the lock stays. The lock files have not been edited.
