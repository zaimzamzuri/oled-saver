<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/readme/hero-dark.svg">
  <img src=".github/readme/hero-light.svg" width="830" alt="OLED Saver: burn-in protection for just your OLED. An example desk with three monitors: a portrait IPS 24 on the left, an OLED 32 in the middle and an ultrawide IPS 34 on the right. After 10 minutes away the OLED goes fully black, pixels off, while both IPS monitors are left alone and stay on.">
</picture>

<p align="center"><b>Burn-in protection for just your OLED.</b><br>
Windows can only turn off every monitor at once. OLED Saver blanks the screens you pick when you're away, or runs a swapping pixel pattern, and leaves the rest of your desk on.</p>

<p align="center"><a href="https://github.com/zaimzamzuri/oled-saver/releases/latest/download/OledSaver.exe"><picture><source media="(prefers-color-scheme: dark)" srcset=".github/readme/download-dark.svg"><img src=".github/readme/download-light.svg" width="452" height="66" alt="Download OledSaver.exe: about 140 KB, no installer, Windows 10 and 11"></picture></a></p>

<p align="center">Free and open source (MIT) · one ~140 KB <code>.exe</code>, no installer · about 0% CPU · <a href="https://zaimzamzuri.my/oled-saver/">Website</a> · <a href="../../releases/latest">Latest release</a></p>

<!-- why: made by readme-art/usp/readme.py -->
<p align="center"><a href="https://zaimzamzuri.my/oled-saver/#how"><picture><source media="(prefers-color-scheme: dark)" srcset=".github/readme/why-1-dark.svg"><img src=".github/readme/why-1-light.svg" width="268" alt="Only the OLED goes dark. Your other screens stay on, and your windows stay where they are."></picture></a> <a href="https://zaimzamzuri.my/oled-saver/#pattern"><picture><source media="(prefers-color-scheme: dark)" srcset=".github/readme/why-2-dark.svg"><img src=".github/readme/why-2-light.svg" width="268" alt="Or half the wear while you work. Every other pixel rests, and the two halves take turns."></picture></a> <a href="https://zaimzamzuri.my/oled-saver/#smart"><picture><source media="(prefers-color-scheme: dark)" srcset=".github/readme/why-3-dark.svg"><img src=".github/readme/why-3-light.svg" width="268" alt="It knows when you are watching. While a video plays or a game fills the screen, it waits."></picture></a></p>
<!-- /why -->

<p align="center"><img src="docs/settings.png" width="830" alt="OLED Saver's settings window, true black: a desk with three screens, the OLED 32 in the middle glowing blue and marked Protected, the two IPS screens marked Left alone; three choices for when you're away (Black, picked, Pixel pattern, Do nothing) after 10 minutes; the pixel pattern magnified; and switches for the options."><br>
<sub>The settings window: click your OLED on the map, choose what happens when you're away, press Save.</sub></p>

## <a id="what-it-does"></a>Only your OLED goes dark

An OLED wears where it shows the same thing for hours: taskbars, toolbars, a game's HUD. Black is the cure, because on an OLED black pixels are switched off. But Windows' own "turn off the display" blacks out every monitor at once, including the ones you're still reading. OLED Saver does it per screen.

- **Black when you're away.** After a time you choose (default 10 minutes) with no mouse or keyboard activity, the screens you picked turn fully black. Switched-off pixels don't wear. The mouse pointer is hidden on the black screen, so it doesn't stay lit either.
- **Any screens you pick.** Click them on the little map (or Tab to it and use the arrow keys and Space). Other screens are never touched.
- **Wakes instantly.** The monitor itself stays on, so your windows don't get rearranged ([why](#good-to-know)).

## Or keep working, at half the wear

<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/readme/pattern-dark.svg">
  <img src=".github/readme/pattern-light.svg" width="830" alt="The pixel pattern on an OLED 32, magnified: every other pixel is switched off in a fine checkerboard while the screen keeps showing everything, and the two halves take turns, every 30 seconds by default (sped up in the picture), so each pixel is lit half the time.">
</picture>

The **pixel pattern** (optional) keeps the screen showing everything, but switches off every other pixel in a fine checkerboard. The two halves swap every N seconds (default 30), so each pixel is on only half the time.

- **Click-through:** keep using the screen as usual.
- **Invisible to screenshots** and screen sharing (Windows 10 version 2004 or later).
- **When you're away, or all the time (24/7).** Your choice, and 24/7 is one click in the tray menu.
- It slows burn-in; it doesn't stop it. [More on that below](#good-to-know).

## Smart about when you're away

Blanking a screen you're watching would be useless. OLED Saver knows the difference.

