// OLED Saver - protects the monitors you choose from burn-in:
//   * turns them black when you're away, and/or
//   * shows a "pixel pattern" (every other pixel off, halves taking turns) when away or 24/7.
// Build: run build.bat (uses the C# compiler that ships with Windows, no install needed).
// Note: written in C# 5 syntax so the built-in .NET Framework compiler can build it.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("OLED Saver")]
[assembly: AssemblyDescription("Protects chosen monitors from burn-in")]
[assembly: AssemblyProduct("OLED Saver")]
[assembly: AssemblyVersion("1.6.0.0")]
[assembly: AssemblyFileVersion("1.6.0.0")]

namespace OledSaver
{
    static class Program
    {
        const string MutexName = @"Local\OledSaver.SingleInstance";
        const string BlankEventName = @"Local\OledSaver.BlankNow";
        const string ShowEventName = @"Local\OledSaver.ShowSettings";

        // OledSaver.exe          -> start (or, if already running, open the settings window)
        // OledSaver.exe --tray   -> start quietly in the tray (used by "Start with Windows")
        // OledSaver.exe --blank  -> turn the chosen screens black now
        [STAThread]
        static void Main(string[] args)
        {
            // OledSaver.exe --make-icon <file>  writes app.ico (used when building)
            if (args.Length == 2 && args[0] == "--make-icon") { Icons.SaveIco(args[1]); return; }

            bool blankArg = HasArg(args, "blank");
            bool trayArg = HasArg(args, "tray");

            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    if (trayArg && !blankArg) return;
                    Native.AllowAnyForeground(); // let the running copy bring its window to the front
                    Signal(blankArg ? BlankEventName : ShowEventName);
                    return;
                }

