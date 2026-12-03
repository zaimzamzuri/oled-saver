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
[assembly: AssemblyVersion("1.5.1.0")]
[assembly: AssemblyFileVersion("1.5.1.0")]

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

            // The settings window uses system DPI scaling so Windows sizes it correctly on
            // every monitor; the overlays stay per-monitor so they cover screens exactly.
            IntPtr oldDpi = Native.EnterSystemDpiContext();
            try
            {
                settingsForm = new SettingsForm(settings, displays, iconApp);
                settingsForm.Saved += delegate { pendingApply = true; UpdateTrayLook(); };
                settingsForm.PreviewRequested += delegate(object s, PreviewEventArgs e) { pendingPreview = e; };
                settingsForm.FormClosed += delegate { settingsForm = null; };
                settingsForm.Show();
                settingsForm.Activate();
            }
            finally
            {
                Native.RestoreDpiContext(oldDpi);
            }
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

    class PreviewEventArgs : EventArgs
    {
        public HashSet<string> Keys;
        public bool Pattern;
        public int SwapSeconds;
        public bool IgnoreMouseMove;
    }

    class SettingsForm : Form
    {
        static readonly Color HintColor = Color.FromArgb(96, 96, 96);
        static readonly Color WarnColor = Color.FromArgb(196, 43, 28);

        readonly Settings settings;
        readonly List<DisplayInfo> displays;
        readonly HashSet<string> selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly float scale;
        readonly int contentWidth;
        readonly Font titleFont, sectionFont, smallFont;
        readonly ToolTip tips = new ToolTip();
        readonly List<CheckBox> screenBoxes = new List<CheckBox>();
        readonly MonitorMap map;
        readonly Label selectionLabel;
        readonly RadioButton actionBlack, actionPattern, actionNone;
        readonly NumericUpDown minutesBox, secondsBox, swapBox;
        readonly CheckBox perScreenBox, ignoreMoveBox, alwaysPatternBox, fullscreenBox, videoBox, startupBox;
        readonly Button previewBlackButton, previewPatternButton, saveButton, cancelButton;
        bool syncing;

        public event EventHandler Saved;
        public event EventHandler<PreviewEventArgs> PreviewRequested;

        int S(int px) { return (int)Math.Round(px * scale); }

        public SettingsForm(Settings settings, List<DisplayInfo> displays, Icon icon)
        {
            this.settings = settings;
            this.displays = displays;
            foreach (var d in displays)
                if (settings.Screens.Contains(d.Key)) selected.Add(d.Key);

            scale = Native.SystemDpi() / 96f;
            contentWidth = S(520);
            int ind = S(3); // lines controls up with the text of the labels above them

            Font = SystemFonts.MessageBoxFont;
            titleFont = new Font(Font.FontFamily, Font.SizeInPoints * 1.6f, FontStyle.Bold);
            sectionFont = new Font(Font.FontFamily, Font.SizeInPoints * 1.05f, FontStyle.Bold);
            smallFont = new Font(Font.FontFamily, Font.SizeInPoints * 0.92f);

            Text = "OLED Saver - Settings";
            Icon = icon;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            BackColor = SystemColors.Window;

            var root = new TableLayoutPanel();
            root.ColumnCount = 1;
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            root.Padding = new Padding(S(22), S(14), S(22), S(14));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            // ---- header
            AddLabel(root, "OLED Saver", titleFont, SystemColors.ControlText, 0, 0);
            AddLabel(root, "Protects the screens you pick from burn-in. Your other screens are left alone.", null, HintColor, S(2), 0);

            // ---- screens
            AddLabel(root, "Screens to protect", sectionFont, SystemColors.ControlText, S(16), 0);
            AddLabel(root, "Click a screen (or tick it below) to pick it. You can pick more than one.", null, HintColor, S(2), 0);

            map = new MonitorMap(displays, selected, Font);
            map.Size = new Size(contentWidth - ind, S(140));
            map.Margin = new Padding(ind, S(8), 0, S(6));
            map.SelectionChanged += delegate { SyncSelection(); };
            root.Controls.Add(map);

            var boxes = new FlowLayoutPanel();
            boxes.FlowDirection = FlowDirection.TopDown;
            boxes.WrapContents = false;
            boxes.AutoSize = true;
            boxes.Margin = new Padding(ind, 0, 0, 0);
            if (displays.Count == 0) AddLabel(boxes, "No screens found.", null, WarnColor, 0, 0);
            foreach (var d in displays)
            {
                var cb = new CheckBox();
                cb.Text = d.Label;
                cb.Tag = d.Key;
                cb.AutoSize = true;
                cb.Checked = selected.Contains(d.Key);
                cb.Margin = new Padding(0, S(1), 0, S(1));
                cb.CheckedChanged += delegate
                {
                    if (syncing) return;
                    string key = (string)cb.Tag;
                    if (cb.Checked) selected.Add(key); else selected.Remove(key);
                    SyncSelection();
                };
                screenBoxes.Add(cb);
                boxes.Controls.Add(cb);
            }
            root.Controls.Add(boxes);
            selectionLabel = AddLabel(root, "", null, HintColor, S(4), 0);

            // ---- when away
            AddLabel(root, "When I'm away", sectionFont, SystemColors.ControlText, S(16), 0);
            actionBlack = AddRadio(root, "Turn the screen black", settings.IdleAction == IdleActions.Black, ind, S(4));
            actionPattern = AddRadio(root, "Keep showing it, with the pixel pattern (see below)", settings.IdleAction == IdleActions.Pattern, ind, S(2));
            actionNone = AddRadio(root, "Do nothing", settings.IdleAction == IdleActions.None, ind, S(2));

            minutesBox = MakeNumber(0, 1440, Math.Min(1440, settings.TimeoutSeconds / 60), 72);
            secondsBox = MakeNumber(0, 59, settings.TimeoutSeconds % 60, 60);
            root.Controls.Add(MakeRow(ind, S(8),
                InlineLabel("after", 0, S(8)), minutesBox, InlineLabel("minutes", S(6), S(12)),
                secondsBox, InlineLabel("seconds with no activity", S(6), 0)));

            perScreenBox = AddCheck(root, "Count me as away from a screen whenever the mouse isn't on it", settings.PerScreen, ind, S(8));
            AddLabel(root, "Even while you're using your other screens. It comes back as soon as you use it again.",
                     smallFont, HintColor, 0, S(20));

            ignoreMoveBox = AddCheck(root, "Don't let mouse movement wake a black screen", settings.IgnoreMouseMove, ind, S(6));
            AddLabel(root, "Only a click, the scroll wheel or a key press brings it back, so bumping the desk won't. " +
                           "Shift is a safe key to press.", smallFont, HintColor, 0, S(20));

            // ---- pixel pattern
            AddLabel(root, "Pixel pattern", sectionFont, SystemColors.ControlText, S(16), 0);
            AddLabel(root, "Switches off every other pixel in a fine checkerboard while the screen keeps showing everything. " +
                           "The two halves take turns, so each pixel is only on half the time and they all wear evenly. " +
                           "The screen looks about half as bright. You can still use it normally.", null, HintColor, S(2), 0);
            alwaysPatternBox = AddCheck(root, "Use the pixel pattern all the time (24/7), not only when I'm away", settings.PatternAlways, ind, S(6));
            swapBox = MakeNumber(1, 3600, settings.PatternSwapSeconds, 72);
            root.Controls.Add(MakeRow(ind, S(6),
                InlineLabel("Swap the two halves every", 0, S(8)), swapBox, InlineLabel("seconds", S(6), 0)));

            // ---- options
            AddLabel(root, "Options", sectionFont, SystemColors.ControlText, S(16), 0);
            fullscreenBox = AddCheck(root, "Leave the screen alone while a fullscreen video or game is showing on it", settings.SkipFullscreen, ind, S(4));
            videoBox = AddCheck(root, "Don't count me as away while a video is playing, even in a window", settings.KeepOnForVideo, ind, S(2));
            AddLabel(root, "Uses the signal browsers and video players send Windows to keep the display on. " +
                           "Applies to all picked screens.", smallFont, HintColor, 0, S(20));
            startupBox = AddCheck(root, "Start OLED Saver automatically when Windows starts", Startup.IsEnabled(), ind, S(2));

            // ---- buttons
            var buttons = new TableLayoutPanel();
            buttons.ColumnCount = 5;
            buttons.RowCount = 1;
            buttons.AutoSize = true;
            buttons.MinimumSize = new Size(contentWidth - ind, 0);
            buttons.Margin = new Padding(ind, S(18), 0, 0);
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            previewBlackButton = MakeButton("Preview black");
            previewBlackButton.Margin = new Padding(0, 0, S(8), 0);
            previewBlackButton.Click += delegate { OnPreview(false); };
            ignoreMoveBox.CheckedChanged += delegate { UpdatePreviewTip(); };
            UpdatePreviewTip();
            previewPatternButton = MakeButton("Preview pattern");
            previewPatternButton.Margin = new Padding(0);
            previewPatternButton.Click += delegate { OnPreview(true); };
            tips.SetToolTip(previewPatternButton, "Shows the pixel pattern on the picked screens for 12 seconds,\nswapping at the interval set above.");
            saveButton = MakeButton("Save");
            saveButton.Margin = new Padding(0, 0, S(8), 0);
            saveButton.Click += delegate { OnSave(); };
            cancelButton = MakeButton("Cancel");
            cancelButton.Margin = new Padding(0);
            cancelButton.DialogResult = DialogResult.Cancel;
            cancelButton.Click += delegate { Close(); };
            buttons.Controls.Add(previewBlackButton, 0, 0);
            buttons.Controls.Add(previewPatternButton, 1, 0);
            buttons.Controls.Add(saveButton, 3, 0);
            buttons.Controls.Add(cancelButton, 4, 0);
            root.Controls.Add(buttons);

            AddLabel(root, "Closing this window keeps OLED Saver running in the tray (near the clock). " +
                           "To quit it completely, right-click the tray icon and choose Exit.", smallFont, HintColor, S(12), 0);

            Controls.Add(root);
            AcceptButton = saveButton;
            CancelButton = cancelButton;
            SyncSelection();
        }

        Label AddLabel(Control parent, string text, Font font, Color color, int top, int indent)
        {
            var l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.MaximumSize = new Size(contentWidth - indent, 0);
            l.ForeColor = color;
            l.Margin = new Padding(indent, top, 0, 0);
            if (font != null) l.Font = font;
            parent.Controls.Add(l);
            return l;
        }

        RadioButton AddRadio(Control parent, string text, bool isChecked, int left, int top)
        {
            var rb = new RadioButton();
            rb.Text = text;
            rb.AutoSize = true;
            rb.Checked = isChecked;
            rb.Margin = new Padding(left, top, 0, 0);
            parent.Controls.Add(rb);
            return rb;
        }

        CheckBox AddCheck(Control parent, string text, bool isChecked, int left, int top)
        {
            var cb = new CheckBox();
            cb.Text = text;
            cb.AutoSize = true;
            cb.Checked = isChecked;
            cb.Margin = new Padding(left, top, 0, 0);
            parent.Controls.Add(cb);
            return cb;
        }

        NumericUpDown MakeNumber(int min, int max, int value, int width)
        {
            var n = new NumericUpDown();
            n.Minimum = min;
            n.Maximum = max;
            n.Value = Math.Max(min, Math.Min(max, value));
            n.Width = S(width);
            n.TextAlign = HorizontalAlignment.Right;
            n.Margin = new Padding(0);
            return n;
        }

        TableLayoutPanel MakeRow(int left, int top, params Control[] items)
        {
            var row = new TableLayoutPanel();
            row.ColumnCount = items.Length;
            row.RowCount = 1;
            row.AutoSize = true;
            row.Margin = new Padding(left, top, 0, 0);
            for (int i = 0; i < items.Length; i++) row.Controls.Add(items[i], i, 0);
            return row;
        }

        Label InlineLabel(string text, int left, int right)
        {
            var l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.Anchor = AnchorStyles.Left;
            l.Margin = new Padding(left, 0, right, 0);
            return l;
        }

        Button MakeButton(string text)
        {
            var b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.MinimumSize = new Size(S(92), S(30));
            b.UseVisualStyleBackColor = true;
            return b;
        }

        void SyncSelection()
        {
            syncing = true;
            foreach (var cb in screenBoxes) cb.Checked = selected.Contains((string)cb.Tag);
            syncing = false;
            map.Invalidate();

            if (selected.Count == 0)
            {
                selectionLabel.Text = "Pick at least one screen, or OLED Saver won't do anything.";
                selectionLabel.ForeColor = WarnColor;
            }
            else
            {
                var names = displays.Where(d => selected.Contains(d.Key)).Select(d => d.FriendlyName);
                selectionLabel.Text = "Protecting: " + string.Join(", ", names);
                selectionLabel.ForeColor = HintColor;
            }
            previewBlackButton.Enabled = selected.Count > 0;
            previewPatternButton.Enabled = selected.Count > 0;
        }

        void OnPreview(bool pattern)
        {
            if (selected.Count == 0 || PreviewRequested == null) return;
            var e = new PreviewEventArgs();
            e.Keys = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
            e.Pattern = pattern;
            e.SwapSeconds = (int)swapBox.Value;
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
            int total = (int)minutesBox.Value * 60 + (int)secondsBox.Value;
            if (total < 5)
            {
                MessageBox.Show(this, "Please set at least 5 seconds.", "OLED Saver", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (selected.Count == 0 &&
                MessageBox.Show(this, "No screen is picked, so OLED Saver won't do anything.\n\nSave anyway?", "OLED Saver",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            settings.TimeoutSeconds = total;
            // Keep screens that are picked but not connected right now (e.g. switched off).
            var disconnected = settings.Screens.Where(k => !displays.Any(d => string.Equals(d.Key, k, StringComparison.OrdinalIgnoreCase))).ToList();
            settings.Screens.Clear();
            foreach (var k in disconnected) settings.Screens.Add(k);
            foreach (var k in selected) settings.Screens.Add(k);
            settings.IdleAction = actionPattern.Checked ? IdleActions.Pattern : actionNone.Checked ? IdleActions.None : IdleActions.Black;
            settings.PerScreen = perScreenBox.Checked;
            settings.IgnoreMouseMove = ignoreMoveBox.Checked;
            settings.PatternAlways = alwaysPatternBox.Checked;
            settings.PatternSwapSeconds = (int)swapBox.Value;
            settings.SkipFullscreen = fullscreenBox.Checked;
            settings.KeepOnForVideo = videoBox.Checked;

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

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                tips.Dispose();
                titleFont.Dispose();
                sectionFont.Dispose();
                smallFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // Clickable picture of your monitor layout.
    class MonitorMap : Control
    {
        static readonly Color Accent = Color.FromArgb(0, 120, 215);

        readonly List<DisplayInfo> displays;
        readonly HashSet<string> selected;
        readonly List<Rectangle> tiles = new List<Rectangle>();
        readonly Font nameFont, subFont;
        int hover = -1;

        public event EventHandler SelectionChanged;

        public MonitorMap(List<DisplayInfo> displays, HashSet<string> selected, Font baseFont)
        {
            this.displays = displays;
            this.selected = selected;
            nameFont = new Font(baseFont.FontFamily, baseFont.SizeInPoints, FontStyle.Bold);
            subFont = new Font(baseFont.FontFamily, baseFont.SizeInPoints * 0.9f);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(240, 240, 240);
        }

        void ComputeTiles()
        {
            tiles.Clear();
            if (displays.Count == 0) return;
            Rectangle all = displays[0].Bounds;
            foreach (var d in displays) all = Rectangle.Union(all, d.Bounds);

            int pad = Math.Max(8, Height / 12);
            Rectangle area = Rectangle.Inflate(ClientRectangle, -pad, -pad);
            float k = Math.Min(area.Width / (float)all.Width, area.Height / (float)all.Height);
            float ox = area.X + (area.Width - all.Width * k) / 2f;
            float oy = area.Y + (area.Height - all.Height * k) / 2f;
            int gap = Math.Max(2, Height / 50);
            foreach (var d in displays)
            {
                var r = new Rectangle(
                    (int)Math.Round(ox + (d.Bounds.X - all.X) * k), (int)Math.Round(oy + (d.Bounds.Y - all.Y) * k),
                    (int)Math.Round(d.Bounds.Width * k), (int)Math.Round(d.Bounds.Height * k));
                tiles.Add(Rectangle.Inflate(r, -gap, -gap));
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            ComputeTiles();
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float radius = Math.Max(3f, Height / 28f);

            for (int i = 0; i < displays.Count; i++)
            {
                DisplayInfo d = displays[i];
                Rectangle r = tiles[i];
                if (r.Width < 4 || r.Height < 4) continue;
                bool on = selected.Contains(d.Key);
                bool hot = i == hover;

                Color fill = on ? Color.Black : (hot ? Color.FromArgb(232, 241, 251) : Color.White);
                Color border = on || hot ? Accent : Color.FromArgb(160, 160, 160);
                float bw = on ? Math.Max(2f, Height / 55f) : Math.Max(1f, Height / 150f);

                using (var path = Icons.Rounded(new RectangleF(r.X + bw / 2, r.Y + bw / 2, r.Width - bw, r.Height - bw), radius))
                using (var fb = new SolidBrush(fill))
                using (var pen = new Pen(border, bw))
                {
                    g.FillPath(fb, path);
                    g.DrawPath(pen, path);
                }

                string sub = on ? "\u2713 Protected" : "Left alone";
                Color nameColor = on ? Color.White : Color.FromArgb(30, 30, 30);
                Color subColor = on ? Color.FromArgb(110, 190, 255) : Color.FromArgb(110, 110, 110);
                const TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis |
                                              TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
                int avail = r.Width - 8;
                using (var nf = FitFont(g, d.FriendlyName, nameFont, avail))
                using (var sf = FitFont(g, sub, subFont, avail))
                {
                    int nameH = TextRenderer.MeasureText(g, "Ag", nf).Height;
                    int subH = TextRenderer.MeasureText(g, "Ag", sf).Height;
                    int top = r.Y + (r.Height - nameH - subH) / 2;
                    TextRenderer.DrawText(g, d.FriendlyName, nf, new Rectangle(r.X + 4, top, avail, nameH), nameColor, flags);
                    TextRenderer.DrawText(g, sub, sf, new Rectangle(r.X + 4, top + nameH, avail, subH), subColor, flags);
                }
            }
        }

        // Shrinks the font (down to 60%) so names fit on narrow screens, e.g. a portrait monitor.
        static Font FitFont(Graphics g, string text, Font f, int width)
        {
            const TextFormatFlags measure = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
            float size = f.SizeInPoints;
            var font = new Font(f.FontFamily, size, f.Style);
            while (size > f.SizeInPoints * 0.6f &&
                   TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, int.MaxValue), measure).Width > width - 2)
            {
                font.Dispose();
                size *= 0.94f;
                font = new Font(f.FontFamily, size, f.Style);
            }
            return font;
        }

        int HitTest(Point p)
        {
            ComputeTiles();
            for (int i = 0; i < tiles.Count; i++)
                if (tiles[i].Contains(p)) return i;
            return -1;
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
            string key = displays[h].Key;
            if (!selected.Remove(key)) selected.Add(key);
            Invalidate();
            if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { nameFont.Dispose(); subFont.Dispose(); }
            base.Dispose(disposing);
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
        static Bitmap Render(bool paused, int size)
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
        [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern uint GetDpiForSystem();
        static readonly IntPtr DPI_SYSTEM_AWARE = new IntPtr(-2);
        static readonly IntPtr DPI_PER_MONITOR_V2 = new IntPtr(-4);

        public static void EnableDpiAwareness()
        {
            try { if (SetProcessDpiAwarenessContext(DPI_PER_MONITOR_V2)) return; }
            catch (EntryPointNotFoundException) { }
            try { SetProcessDPIAware(); } catch (EntryPointNotFoundException) { }
        }

        public static IntPtr EnterSystemDpiContext()
        {
            try { return SetThreadDpiAwarenessContext(DPI_SYSTEM_AWARE); }
            catch (EntryPointNotFoundException) { return IntPtr.Zero; }
        }

        public static void RestoreDpiContext(IntPtr old)
        {
            if (old == IntPtr.Zero) return;
            try { SetThreadDpiAwarenessContext(old); } catch (EntryPointNotFoundException) { }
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