- **Watching a video counts as activity**, even in a normal browser window. While a video plays you're not counted as away, the same way Windows keeps the display on while you watch.
- **Fullscreen video and games are left alone** (can be turned off).
- **Per-screen away (optional).** A screen can count as "away" whenever you're not using it, even while you work on your other monitors.
- **Bump-proof (optional).** "Don't let mouse movement wake a black screen" means only a click, the scroll wheel or a key press brings it back. Bumping the desk won't wake it.
- **Tiny and quiet.** A single ~140 KB `.exe`, no installer, about 0% CPU. It lives quietly in the tray, and **Start with Windows** is one switch.

## <a id="download-and-run"></a>Set up in two minutes

1. Download **`OledSaver.exe`** from the [latest release](../../releases/latest).
2. Put it in a folder where it can stay, for example `C:\Users\<you>\Apps\OledSaver\`. "Start with Windows" remembers this location.
3. Double-click it. The first time, Windows SmartScreen may say *"Windows protected your PC"*, because the app isn't code-signed. Click **More info**, then **Run anyway**.
4. The settings window opens. Pick your OLED screen(s), choose what should happen, and press **Save**. **Preview black** and **Preview pattern** show you the result on the picked screens first.

Needs Windows 10 or 11 (it uses the .NET Framework 4 that's built into Windows). Hiding the pixel pattern from screenshots needs Windows 10 version 2004 or later.

## Using it

OLED Saver runs in the tray, near the clock.

- **Left-click** the tray icon to open the settings.
- **Right-click** it for **Blank now**, **Pixel pattern 24/7** (on/off), **Pause**, and **Exit**.

**Blank now** turns the picked screens black right away. They stay black until you use that screen again: move the mouse onto it, or type into a window that's on it.

Running `OledSaver.exe` again while it's already running just opens the settings window. Command-line options:

| Command | What it does |
|---|---|
| `OledSaver.exe` | Start, or open the settings if it's already running |
| `OledSaver.exe --tray` | Start quietly in the tray (used by "Start with Windows") |
| `OledSaver.exe --blank` | Blank the picked screens now. Handy for a desktop shortcut with a keyboard shortcut. |

## Good to know

<details>
<summary><b>The monitor stays on.</b> It wakes instantly, and your windows stay where they are.</summary>

OLED Saver covers the screen with pure black. It doesn't put the monitor into standby, so it wakes instantly and your windows don't get rearranged.
</details>

<details>
<summary><b>The pixel pattern slows burn-in; it doesn't stop it.</b></summary>

Static parts of the picture still wear more than their surroundings, just at about half the rate. Each lit pixel still runs at full brightness. Lowering the monitor's brightness usually extends panel life more for the same dimming. Keep your monitor's own OLED care features (pixel refresh, pixel shift) switched on.
</details>

<details>
<summary><b>If your screen never goes black,</b> some app is keeping the display on.</summary>

Some app is asking Windows to keep the display on. That's usually a video or a call, and occasionally an app that never lets go. The tray menu then says *"waiting, a video is playing"*. Close that app, or switch off *"Don't count me as away while a video is playing"*.
</details>

<details>
<summary><b>With the pixel pattern on, the mouse pointer stays visible.</b></summary>

The screen is still usable, so the pointer stays. If you leave the computer, park the pointer on another screen.
</details>

<details>
<summary><b>Privacy.</b> It never connects to the internet and stores nothing except its settings.</summary>

With "Don't let mouse movement wake a black screen" switched on, it counts clicks and key presses while a black screen is showing, to know when to wake it. It only counts that a key was pressed, never which key, and it stops listening as soon as the screen wakes.
</details>

## Reference

<details>
<summary><a id="settings-file"></a><b>Settings file</b></summary>

Settings are saved in `%APPDATA%\OledSaver\settings.ini`. Everything is in the settings window, except one option: `hidePatternFromCapture=0` makes the pixel pattern show up in screenshots and screen sharing.
</details>

<details>
<summary><a id="uninstall"></a><b>Uninstall</b></summary>

1. Open the settings, switch off **Start OLED Saver automatically when Windows starts**, and press **Save**.
2. Right-click the tray icon and choose **Exit**.
3. Delete `OledSaver.exe` and the folder `%APPDATA%\OledSaver`.
</details>

<details>
<summary><a id="build-from-source"></a><b>Build from source</b></summary>

No SDK needed. The C# compiler that ships with Windows (.NET Framework 4) is enough:

```
build.bat
```

This compiles `OledSaver.cs` into `OledSaver.exe`, with `app.ico` as its icon. Exit OLED Saver first, or the `.exe` will be locked. The code sticks to C# 5 syntax so that this built-in compiler can build it.
</details>

## License

[MIT](LICENSE)