                Native.EnableDpiAwareness();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                using (var blankEvent = new EventWaitHandle(false, EventResetMode.AutoReset, BlankEventName))
                using (var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName))
                using (var app = new TrayApp(blankEvent, showEvent, blankArg, !trayArg && !blankArg))
                {
                    Application.Run(app);
                }
            }
        }

        static bool HasArg(string[] args, string name)
        {
            return args.Any(a => a.TrimStart('-', '/').Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        static void Signal(string name)
        {
            try { using (var ev = EventWaitHandle.OpenExisting(name)) ev.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
        }
    }

    // ------------------------------------------------------------------ tray app

    enum AwayMode { None, Black, Pattern }

    class TrayApp : ApplicationContext
    {
        const int TickMs = 250;
        const long GraceMs = 1000;
        const long PatternPreviewMs = 12000;

        class Watched
        {
            public DisplayInfo Display;
            public BlankForm Black;
            public PatternForm Pattern;
            public AwayMode Away;          // what's shown because you're away (or "Blank now")
            public bool WakeOnAnyInput;
            public long LastActiveMs;
            public long GraceUntilMs;
            public uint InputBaseline;
            public int PressBaseline;
            public bool Fullscreen;
            public long FullscreenCheckedMs = -100000;
        }

        readonly Settings settings;
        readonly EventWaitHandle blankEvent, showEvent;
        readonly NotifyIcon tray;
        readonly ContextMenuStrip menu;
        readonly System.Windows.Forms.Timer timer;
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Icon iconActive, iconPaused, iconApp;
        readonly List<Watched> watched = new List<Watched>();
        List<DisplayInfo> displays;
        SettingsForm settingsForm;

        // pixel pattern: which half of the pixels is off right now
        int patternPhase;
        long lastSwapMs;

        // previews started from the settings window
        readonly List<BlankForm> previewBlack = new List<BlankForm>();
        long previewBlackGraceUntil;
        uint previewBlackBaseline;
        bool previewBlackIgnoreMove;
        int previewBlackPressBaseline;
        readonly List<PatternForm> previewPattern = new List<PatternForm>();
        readonly HashSet<string> previewPatternKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long previewPatternUntil, previewPatternLastSwap, previewPatternSwapMs;
        int previewPatternPhase;

        // Requests are carried out on the next tick, so every overlay window is created and
        // positioned from the same (per-monitor DPI) context and lines up pixel-exactly.
        volatile bool displaysChanged;
        bool pendingApply, pendingBlankNow, pendingShowSettings;
        PreviewEventArgs pendingPreview;

        uint prevLastInput;
        Point prevCursor;

        // A playing video (any app asking Windows to keep the display on) counts as activity.
        bool videoPlaying;
        long lastVideoMs = long.MinValue / 4;

        // clicks / wheel / key presses, for "don't let mouse movement wake a black screen"
        readonly PressWatcher presses = new PressWatcher();
        int prevMousePresses, prevKeyPresses;

        public TrayApp(EventWaitHandle blankEvent, EventWaitHandle showEvent, bool blankOnStart, bool showOnStart)
        {
            this.blankEvent = blankEvent;
            this.showEvent = showEvent;
            settings = Settings.Load();

            int trayPx = Math.Max(16, SystemInformation.SmallIconSize.Width);
            iconActive = Icons.Make(false, trayPx);
            iconPaused = Icons.Make(true, trayPx);
            iconApp = Icons.MakeMultiSize();

            menu = new ContextMenuStrip();
            menu.Opening += delegate { BuildMenu(); };

            tray = new NotifyIcon();
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowSettings(); };

            displays = Displays.Enumerate();
            bool firstRun = !settings.Existed;
            if (firstRun)
            {
                foreach (var d in displays)
                    if (d.FriendlyName.IndexOf("OLED", StringComparison.OrdinalIgnoreCase) >= 0)
                        settings.Screens.Add(d.Key);
                settings.Save();
            }
            RebuildWatched();
            tray.Visible = true;
            UpdateTrayLook();

            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            pendingBlankNow = blankOnStart;
            pendingShowSettings = showOnStart || firstRun;

            prevLastInput = Native.LastInputTick();
            prevCursor = Native.CursorPos();
            timer = new System.Windows.Forms.Timer();
            timer.Interval = TickMs;
            timer.Tick += OnTick;
            timer.Start();
        }

        void OnDisplaySettingsChanged(object sender, EventArgs e) { displaysChanged = true; }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume) displaysChanged = true;
        }

        // ---------------------------------------------------------- main loop

        void OnTick(object sender, EventArgs e)
        {
            long now = clock.ElapsedMilliseconds;

            if (displaysChanged)
            {
                displaysChanged = false;
                displays = Displays.Enumerate();
                RebuildWatched();
            }
            if (pendingApply)
            {
                pendingApply = false;
                RebuildWatched();
                foreach (var w in watched) { w.Away = AwayMode.None; w.LastActiveMs = now; }
            }
            if (showEvent.WaitOne(0)) pendingShowSettings = true;
            if (blankEvent.WaitOne(0)) pendingBlankNow = true;
            if (pendingShowSettings) { pendingShowSettings = false; ShowSettings(); }
            if (pendingBlankNow) { pendingBlankNow = false; BlankNow(now); }
            if (pendingPreview != null)
            {
                var p = pendingPreview;
                pendingPreview = null;
                if (p.Pattern) StartPatternPreview(p, now); else StartBlackPreview(p.Keys, p.IgnoreMouseMove, now);
            }

            uint lastInput = Native.LastInputTick();
            uint idleMs = Native.MsSince(lastInput);
            Point cursor = Native.CursorPos();
            bool newInput = lastInput != prevLastInput;
            bool cursorMoved = cursor != prevCursor;
            prevLastInput = lastInput;
            prevCursor = cursor;

            int mousePresses = presses.MousePresses, keyPresses = presses.KeyPresses;
            bool mousePressed = mousePresses != prevMousePresses;
            bool keyPressed = keyPresses != prevKeyPresses;
            prevMousePresses = mousePresses;
            prevKeyPresses = keyPresses;
            int pressCount = presses.Total;

            videoPlaying = settings.KeepOnForVideo && Native.DisplayKeptOn();
            if (videoPlaying) lastVideoMs = now;
            long sinceVideo = now - lastVideoMs;

            UpdateBlackPreview(now, lastInput, pressCount);
            UpdatePatternPreview(now);

            if (now - lastSwapMs >= settings.PatternSwapSeconds * 1000L)
            {
                patternPhase ^= 1;
                lastSwapMs = now;
            }

            // Where is the focused window? (typing into it counts as "using that screen")
            Point fgCenter = new Point(int.MinValue, int.MinValue);
            IntPtr fg = Native.GetForegroundWindow();
            Native.RECT fr;
            if (fg != IntPtr.Zero && Native.GetWindowRect(fg, out fr))
                fgCenter = new Point(fr.Left + (fr.Right - fr.Left) / 2, fr.Top + (fr.Bottom - fr.Top) / 2);

            long timeoutMs = settings.TimeoutSeconds * 1000L;

            foreach (var w in watched)
            {
                Rectangle b = w.Display.Bounds;
                bool mouseHere = newInput && b.Contains(cursor);
                bool typingHere = newInput && !cursorMoved && b.Contains(fgCenter);
                bool activeHere = mouseHere || typingHere;
                // the same, but counting only clicks, wheel and keys (no mouse movement)
                bool pressedHere = ((mousePressed || keyPressed) && b.Contains(cursor)) || (keyPressed && b.Contains(fgCenter));

                // ---- are you away from this screen?
                if (w.Away != AwayMode.None)
                {
                    if (now < w.GraceUntilMs)
                    {
                        w.InputBaseline = lastInput;
                        w.PressBaseline = pressCount;
                    }
                    else
                    {
                        bool wake;
                        if (w.Away == AwayMode.Black && settings.IgnoreMouseMove && presses.Listening)
                            wake = w.WakeOnAnyInput ? pressCount != w.PressBaseline : pressedHere;
                        else
                            wake = w.WakeOnAnyInput ? lastInput != w.InputBaseline : activeHere;
                        if (wake || settings.Paused) { w.Away = AwayMode.None; w.LastActiveMs = now; }
                    }
                }
                else
                {
                    if (activeHere) w.LastActiveMs = now;
                    if (!settings.Paused && settings.IdleAction != IdleActions.None)
                    {
                        // the countdown starts from your last input, or from when the video stopped
                        bool due = Math.Min((long)idleMs, sinceVideo) >= timeoutMs ||
                                   (settings.PerScreen && Math.Min(now - w.LastActiveMs, sinceVideo) >= timeoutMs);
                        if (due && !(settings.SkipFullscreen && FullscreenOn(w, now)))
                        {
                            var mode = settings.IdleAction == IdleActions.Pattern ? AwayMode.Pattern : AwayMode.Black;
                            GoAway(w, mode, !settings.PerScreen, 0, now, lastInput);
                        }
                    }
                }

                // ---- what to show on it
                bool showBlack = w.Away == AwayMode.Black;
                bool showPattern = !showBlack && !settings.Paused
                                   && (w.Away == AwayMode.Pattern || settings.PatternAlways)
                                   && !previewPatternKeys.Contains(w.Display.Key);
                if (showPattern && settings.SkipFullscreen && FullscreenOn(w, now)) showPattern = false;

                SetBlack(w, showBlack);
                SetPattern(w, showPattern);
            }

            // Listen for clicks and key presses only while a black screen needs them.
            presses.Listen((settings.IgnoreMouseMove && watched.Any(x => x.Away == AwayMode.Black))
                           || (previewBlack.Count > 0 && previewBlackIgnoreMove));
        }

        void GoAway(Watched w, AwayMode mode, bool wakeOnAnyInput, long graceMs, long now, uint lastInput)
        {
            w.Away = mode;
            w.WakeOnAnyInput = wakeOnAnyInput;
            w.InputBaseline = lastInput;
            w.PressBaseline = presses.Total;
            w.GraceUntilMs = now + graceMs;
        }

        void SetBlack(Watched w, bool on)
        {
            if (on)
            {
                if (w.Black == null || w.Black.IsDisposed) w.Black = new BlankForm();
                w.Black.Cover(w.Display.Bounds); // also keeps it above anything that popped up
                w.Black.HidePointerIfHere();
            }
            else if (w.Black != null && !w.Black.IsDisposed && w.Black.Visible)
            {
                w.Black.Hide();
            }
        }

        void SetPattern(Watched w, bool on)
        {
            if (on)
            {
                if (w.Pattern == null || w.Pattern.IsDisposed) w.Pattern = new PatternForm(settings.HidePatternFromCapture);
                w.Pattern.Phase = patternPhase;
                w.Pattern.Cover(w.Display.Bounds);
            }
            else if (w.Pattern != null && !w.Pattern.IsDisposed && w.Pattern.Visible)
            {
                w.Pattern.Hide();
            }
        }

        bool FullscreenOn(Watched w, long now)
        {
            if (now - w.FullscreenCheckedMs >= 1000)
            {
                w.Fullscreen = Native.IsFullscreenAppOn(w.Display.Bounds);
                w.FullscreenCheckedMs = now;
            }
            return w.Fullscreen;
        }

        // "Blank now" stays black until you actually use that screen
        // (mouse moves onto it, or you type into a window on it).
        void BlankNow(long now)
        {
            if (watched.Count == 0)
            {
                tray.ShowBalloonTip(5000, "OLED Saver", "Pick a screen first: click the tray icon to open the settings.", ToolTipIcon.Info);
                return;
            }
            uint lastInput = Native.LastInputTick();
            foreach (var w in watched)
                if (w.Away != AwayMode.Black) GoAway(w, AwayMode.Black, false, GraceMs, now, lastInput);
        }

        // ---------------------------------------------------------- previews

        void StartBlackPreview(HashSet<string> keys, bool ignoreMouseMove, long now)
        {
            EndBlackPreview();
            foreach (var d in displays)
            {
                if (!keys.Contains(d.Key)) continue;
                var f = new BlankForm();
                f.Cover(d.Bounds);
                previewBlack.Add(f);
            }
            previewBlackBaseline = Native.LastInputTick();
            previewBlackPressBaseline = presses.Total;
            previewBlackIgnoreMove = ignoreMouseMove;
            previewBlackGraceUntil = now + GraceMs;
        }

        void UpdateBlackPreview(long now, uint lastInput, int pressCount)
        {
            if (previewBlack.Count == 0) return;
            if (now < previewBlackGraceUntil)
            {
                previewBlackBaseline = lastInput;
                previewBlackPressBaseline = pressCount;
                return;
            }
            bool end = previewBlackIgnoreMove && presses.Listening
                ? pressCount != previewBlackPressBaseline
                : lastInput != previewBlackBaseline;
            if (end) { EndBlackPreview(); return; }
            foreach (var f in previewBlack) { f.KeepOnTop(); f.HidePointerIfHere(); }
        }

        void EndBlackPreview()
        {
            foreach (var f in previewBlack) f.Dispose();
            previewBlack.Clear();
        }

        // The pattern preview runs for a fixed time (it's click-through, so you can keep working).
        void StartPatternPreview(PreviewEventArgs p, long now)
        {
            EndPatternPreview();
            foreach (var d in displays)
            {
                if (!p.Keys.Contains(d.Key)) continue;
                var f = new PatternForm(settings.HidePatternFromCapture);
                f.Cover(d.Bounds);
                previewPattern.Add(f);
                previewPatternKeys.Add(d.Key);
            }
            previewPatternUntil = now + PatternPreviewMs;
            previewPatternSwapMs = Math.Max(1, p.SwapSeconds) * 1000L;
            previewPatternLastSwap = now;
            previewPatternPhase = 0;
        }

        void UpdatePatternPreview(long now)
        {
            if (previewPattern.Count == 0) return;
            if (now >= previewPatternUntil) { EndPatternPreview(); return; }
            if (now - previewPatternLastSwap >= previewPatternSwapMs)
            {
                previewPatternPhase ^= 1;
                previewPatternLastSwap = now;
            }
            foreach (var f in previewPattern)
            {
                f.Phase = previewPatternPhase;
                f.KeepOnTop();
            }
        }

        void EndPatternPreview()
        {
            foreach (var f in previewPattern) f.Dispose();
            previewPattern.Clear();
            previewPatternKeys.Clear();
        }

        // ---------------------------------------------------------- screens

        void RebuildWatched()
        {
            long now = clock.ElapsedMilliseconds;
            var old = new Dictionary<string, Watched>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in watched) old[w.Display.Key] = w;

            var fresh = new List<Watched>();
            foreach (var d in displays)
            {
                if (!settings.Screens.Contains(d.Key)) continue;
                Watched w;
                if (old.TryGetValue(d.Key, out w))
                {
                    old.Remove(d.Key);
                    w.Display = d;               // overlays move to the new bounds on the next tick
                    w.FullscreenCheckedMs = -100000;
                }
                else
                {
                    w = new Watched { Display = d, LastActiveMs = now };
                }
                fresh.Add(w);
            }
            foreach (var w in old.Values) DisposeForms(w);

            watched.Clear();
            watched.AddRange(fresh);
            UpdateTrayLook();
        }

        static void DisposeForms(Watched w)
        {
            if (w.Black != null) w.Black.Dispose();
            if (w.Pattern != null) w.Pattern.Dispose();
        }

        // ---------------------------------------------------------- settings window

        void ShowSettings()
        {
            if (settingsForm != null && !settingsForm.IsDisposed)
            {
                if (settingsForm.WindowState == FormWindowState.Minimized) settingsForm.WindowState = FormWindowState.Normal;
                settingsForm.Activate();
                return;
            }

            // The settings window scales itself for each monitor (it's drawn by OLED Saver),
            // so like the overlays it's created per-monitor DPI aware and stays sharp everywhere.
            settingsForm = new SettingsForm(settings, displays, iconApp);
            settingsForm.Saved += delegate { pendingApply = true; UpdateTrayLook(); };
            settingsForm.PreviewRequested += delegate(object s, PreviewEventArgs e) { pendingPreview = e; };
            settingsForm.FormClosed += delegate { settingsForm = null; };
            settingsForm.Show();
            settingsForm.Activate();
        }

        // ---------------------------------------------------------- tray menu

        void BuildMenu()
        {
            var oldItems = menu.Items.Cast<ToolStripItem>().ToList();
            menu.Items.Clear();
            foreach (var it in oldItems) it.Dispose();

            var status = new ToolStripMenuItem(StatusText());
            status.Enabled = false;
            menu.Items.Add(status);
            menu.Items.Add(new ToolStripSeparator());

            var open = new ToolStripMenuItem("Settings...");
            open.Font = new Font(open.Font, FontStyle.Bold);
            open.Click += delegate { ShowSettings(); };
            menu.Items.Add(open);

            var blankNow = new ToolStripMenuItem("Blank now");
            blankNow.Enabled = watched.Count > 0;
            blankNow.Click += delegate { pendingBlankNow = true; };
            menu.Items.Add(blankNow);

            var always = new ToolStripMenuItem("Pixel pattern 24/7");
            always.Checked = settings.PatternAlways;
            always.Click += delegate { settings.PatternAlways = !settings.PatternAlways; settings.Save(); UpdateTrayLook(); };
            menu.Items.Add(always);

            var pause = new ToolStripMenuItem("Pause");
            pause.Checked = settings.Paused;
            pause.Click += delegate { settings.Paused = !settings.Paused; settings.Save(); UpdateTrayLook(); };
            menu.Items.Add(pause);

            menu.Items.Add(new ToolStripSeparator());
            var exit = new ToolStripMenuItem("Exit");
            exit.Click += delegate { ExitThread(); };
            menu.Items.Add(exit);
        }

        string WatchedNames()
        {
            return string.Join(", ", watched.Select(w => w.Display.FriendlyName));
        }

        string Summary()
        {
            var parts = new List<string>();
            string t = Settings.FormatTimeout(settings.TimeoutSeconds);
            if (settings.PatternAlways) parts.Add("pattern 24/7");
            if (settings.IdleAction == IdleActions.Black) parts.Add("black after " + t);
            else if (settings.IdleAction == IdleActions.Pattern && !settings.PatternAlways) parts.Add("pattern after " + t);
            return parts.Count == 0 ? "doing nothing" : string.Join(", ", parts);
        }

        string StatusText()
        {
            if (watched.Count == 0)
                return settings.Screens.Count == 0 ? "No screen chosen yet" : "Chosen screen is not connected";
            if (settings.Paused) return "Paused";
            if (watched.Any(w => w.Away == AwayMode.Black)) return WatchedNames() + " is black";
            if (videoPlaying && settings.IdleAction != IdleActions.None) return WatchedNames() + ": waiting, a video is playing";
            return WatchedNames() + ": " + Summary();
        }

        void UpdateTrayLook()
        {
            tray.Icon = settings.Paused ? iconPaused : iconActive;
            string text;
            if (watched.Count == 0) text = "OLED Saver - no screen chosen";
            else if (settings.Paused) text = "OLED Saver - paused";
            else text = "OLED Saver - " + WatchedNames() + ": " + Summary();
            tray.Text = text.Length > 63 ? text.Substring(0, 60) + "..." : text; // NotifyIcon limit is 63 chars
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                timer.Dispose();
                if (settingsForm != null && !settingsForm.IsDisposed) settingsForm.Dispose();
                EndBlackPreview();
                EndPatternPreview();
                presses.Dispose();
                tray.Visible = false;
                tray.Dispose();
                menu.Dispose();
                foreach (var w in watched) DisposeForms(w);
                iconActive.Dispose();
                iconPaused.Dispose();
                iconApp.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------ settings window
    //
    // OLED Saver draws its settings window itself, in the look of its icon, "Eclipse": true
    // black, with a blue corona wherever a screen is protected. The window lays itself out for
    // the scaling of the screen it opens on, and again when it's dragged to a screen with other
    // scaling, so it stays sharp on every monitor.

    class PreviewEventArgs : EventArgs
    {
        public HashSet<string> Keys;
        public bool Pattern;
        public int SwapSeconds;
        public bool IgnoreMouseMove;
    }

    class SettingsForm : Form
    {
        const int WM_DPICHANGED = 0x02E0;
        static readonly int[] QuickMinutes = { 1, 5, 10, 15, 30 };

        class Block
        {
            public string Text;
            public Font Font;
            public Color Color;
            public Rectangle Bounds;
            public TextFormatFlags Flags;
        }

        readonly Settings settings;
        readonly List<DisplayInfo> displays;
        readonly HashSet<string> selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly ToolTip tips = new ToolTip();
        readonly Panel host;   // scrolls the page, only if the screen is too small for it
        readonly Canvas page;
        readonly DeskMap map;
        readonly ChoiceTile[] tiles;
        readonly Stepper minutesBox, secondsBox, swapBox;
        readonly FlatButton[] chips;
        readonly PatternLens lens;
        readonly Toggle alwaysPatternBox, perScreenBox, ignoreMoveBox, fullscreenBox, videoBox, startupBox;
        readonly FlatButton previewBlackButton, previewPatternButton, saveButton, cancelButton;
        readonly List<SkinnedControl> parts = new List<SkinnedControl>();
        readonly List<Block> blocks = new List<Block>();
        readonly List<Rectangle> rules = new List<Rectangle>();
        readonly System.Windows.Forms.Timer patternClock = new System.Windows.Forms.Timer();
        Block statusBlock, choiceBlock;
        Rectangle markRect;
        Bitmap mark;
        Skin skin;
        int dpi, phase;
        string idleAction;

        public event EventHandler Saved;
        public event EventHandler<PreviewEventArgs> PreviewRequested;

        public SettingsForm(Settings settings, List<DisplayInfo> displays, Icon icon)
        {
            this.settings = settings;
            this.displays = displays;
            foreach (var d in displays)
                if (settings.Screens.Contains(d.Key)) selected.Add(d.Key);
            idleAction = settings.IdleAction;

            Text = "OLED Saver - Settings";
            Icon = icon;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.Manual;

            host = new Panel();
            host.Dock = DockStyle.Fill;
            host.AutoScroll = true;
            host.HandleCreated += delegate { Native.DarkScrollbars(host.Handle, skin != null && !skin.HighContrast); };
            page = new Canvas();
            page.Paint += PaintPage;
            host.Controls.Add(page);
            Controls.Add(host);

            // created in the order Tab moves through them
            map = Add(new DeskMap(displays, selected));
            map.SelectionChanged += delegate { SyncSelection(); };

            tiles = new[]
            {
                new ChoiceTile(IdleActions.Black, "Black", ChoiceTile.Eclipse),
                new ChoiceTile(IdleActions.Pattern, "Pixel pattern", ChoiceTile.Checkerboard),
                new ChoiceTile(IdleActions.None, "Do nothing", ChoiceTile.Showing),
            };
            for (int i = 0; i < tiles.Length; i++)
            {
                int index = i;
                Add(tiles[i]);
                tiles[i].Picked += delegate { PickIdleAction(tiles[index].Value); };
                tiles[i].Step += delegate(int delta)
                {
                    int next = (index + delta + tiles.Length) % tiles.Length;
                    PickIdleAction(tiles[next].Value);
                    tiles[next].Focus();
                };
            }

            minutesBox = Add(new Stepper(0, 1440, Math.Min(1440, settings.TimeoutSeconds / 60), "min", false));
            minutesBox.AccessibleName = "Minutes with no activity";
            secondsBox = Add(new Stepper(0, 59, settings.TimeoutSeconds % 60, "sec", true));
            secondsBox.AccessibleName = "Seconds with no activity";
            minutesBox.ValueChanged += delegate { SyncChips(); };
            secondsBox.ValueChanged += delegate { SyncChips(); };
            chips = new FlatButton[QuickMinutes.Length];
            for (int i = 0; i < chips.Length; i++)
            {
                int minutes = QuickMinutes[i];
                chips[i] = Add(new FlatButton(minutes.ToString(), ButtonLook.Chip));
                chips[i].TabStop = false; // the boxes above do the same from the keyboard
                chips[i].AccessibleName = minutes + (minutes == 1 ? " minute" : " minutes");
                chips[i].Click += delegate { minutesBox.Value = minutes; secondsBox.Value = 0; };
            }

            perScreenBox = Add(new Toggle("Count me as away from a screen whenever the mouse isn't on it",
                "Even while you're using your other screens. It comes back as soon as you use it again.", settings.PerScreen));

            lens = Add(new PatternLens());
            alwaysPatternBox = Add(new Toggle("Use the pixel pattern all the time (24/7), not only when I'm away", null, settings.PatternAlways));
            swapBox = Add(new Stepper(1, 3600, settings.PatternSwapSeconds, "sec", false));
            swapBox.AccessibleName = "Swap the two halves every, in seconds";

            ignoreMoveBox = Add(new Toggle("Don't let mouse movement wake a black screen",
                "Only a click, the scroll wheel or a key brings it back, so bumping the desk won't. Shift is a safe key to press.",
                settings.IgnoreMouseMove));
            fullscreenBox = Add(new Toggle("Leave a screen alone while a fullscreen video or game is showing on it", null, settings.SkipFullscreen));
            videoBox = Add(new Toggle("Don't count me as away while a video is playing, even in a window",
                "Uses the signal browsers and video players send Windows to keep the display on. Applies to all picked screens.",
                settings.KeepOnForVideo));
            startupBox = Add(new Toggle("Start OLED Saver automatically when Windows starts", null, Startup.IsEnabled()));

            previewBlackButton = Add(new FlatButton("Preview black", ButtonLook.Ghost));
            previewBlackButton.Glyph = FlatButton.EclipseGlyph;
            previewBlackButton.Click += delegate { OnPreview(false); };
            previewPatternButton = Add(new FlatButton("Preview pattern", ButtonLook.Ghost));
            previewPatternButton.Glyph = FlatButton.CheckerGlyph;
            previewPatternButton.Click += delegate { OnPreview(true); };
            tips.SetToolTip(previewPatternButton, "Shows the pixel pattern on the picked screens for 12 seconds,\nswapping at the interval set above.");
            ignoreMoveBox.CheckedChanged += delegate { UpdatePreviewTip(); };
            UpdatePreviewTip();
            saveButton = Add(new FlatButton("Save", ButtonLook.Solid));
            saveButton.Click += delegate { OnSave(); };
            cancelButton = Add(new FlatButton("Cancel", ButtonLook.Ghost));
            cancelButton.DialogResult = DialogResult.Cancel;
            cancelButton.Click += delegate { Close(); };
            AcceptButton = saveButton;
            CancelButton = cancelButton;

            patternClock.Interval = 1500;
            patternClock.Tick += delegate { phase ^= 1; lens.Phase = phase; tiles[1].Phase = phase; };
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

            PickIdleAction(idleAction);
            SyncChips();

            // Laid out for the screen with the mouse pointer (where the tray icon was clicked);
            // once the window exists, OnHandleCreated checks that screen's scaling and centres it.
            Point pointer = Cursor.Position;
            ApplyDpi(Native.DpiAt(pointer), null, false);
            Rectangle work = Screen.FromPoint(pointer).WorkingArea;
            ClientSize = new Size(Math.Min(page.Width, work.Width), Math.Min(page.Height, work.Height));
            Location = new Point(work.X + Math.Max(0, (work.Width - Width) / 2), work.Y + Math.Max(0, (work.Height - Height) / 2));
            SyncSelection();
        }

        T Add<T>(T part) where T : SkinnedControl
        {
            part.TabIndex = parts.Count;
            parts.Add(part);
            page.Controls.Add(part);
            return part;
        }

        // ---------------------------------------------------------- scaling

        void ApplyDpi(int newDpi, Point? topLeft, bool center)
        {
            dpi = newDpi;
            Skin old = skin;
            skin = new Skin(dpi / 96f);
            BackColor = host.BackColor = page.BackColor = skin.Bg;
            foreach (var p in parts) p.SetSkin(skin);
            int width = skin.S(1150), mapHeight = skin.S(212);
            if (!IsHandleCreated) page.Size = LayoutPage(width, mapHeight);
            else
            {
                // narrower if the screen is (the columns stack up below a width that can't fit three),
                // and on a short screen the desk gives up some height before anything has to scroll
                Rectangle work = Screen.FromHandle(Handle).WorkingArea;
                Size frame = Native.FrameSize(Handle, dpi);
                width = Math.Min(width, work.Width - frame.Width);
                page.Size = LayoutPage(width, mapHeight);
                int over = page.Height - (work.Height - frame.Height);
                if (over > 0) page.Size = LayoutPage(width, Math.Max(skin.S(140), mapHeight - over));
            }
            if (old != null) old.Dispose();
            if (IsHandleCreated)
            {
                FitWindow(topLeft, center);
                StyleTitleBar();
                Native.DarkScrollbars(host.Handle, !skin.HighContrast);
            }
            page.Invalidate(true);
        }

        void FitWindow(Point? topLeft, bool center)
        {
            Rectangle work = Screen.FromHandle(Handle).WorkingArea;
            Size frame = Native.FrameSize(Handle, dpi);
            int w = page.Width, h = page.Height;
            if (h > work.Height - frame.Height) { h = work.Height - frame.Height; w += Native.ScrollbarWidth(dpi); }
            w = Math.Min(w, work.Width - frame.Width);
            var size = new Size(w + frame.Width, h + frame.Height);
            Point at = topLeft.HasValue ? topLeft.Value : Location;
            if (center) at = new Point(work.X + (work.Width - size.Width) / 2, work.Y + (work.Height - size.Height) / 2);
            Native.SetBounds(Handle, at, size);
        }

        void StyleTitleBar()
        {
            if (skin.HighContrast) Native.SetTitleBar(Handle, false, -1, -1, -1); // -1: Windows' own colours
            else Native.SetTitleBar(Handle, true, 0x000000, 0x382E2C, 0xF5F4F4); // black bar, the icon's rim, ink
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int actual = Native.DpiOf(Handle);
            if (actual != dpi) ApplyDpi(actual, null, true);
            else
            {
                // same scaling, but the width may need to shrink for a narrow screen
                ApplyDpi(dpi, null, true);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DPICHANGED)
            {
                // dragged to a screen with other scaling: lay out again at the new size, where Windows suggests
                var r = (Native.RECT)Marshal.PtrToStructure(m.LParam, typeof(Native.RECT));
                ApplyDpi((int)((long)m.WParam & 0xFFFF), new Point(r.Left, r.Top), false);
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (!IsHandleCreated || IsDisposed || skin == null || skin.HighContrast == SystemInformation.HighContrast) return;
            BeginInvoke(new MethodInvoker(delegate { if (!IsDisposed) ApplyDpi(dpi, null, false); }));
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            patternClock.Start();
        }

        // ---------------------------------------------------------- layout

        Block Put(string text, Font font, Color color, int x, int y, int width, bool wrap)
        {
            var b = new Block();
            b.Text = text;
            b.Font = font;
            b.Color = color;
            b.Flags = wrap ? Skin.Wrap : Skin.OneLine;
            int h = wrap ? Skin.Measure(text, font, width, b.Flags).Height : Skin.LineHeight(font);
            b.Bounds = new Rectangle(x, y, Math.Max(1, width), h);
            blocks.Add(b);
            return b;
        }

        int Heading(string text, int x, int y, int width)
        {
            return Put(text, skin.HeadFont, skin.Ink, x, y, width, false).Bounds.Bottom + skin.S(14);
        }

        // Places everything for the current skin and returns the size of the page.
        Size LayoutPage(int width, int mapHeight)
        {
            Skin k = skin;
            blocks.Clear();
            rules.Clear();
            int pad = k.S(32), inner = width - 2 * pad;
            int y = k.S(24);

            // the mark, the name and what it does
            int markSize = k.S(44);
            if (mark != null) mark.Dispose();
            mark = Icons.Render(settings.Paused, markSize);
            markRect = new Rectangle(pad - k.S(3), y, markSize, markSize);
            int tx = pad + markSize + k.S(12);
            Put("OLED Saver", k.TitleFont, k.Ink, tx, y - k.S(4), inner - (tx - pad), false);
            Block tagline = Put("Protects the screens you pick from burn-in. Your other screens are left alone.",
                                k.TextFont, k.Ink2, tx, y + k.S(28), inner - (tx - pad), true);
            // how to use the desk below, or why nothing would happen (wraps on a narrow window)
            int hintWidth = inner - (tx - pad);
            int hintHeight = Math.Max(Skin.Measure(HintText, k.SmallFont, hintWidth, Skin.Wrap).Height,
                                      Skin.Measure(NothingPickedText, k.SmallFont, hintWidth, Skin.Wrap).Height);
            statusBlock = Put("", k.SmallFont, k.Muted, tx, tagline.Bounds.Bottom + k.S(5), hintWidth, true);
            statusBlock.Bounds = new Rectangle(tx, statusBlock.Bounds.Y, hintWidth, hintHeight);
            UpdateStatus();
            if (settings.Paused)
            {
                Block p = Put("Paused from the tray menu", k.LabelFont, k.Warm, pad, y + k.S(2), inner, false);
                p.Flags |= TextFormatFlags.Right;
            }
            y = statusBlock.Bounds.Bottom + k.S(2);

            // the desk
            map.Bounds = new Rectangle(pad - k.S(8), y, inner + k.S(16), mapHeight);
            y += mapHeight + k.S(10);
            rules.Add(new Rectangle(pad, y, inner, 0));
            y += k.S(26);

            // When I'm away / Pixel pattern / Options: three columns, or stacked on a narrow screen
            int gap = k.S(44);
            int columns = inner >= k.S(900) ? 3 : inner >= k.S(560) ? 2 : 1;
            int col = (inner - (columns - 1) * gap) / columns;
            int x2 = pad + col + gap, x3 = pad + 2 * (col + gap);
            int bottom;
            if (columns == 3)
            {
                bottom = Math.Max(LayoutAway(pad, y, col), Math.Max(LayoutPattern(x2, y, col), LayoutOptions(x3, y, col)));
                rules.Add(new Rectangle(x2 - gap / 2, y + k.S(4), 0, bottom - y - k.S(4)));
                rules.Add(new Rectangle(x3 - gap / 2, y + k.S(4), 0, bottom - y - k.S(4)));
            }
            else if (columns == 2)
            {
                int left = LayoutAway(pad, y, col);
                left = LayoutOptions(pad, left + k.S(36), col);
                bottom = Math.Max(left, LayoutPattern(x2, y, col));
                rules.Add(new Rectangle(x2 - gap / 2, y + k.S(4), 0, bottom - y - k.S(4)));
            }
            else
            {
                bottom = LayoutAway(pad, y, col);
                bottom = LayoutPattern(pad, bottom + k.S(36), col);
                bottom = LayoutOptions(pad, bottom + k.S(36), col);
            }
            y = bottom + k.S(30);

            // the buttons, and a word about the tray
            int bh = k.S(40), x = pad;
            foreach (var b in new[] { previewBlackButton, previewPatternButton })
            {
                int w = b.PreferredWidth();
                b.Bounds = new Rectangle(x, y, w, bh);
                x += w + k.S(10);
            }
            int cw = Math.Max(k.S(108), cancelButton.PreferredWidth()), sw = Math.Max(k.S(108), saveButton.PreferredWidth());
            int right = pad + inner;
            if (x + sw + cw + k.S(20) > right) { y += bh + k.S(10); }  // narrow: Save and Cancel go on their own row
            cancelButton.Bounds = new Rectangle(right - cw, y, cw, bh);
            saveButton.Bounds = new Rectangle(right - cw - k.S(10) - sw, y, sw, bh);
            y += bh + k.S(16);
            Block note = Put("Closing this window keeps OLED Saver running in the tray, near the clock. " +
                             "To quit it completely, right-click the tray icon and choose Exit.", k.SmallFont, k.Muted, pad, y, inner, true);
            y = note.Bounds.Bottom + k.S(24);
            return new Size(width, y);
        }

        int LayoutAway(int x, int y, int w)
        {
            Skin k = skin;
            y = Heading("When I'm away", x, y, w);
            int gap = k.S(10), inset = ChoiceTile.Inset(k);
            int tw = (w - 2 * gap) / 3, th = k.S(106);
            for (int i = 0; i < tiles.Length; i++)
                tiles[i].Bounds = new Rectangle(x + i * (tw + gap) - inset, y - inset, tw + 2 * inset, th + 2 * inset);
            y += th + k.S(12);
            // what the picked one does; as tall as the longest of the three, so nothing jumps
            int h = 0;
            foreach (var t in tiles) h = Math.Max(h, Skin.Measure(ChoiceText(t.Value), k.SmallFont, w, Skin.Wrap).Height);
            choiceBlock = Put(ChoiceText(idleAction), k.SmallFont, k.Muted, x, y, w, true);
            choiceBlock.Bounds = new Rectangle(x, y, w, h);
            y += h + k.S(18);
            y = Put("After this long with no activity", k.SmallFont, k.Ink2, x, y, w, true).Bounds.Bottom + k.S(8);
            int sh = k.S(62), mw = k.S(126);
            minutesBox.Bounds = new Rectangle(x, y, mw, sh);
            secondsBox.Bounds = new Rectangle(x + mw + k.S(10), y, k.S(112), sh);
            y += sh + k.S(12);
            int cx = x, chipHeight = k.S(28);
            foreach (var c in chips)
            {
                int cw = Math.Max(chipHeight + k.S(8), c.PreferredWidth());
                c.Bounds = new Rectangle(cx, y, cw, chipHeight);
                cx += cw + k.S(6);
            }
            Put("minutes", k.SmallFont, k.Muted, cx + k.S(4), y + (chipHeight - Skin.LineHeight(k.SmallFont)) / 2,
                Math.Max(1, x + w - cx - k.S(4)), false);
            y += chipHeight + k.S(22);
            perScreenBox.Bounds = new Rectangle(x, y, w, perScreenBox.HeightFor(w));
            return perScreenBox.Bottom;
        }

        int LayoutPattern(int x, int y, int w)
        {
            Skin k = skin;
            y = Heading("Pixel pattern", x, y, w);
            lens.Bounds = new Rectangle(x, y, w, k.S(104));
            y += k.S(104) + k.S(14);
            y = Put("Every other pixel goes dark in a fine checkerboard while the screen keeps showing everything. " +
                    "The two halves take turns, so each pixel rests half the time. " +
                    "It looks about half as bright, and you can still use it normally.",
                    k.SmallFont, k.Muted, x, y, w, true).Bounds.Bottom + k.S(14);
            alwaysPatternBox.Bounds = new Rectangle(x, y, w, alwaysPatternBox.HeightFor(w));
            y = alwaysPatternBox.Bottom + k.S(14);
            y = Put("Swap the two halves every", k.SmallFont, k.Ink2, x, y, w, true).Bounds.Bottom + k.S(8);
            swapBox.Bounds = new Rectangle(x, y, k.S(126), k.S(62));
            return y + k.S(62);
        }

        int LayoutOptions(int x, int y, int w)
        {
            Skin k = skin;
            y = Heading("Options", x, y, w);
            var list = new[] { ignoreMoveBox, fullscreenBox, videoBox, startupBox };
            for (int i = 0; i < list.Length; i++)
            {
                if (i > 0) y += k.S(14);
                list[i].Bounds = new Rectangle(x, y, w, list[i].HeightFor(w));
                y = list[i].Bottom;
            }
            return y;
        }

        void PaintPage(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(skin.Bg);
            if (mark != null)
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(mark, markRect);
            }
            using (var pen = new Pen(skin.Line))
                foreach (var r in rules) g.DrawLine(pen, r.Left, r.Top, r.Right, r.Bottom);
            foreach (var b in blocks)
                if (b.Text.Length > 0 && b.Bounds.IntersectsWith(e.ClipRectangle))
                    TextRenderer.DrawText(g, b.Text, b.Font, b.Bounds, b.Color, b.Flags);
        }

        // ---------------------------------------------------------- state

        static string ChoiceText(string value)
        {
            if (value == IdleActions.Pattern) return "Keeps showing the screen, with the pixel pattern.";
            if (value == IdleActions.None) return "Leaves it as it is. A 24/7 pattern, if on, still runs.";
            return "Turns the screen black until you use it again.";
        }

        void PickIdleAction(string value)
        {
            idleAction = value;
            foreach (var t in tiles) t.Checked = t.Value == value;
            if (choiceBlock != null)
            {
                choiceBlock.Text = ChoiceText(value);
                page.Invalidate(choiceBlock.Bounds);
            }
        }

        void SyncChips()
        {
            for (int i = 0; i < chips.Length; i++)
                chips[i].Selected = minutesBox.Value == QuickMinutes[i] && secondsBox.Value == 0;
        }

        const string HintText = "Click a screen below to protect it, or to leave it alone. You can pick more than one.";
        const string NothingPickedText = "Pick at least one screen below, or OLED Saver won't do anything.";

        void UpdateStatus()
        {
            if (statusBlock == null) return;
            bool none = selected.Count == 0;
            statusBlock.Text = none ? NothingPickedText : HintText;
            statusBlock.Color = none ? skin.Warm : skin.Muted;
            page.Invalidate(statusBlock.Bounds);
        }

        void SyncSelection()
        {
            map.Invalidate();
            UpdateStatus();
            previewBlackButton.Enabled = selected.Count > 0;
            previewPatternButton.Enabled = selected.Count > 0;
        }

        void OnPreview(bool pattern)
        {
            if (selected.Count == 0 || PreviewRequested == null) return;
            var e = new PreviewEventArgs();
            e.Keys = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
            e.Pattern = pattern;
            e.SwapSeconds = swapBox.Value;
            e.IgnoreMouseMove = ignoreMoveBox.Checked;
            PreviewRequested(this, e);
        }

        void UpdatePreviewTip()
        {
            tips.SetToolTip(previewBlackButton, "Turns the picked screens black right now.\n" +
                (ignoreMoveBox.Checked ? "Click or press a key to bring them back." : "Move the mouse or press a key to bring them back."));
        }

        void OnSave()
        {
            int total = minutesBox.Value * 60 + secondsBox.Value;
            if (total < 5)
            {
                MessageBox.Show(this, "Please set at least 5 seconds.", "OLED Saver", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (selected.Count == 0 &&
                MessageBox.Show(this, "No screen is picked, so OLED Saver won't do anything.\n\nSave anyway?", "OLED Saver",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            CopyTo(settings, total);
            string error = settings.Save();
            if (error != null)
                MessageBox.Show(this, "Couldn't save the settings:\n" + error, "OLED Saver", MessageBoxButtons.OK, MessageBoxIcon.Warning);

            try { Startup.Set(startupBox.Checked); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't change the Windows startup setting:\n" + ex.Message, "OLED Saver",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            if (Saved != null) Saved(this, EventArgs.Empty);
            Close();
        }

        // Puts what the window shows into the settings (saving is up to the caller).
        void CopyTo(Settings s, int totalSeconds)
        {
            s.TimeoutSeconds = totalSeconds;
            // Keep screens that are picked but not connected right now (e.g. switched off).
            var disconnected = s.Screens.Where(k => !displays.Any(d => string.Equals(d.Key, k, StringComparison.OrdinalIgnoreCase))).ToList();
            s.Screens.Clear();
            foreach (var k in disconnected) s.Screens.Add(k);
            foreach (var k in selected) s.Screens.Add(k);
            s.IdleAction = idleAction;
            s.PerScreen = perScreenBox.Checked;
            s.IgnoreMouseMove = ignoreMoveBox.Checked;
            s.PatternAlways = alwaysPatternBox.Checked;
            s.PatternSwapSeconds = swapBox.Value;
            s.SkipFullscreen = fullscreenBox.Checked;
            s.KeepOnForVideo = videoBox.Checked;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
                patternClock.Dispose();
                tips.Dispose();
                if (mark != null) mark.Dispose();
            }
            base.Dispose(disposing);
            if (disposing && skin != null) { skin.Dispose(); skin = null; }
        }
    }

    // The window's colours, fonts and sizes at one scale. With Windows' High Contrast on, it
    // uses the system's colours and leaves out the glows.
    sealed class Skin : IDisposable
    {
        public readonly float Scale;
        public readonly bool HighContrast;
        public readonly Color Bg, Ink, Ink2, Muted, Line, Edge, EdgeHot, Wash, Bezel, Panel, Moon, MoonInk, Hot, Deep, Warm,
                              Disabled, MoonBody, Spark, SolidFill, SolidHot, SolidText, ChipFill;
        public readonly Font TitleFont, HeadFont, TextFont, LabelFont, SmallFont, MonoFont, DigitFont;

        public const TextFormatFlags Wrap = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl;
        public const TextFormatFlags OneLine = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        public const TextFormatFlags Centered = OneLine | TextFormatFlags.HorizontalCenter;

        static HashSet<string> installed;

        public Skin(float scale)
        {
            Scale = scale;
            HighContrast = SystemInformation.HighContrast;
            if (HighContrast)
            {
                Bg = Panel = Wash = MoonBody = ChipFill = SystemColors.Window;
                Ink = Ink2 = Muted = Line = Edge = EdgeHot = Bezel = Warm = SystemColors.WindowText;
                Moon = MoonInk = Hot = Deep = Spark = SolidFill = SolidHot = SystemColors.Highlight;
                SolidText = SystemColors.HighlightText;
                Disabled = SystemColors.GrayText;
            }
            else
            {
                // the website's palette, and the icon's corona
                Bg = MoonBody = Color.Black;
                Ink = Rgb(0xF4F4F5); Ink2 = Rgb(0xC4C4CC); Muted = Rgb(0x9A9AA6);
                Line = Rgb(0x1C1C22); Edge = Rgb(0x5E606C); EdgeHot = Rgb(0x8A8C98); Wash = Rgb(0x141419);
                Bezel = Rgb(0x232329); Panel = Rgb(0x0A0A0D);
                Moon = Rgb(0x6EBEFF); MoonInk = Rgb(0x9FD3FF); Hot = Rgb(0xDFF1FF); Deep = Rgb(0x2A6FC4);
                Warm = Rgb(0xFFBE46); Disabled = Rgb(0x5A5A64); Spark = Color.White;
                SolidFill = Ink; SolidHot = Color.White; SolidText = Color.Black; ChipFill = Rgb(0x0B1726);
            }
            TitleFont = MakeFont(27, "Segoe UI Variable Display Semib", "Segoe UI Semibold");
            HeadFont = MakeFont(16.5f, "Segoe UI Variable Text Semibold", "Segoe UI Semibold");
            TextFont = MakeFont(14.5f, "Segoe UI Variable Text", "Segoe UI");
            LabelFont = MakeFont(13.5f, "Segoe UI Variable Text Semibold", "Segoe UI Semibold");
            SmallFont = MakeFont(13, "Segoe UI Variable Text", "Segoe UI");
            MonoFont = MakeFont(11.5f, "Cascadia Mono", "Consolas");
            DigitFont = MakeFont(29, "Segoe UI Variable Display Semib", "Segoe UI Semibold");
        }

        static Color Rgb(int rgb) { return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }

        Font MakeFont(float px, params string[] families)
        {
            if (installed == null)
            {
                installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var all = new InstalledFontCollection())
                    foreach (var f in all.Families) installed.Add(f.Name);
            }
            foreach (var name in families)
            {
                if (!installed.Contains(name)) continue;
                try { return new Font(name, px * Scale, FontStyle.Regular, GraphicsUnit.Pixel); }
                catch (ArgumentException) { }
            }
            return new Font(SystemFonts.MessageBoxFont.FontFamily, px * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        public int S(float v) { return (int)Math.Round(v * Scale); }
        public float F(float v) { return v * Scale; }

        public static Color Mix(Color a, Color b, float t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb((int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t),
                                  (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        public static Size Measure(string text, Font font, int width, TextFormatFlags flags)
        {
            return TextRenderer.MeasureText(text, font, new Size(Math.Max(1, width), int.MaxValue), flags);
        }

        public static int LineHeight(Font font)
        {
            return TextRenderer.MeasureText("Ag", font, new Size(int.MaxValue, int.MaxValue), OneLine).Height;
        }

        // Light leaking out around a black shape, bright at its edge and fading out: the corona.
        void Corona(Graphics g, Func<float, GraphicsPath> shapeAt, float spread, float strength)
        {
            if (HighContrast || strength <= 0.01f || spread < 1) return;
            int bands = Math.Max(4, (int)Math.Ceiling(spread / Math.Max(1f, F(1.2f))));
            float step = spread / bands;
            for (int i = 0; i < bands; i++)
            {
                float d = (i + 0.5f) * step, t = d / spread; // t: 0 at the edge, 1 at the outside
                int a = (int)Math.Round(255 * strength * 0.6 * Math.Pow(1 - t, 2.1));
                if (a <= 0) continue;
                using (var path = shapeAt(d))
                using (var pen = new Pen(Color.FromArgb(Math.Min(255, a), Mix(Moon, Deep, t)), step + 0.4f))
                    g.DrawPath(pen, path);
            }
        }

        public void CoronaRect(Graphics g, RectangleF r, float radius, float spread, float strength)
        {
            Corona(g, d => Icons.Rounded(RectangleF.Inflate(r, d, d), radius + d), spread, strength);
        }

        public void CoronaCircle(Graphics g, PointF c, float r, float spread, float strength)
        {
            Corona(g, d => Circle(c, r + d), spread, strength);
        }

        static GraphicsPath Circle(PointF c, float r)
        {
            var p = new GraphicsPath();
            p.AddEllipse(c.X - r, c.Y - r, 2 * r, 2 * r);
            return p;
        }

        // A black moon with a bright rim and its corona: "on", in OLED Saver's look.
        public void Eclipse(Graphics g, PointF c, float r, float spread, float strength)
        {
            CoronaCircle(g, c, r, spread, strength);
            using (var b = new SolidBrush(MoonBody)) g.FillEllipse(b, c.X - r, c.Y - r, 2 * r, 2 * r);
            using (var pen = new Pen(HighContrast ? Hot : Color.FromArgb(225, Hot), Math.Max(1f, F(1.1f))))
                g.DrawEllipse(pen, c.X - r, c.Y - r, 2 * r, 2 * r);
        }

        // The diamond-ring spark from the icon: where the light breaks out first.
        public void Sparkle(Graphics g, PointF c, float size)
        {
            if (size < 1) return;
            CoronaCircle(g, c, 0, size * 1.15f, 0.85f);
            float d = Math.Max(F(0.55f), size * 0.1f);
            using (var b = new SolidBrush(Spark))
            {
                g.FillPolygon(b, new[] {
                    new PointF(c.X - size, c.Y), new PointF(c.X - d, c.Y - d), new PointF(c.X, c.Y - size), new PointF(c.X + d, c.Y - d),
                    new PointF(c.X + size, c.Y), new PointF(c.X + d, c.Y + d), new PointF(c.X, c.Y + size), new PointF(c.X - d, c.Y + d) });
                g.FillEllipse(b, c.X - d * 1.7f, c.Y - d * 1.7f, d * 3.4f, d * 3.4f);
            }
        }

        // A bright picture (what a screen shows), as on the website: a low sun over a dusk gradient.
        public static void Scene(Graphics g, Rectangle r)
        {
            if (r.Width < 2 || r.Height < 2) return;
            var grow = Rectangle.Inflate(r, 1, 1); // GDI+ wraps the gradient's last colour onto the first pixel otherwise
            using (var lg = new LinearGradientBrush(grow, Color.Black, Color.Black, 28f))
            {
                var blend = new ColorBlend();
                blend.Colors = new[] { Rgb(0x1E3A8A), Rgb(0x7C3AED), Rgb(0xF472B6), Rgb(0xFBBF24) };
                blend.Positions = new[] { 0f, 0.45f, 0.72f, 1f };
                lg.InterpolationColors = blend;
                g.FillRectangle(lg, r);
            }
            float sr = Math.Min(r.Width, r.Height) * 0.2f;
            float sx = r.X + r.Width * 0.3f, sy = r.Y + r.Height * 0.38f;
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var sun = new SolidBrush(Rgb(0xFFD27A))) g.FillEllipse(sun, sx - sr, sy - sr, 2 * sr, 2 * sr);
            g.SmoothingMode = old;
        }

        // Every other pixel (cell) black, like the pixel pattern itself.
        public static void Checker(Graphics g, Rectangle r, int cell, int phase)
        {
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.None;
            for (int y = r.Top, row = 0; y < r.Bottom; y += cell, row++)
                for (int x = r.Left, col = 0; x < r.Right; x += cell, col++)
                    if (((row + col + phase) & 1) == 0)
                        g.FillRectangle(Brushes.Black, x, y, Math.Min(cell, r.Right - x), Math.Min(cell, r.Bottom - y));
            g.SmoothingMode = old;
        }

        // Fills a shape with a picture, with smooth (anti-aliased) edges, which clipping can't give.
        public static void FillWith(Graphics g, GraphicsPath shape, Bitmap art, PointF origin)
        {
            using (var brush = new TextureBrush(art))
            {
                brush.WrapMode = WrapMode.Clamp;
                brush.TranslateTransform(origin.X, origin.Y);
                g.FillPath(brush, shape);
            }
        }

        public void Dispose()
        {
            TitleFont.Dispose(); HeadFont.Dispose(); TextFont.Dispose(); LabelFont.Dispose();
            SmallFont.Dispose(); MonoFont.Dispose(); DigitFont.Dispose();
        }
    }

    // A control that draws itself with the window's skin.
    class SkinnedControl : Control
    {
        protected Skin skin;

        public SkinnedControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.StandardDoubleClick, false); // two quick clicks are two clicks
        }

        public virtual void SetSkin(Skin s)
        {
            skin = s;
            BackColor = s.Bg;
            Invalidate();
        }

        // a focus ring only while you use the keyboard, like Windows' own controls
        protected bool KeyboardFocus { get { return Focused && ShowFocusCues; } }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnChangeUICues(UICuesEventArgs e) { base.OnChangeUICues(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected void FocusRing(Graphics g, RectangleF r, float radius)
        {
            using (var path = Icons.Rounded(r, radius))
            using (var pen = new Pen(skin.Ink, skin.F(2)))
                g.DrawPath(pen, path);
        }
    }

    // The page the window's text is painted on; it holds all the other parts.
    class Canvas : Control
    {
        public Canvas()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
        }
    }

    // Your monitors as they stand on your desk. A protected screen is a black moon with a blue
    // corona; a screen left alone is a dim outline. Click one, or use the arrows and Space, to switch it.
    class DeskMap : SkinnedControl
    {
        readonly List<DisplayInfo> displays;
        readonly HashSet<string> selected;
        readonly float[] glow;
        readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer();
        RectangleF[] screens = new RectangleF[0];
        float deskY;
        int hover = -1, current;

        public event EventHandler SelectionChanged;

        public DeskMap(List<DisplayInfo> displays, HashSet<string> selected)
        {
            this.displays = displays;
            this.selected = selected;
            glow = new float[displays.Count];
            current = -1;
            for (int i = 0; i < displays.Count; i++)
            {
                glow[i] = IsOn(i) ? 1 : 0;
                if (current < 0 && IsOn(i)) current = i;
            }
            if (current < 0) current = Math.Max(0, displays.FindIndex(d => d.Primary));
            TabStop = displays.Count > 0;
            AccessibleName = "Screens to protect";
            AccessibleRole = AccessibleRole.List;
            anim.Interval = 15;
            anim.Tick += delegate { Animate(); };
        }

        bool IsOn(int i) { return selected.Contains(displays[i].Key); }

        string Describe(int i)
        {
            DisplayInfo d = displays[i];
            string s = d.FriendlyName;
            if (d.Position.Length > 0) s += ", " + d.Position;
            s += ", " + d.Bounds.Width + " by " + d.Bounds.Height;
            if (d.Primary) s += ", main display";
            return s;
        }

        void Arrange()
        {
            int n = displays.Count;
            if (screens.Length != n) screens = new RectangleF[n];
            if (n == 0) return;
            Rectangle all = displays[0].Bounds;
            foreach (var d in displays) all = Rectangle.Union(all, d.Bounds);
            Skin k = skin;
            float top = k.F(22), side = k.F(30), stand = k.F(18), labels = k.F(48);
            float availW = Width - 2 * side, availH = Height - top - stand - labels;
            float scale = Math.Min(availW / all.Width, availH / all.Height);
            float ox = (Width - all.Width * scale) / 2f, oy = top + (availH - all.Height * scale);
            float gap = k.F(5), bottom = 0;
            for (int i = 0; i < n; i++)
            {
                Rectangle b = displays[i].Bounds;
                var r = new RectangleF(ox + (b.X - all.X) * scale, oy + (b.Y - all.Y) * scale, b.Width * scale, b.Height * scale);
                r.Inflate(-gap, -gap);
                screens[i] = r;
                bottom = Math.Max(bottom, r.Bottom);
            }
            deskY = bottom + stand;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Skin k = skin;
            Graphics g = e.Graphics;
            g.Clear(k.Bg);
            if (displays.Count == 0)
            {
                TextRenderer.DrawText(g, "No screens found.", k.TextFont, ClientRectangle, k.Warm, Skin.Centered | TextFormatFlags.VerticalCenter);
                return;
            }
            Arrange();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float radius = k.F(7);

            // the desk the stands rest on: a faint line that fades out at both ends
            float left = screens.Min(r => r.Left) - k.F(60), right = screens.Max(r => r.Right) + k.F(60);
            using (var brush = new LinearGradientBrush(new PointF(left - 1, 0), new PointF(right + 1, 0), Color.Transparent, Color.Transparent))
            {
                var blend = new ColorBlend();
                blend.Colors = new[] { Color.FromArgb(0, k.Line), k.Line, k.Line, Color.FromArgb(0, k.Line) };
                blend.Positions = new[] { 0f, 0.2f, 0.8f, 1f };
                brush.InterpolationColors = blend;
                g.FillRectangle(brush, left, deskY, right - left, Math.Max(1f, k.F(1)));
            }

            // coronas first, so a screen stands in front of its neighbour's light
            for (int i = 0; i < screens.Length; i++)
            {
                float s = glow[i];
                if (i == hover) s = Math.Max(s, 0.3f) + (IsOn(i) ? 0.15f : 0);
                k.CoronaRect(g, screens[i], radius, k.F(22), s);
            }
            for (int i = 0; i < screens.Length; i++) DrawScreen(g, i, radius);
        }

        void DrawScreen(Graphics g, int i, float radius)
        {
            Skin k = skin;
            DisplayInfo d = displays[i];
            RectangleF r = screens[i];
            bool on = IsOn(i), hot = i == hover;
            float s = glow[i];

            // the stand
            float neck = Math.Max(k.F(7), Math.Min(k.F(30), r.Width * 0.14f));
            using (var b = new SolidBrush(k.Bezel))
            {
                g.FillRectangle(b, r.X + (r.Width - neck) / 2, r.Bottom, neck, deskY - r.Bottom);
                using (var foot = Icons.Rounded(new RectangleF(r.X + (r.Width - neck * 2.8f) / 2, deskY - k.F(3), neck * 2.8f, k.F(4)), k.F(2)))
                    g.FillPath(b, foot);
            }

            // the screen: a black moon with a bright rim, or a dim outline
            using (var path = Icons.Rounded(r, radius))
            {
                using (var fill = new SolidBrush(on ? k.MoonBody : k.Panel)) g.FillPath(fill, path);
                Color edge = on ? Skin.Mix(k.EdgeHot, k.Hot, s) : (hot ? k.EdgeHot : k.Edge);
                using (var pen = new Pen(edge, on ? k.F(1.4f) : k.F(1))) g.DrawPath(pen, path);
            }
            if (on) k.Sparkle(g, new PointF(r.Right - radius * 0.55f, r.Top + radius * 0.55f), k.F(9) * s);

            // its name and resolution
            const TextFormatFlags flags = Skin.Centered;
            string res = d.Bounds.Width + " × " + d.Bounds.Height;
            Rectangle tr = Rectangle.Round(RectangleF.Inflate(r, -k.F(5), -k.F(4)));
            using (var nf = Fit(g, d.FriendlyName, k.LabelFont, tr.Width, 0.6f))
            {
                int lines = 1;
                Font rf = Fit(g, res, k.MonoFont, tr.Width, 0.85f);
                if (TextRenderer.MeasureText(g, res, rf, new Size(int.MaxValue, int.MaxValue), Skin.OneLine).Width > tr.Width)
                {
                    rf.Dispose();
                    lines = 2;
                    string wider = d.Bounds.Width + " ×";
                    rf = Fit(g, wider, k.MonoFont, tr.Width, 0.7f);
                    if (TextRenderer.MeasureText(g, wider, rf, new Size(int.MaxValue, int.MaxValue), Skin.OneLine).Width > tr.Width)
                        lines = 0; // too narrow for numbers: the name alone
                }
                using (rf)
                {
                    int nh = Skin.LineHeight(nf), lh = Skin.LineHeight(rf), rh = lh * lines;
                    bool both = lines > 0 && tr.Height >= nh + rh + k.S(4);
                    int ty = tr.Y + (tr.Height - (both ? nh + rh + k.S(2) : nh)) / 2;
                    TextRenderer.DrawText(g, d.FriendlyName, nf, new Rectangle(tr.X, ty, tr.Width, nh), on ? k.Ink : k.Ink2, flags);
                    if (both)
                    {
                        Color c = on ? k.MoonInk : k.Muted;
                        int ry = ty + nh + k.S(2);
                        if (lines == 1) TextRenderer.DrawText(g, res, rf, new Rectangle(tr.X, ry, tr.Width, lh), c, flags);
                        else
                        {
                            TextRenderer.DrawText(g, d.Bounds.Width + " ×", rf, new Rectangle(tr.X, ry, tr.Width, lh), c, flags);
                            TextRenderer.DrawText(g, d.Bounds.Height.ToString(), rf, new Rectangle(tr.X, ry + lh, tr.Width, lh), c, flags);
                        }
                    }
                }
            }

            // under the desk: what happens to it, and where it is
            int lw = (int)(r.Width + k.F(14)), lx = (int)(r.X + r.Width / 2 - lw / 2f);
            int ly = (int)(deskY + k.F(9));
            int sh = Skin.LineHeight(k.LabelFont);
            using (var sf = Fit(g, on ? "Protected" : "Left alone", k.LabelFont, lw, 0.6f))
                TextRenderer.DrawText(g, on ? "Protected" : "Left alone", sf, new Rectangle(lx, ly, lw, sh), on ? k.MoonInk : k.Muted, flags);
            string where = d.Position;
            if (d.Primary) where += (where.Length > 0 ? " · " : "") + "main display";
            if (where.Length > 0)
                TextRenderer.DrawText(g, where, k.MonoFont, new Rectangle(lx - k.S(4), ly + sh + k.S(1), lw + k.S(8), Height - ly - sh),
                                      k.Muted, Skin.Wrap | TextFormatFlags.HorizontalCenter);

            if (KeyboardFocus && i == current)
                FocusRing(g, RectangleF.Inflate(r, k.F(6), k.F(6)), radius + k.F(6));
        }

        // Shrinks a font (down to a share of its size) so a name fits a narrow screen, e.g. a portrait monitor.
        static Font Fit(Graphics g, string text, Font f, int width, float least)
        {
            float size = f.Size;
            var font = new Font(f.FontFamily, size, f.Style, GraphicsUnit.Pixel);
            while (size > f.Size * least &&
                   TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, int.MaxValue), Skin.OneLine).Width > width)
            {
                font.Dispose();
                size *= 0.93f;
                font = new Font(f.FontFamily, size, f.Style, GraphicsUnit.Pixel);
            }
            return font;
        }

        int HitTest(Point p)
        {
            for (int i = 0; i < screens.Length; i++)
            {
                RectangleF r = screens[i];
                // the screen, its stand and its words below
                if (new RectangleF(r.X, r.Y, r.Width, Height - r.Y).Contains(p)) return i;
            }
            return -1;
        }

        public void Flip(int i)
        {
            if (i < 0 || i >= displays.Count) return;
            string key = displays[i].Key;
            if (!selected.Remove(key)) selected.Add(key);
            current = i;
            anim.Start();
            Invalidate();
            if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
            AccessibilityNotifyClients(AccessibleEvents.StateChange, i);
        }

        void Animate()
        {
            bool more = false;
            for (int i = 0; i < glow.Length; i++)
            {
                float target = IsOn(i) ? 1 : 0;
                if (glow[i] < target) glow[i] = Math.Min(target, glow[i] + 0.09f);
                else if (glow[i] > target) glow[i] = Math.Max(target, glow[i] - 0.12f);
                if (glow[i] != target) more = true;
            }
            Invalidate();
            if (!more) anim.Stop();
        }

        void MoveTo(int i)
        {
            if (displays.Count == 0) return;
            current = Math.Max(0, Math.Min(displays.Count - 1, i));
            Invalidate();
            AccessibilityNotifyClients(AccessibleEvents.Focus, current);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Left: case Keys.Right: case Keys.Up: case Keys.Down:
                case Keys.Home: case Keys.End: case Keys.Space: case Keys.Enter:
                    return (keyData & (Keys.Alt | Keys.Control)) == 0;
            }
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            switch (e.KeyCode)
            {
                case Keys.Left: case Keys.Up: MoveTo(current - 1); break;
                case Keys.Right: case Keys.Down: MoveTo(current + 1); break;
                case Keys.Home: MoveTo(0); break;
                case Keys.End: MoveTo(displays.Count - 1); break;
                case Keys.Space: case Keys.Enter: Flip(current); break;
                default: return;
            }
            e.Handled = true;
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            AccessibilityNotifyClients(AccessibleEvents.Focus, current);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = HitTest(e.Location);
            if (h == hover) return;
            hover = h;
            Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hover = -1;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int h = HitTest(e.Location);
            if (h < 0) return;
            Focus();
            Flip(h);
        }

        protected override AccessibleObject CreateAccessibilityInstance() { return new MapAccessible(this); }

        class MapAccessible : ControlAccessibleObject
        {
            readonly DeskMap map;
            public MapAccessible(DeskMap map) : base(map) { this.map = map; }
            public override int GetChildCount() { return map.displays.Count; }
            public override AccessibleObject GetChild(int index)
            {
                return index >= 0 && index < map.displays.Count ? new ScreenAccessible(map, index) : null;
            }
            public override AccessibleObject GetFocused()
            {
                return map.Focused && map.displays.Count > 0 ? GetChild(map.current) : base.GetFocused();
            }
        }

        class ScreenAccessible : AccessibleObject
        {
            readonly DeskMap map;
            readonly int index;
            public ScreenAccessible(DeskMap map, int index) { this.map = map; this.index = index; }
            public override string Name { get { return map.Describe(index); } }
            public override AccessibleRole Role { get { return AccessibleRole.CheckButton; } }
            public override AccessibleObject Parent { get { return map.AccessibilityObject; } }
            public override string DefaultAction { get { return map.IsOn(index) ? "Leave alone" : "Protect"; } }
            public override void DoDefaultAction() { map.Flip(index); }
            public override AccessibleStates State
            {
                get
                {
                    AccessibleStates s = AccessibleStates.Focusable | AccessibleStates.Selectable;
                    if (map.IsOn(index)) s |= AccessibleStates.Checked;
                    if (map.Focused && map.current == index) s |= AccessibleStates.Focused;
                    return s;
                }
            }
            public override Rectangle Bounds
            {
                get
                {
                    if (index >= map.screens.Length) return Rectangle.Empty;
                    return map.RectangleToScreen(Rectangle.Round(map.screens[index]));
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) anim.Dispose();
            base.Dispose(disposing);
        }
    }

    // One of the three "When I'm away" choices, with a little picture of what it does.
    class ChoiceTile : SkinnedControl
    {
        public const int Eclipse = 0, Checkerboard = 1, Showing = 2;
        public readonly string Value;
        readonly string caption;
        readonly int kind;
        bool isChecked, hot;
        int phase;

        public event EventHandler Picked;
        public event Action<int> Step;

        public ChoiceTile(string value, string caption, int kind)
        {
            Value = value;
            this.caption = caption;
            this.kind = kind;
            Text = caption;
            AccessibleName = caption;
        }

        // room around the tile for its glow
        public static int Inset(Skin k) { return k.S(6); }

        public bool Checked
        {
            get { return isChecked; }
            set
            {
                if (isChecked == value && TabStop == value) return;
                isChecked = value;
                TabStop = value; // like radio buttons: Tab lands on the picked one, the arrows move
                Invalidate();
                AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
            }
        }

        public int Phase { set { if (phase == value) return; phase = value; if (kind == Checkerboard) Invalidate(); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            Skin k = skin;
            Graphics g = e.Graphics;
            g.Clear(k.Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float inset = Inset(k), radius = k.F(12);
            var box = new RectangleF(inset, inset, Width - 2 * inset, Height - 2 * inset);
            if (isChecked) k.CoronaRect(g, box, radius, inset, 0.5f);
            bool kb = KeyboardFocus;
            float bw = isChecked || kb ? k.F(1.6f) : k.F(1);
            Color edge = kb ? k.Ink : isChecked ? k.Moon : hot ? k.EdgeHot : k.Edge;
            using (var path = Icons.Rounded(RectangleF.Inflate(box, -bw / 2, -bw / 2), radius))
            {
                using (var b = new SolidBrush(isChecked ? k.ChipFill : (hot ? k.Panel : k.Bg))) g.FillPath(b, path);
                using (var pen = new Pen(edge, bw)) g.DrawPath(pen, path);
            }

            // picked or not, also as a shape: a filled dot, or a ring
            float dr = k.F(4.5f);
            var dc = new PointF(box.X + k.F(13), box.Y + k.F(13));
            if (isChecked) using (var b = new SolidBrush(k.Moon)) g.FillEllipse(b, dc.X - dr, dc.Y - dr, 2 * dr, 2 * dr);
            else using (var pen = new Pen(k.Edge, k.F(1.2f))) g.DrawEllipse(pen, dc.X - dr, dc.Y - dr, 2 * dr, 2 * dr);

            // the little monitor, on its stand above the name
            int lh = Skin.LineHeight(k.LabelFont);
            float pw = Math.Min(box.Width - k.F(34), k.F(96)), ph = pw * 0.58f;
            float room = box.Bottom - lh - k.F(11) - k.F(15) - (box.Y + k.F(24));
            if (ph > room) { ph = Math.Max(k.F(10), room); pw = ph / 0.58f; }
            var screen = new RectangleF(box.X + (box.Width - pw) / 2, box.Y + k.F(24), pw, ph);
            DrawMonitor(g, screen);

            var cap = new Rectangle((int)box.X + k.S(4), (int)(box.Bottom - lh - k.F(11)), (int)box.Width - k.S(8), lh);
            TextRenderer.DrawText(g, caption, k.LabelFont, cap, isChecked ? k.Ink : k.Ink2, Skin.Centered);
        }

        void DrawMonitor(Graphics g, RectangleF r)
        {
            Skin k = skin;
            float rr = k.F(4);
            // the stand
            using (var b = new SolidBrush(k.Bezel))
            {
                float neck = Math.Max(k.F(5), r.Width * 0.12f);
                g.FillRectangle(b, r.X + (r.Width - neck) / 2, r.Bottom, neck, k.F(7));
                using (var foot = Icons.Rounded(new RectangleF(r.X + (r.Width - neck * 3) / 2, r.Bottom + k.F(6), neck * 3, k.F(3)), k.F(1.5f)))
                    g.FillPath(b, foot);
            }
            if (kind == Eclipse)
            {
                k.CoronaRect(g, r, rr, k.F(9), isChecked ? 0.95f : 0.6f);
                using (var path = Icons.Rounded(r, rr))
                {
                    using (var b = new SolidBrush(k.MoonBody)) g.FillPath(b, path);
                    using (var pen = new Pen(Color.FromArgb(k.HighContrast ? 255 : 210, k.Hot), k.F(1.2f))) g.DrawPath(pen, path);
                }
                k.Sparkle(g, new PointF(r.Right - rr * 0.6f, r.Top + rr * 0.6f), k.F(5.5f));
                return;
            }
            // a bezel round a picture, with the pattern over it or not
            float bz = k.F(2.5f);
            using (var path = Icons.Rounded(r, rr))
            using (var b = new SolidBrush(k.Bezel))
                g.FillPath(b, path);
            var inner = Rectangle.Round(RectangleF.Inflate(r, -bz, -bz));
            if (inner.Width < 2 || inner.Height < 2) return;
            using (var art = new Bitmap(inner.Width, inner.Height))
            {
                using (var ag = Graphics.FromImage(art))
                {
                    var all = new Rectangle(0, 0, inner.Width, inner.Height);
                    Skin.Scene(ag, all);
                    if (kind == Checkerboard) Skin.Checker(ag, all, Math.Max(2, k.S(2.2f)), phase);
                }
                using (var path = Icons.Rounded(inner, Math.Max(1f, rr - bz)))
                    Skin.FillWith(g, path, art, inner.Location);
            }
        }

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Left: case Keys.Right: case Keys.Up: case Keys.Down:
                    return (keyData & (Keys.Alt | Keys.Control)) == 0;
            }
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            int delta = 0;
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Up) delta = -1;
            else if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Down) delta = 1;
            else if (e.KeyCode == Keys.Space) { Pick(); e.Handled = true; return; }
            if (delta != 0)
            {
                if (Step != null) Step(delta);
                e.Handled = true;
            }
        }

        void Pick() { if (Picked != null) Picked(this, EventArgs.Empty); }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Cursor = Cursors.Hand; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            Pick();
        }

        protected override AccessibleObject CreateAccessibilityInstance() { return new TileAccessible(this); }

        class TileAccessible : ControlAccessibleObject
        {
            readonly ChoiceTile t;
            public TileAccessible(ChoiceTile t) : base(t) { this.t = t; }
            public override AccessibleRole Role { get { return AccessibleRole.RadioButton; } }
            public override AccessibleStates State
            {
                get { AccessibleStates s = base.State; if (t.isChecked) s |= AccessibleStates.Checked; return s; }
            }
            public override string DefaultAction { get { return "Select"; } }
            public override void DoDefaultAction() { t.Pick(); }
        }
    }

    // A number in large digits, with - and + either side. Type digits, use the arrow keys or
    // the mouse wheel, or hold - or + to run.
    class Stepper : SkinnedControl
    {
        readonly int min, max;
        readonly string unit;
        readonly bool twoDigits;
        readonly System.Windows.Forms.Timer repeat = new System.Windows.Forms.Timer();
        int value, hotPart, pressPart, lastTypeTick;
        string typed = "";

        public event EventHandler ValueChanged;

        public Stepper(int min, int max, int value, string unit, bool twoDigits)
        {
            this.min = min;
            this.max = max;
            this.unit = unit;
            this.twoDigits = twoDigits;
            this.value = Math.Max(min, Math.Min(max, value));
            hotPart = 2; // 2: the mouse isn't over it
            TabStop = true;
            repeat.Tick += delegate { repeat.Interval = 60; Nudge(pressPart); };
        }

        public int Value
        {
            get { return value; }
            set
            {
                int v = Math.Max(min, Math.Min(max, value));
                if (v == this.value) return;
                this.value = v;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
                AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
            }
        }

        string Shown { get { return twoDigits ? value.ToString("00") : value.ToString(); } }
        int Side { get { return skin.S(34); } }

        int PartAt(Point p)
        {
            if (p.X < Side) return -1;
            if (p.X >= Width - Side) return 1;
            return 0;
        }

        void Nudge(int direction)
        {
            if (direction == 0) return;
            typed = "";
            Value = value + direction;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Skin k = skin;
            Graphics g = e.Graphics;
            g.Clear(k.Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool focused = Focused;
            float bw = focused ? k.F(1.6f) : k.F(1);
            Color edge = KeyboardFocus ? k.Ink : focused ? k.Moon : hotPart != 2 ? k.EdgeHot : k.Edge;
            using (var path = Icons.Rounded(new RectangleF(bw / 2, bw / 2, Width - bw, Height - bw), k.F(12)))
            using (var pen = new Pen(edge, bw))
                g.DrawPath(pen, path);

            Sign(g, new RectangleF(0, 0, Side, Height), false, value > min, hotPart == -1);
            Sign(g, new RectangleF(Width - Side, 0, Side, Height), true, value < max, hotPart == 1);

            int dh = Skin.LineHeight(k.DigitFont), uh = Skin.LineHeight(k.SmallFont);
            int top = (Height - dh - uh + k.S(4)) / 2;
            var digits = new Rectangle(Side, top, Width - 2 * Side, dh);
            TextRenderer.DrawText(g, Shown, k.DigitFont, digits, Enabled ? k.Ink : k.Disabled, Skin.Centered);
            TextRenderer.DrawText(g, unit, k.SmallFont, new Rectangle(Side, top + dh - k.S(4), Width - 2 * Side, uh), k.Muted, Skin.Centered);
            if (focused && typed.Length > 0)
            {
                // typing: a line under the digits
                int tw = TextRenderer.MeasureText(g, Shown, k.DigitFont, new Size(int.MaxValue, int.MaxValue), Skin.OneLine).Width;
                using (var pen = new Pen(k.Moon, k.F(1.5f)))
                    g.DrawLine(pen, Width / 2f - tw / 2f, top + dh - k.F(4), Width / 2f + tw / 2f, top + dh - k.F(4));
            }
        }

        void Sign(Graphics g, RectangleF r, bool plus, bool active, bool hot)
        {
            Skin k = skin;
            float cx = r.X + r.Width / 2 + (plus ? -k.F(3) : k.F(3)), cy = r.Y + r.Height / 2, a = k.F(5.5f);
            if (hot && active)
                using (var b = new SolidBrush(k.Wash)) g.FillEllipse(b, cx - k.F(13), cy - k.F(13), k.F(26), k.F(26));
            using (var pen = new Pen(!active ? k.Disabled : hot ? k.Ink : k.Ink2, k.F(1.7f)))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                g.DrawLine(pen, cx - a, cy, cx + a, cy);
                if (plus) g.DrawLine(pen, cx, cy - a, cx, cy + a);
            }
        }

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Up: case Keys.Down: case Keys.PageUp: case Keys.PageDown: case Keys.Home: case Keys.End:
                    return (keyData & (Keys.Alt | Keys.Control)) == 0;
            }
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            switch (e.KeyCode)
            {
                case Keys.Up: Nudge(1); break;
                case Keys.Down: Nudge(-1); break;
                case Keys.PageUp: typed = ""; Value = value + 10; break;
                case Keys.PageDown: typed = ""; Value = value - 10; break;
                case Keys.Home: typed = ""; Value = min; break;
                case Keys.End: typed = ""; Value = max; break;
                default: return;
            }
            e.Handled = true;
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (e.KeyChar >= '0' && e.KeyChar <= '9')
            {
                // typing a number: digits add up for a moment, then a new number starts
                if (unchecked(Environment.TickCount - lastTypeTick) > 1500) typed = "";
                lastTypeTick = Environment.TickCount;
                string next = typed + e.KeyChar;
                int n;
                if (!int.TryParse(next, out n) || n > max) next = e.KeyChar.ToString();
                typed = next.TrimStart('0');
                if (typed.Length == 0) typed = "0";
                int parsed = int.Parse(typed);
                Value = parsed;
                Invalidate();
                e.Handled = true;
            }
            else if (e.KeyChar == '\b')
            {
                lastTypeTick = Environment.TickCount;
                string s = (typed.Length > 0 ? typed : value.ToString());
                typed = s.Length > 1 ? s.Substring(0, s.Length - 1) : "0";
                Value = int.Parse(typed);
                Invalidate();
                e.Handled = true;
            }
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            typed = "";
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int p = PartAt(e.Location);
            Cursor = p != 0 ? Cursors.Hand : Cursors.Default;
            if (p == hotPart) return;
            hotPart = p;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hotPart = PartAt(PointToClient(MousePosition)); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hotPart = 2; repeat.Stop(); Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            pressPart = PartAt(e.Location);
            if (pressPart == 0) return;
            Nudge(pressPart);
            repeat.Interval = 420; // hold to keep going
            repeat.Start();
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); repeat.Stop(); }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            Nudge(e.Delta > 0 ? 1 : -1);
        }

        public override void SetSkin(Skin s)
        {
            base.SetSkin(s);
            hotPart = 2;
        }

        protected override AccessibleObject CreateAccessibilityInstance() { return new StepperAccessible(this); }

        class StepperAccessible : ControlAccessibleObject
        {
            readonly Stepper s;
            public StepperAccessible(Stepper s) : base(s) { this.s = s; }
            public override AccessibleRole Role { get { return AccessibleRole.SpinButton; } }
            public override string Value
            {
                get { return s.Value.ToString(); }
                set { int v; if (int.TryParse(value, out v)) s.Value = v; }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) repeat.Dispose();
            base.Dispose(disposing);
        }
    }

    // An on/off switch with its words; on, the knob is a little eclipse. The whole row is clickable.
    class Toggle : SkinnedControl
    {
        readonly string text, help;
        readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer();
        bool on, hot;
        float pos;

        public event EventHandler CheckedChanged;

        public Toggle(string text, string help, bool on)
        {
            this.text = text;
            this.help = help;
            this.on = on;
            pos = on ? 1 : 0;
            Text = text;
            TabStop = true;
            anim.Interval = 15;
            anim.Tick += delegate
            {
                float target = this.on ? 1 : 0;
                pos = pos < target ? Math.Min(target, pos + 0.2f) : Math.Max(target, pos - 0.2f);
                if (pos == target) anim.Stop();
                Invalidate();
            };
        }

        public bool Checked
        {
            get { return on; }
            set
            {
                if (on == value) return;
                on = value;
                anim.Start();
                Invalidate();
                if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
                AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
            }
        }

        int TextX { get { return skin.S(62); } }

        public int HeightFor(int width)
        {
            Skin k = skin;
            int w = width - TextX;
            int h = k.S(6) + Skin.Measure(text, k.TextFont, w, Skin.Wrap).Height;
            if (help != null) h += k.S(3) + Skin.Measure(help, k.SmallFont, w, Skin.Wrap).Height;
            return Math.Max(h, k.S(32)) + k.S(2);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Skin k = skin;
            Graphics g = e.Graphics;
            g.Clear(k.Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var track = new RectangleF(k.F(4), k.F(5), k.F(44), k.F(24));
            float r = track.Height / 2;
            using (var path = Icons.Rounded(track, r))
            {
                using (var b = new SolidBrush(Skin.Mix(k.Panel, k.Deep, pos))) g.FillPath(b, path);
                Color edge = pos > 0.5f ? Skin.Mix(k.Deep, k.Moon, 0.45f) : (hot ? k.EdgeHot : k.Edge);
                using (var pen = new Pen(edge, k.F(1))) g.DrawPath(pen, path);
            }
            float kr = r - k.F(4.5f);
            var c = new PointF(track.X + r + (track.Width - 2 * r) * pos, track.Y + r);
            if (pos > 0.5f) k.Eclipse(g, c, kr, k.F(4), (pos - 0.5f) * 2);
            else using (var b = new SolidBrush(hot ? k.Ink2 : k.Muted)) g.FillEllipse(b, c.X - kr, c.Y - kr, 2 * kr, 2 * kr);
            if (KeyboardFocus) FocusRing(g, RectangleF.Inflate(track, k.F(3), k.F(3)), r + k.F(3));

            int w = Width - TextX;
            int th = Skin.Measure(text, k.TextFont, w, Skin.Wrap).Height;
            TextRenderer.DrawText(g, text, k.TextFont, new Rectangle(TextX, k.S(6), w, th), Enabled ? k.Ink : k.Disabled, Skin.Wrap);
            if (help != null)
            {
                int hy = k.S(6) + th + k.S(3);
                TextRenderer.DrawText(g, help, k.SmallFont, new Rectangle(TextX, hy, w, Height - hy), k.Muted, Skin.Wrap);
            }
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            Focus();
            Checked = !Checked;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Space) { Checked = !Checked; e.Handled = true; }
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Cursor = Cursors.Hand; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }

        protected override AccessibleObject CreateAccessibilityInstance() { return new ToggleAccessible(this); }

        class ToggleAccessible : ControlAccessibleObject
        {
            readonly Toggle t;
            public ToggleAccessible(Toggle t) : base(t) { this.t = t; }
            public override AccessibleRole Role { get { return AccessibleRole.CheckButton; } }
            public override string Description { get { return t.help; } }
            public override AccessibleStates State
            {
                get { AccessibleStates s = base.State; if (t.on) s |= AccessibleStates.Checked; return s; }
            }
            public override string DefaultAction { get { return t.on ? "Uncheck" : "Check"; } }
            public override void DoDefaultAction() { t.Checked = !t.Checked; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) anim.Dispose();
            base.Dispose(disposing);
        }
    }

    enum ButtonLook { Solid, Ghost, Chip }

    class FlatButton : SkinnedControl, IButtonControl
    {
        public const int NoGlyph = 0, EclipseGlyph = 1, CheckerGlyph = 2;
        readonly ButtonLook look;
        bool hot, down, isSelected;
        public int Glyph;

        public FlatButton(string text, ButtonLook look)
        {
            Text = text;
            this.look = look;
            TabStop = true;
        }

        public DialogResult DialogResult { get; set; }
        public void NotifyDefault(bool value) { }
        public void PerformClick() { if (Enabled && Visible) OnClick(EventArgs.Empty); }

        public bool Selected
        {
            set { if (isSelected == value) return; isSelected = value; Invalidate(); }
        }

        Font TextFont { get { return skin.LabelFont; } }

        public int PreferredWidth()
        {
            int tw = TextRenderer.MeasureText(Text, TextFont, new Size(int.MaxValue, int.MaxValue), Skin.OneLine).Width;
            int padding = look == ButtonLook.Chip ? skin.S(12) : skin.S(20);
            return tw + 2 * padding + (Glyph != NoGlyph ? skin.S(22) : 0);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Skin k = skin;
            Graphics g = e.Graphics;
            g.Clear(k.Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool kb = KeyboardFocus;
            float bw = k.F(1);
            Color fill, edge, ink;
            if (look == ButtonLook.Solid)
            {
                fill = !Enabled ? k.Line : down ? Skin.Mix(k.SolidFill, k.Bg, 0.18f) : hot ? k.SolidHot : k.SolidFill;
                edge = fill;
                ink = Enabled ? k.SolidText : k.Disabled;
            }
            else if (look == ButtonLook.Ghost)
            {
                fill = down ? k.Wash : hot ? k.Panel : k.Bg;
                edge = !Enabled ? k.Line : kb ? k.Ink : hot ? k.EdgeHot : k.Edge;
                ink = Enabled ? k.Ink : k.Disabled;
                if (kb) bw = k.F(2);
            }
            else
            {
                fill = isSelected ? k.ChipFill : hot ? k.Panel : k.Bg;
                edge = kb ? k.Ink : isSelected ? k.Moon : hot ? k.EdgeHot : k.Edge;
                ink = isSelected ? k.MoonInk : k.Ink2;
                if (isSelected || kb) bw = k.F(1.5f);
            }
            var box = new RectangleF(bw / 2, bw / 2, Width - bw, Height - bw);
            float radius = look == ButtonLook.Chip ? box.Height / 2 : k.F(10);
            using (var path = Icons.Rounded(box, radius))
            {
                using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                using (var pen = new Pen(edge, bw)) g.DrawPath(pen, path);
            }
            if (look == ButtonLook.Solid && kb)
                using (var path = Icons.Rounded(RectangleF.Inflate(box, -k.F(3), -k.F(3)), radius - k.F(3)))
                using (var pen = new Pen(k.Bg, k.F(1.6f)))
                    g.DrawPath(pen, path);

            int tw = TextRenderer.MeasureText(g, Text, TextFont, new Size(int.MaxValue, int.MaxValue), Skin.OneLine).Width;
            int gw = Glyph != NoGlyph ? k.S(22) : 0;
            int x = (Width - tw - gw) / 2;
            if (Glyph != NoGlyph)
            {
                var c = new PointF(x + k.F(7), Height / 2f);
                if (Glyph == EclipseGlyph)
                {
                    if (Enabled) k.Eclipse(g, c, k.F(5), k.F(3), 0.9f);
                    else using (var pen = new Pen(k.Disabled, k.F(1.1f))) g.DrawEllipse(pen, c.X - k.F(5), c.Y - k.F(5), k.F(10), k.F(10));
                }
                else
                {
                    int cell = Math.Max(2, k.S(3.4f)), x0 = (int)(c.X - cell * 1.5f), y0 = (int)(c.Y - cell * 1.5f);
                    using (var b = new SolidBrush(Enabled ? k.MoonInk : k.Disabled))
                        for (int row = 0; row < 3; row++)
                            for (int col = 0; col < 3; col++)
                                if (((row + col) & 1) == 0) g.FillRectangle(b, x0 + col * cell, y0 + row * cell, cell, cell);
                }
            }
            TextRenderer.DrawText(g, Text, TextFont, new Rectangle(x + gw, 0, tw + 2, Height), ink,
                                  Skin.OneLine | TextFormatFlags.VerticalCenter);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; down = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { down = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); down = false; Invalidate(); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Space) { down = true; Invalidate(); e.Handled = true; }
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            if (e.KeyCode == Keys.Space && down) { down = false; Invalidate(); PerformClick(); e.Handled = true; }
        }

        protected override AccessibleObject CreateAccessibilityInstance() { return new ButtonAccessible(this); }

        class ButtonAccessible : ControlAccessibleObject
        {
            readonly FlatButton b;
            public ButtonAccessible(FlatButton b) : base(b) { this.b = b; }
            public override AccessibleRole Role { get { return AccessibleRole.PushButton; } }
            public override string DefaultAction { get { return "Press"; } }
            public override void DoDefaultAction() { b.PerformClick(); }
        }
    }

    // The pixel pattern, magnified: a bright picture with every other square black, the
    // halves taking turns.
    class PatternLens : SkinnedControl
    {
        int phase;

        public PatternLens()
        {
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            AccessibleRole = AccessibleRole.Graphic;
            AccessibleName = "The pixel pattern, magnified";
        }

        public int Phase { set { if (phase == value) return; phase = value; Invalidate(); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            Skin k = skin;
            Graphics g = e.Graphics;
            g.Clear(k.Bg);
            if (Width < 4 || Height < 4) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var art = new Bitmap(Width, Height))
            {
                using (var ag = Graphics.FromImage(art))
                {
                    Skin.Scene(ag, new Rectangle(0, 0, Width, Height));
                    Skin.Checker(ag, new Rectangle(0, 0, Width, Height), Math.Max(3, k.S(8)), phase);
                }
                using (var path = Icons.Rounded(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), k.F(14)))
                {
                    Skin.FillWith(g, path, art, PointF.Empty);
                    using (var pen = new Pen(k.Line, k.F(1))) g.DrawPath(pen, path);
                }
            }
            // a tag, like a magnifier's
            const string tag = "1 square = 1 pixel";
            Size ts = TextRenderer.MeasureText(g, tag, k.MonoFont, new Size(int.MaxValue, int.MaxValue), Skin.OneLine);
            var pill = new RectangleF(k.F(10), Height - k.F(10) - ts.Height - k.F(8), ts.Width + k.F(16), ts.Height + k.F(8));
            using (var path = Icons.Rounded(pill, k.F(6)))
            using (var b = new SolidBrush(k.HighContrast ? k.Bg : Color.FromArgb(215, 0, 0, 0)))
                g.FillPath(b, path);
            TextRenderer.DrawText(g, tag, k.MonoFont, Rectangle.Round(pill), k.Ink,
                                  Skin.Centered | TextFormatFlags.VerticalCenter);
        }
    }

    // ------------------------------------------------------------------ overlay windows

    // Borderless, topmost window covering one screen. Never takes focus.
    class OverlayForm : Form
    {
        protected const int WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80,
                            WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
        const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;
        Rectangle target;

        public OverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            ControlBox = false;
            MinimizeBox = false;
            MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            Text = "OLED Saver";
        }

        protected virtual int ExtraExStyle { get { return 0; } }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | ExtraExStyle;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE) { m.Result = new IntPtr(MA_NOACTIVATE); return; }
            base.WndProc(ref m);
        }

        // Shows the window over the given screen (if hidden) and keeps it on top.
        public void Cover(Rectangle bounds)
        {
            target = bounds;
            if (!Visible)
            {
                Bounds = bounds;
                Show();
            }
            KeepOnTop();
        }

        public void KeepOnTop() { Native.PlaceTopmost(Handle, target); }
    }

    // Counts mouse clicks, wheel turns and key presses anywhere, but not mouse movement,
    // using Windows raw input. It only listens while something needs it.
    class PressWatcher : NativeWindow, IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTDEVICE { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTHEADER { public uint Type, Size; public IntPtr Device, WParam; }

        [DllImport("user32.dll")]
        static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);
        [DllImport("user32.dll")]
        static extern uint GetRawInputData(IntPtr rawInput, uint command, IntPtr data, ref uint size, uint headerSize);

        const int WM_INPUT = 0xFF;
        const uint RIDEV_REMOVE = 0x1, RIDEV_INPUTSINK = 0x100, RID_INPUT = 0x10000003;
        const uint RIM_TYPEMOUSE = 0, RIM_TYPEKEYBOARD = 1;
        const int RI_KEY_BREAK = 0x1;
        // "button down" for all five mouse buttons, plus the vertical and horizontal wheel
        const int MousePressFlags = 0x001 | 0x004 | 0x010 | 0x040 | 0x100 | 0x400 | 0x800;
        const int BufferSize = 128;

        readonly int headerSize = Marshal.SizeOf(typeof(RAWINPUTHEADER));
        IntPtr buffer = Marshal.AllocHGlobal(BufferSize);
        bool listening;

        public int MousePresses { get; private set; }
        public int KeyPresses { get; private set; }
        public int Total { get { return unchecked(MousePresses + KeyPresses); } }
        public bool Listening { get { return listening; } }

        public PressWatcher() { CreateHandle(new CreateParams()); } // hidden window that receives the input

        public void Listen(bool on)
        {
            if (on == listening || Handle == IntPtr.Zero) return;
            var devices = new RAWINPUTDEVICE[2];
            devices[0].UsagePage = 1; devices[0].Usage = 2; // mouse
            devices[1].UsagePage = 1; devices[1].Usage = 6; // keyboard
            for (int i = 0; i < devices.Length; i++)
            {
                devices[i].Flags = on ? RIDEV_INPUTSINK : RIDEV_REMOVE; // INPUTSINK: even while other apps have focus
                devices[i].Target = on ? Handle : IntPtr.Zero;
            }
            if (RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE))))
                listening = on;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_INPUT && listening) Read(m.LParam);
            base.WndProc(ref m);
        }

        void Read(IntPtr rawInput)
        {
            uint size = BufferSize;
            uint got = GetRawInputData(rawInput, RID_INPUT, buffer, ref size, (uint)headerSize);
            if (got == uint.MaxValue || got < headerSize + 8) return;
            uint type = (uint)Marshal.ReadInt32(buffer, 0);
            if (type == RIM_TYPEMOUSE)
            {
                int buttonFlags = Marshal.ReadInt16(buffer, headerSize + 4) & 0xFFFF; // RAWMOUSE.usButtonFlags
                if ((buttonFlags & MousePressFlags) != 0) MousePresses = unchecked(MousePresses + 1);
            }
            else if (type == RIM_TYPEKEYBOARD)
            {
                int keyFlags = Marshal.ReadInt16(buffer, headerSize + 2) & 0xFFFF; // RAWKEYBOARD.Flags
                if ((keyFlags & RI_KEY_BREAK) == 0) KeyPresses = unchecked(KeyPresses + 1);
            }
        }

        public void Dispose()
        {
            Listen(false);
            DestroyHandle();
            if (buffer != IntPtr.Zero) { Marshal.FreeHGlobal(buffer); buffer = IntPtr.Zero; }
        }
    }

    // Solid black, with no mouse pointer: a pointer left resting on the screen would stay lit.
    class BlankForm : OverlayForm
    {
        const int WM_SETCURSOR = 0x20;

        public BlankForm() { BackColor = Color.Black; }

        protected override void OnPaintBackground(PaintEventArgs e) { e.Graphics.Clear(Color.Black); }

        protected override void WndProc(ref Message m)
        {
            // Windows asks the window under the pointer which pointer to show: answer "none".
            if (m.Msg == WM_SETCURSOR) { Native.SetCursor(IntPtr.Zero); m.Result = new IntPtr(1); return; }
            base.WndProc(ref m);
        }

        // Windows only asks when the mouse moves, so also clear the pointer if it is
        // already resting on this screen (e.g. it was parked here when the screen went black).
        public void HidePointerIfHere()
        {
            if (Visible && Native.WindowUnderCursor() == Handle) Native.SetCursor(IntPtr.Zero);
        }
    }

    // Click-through checkerboard: half the pixels black, the other half see-through.
    // Uses a colour-keyed layered window and a GDI pattern brush, so it is pixel-exact and cheap.
    class PatternForm : OverlayForm
    {
        const int KeyColor = 0x00FF00FF; // magenta (COLORREF) = see-through
        readonly bool hideFromCapture;
        IntPtr bmpA, bmpB, brushA, brushB;
        int phase;

        public PatternForm(bool hideFromCapture)
        {
            this.hideFromCapture = hideFromCapture;
            BackColor = Color.FromArgb(255, 0, 255);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.Opaque | ControlStyles.ResizeRedraw, true);
            Native.CreateCheckerBrush(false, out bmpA, out brushA);
            Native.CreateCheckerBrush(true, out bmpB, out brushB);
        }

        // Layered + transparent = mouse clicks go straight through to the windows underneath.
        protected override int ExtraExStyle { get { return WS_EX_LAYERED | WS_EX_TRANSPARENT; } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.SetColorKey(Handle, KeyColor);
            // Keep screenshots / screen sharing showing the real picture, not the pattern.
            if (hideFromCapture) Native.ExcludeFromCapture(Handle);
        }

        public int Phase
        {
            get { return phase; }
            set
            {
                if (phase == value) return;
                phase = value;
                if (IsHandleCreated && Visible) Invalidate();
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            IntPtr hdc = e.Graphics.GetHdc();
            try { Native.FillWithPattern(hdc, phase == 0 ? brushA : brushB, KeyColor, ClientSize.Width, ClientSize.Height); }
            finally { e.Graphics.ReleaseHdc(hdc); }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (brushA != IntPtr.Zero)
            {
                Native.DeleteObject(brushA); Native.DeleteObject(brushB);
                Native.DeleteObject(bmpA); Native.DeleteObject(bmpB);
                brushA = brushB = bmpA = bmpB = IntPtr.Zero;
            }
        }
    }

    // ------------------------------------------------------------------ settings

    static class IdleActions
    {
        public const string Black = "black";
        public const string Pattern = "pattern";
        public const string None = "none";
    }

    class Settings
    {
        public int TimeoutSeconds = 600;
        public HashSet<string> Screens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string IdleAction = IdleActions.Black;
        public bool PatternAlways = false;
        public int PatternSwapSeconds = 30;
        public bool HidePatternFromCapture = true; // only in the .ini file
        public bool SkipFullscreen = true;
        public bool PerScreen = false;
        public bool IgnoreMouseMove = false;
        public bool KeepOnForVideo = true;
        public bool Paused = false;
        public bool Existed;

        static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OledSaver"); }
        }

        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        public static string FormatTimeout(int seconds)
        {
            int m = seconds / 60, s = seconds % 60;
            if (m == 0) return s + " sec";
            if (s == 0) return m + " min";
            return m + " min " + s + " sec";
        }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                s.Existed = true;
                bool haveSeconds = false;
                foreach (var raw in File.ReadAllLines(FilePath))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = raw.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = raw.Substring(eq + 1).Trim();
                    int n;
                    switch (k)
                    {
                        case "timeoutseconds":
                            if (int.TryParse(v, out n) && n >= 5 && n <= 86400) { s.TimeoutSeconds = n; haveSeconds = true; }
                            break;
                        case "timeout": // older versions stored minutes
                            if (!haveSeconds && int.TryParse(v, out n) && n >= 1 && n <= 1440) s.TimeoutSeconds = n * 60;
                            break;
                        case "screens":
                            foreach (var p in v.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
                                s.Screens.Add(p.Trim());
                            break;
                        case "idleaction":
                            v = v.ToLowerInvariant();
                            if (v == IdleActions.Black || v == IdleActions.Pattern || v == IdleActions.None) s.IdleAction = v;
                            break;
                        case "patternalways": s.PatternAlways = v == "1"; break;
                        case "patternswapseconds":
                            if (int.TryParse(v, out n) && n >= 1 && n <= 3600) s.PatternSwapSeconds = n;
                            break;
                        case "hidepatternfromcapture": s.HidePatternFromCapture = v != "0"; break;
                        case "skipfullscreen": s.SkipFullscreen = v == "1"; break;
                        case "perscreen": s.PerScreen = v == "1"; break;
                        case "ignoremousemove": s.IgnoreMouseMove = v == "1"; break;
                        case "keeponforvideo": s.KeepOnForVideo = v != "0"; break;
                        case "paused": s.Paused = v == "1"; break;
                    }
                }
            }
            catch { }
            return s;
        }

        // Returns null on success, or the error message.
        public string Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllLines(FilePath, new[]
                {
                    "timeoutSeconds=" + TimeoutSeconds,
                    "screens=" + string.Join("|", Screens),
                    "idleAction=" + IdleAction,
                    "patternAlways=" + (PatternAlways ? "1" : "0"),
                    "patternSwapSeconds=" + PatternSwapSeconds,
                    "hidePatternFromCapture=" + (HidePatternFromCapture ? "1" : "0"),
                    "skipFullscreen=" + (SkipFullscreen ? "1" : "0"),
                    "perScreen=" + (PerScreen ? "1" : "0"),
                    "ignoreMouseMove=" + (IgnoreMouseMove ? "1" : "0"),
                    "keepOnForVideo=" + (KeepOnForVideo ? "1" : "0"),
                    "paused=" + (Paused ? "1" : "0"),
                });
                Existed = true;
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }
    }

    static class Startup
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        const string ValueName = "OLED Saver";

        static string Command { get { return "\"" + Application.ExecutablePath + "\" --tray"; } }

        public static bool IsEnabled()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                {
                    var v = k == null ? null : k.GetValue(ValueName) as string;
                    if (v == null || !string.Equals(v, Command, StringComparison.OrdinalIgnoreCase)) return false;
                }
                // Task Manager > Startup apps can switch it off without removing it.
                using (var a = Registry.CurrentUser.OpenSubKey(ApprovedKey))
                {
                    var b = a == null ? null : a.GetValue(ValueName) as byte[];
                    if (b != null && b.Length > 0 && (b[0] & 1) == 1) return false;
                }
                return true;
            }
            catch { return false; }
        }

        public static void Set(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(ValueName, Command);
                else k.DeleteValue(ValueName, false);
            }
            try
            {
                using (var a = Registry.CurrentUser.OpenSubKey(ApprovedKey, true))
                    if (a != null) a.DeleteValue(ValueName, false); // clear any "disabled" flag
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ displays

    public class DisplayInfo
    {
        public string Key;          // stable id: the monitor's device path (survives reboots / reordering)
        public string DeviceName;   // \\.\DISPLAY2
        public string FriendlyName; // name the monitor reports about itself (usually its model)
        public Rectangle Bounds;    // physical pixels
        public bool Primary;
        public string Position = "";

        public string Label
        {
            get
            {
                var parts = new List<string>();
                if (Position.Length > 0) parts.Add(Position);
                parts.Add(Bounds.Width + "x" + Bounds.Height);
                if (Primary) parts.Add("main display");
                return FriendlyName + "   (" + string.Join(", ", parts) + ")";
            }
        }
    }

    public static class Displays
    {
        public static List<DisplayInfo> Enumerate()
        {
            var names = Native.GetMonitorNames();
            var list = new List<DisplayInfo>();
            foreach (var m in Native.GetMonitors())
            {
                var d = new DisplayInfo { DeviceName = m.DeviceName, Bounds = m.Bounds, Primary = m.Primary, Key = m.DeviceName };
                Native.MonitorName n;
                if (names.TryGetValue(m.DeviceName, out n))
                {
                    d.FriendlyName = n.FriendlyName;
                    if (!string.IsNullOrEmpty(n.DevicePath)) d.Key = n.DevicePath;
                }
                if (string.IsNullOrEmpty(d.FriendlyName))
                    d.FriendlyName = "Display " + new string(m.DeviceName.Where(char.IsDigit).ToArray());
                list.Add(d);
            }

            list.Sort((a, b) => a.Bounds.X != b.Bounds.X ? a.Bounds.X.CompareTo(b.Bounds.X) : a.Bounds.Y.CompareTo(b.Bounds.Y));
            if (list.Count > 1)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (i == 0) list[i].Position = "left";
                    else if (i == list.Count - 1) list[i].Position = "right";
                    else if (list.Count == 3) list[i].Position = "middle";
                    else list[i].Position = "#" + (i + 1) + " from left";
                }
            }
            return list;
        }
    }

    // ------------------------------------------------------------------ icons

    static class Icons
    {
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        static readonly int[] IcoSizes = { 16, 20, 24, 32, 40, 48, 64 };

        // OLED Saver's mark, "Eclipse": on a true-black tile a black moon covers
        // the light, so only its corona and a diamond-ring spark show: black
        // pixels are the cure. Paused, the corona turns amber and the moon shows
        // pause bars. Drawn on a 64-unit grid, like docs/oled-saver.svg.
        public static Bitmap Render(bool paused, int size)
        {
            float k = size / 64f;
            bool tiny = size < 32;
            Color hot = paused ? Color.FromArgb(255, 227, 166) : Color.FromArgb(223, 241, 255);
            Color mid = paused ? Color.FromArgb(255, 190, 70) : Color.FromArgb(110, 190, 255);
            Color deep = paused ? Color.FromArgb(199, 122, 18) : Color.FromArgb(42, 111, 196);
            const float mx = 30.2f, my = 33.8f, mr = 15.4f; // the moon, a little down-left of the light
            using (var art = new Bitmap(size, size, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(art))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(Color.Black);
                    g.ScaleTransform(k, k);
                    // the corona, and the bright edge of the light
                    Glow(g, 32, 32, 29,
                         new[] { Color.FromArgb(0, deep), Color.FromArgb(82, mid), Color.FromArgb(204, mid), hot, hot },
                         new[] { 0f, 0.26f, 0.42f, 0.5f, 1f });
                    using (var rim = new Pen(hot, tiny ? 1.8f : 1.1f)) g.DrawEllipse(rim, 16, 16, 32, 32);
                    g.FillEllipse(Brushes.Black, mx - mr, my - mr, mr * 2, mr * 2);
                    if (paused)
                    {
                        float w = tiny ? 4.4f : 3.2f, h = tiny ? 12f : 10.4f, gap = tiny ? 2.4f : 2.8f;
                        using (var b = new SolidBrush(mid))
                            foreach (float x in new[] { mx - gap / 2 - w, mx + gap / 2 })
                                using (var bar = Rounded(new RectangleF(x, my - h / 2, w, h), 1.2f)) g.FillPath(b, bar);
                    }
                    else
                    {
                        // the diamond-ring spark, where the light breaks out first
                        double a = -42 * Math.PI / 180;
                        float bx = 32 + 16 * (float)Math.Cos(a), by = 32 + 16 * (float)Math.Sin(a);
                        Glow(g, bx, by, 9,
                             new[] { Color.FromArgb(0, mid), Color.FromArgb(89, mid), Color.FromArgb(217, Color.White), Color.White },
                             new[] { 0f, 0.5f, 0.78f, 1f });
                        float s = 7.5f, d = tiny ? 1.2f : 0.75f;
                        g.FillPolygon(Brushes.White, new[] {
                            new PointF(bx - s, by), new PointF(bx - d, by - d), new PointF(bx, by - s), new PointF(bx + d, by - d),
                            new PointF(bx + s, by), new PointF(bx + d, by + d), new PointF(bx, by + s), new PointF(bx - d, by + d) });
                        g.FillEllipse(Brushes.White, bx - 1.7f, by - 1.7f, 3.4f, 3.4f);
                    }
                }
                return OnTile(art, size, Color.FromArgb(44, 46, 56));
            }
        }

        // A radial glow; the colours run from the edge (0) to the centre (1).
        static void Glow(Graphics g, float x, float y, float r, Color[] colors, float[] positions)
        {
            using (var path = new GraphicsPath())
            {
                path.AddEllipse(x - r, y - r, r * 2, r * 2);
                using (var brush = new PathGradientBrush(path))
                {
                    brush.CenterPoint = new PointF(x, y);
                    brush.InterpolationColors = new ColorBlend { Colors = colors, Positions = positions };
                    g.FillPath(brush, path);
                }
            }
        }

        // The art cut to the rounded tile, with smooth edges at every size, and the tile's rim.
        static Bitmap OnTile(Bitmap art, int size, Color rim)
        {
            float k = size / 64f;
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            using (var tile = Rounded(new RectangleF(3 * k, 3 * k, 58 * k, 58 * k), 14 * k))
            using (var tex = new TextureBrush(art) { WrapMode = WrapMode.TileFlipXY }) // mirrored: the edge pixels never pick up the far side
            using (var pen = new Pen(rim, k))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.FillPath(tex, tile);
                g.DrawPath(pen, tile);
            }
            return bmp;
        }

        public static Icon Make(bool paused, int size)
        {
            using (var bmp = Render(paused, size))
            {
                IntPtr h = bmp.GetHicon();
                using (var tmp = Icon.FromHandle(h))
                {
                    var owned = (Icon)tmp.Clone();
                    DestroyIcon(h);
                    return owned;
                }
            }
        }

        public static Icon MakeMultiSize()
        {
            return new Icon(new MemoryStream(BuildIco(false)));
        }

        // Used by the build to create app.ico for the .exe file.
        public static void SaveIco(string path)
        {
            File.WriteAllBytes(path, BuildIco(true));
        }

        static byte[] BuildIco(bool withLargePng)
        {
            var images = new List<byte[]>();
            var sizes = new List<int>();
            foreach (int s in IcoSizes)
            {
                // app.ico keeps every size as PNG, which holds the glow in a fraction of the
                // bytes; the window's own icon stays plain bitmaps, which WinForms always reads
                using (var bmp = Render(false, s)) images.Add(withLargePng ? Png(bmp) : ToDib(bmp));
                sizes.Add(s);
            }
            if (withLargePng)
            {
                using (var bmp = Render(false, 256))
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    images.Add(ms.ToArray());
                    sizes.Add(256);
                }
            }

            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((short)0);
                w.Write((short)1);
                w.Write((short)images.Count);
                int offset = 6 + 16 * images.Count;
                for (int i = 0; i < images.Count; i++)
                {
                    int s = sizes[i];
                    w.Write((byte)(s >= 256 ? 0 : s));
                    w.Write((byte)(s >= 256 ? 0 : s));
                    w.Write((byte)0);
                    w.Write((byte)0);
                    w.Write((short)1);
                    w.Write((short)32);
                    w.Write(images[i].Length);
                    w.Write(offset);
                    offset += images[i].Length;
                }
                foreach (var img in images) w.Write(img);
                w.Flush();
                return ms.ToArray();
            }
        }

        static byte[] Png(Bitmap bmp)
        {
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }

        static byte[] ToDib(Bitmap bmp)
        {
            int s = bmp.Width;
            int maskStride = ((s + 31) / 32) * 4;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(40); w.Write(s); w.Write(s * 2);
                w.Write((short)1); w.Write((short)32);
                w.Write(0); w.Write(s * s * 4 + maskStride * s);
                w.Write(0); w.Write(0); w.Write(0); w.Write(0);
                var data = bmp.LockBits(new Rectangle(0, 0, s, s), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var row = new byte[s * 4];
                for (int y = s - 1; y >= 0; y--)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                    w.Write(row);
                }
                bmp.UnlockBits(data);
                w.Write(new byte[maskStride * s]); // alpha channel decides transparency
                w.Flush();
                return ms.ToArray();
            }
        }

        public static GraphicsPath Rounded(RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // ------------------------------------------------------------------ Win32

    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        // ---- DPI
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern uint GetDpiForSystem();
        static readonly IntPtr DPI_PER_MONITOR_V2 = new IntPtr(-4);

        public static void EnableDpiAwareness()
        {
            try { if (SetProcessDpiAwarenessContext(DPI_PER_MONITOR_V2)) return; }
            catch (EntryPointNotFoundException) { }
            try { SetProcessDPIAware(); } catch (EntryPointNotFoundException) { }
        }

        public static float SystemDpi()
        {
            try { uint d = GetDpiForSystem(); if (d > 0) return d; }
            catch (EntryPointNotFoundException) { }
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX;
        }

        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);
        public static void AllowAnyForeground() { AllowSetForegroundWindow(-1); }

        // ---- pixel pattern drawing
        [DllImport("gdi32.dll")] static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bitsPerPixel, byte[] bits);
        [DllImport("gdi32.dll")] static extern IntPtr CreatePatternBrush(IntPtr hbm);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern int SetTextColor(IntPtr hdc, int color);
        [DllImport("gdi32.dll")] static extern int SetBkColor(IntPtr hdc, int color);
        [DllImport("gdi32.dll")] static extern bool PatBlt(IntPtr hdc, int x, int y, int w, int h, uint rop);
        [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr hwnd, int key, byte alpha, uint flags);
        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
        const uint PATCOPY = 0x00F00021, LWA_COLORKEY = 0x1, WDA_EXCLUDEFROMCAPTURE = 0x11;

        // 8x8 one-bit checkerboard. In a pattern brush, 0 bits draw in the text colour (black)
        // and 1 bits in the background colour (the see-through key).
        public static void CreateCheckerBrush(bool flipped, out IntPtr bitmap, out IntPtr brush)
        {
            var bits = new byte[16]; // 8 rows, each padded to 2 bytes
            for (int row = 0; row < 8; row++)
                bits[row * 2] = (byte)(((row % 2 == 0) != flipped) ? 0xAA : 0x55);
            bitmap = CreateBitmap(8, 8, 1, 1, bits);
            brush = CreatePatternBrush(bitmap);
        }

        public static void FillWithPattern(IntPtr hdc, IntPtr brush, int keyColor, int width, int height)
        {
            SetTextColor(hdc, 0x000000);
            SetBkColor(hdc, keyColor);
            IntPtr old = SelectObject(hdc, brush);
            PatBlt(hdc, 0, 0, width, height, PATCOPY);
            SelectObject(hdc, old);
        }

        public static void SetColorKey(IntPtr hwnd, int keyColor)
        {
            SetLayeredWindowAttributes(hwnd, keyColor, 0, LWA_COLORKEY);
        }

        public static void ExcludeFromCapture(IntPtr hwnd)
        {
            try { SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE); } // Windows 10 2004+
            catch (EntryPointNotFoundException) { }
        }

        // ---- idle time
        [StructLayout(LayoutKind.Sequential)]
        struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        public static uint LastInputTick()
        {
            var info = new LASTINPUTINFO();
            info.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            return GetLastInputInfo(ref info) ? info.dwTime : (uint)Environment.TickCount;
        }

        public static uint MsSince(uint tick)
        {
            uint d = unchecked((uint)Environment.TickCount - tick);
            return d > 0x7FFFFFFF ? 0 : d;
        }

        // ---- cursor / windows
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr hWnd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLong")] static extern int GetWindowLong32(IntPtr hWnd, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

        const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
        const int WS_CAPTION = 0x00C00000;
        const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        const int DWMWA_CLOAKED = 14;
        const uint SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        public static Point CursorPos()
        {
            POINT p;
            return GetCursorPos(out p) ? new Point(p.X, p.Y) : new Point(int.MinValue, int.MinValue);
        }

        // ---- "keep the display on" requests (a playing video, a presentation, ...)
        [DllImport("powrprof.dll")]
        static extern uint CallNtPowerInformation(int level, IntPtr input, uint inputSize, out uint state, uint stateSize);
        const int SystemExecutionState = 16;
        const uint ES_DISPLAY_REQUIRED = 0x2;

        public static bool DisplayKeptOn()
        {
            try
            {
                uint state;
                return CallNtPowerInformation(SystemExecutionState, IntPtr.Zero, 0, out state, 4) == 0
                       && (state & ES_DISPLAY_REQUIRED) != 0;
            }
            catch (Exception) { return false; }
        }

        [DllImport("user32.dll")] public static extern IntPtr SetCursor(IntPtr cursor);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);

        public static IntPtr WindowUnderCursor()
        {
            POINT p;
            return GetCursorPos(out p) ? WindowFromPoint(p) : IntPtr.Zero;
        }

        public static void PlaceTopmost(IntPtr hWnd, Rectangle b)
        {
            SetWindowPos(hWnd, HWND_TOPMOST, b.X, b.Y, b.Width, b.Height, SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }

        static string ClassName(IntPtr h)
        {
            var sb = new StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            return sb.ToString();
        }

        static bool IsCloaked(IntPtr h)
        {
            int v;
            return DwmGetWindowAttribute(h, DWMWA_CLOAKED, out v, 4) == 0 && v != 0;
        }

        // Walks windows top-to-bottom and finds the first real window that fills this screen.
        // It counts as "fullscreen" if it isn't just an ordinary maximized window.
        // (Our own overlay windows are tool windows, so they're skipped automatically.)
        public static bool IsFullscreenAppOn(Rectangle screen)
        {
            bool result = false;
            Rectangle loose = Rectangle.Inflate(screen, 64, 64);
            EnumWindowsProc proc = delegate(IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                int ex = GetWindowLong32(h, GWL_EXSTYLE);
                if ((ex & (WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)) != 0) return true; // overlays
                if (IsCloaked(h)) return true;

                RECT r;
                if (!GetWindowRect(h, out r)) return true;
                var wr = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                if (wr.Width <= 0 || wr.Height <= 0 || !wr.IntersectsWith(screen)) return true;

                string cls = ClassName(h);
                if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd") return true;
                if (cls == "Progman" || cls == "WorkerW") return false; // reached the desktop

                bool covers = wr.Left <= screen.Left && wr.Top <= screen.Top && wr.Right >= screen.Right && wr.Bottom >= screen.Bottom;
                if (!covers || !loose.Contains(wr)) return true; // smaller window, or one spanning several screens

                int style = GetWindowLong32(h, GWL_STYLE);
                bool hasCaption = (style & WS_CAPTION) == WS_CAPTION;
                result = !(IsZoomed(h) && hasCaption);
                return false;
            };
            EnumWindows(proc, IntPtr.Zero);
            GC.KeepAlive(proc);
            return result;
        }

        // ---- the settings window: each monitor's scaling, a dark title bar and scrollbars
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("user32.dll")] static extern bool AdjustWindowRectExForDpi(ref RECT rect, int style, bool menu, int exStyle, uint dpi);
        [DllImport("user32.dll")] static extern bool AdjustWindowRectEx(ref RECT rect, int style, bool menu, int exStyle);
        [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);
        const uint MONITOR_DEFAULTTONEAREST = 2, SWP_NOZORDER = 0x4;
        const int SM_CXVSCROLL = 2;

        // The scaling (DPI) of the screen at a point, and of the screen a window is on.
        public static int DpiAt(Point p)
        {
            try
            {
                var pt = new POINT { X = p.X, Y = p.Y };
                uint x, y;
                if (GetDpiForMonitor(MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST), 0, out x, out y) == 0 && x > 0) return (int)x;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            return (int)SystemDpi();
        }

        public static int DpiOf(IntPtr hwnd)
        {
            try { uint d = GetDpiForWindow(hwnd); if (d > 0) return (int)d; }
            catch (EntryPointNotFoundException) { }
            return (int)SystemDpi();
        }

        // What the title bar and borders add around a window's inside, at a DPI.
        public static Size FrameSize(IntPtr hwnd, int dpi)
        {
            var r = new RECT();
            int style = GetWindowLong32(hwnd, GWL_STYLE), ex = GetWindowLong32(hwnd, GWL_EXSTYLE);
            bool ok = false;
            try { ok = AdjustWindowRectExForDpi(ref r, style, false, ex, (uint)dpi); }
            catch (EntryPointNotFoundException) { }
            if (!ok) AdjustWindowRectEx(ref r, style, false, ex);
            return new Size(r.Right - r.Left, r.Bottom - r.Top);
        }

        public static int ScrollbarWidth(int dpi)
        {
            try { int w = GetSystemMetricsForDpi(SM_CXVSCROLL, (uint)dpi); if (w > 0) return w; }
            catch (EntryPointNotFoundException) { }
            return GetSystemMetrics(SM_CXVSCROLL) * dpi / Math.Max(96, (int)SystemDpi());
        }

        public static void SetBounds(IntPtr hwnd, Point at, Size size)
        {
            SetWindowPos(hwnd, IntPtr.Zero, at.X, at.Y, size.Width, size.Height, SWP_NOZORDER | SWP_NOACTIVATE);
        }

        // A dark title bar (Windows 10 2004 and later), in these colours on Windows 11 (-1: the default).
        public static void SetTitleBar(IntPtr hwnd, bool dark, int caption, int border, int text)
        {
            try
            {
                int on = dark ? 1 : 0;
                if (DwmSetWindowAttribute(hwnd, 20, ref on, 4) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, 4);
                DwmSetWindowAttribute(hwnd, 35, ref caption, 4);
                DwmSetWindowAttribute(hwnd, 34, ref border, 4);
                DwmSetWindowAttribute(hwnd, 36, ref text, 4);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        public static void DarkScrollbars(IntPtr hwnd, bool dark)
        {
            try { SetWindowTheme(hwnd, dark ? "DarkMode_Explorer" : null, null); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        // ---- monitors
        public struct MonitorEntry { public string DeviceName; public Rectangle Bounds; public bool Primary; }

        delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
        }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);

        public static List<MonitorEntry> GetMonitors()
        {
            var list = new List<MonitorEntry>();
            MonitorEnumProc proc = delegate(IntPtr hMon, IntPtr hdc, ref RECT rect, IntPtr data)
            {
                var mi = new MONITORINFOEX();
                mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
                if (GetMonitorInfo(hMon, ref mi))
                {
                    list.Add(new MonitorEntry
                    {
                        DeviceName = mi.szDevice,
                        Bounds = Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom),
                        Primary = (mi.dwFlags & 1) != 0,
                    });
                }
                return true;
            };
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
            GC.KeepAlive(proc);
            return list;
        }

        // ---- monitor names (from the monitor's EDID) via the DisplayConfig API
        public class MonitorName { public string FriendlyName; public string DevicePath; }

        [StructLayout(LayoutKind.Sequential)] struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_SOURCE_INFO { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public LUID adapterId; public uint id; public uint modeInfoIdx; public uint outputTechnology;
            public uint rotation; public uint scaling; public uint refreshNumerator; public uint refreshDenominator;
            public uint scanLineOrdering; public int targetAvailable; public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_INFO { public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo; public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo; public uint flags; }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_MODE_INFO { public uint infoType; public uint id; public LUID adapterId; public ulong u0, u1, u2, u3, u4, u5; }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_DEVICE_INFO_HEADER { public uint type; public uint size; public LUID adapterId; public uint id; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAYCONFIG_TARGET_DEVICE_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint flags; public uint outputTechnology;
            public ushort edidManufactureId; public ushort edidProductCodeId; public uint connectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
        }

        const uint QDC_ONLY_ACTIVE_PATHS = 2;
        [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);
        [DllImport("user32.dll")]
        static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] DISPLAYCONFIG_PATH_INFO[] paths,
                                             ref uint numModes, [Out] DISPLAYCONFIG_MODE_INFO[] modes, IntPtr topology);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME req);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME req);

        public static Dictionary<string, MonitorName> GetMonitorNames()
        {
            var result = new Dictionary<string, MonitorName>(StringComparer.OrdinalIgnoreCase);
            try
            {
                DISPLAYCONFIG_PATH_INFO[] paths = null;
                uint np = 0, nm = 0;
                int err = -1;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out np, out nm) != 0) return result;
                    paths = new DISPLAYCONFIG_PATH_INFO[np];
                    var modes = new DISPLAYCONFIG_MODE_INFO[nm];
                    err = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero);
                    if (err != 122) break; // 122 = buffer too small (config changed meanwhile), retry
                }
                if (err != 0) return result;

                for (int i = 0; i < np; i++)
                {
                    var p = paths[i];
                    var src = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                    src.header.type = 1; // GET_SOURCE_NAME
                    src.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME));
                    src.header.adapterId = p.sourceInfo.adapterId;
                    src.header.id = p.sourceInfo.id;
                    if (DisplayConfigGetDeviceInfo(ref src) != 0) continue;

                    var tgt = new DISPLAYCONFIG_TARGET_DEVICE_NAME();
                    tgt.header.type = 2; // GET_TARGET_NAME
                    tgt.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_TARGET_DEVICE_NAME));
                    tgt.header.adapterId = p.targetInfo.adapterId;
                    tgt.header.id = p.targetInfo.id;
                    if (DisplayConfigGetDeviceInfo(ref tgt) != 0) continue;

                    if (!result.ContainsKey(src.viewGdiDeviceName))
                        result[src.viewGdiDeviceName] = new MonitorName { FriendlyName = tgt.monitorFriendlyDeviceName, DevicePath = tgt.monitorDevicePath };
                }
            }
            catch { }
            return result;
        }
    }
}
