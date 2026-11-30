<p align="center"><img src="docs/mark.svg" width="80" height="80" alt=""></p>

<h1 align="center">OLED Saver</h1>

<p align="center"><b>Burn-in protection for just your OLED.</b><br>
Windows can only turn off every monitor at once. OLED Saver blanks the screens you pick when you're away, or runs a swapping pixel pattern, and leaves the rest of your desk on.</p>

<p align="center"><a href="https://github.com/zaimzamzuri/oled-saver/releases/latest/download/OledSaver.exe"><b>Download OledSaver.exe</b></a> · <a href="https://zaimzamzuri.github.io/oled-saver/">Website</a> · about 100 KB, free and open source, Windows 10 and 11</p>

<p align="center"><img src="docs/settings.png" width="480" alt="OLED Saver settings window"></p>

## What it does

- **Black screen when you're away.** After a time you choose (default 10 minutes) with no mouse or keyboard
  activity, the screens you picked turn fully black. On an OLED, black pixels are switched off, so they don't wear.
  The mouse pointer is hidden on the black screen, so it doesn't stay lit either.
- **Pick any screens.** Click them on the little map, or tick them in the list. Other screens are never touched.
- **Per-screen away (optional).** A screen can count as "away" whenever you're not using it, even while you work on
  your other monitors.
- **Pixel pattern (optional).** Instead of going black, the screen keeps showing everything, but every other
  pixel is switched off in a fine checkerboard. The two halves swap every N seconds (default 30), so each pixel is on
  only half the time. You can use it only when you're away, or all the time (24/7). It's click-through, so you can
  keep working, and it doesn't show up in screenshots or screen sharing.
- **Ignore bumps (optional).** "Don't let mouse movement wake a black screen" means only a click, the scroll wheel
  or a key press brings it back. Bumping the desk won't wake it.
- **Watching a video counts as activity**, even in a normal browser window. While a video plays you're not counted
  as away, the same way Windows keeps the display on while you watch.
- **Fullscreen video and games are left alone** (can be turned off).
- **Start with Windows** (one checkbox), and it lives quietly in the tray.
- Tiny and light: a single ~100 KB `.exe`, no installer, about 0% CPU.

## Download and run

1. Download **`OledSaver.exe`** from the [latest release](../../releases/latest).
2. Put it in a folder where it can stay, for example `C:\Users\<you>\Apps\OledSaver\`.
   "Start with Windows" remembers this location.
3. Double-click it. The first time, Windows SmartScreen may say *"Windows protected your PC"*, because the app isn't
   code-signed. Click **More info**, then **Run anyway**.
4. The settings window opens. Pick your OLED screen(s), choose what should happen, and press **Save**.

Needs Windows 10 or 11 (it uses the .NET Framework 4 that's built into Windows). Hiding the pixel pattern from
screenshots needs Windows 10 version 2004 or later.

## Using it

OLED Saver runs in the tray, near the clock.

- **Left-click** the tray icon to open the settings.
- **Right-click** it for **Blank now**, **Pixel pattern 24/7** (on/off), **Pause**, and **Exit**.

**Blank now** turns the picked screens black right away. They stay black until you use that screen again: move
the mouse onto it, or type into a window that's on it.

Running `OledSaver.exe` again while it's already running just opens the settings window. Command-line options:

| Command | What it does |
|---|---|
| `OledSaver.exe` | Start, or open the settings if it's already running |
| `OledSaver.exe --tray` | Start quietly in the tray (used by "Start with Windows") |
| `OledSaver.exe --blank` | Blank the picked screens now. Handy for a desktop shortcut with a keyboard shortcut. |

## Good to know

- **The monitor stays on.** OLED Saver covers the screen with pure black. It doesn't put the monitor into standby,
  so it wakes instantly and your windows don't get rearranged.
- **The pixel pattern slows burn-in; it doesn't stop it.** Static parts of the picture still wear more than their
  surroundings, just at about half the rate. Each lit pixel still runs at full brightness. Lowering the monitor's
  brightness usually extends panel life more for the same dimming. Keep your monitor's own OLED care features
  (pixel refresh, pixel shift) switched on.
- **If your screen never goes black**, some app is asking Windows to keep the display on. That's usually a video
  or a call, and occasionally an app that never lets go. The tray menu then says *"waiting, a video is playing"*.
  Close that app, or untick *"Don't count me as away while a video is playing"*.
- **With the pixel pattern on, the mouse pointer stays visible**, because the screen is still usable. If you leave
  the computer, park the pointer on another screen.
- **Privacy.** OLED Saver never connects to the internet and stores nothing except its settings.
  With "Don't let mouse movement wake a black screen" ticked, it counts clicks and key presses while a black screen
  is showing, to know when to wake it. It only counts that a key was pressed, never which key, and it stops
  listening as soon as the screen wakes.

## Settings file

Settings are saved in `%APPDATA%\OledSaver\settings.ini`. Everything is in the settings window, except one option:
`hidePatternFromCapture=0` makes the pixel pattern show up in screenshots and screen sharing.

## Uninstall

1. Open the settings, untick **Start OLED Saver automatically when Windows starts**, and press **Save**.
2. Right-click the tray icon and choose **Exit**.
3. Delete `OledSaver.exe` and the folder `%APPDATA%\OledSaver`.

## Build from source

No SDK needed. The C# compiler that ships with Windows (.NET Framework 4) is enough:

```
build.bat
```

This compiles `OledSaver.cs` into `OledSaver.exe`, with `app.ico` as its icon. Exit OLED Saver first, or the
`.exe` will be locked. The code sticks to C# 5 syntax so that this built-in compiler can build it.

## License

[MIT](LICENSE)
