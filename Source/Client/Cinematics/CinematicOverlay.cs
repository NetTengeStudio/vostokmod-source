using System;
using System.Collections.Generic;
using System.Text;
using Barotrauma;
using Barotrauma.Sounds;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Motion;
using Vostok.Intro;
using static Vostok.Intro.IntroTimeline;

namespace Vostok.Cinematics {
    internal static class CinematicOverlay {
        private const int MaximumTitles = 4;
        private static Sound typeSound;
        private static SoundManager soundOwner;
        private static bool soundProbed;
        private const float SnapSeconds = .15f, DesignHeight = 1080f, SmallScale = .5f, LeftMargin = .07f, TypeGain = .35f, TypePitchSpread = .06f, TypeCharsPerSecond = 13f, TypeSoftChars = 2.5f;
        private const float SyncLineSpacing = 1.42f, SyncParagraphExtra = 0.90f, SyncClickGain = 0.22f;

        private static readonly Color ink = new Color(238, 242, 248), shadow = new Color(0, 0, 0);
        private static readonly Color introInk = new Color(216, 214, 206), introPunchInk = new Color(242, 238, 228);
        private static readonly Color loaderPrimary = new Color(230, 225, 211), loaderAccent = new Color(185, 167, 130), loaderMuted = new Color(150, 147, 140);
        private static readonly List<Title> titles = new List<Title>(MaximumTitles);
        private static MotionScope scope;
        private static MotionHandle<float> bars, fade, introAlpha, loaderSpin, loaderRingSpin, loaderSlide, loaderScale, loaderPulse, statusShift;
        private static MotionSequence spinLoop, ringLoop;
        private static MotionPlayback spinPlayback, ringPlayback;
        private static float aspect = 2.39f;

        private static Texture2D spinnerCometTex, spinnerOuterTex;
        private static bool introActive, introClosing, syncVeilHeld, cutsceneOwnsFade, fadeLowering;
        private static string introFirstParagraph = SyncIntroParagraph1;
        private static double introStartedAt = -1, introLastClickAt = -1, introDuration = ComputeIntroDuration(introFirstParagraph);
        private static int introLastSoundGlyph = -1, introLayoutW, introLayoutH, introParagraph2FirstLine;
        private static uint introFontSize;
        private static ScalableFont introFontRef;
        private static bool introFontUpper;
        private static float introScale, introRowHeight, introBlockWidth, introTotalHeight;
        private static SyncIntroLine[] introLines = Array.Empty<SyncIntroLine>();
        private static int syncShownReady = -1, syncShownTotal = -1, cachedTimerSec = -1, cachedTimerReady = -1, cachedTimerTotal = -1, cachedFontGen = -1;
        private static uint cachedTitlePx, cachedIntroPx, cachedSubPx;
        private static ScalableFont cachedTitleFont, cachedIntroFont, cachedSubFont;
        private static bool syncLocalReady = true, syncLaunching;
        private static string syncStatusText = "ЗАГРУЗКА", syncSubText = "00:00";

        private sealed class SyncIntroLine {
            internal string Text;
            internal string[] Glyphs;
            internal float[] PrefixWidths;
            internal double[] RevealAt;
            internal bool[] IsWhitespace;
            internal bool SecondParagraph;
        }

        private sealed class Title {
            internal string[] Lines;
            internal string[][] Glyphs;
            internal float[][] PrefixWidths;
            internal float[] Widths;
            internal bool[] Small;
            internal ScalableFont MeasuredFont;
            internal uint MeasuredSize;
            internal bool MeasuredUpperCase, MetricsReady;
            internal float RowHeight;
            internal bool Left;
            internal double Started;
            internal int Clicked;
            internal float Scale, Place;
            internal double Release;
            internal float FadeSeconds;
            internal bool Releasing;
            internal MotionScope Scope;
            internal MotionHandle<float> Alpha, Slide;
        }

        private static bool Live => scope != null && scope.Alive && bars.Alive && fade.Alive && introAlpha.Alive
            && loaderSpin.Alive && loaderRingSpin.Alive
            && loaderSlide.Alive && loaderScale.Alive && loaderPulse.Alive && statusShift.Alive;

        internal static bool Active => Live && (bars.Value > .001f || fade.Value > .001f || introAlpha.Value > .001f || titles.Count > 0);
        internal static (float Fade, float Bars, float Intro, bool SyncVeil, bool OwnsFade) DebugState =>
            Live ? (fade.Value, bars.Value, introAlpha.Value, syncVeilHeld, cutsceneOwnsFade) : (0f, 0f, 0f, syncVeilHeld, cutsceneOwnsFade);

        private static void Ensure() {
            if (Live) return;
            DisposeHandles();
            scope = MotionClient.Runtime.Scope();
            bars = scope.Scalar(0); fade = scope.Scalar(0); introAlpha = scope.Scalar(0);
            loaderSpin = scope.Scalar(0); loaderRingSpin = scope.Scalar(MathF.Tau);
            loaderSlide = scope.Scalar(22f); loaderScale = scope.Scalar(.90f);
            loaderPulse = scope.Scalar(0); statusShift = scope.Scalar(0);
            spinLoop = new MotionSequenceBuilder()
                .Marker(0, () => { if (loaderSpin.Alive) loaderSpin.Snap(0f); })
                .To(loaderSpin, MathF.Tau, MotionTransition.Tween(1.25f, MotionKind.Linear), at: 0)
                .Compile();
            ringLoop = new MotionSequenceBuilder()
                .Marker(0, () => { if (loaderRingSpin.Alive) loaderRingSpin.Snap(MathF.Tau); })
                .To(loaderRingSpin, 0f, MotionTransition.Tween(8f, MotionKind.Linear), at: 0)
                .Compile();
        }

        private static void DisposeHandles() {
            foreach (Title title in titles) title.Scope.Dispose();
            titles.Clear();
            StopLoaderLoops();
            spinLoop = null; ringLoop = null;
            if (scope != null) { scope.Dispose(); scope = null; }
            spinnerCometTex?.Dispose(); spinnerCometTex = null;
            spinnerOuterTex?.Dispose(); spinnerOuterTex = null;
        }

        private static void StartLoaderLoops() {
            if (!Live) return;
            if ((spinPlayback == null || !spinPlayback.Active) && spinLoop != null)
                spinPlayback = scope.Play(spinLoop, 1f, 1024).OnCompleted(RestartSpin);
            if ((ringPlayback == null || !ringPlayback.Active) && ringLoop != null)
                ringPlayback = scope.Play(ringLoop, 1f, 1024).OnCompleted(RestartRingSpin);
        }

        private static void StopLoaderLoops() {
            spinPlayback?.Cancel(); spinPlayback = null;
            ringPlayback?.Cancel(); ringPlayback = null;
        }

        private static void RestartSpin() {
            if (Live && introActive && !introClosing && spinLoop != null) {
                spinPlayback = null;
                StartLoaderLoops();
            }
        }

        private static void RestartRingSpin() {
            if (Live && introActive && !introClosing && ringLoop != null) {
                ringPlayback = null;
                StartLoaderLoops();
            }
        }

        private static void Drive(MotionHandle<float> handle, float target, float seconds) {
            if (seconds < SnapSeconds || MotionClient.Runtime.ReducedMotion) handle.Snap(target);
            else handle.To(target, MotionTransition.Tween(seconds, MotionKind.Smoother));
        }

        internal static void SetSyncProgress(int ready, int total, bool localReady = true, bool launching = false) {
            if (ready == syncShownReady && total == syncShownTotal && localReady == syncLocalReady && launching == syncLaunching) return;
            int prevReady = syncShownReady;
            string prevStatus = syncStatusText;
            syncShownReady = ready;
            syncShownTotal = total;
            syncLocalReady = localReady;
            syncLaunching = launching;
            syncStatusText = !localReady
                ? "ЗАГРУЗКА"
                : launching || (total > 0 && ready >= total)
                    ? "ОЖИДАНИЕ НАЧАЛА"
                    : "СИНХРОНИЗАЦИЯ ИГРОКОВ";
            cachedTimerSec = -1;
            if (!Live || !introActive || introClosing) return;
            if (syncStatusText != prevStatus) {
                statusShift.Snap(6f);
                statusShift.To(0f, MotionPresets.Layout);
            }
            if ((ready > prevReady && prevReady >= 0) || launching) {
                loaderPulse.To(0f, MotionTransition.Spring(20f, .75f));
                loaderPulse.Impulse(launching ? 4.5f : 2.5f);
            }
        }

        private static bool arrival, titleStarted, preparingArrival;
        private static float openingAge, titleAge;
        internal static void ArrivalFrame(IntroState phase,float age,float flight,bool distant)
        {
            Ensure();
            arrival = true;
            preparingArrival = phase == IntroState.Preparing;
            bool opening = phase <= IntroState.Opening;
            openingAge = phase == IntroState.Preparing ? 0 : opening ? age : OpeningDuration;
            if (opening && !syncVeilHeld) { ArmSyncIntro(); SetSyncVeil(true); }
            if (!opening && syncVeilHeld) SetSyncVeil(false,true);
            if (opening) introStartedAt = MotionClient.Runtime.Time - openingAge;
            aspect = 2.39f;
            float hand = phase == IntroState.Handoff ? SmoothStep(0,HandoffDuration,age) : 0;
            bars.Snap(1-hand);
            cutsceneOwnsFade = true;
            float fadeAmount = opening ? 1 : 1-SmoothStep(0,1.5f,flight);
            if (distant) fadeAmount = SmoothStep(0,.88f,age)*SmoothStep(0,.88f,HandoffDuration-age);
            fade.Snap(fadeAmount);
            // The same server timeline owns both transitions. A stopped UI tween
            // must never bring back the text when the scene fade reaches zero.
            introAlpha.Snap(opening ? 1f : 1f - SmoothStep(0f,.55f,flight));
            if (!opening && !titleStarted && flight >= .75f && flight < 6.7f)
            {
                titleStarted = true;
                ShowTitle("<АНТАРКТИЧЕСКАЯ БАЗА «ВОСТОК-10»|~БОРТ МИ-8АМТШ-ВН",6,.65f,.82f,.72f);
            }
            titleAge = flight-.75f;
            if (titleStarted && titles.Count > 0)
            {
                var t = titles[^1];
                t.Started = MotionClient.Runtime.Time - titleAge;
                t.Release = MotionClient.Runtime.Time + 1;
                t.Alpha.Snap(SmoothStep(0,.65f,titleAge)*(1-SmoothStep(5,6,titleAge)));
            }
        }

        internal static void EndArrival()
        {
            arrival = titleStarted = preparingArrival = false;
            Reset();
        }

        internal static bool IntroTextPending {
            get {
                if (arrival || !introActive || introClosing) return false;
                if (introStartedAt < 0) return true;
                double required = MotionClient.Runtime.ReducedMotion ? SyncReducedHoldSeconds : introDuration;
                return MotionClient.Runtime.Time - introStartedAt < required;
            }
        }

        internal static void ArmSyncIntro() {
            string nextParagraph = Submarine.MainSub?.Info?.Name?.StartsWith("Восток-11", StringComparison.OrdinalIgnoreCase) == true
                ? SyncIntroParagraph1.Replace("Восток-10", "Восток-11", StringComparison.Ordinal)
                : SyncIntroParagraph1;
            if (!string.Equals(introFirstParagraph, nextParagraph, StringComparison.Ordinal)) {
                introFirstParagraph = nextParagraph;
                introLines = Array.Empty<SyncIntroLine>();
                introDuration = ComputeIntroDuration(introFirstParagraph);
            }
            introLastClickAt = -1;
            introLastSoundGlyph = -1;
            cachedTimerSec = -1;
            if (!syncVeilHeld) introStartedAt = -1;
        }

        internal static void BeginSyncLaunch() {
            if (!Live || !introActive || introClosing) return;
            introClosing = true;
            Drive(introAlpha, 0f, .65f);
            loaderSlide.To(12f, MotionTransition.Spring(22f, 1f));
            loaderScale.To(.94f, MotionTransition.Spring(22f, 1f));
        }

        internal static void SetLetterbox(bool enabled, float aspectRatio = 2.39f, float blendSeconds = 0.75f) {
            Ensure();
            aspect = Math.Clamp(aspectRatio, 1.5f, 3.0f);
            Drive(bars, enabled ? 1f : 0f, MathF.Max(0f, blendSeconds));
        }

        internal static void SetFade(bool enabled, float intensity = 1f, float blendSeconds = 0.8f) {
            Ensure();
            cutsceneOwnsFade = enabled;
            fadeLowering = false;
            Drive(fade, enabled ? Math.Clamp(intensity, 0f, 1f) : 0f, MathF.Max(0f, blendSeconds));
        }

        internal static void ShowTitle(string value, float duration = 4.2f, float blend = 0.65f, float zoom = 1.0f, float frameY = 0.76f) {
            if (string.IsNullOrWhiteSpace(value)) return;
            Ensure();
            if (titles.Count >= MaximumTitles) Release(titles[0], true);
            string text = value; bool left = text.StartsWith("<", StringComparison.Ordinal); if (left) text = text.Substring(1);
            var title = new Title { Started = MotionClient.Runtime.Time, Left = left, Lines = text.Split('|'), Scale = zoom, Place = frameY, FadeSeconds = blend, Release = MotionClient.Runtime.Time + duration - blend, Scope = MotionClient.Runtime.Scope() };
            title.Small = new bool[title.Lines.Length];
            title.Glyphs = new string[title.Lines.Length][];
            title.PrefixWidths = new float[title.Lines.Length][];
            title.Widths = new float[title.Lines.Length];
            for (int line = 0; line < title.Lines.Length; line++) {
                string trimmed = title.Lines[line].Trim();
                title.Small[line] = trimmed.StartsWith("~", StringComparison.Ordinal);
                string lineVal = title.Lines[line] = title.Small[line] ? trimmed.Substring(1).Trim() : trimmed;
                title.Glyphs[line] = new string[lineVal.Length];
                title.PrefixWidths[line] = new float[lineVal.Length];
                for (int c = 0; c < lineVal.Length; c++) title.Glyphs[line][c] = lineVal.Substring(c, 1);
            }
            title.Alpha = title.Scope.Scalar(0f);
            float slideSeconds = MathF.Max(.4f, blend * 1.4f);
            title.Slide = title.Scope.Scalar(1f);
            title.Alpha.To(1f, MotionTransition.Tween(blend, MotionKind.Smoother));
            title.Slide.To(0f, MotionTransition.Tween(slideSeconds, MotionKind.Smoother));
            titles.Add(title);
        }

        internal static void Apply(CinematicCue cue, double age) {
            Ensure();
            switch (cue.Action) {
                case CinematicAction.Letterbox:
                    aspect = cue.Intensity;
                    Drive(bars, cue.Enabled ? 1f : 0f, (float)Math.Max(0, cue.Duration - age));
                    break;
                case CinematicAction.Fade:
                    cutsceneOwnsFade = true;
                    fadeLowering = false;
                    Drive(fade, cue.Enabled ? MathF.Min(1f, cue.Intensity) : 0f, (float)Math.Max(0, cue.Duration - age));
                    break;
                case CinematicAction.Title:
                    if (!CinematicTitleMath.Visible(age, cue.Duration)) break;
                    if (titles.Count >= MaximumTitles) Release(titles[0], true);
                    string text = cue.Value; bool left = text.StartsWith("<", StringComparison.Ordinal); if (left) text = text.Substring(1);
                    var title = new Title { Started = MotionClient.Runtime.Time - age, Left = left, Lines = text.Split('|'), Scale = cue.Zoom, Place = cue.FrameY, FadeSeconds = cue.Blend, Release = MotionClient.Runtime.Time + cue.Duration - age - cue.Blend, Scope = MotionClient.Runtime.Scope() };
                    title.Small = new bool[title.Lines.Length];
                    title.Glyphs = new string[title.Lines.Length][];
                    title.PrefixWidths = new float[title.Lines.Length][];
                    title.Widths = new float[title.Lines.Length];
                    for (int line = 0; line < title.Lines.Length; line++) {
                        string trimmed = title.Lines[line].Trim();
                        title.Small[line] = trimmed.StartsWith("~", StringComparison.Ordinal);
                        string value = title.Lines[line] = title.Small[line] ? trimmed.Substring(1).Trim() : trimmed;
                        title.Glyphs[line] = new string[value.Length];
                        title.PrefixWidths[line] = new float[value.Length];
                        for (int c = 0; c < value.Length; c++) title.Glyphs[line][c] = value.Substring(c, 1);
                    }
                    title.Alpha = title.Scope.Scalar(CinematicTitleMath.Opacity(age, cue.Duration, cue.Blend));
                    float slideSeconds = MathF.Max(.4f, cue.Blend * 1.4f);
                    title.Slide = title.Scope.Scalar(1f - CinematicTitleMath.Ease(age, slideSeconds));
                    if (age < cue.Blend) title.Alpha.To(1, MotionTransition.Tween((float)(cue.Blend - age), MotionKind.Smoother));
                    if (age < slideSeconds) title.Slide.To(0, MotionTransition.Tween((float)(slideSeconds - age), MotionKind.Smoother));
                    if (age >= cue.Duration - cue.Blend) {
                        title.Releasing = true; title.Release = MotionClient.Runtime.Time + cue.Duration - age;
                        title.Alpha.To(0, MotionTransition.Tween((float)(cue.Duration - age), MotionKind.Smoother));
                    }
                    titles.Add(title);
                    break;
            }
        }

        private static void Release(Title title, bool immediate) {
            if (title.Releasing && !immediate) return;
            title.Releasing = true;
            if (immediate) { title.Scope.Dispose(); titles.Remove(title); return; }
            float seconds = MathF.Max(.2f, title.FadeSeconds);
            title.Alpha.To(0, MotionTransition.Tween(seconds, MotionKind.Smoother));
            title.Release = MotionClient.Runtime.Time + seconds;
        }

        internal static void Draw(SpriteBatch __1) {
            if (!Live || Screen.Selected is not GameScreen) return;
            try { Render(__1); }
            catch (Exception error) { ModLog.Once("Cinematic overlay recovered: " + error.Message); Reset(); }
        }

        private static void Render(SpriteBatch batch) {
            double now = MotionClient.Runtime.Time;
            for (int i = titles.Count - 1; i >= 0; i--) {
                Title title = titles[i];
                TypeSounds(title, now);
                if (!title.Releasing && now >= title.Release) Release(title, false);
                else if (title.Releasing && now >= title.Release && title.Alpha.Value < .01f) Release(title, true);
            }
            if (introActive && introClosing && introAlpha.Value < .002f) {
                StopLoaderLoops();
                introActive = false;
                introClosing = false;
                introStartedAt = -1;
                introLastClickAt = -1;
                introLastSoundGlyph = -1;
            }
            if (!syncVeilHeld && !cutsceneOwnsFade && fade.Value > .001f && !fadeLowering) {
                fadeLowering = true;
                Drive(fade, 0f, 1.0f);
            }
            if (fade.Value <= .002f) fadeLowering = false;
            int viewW = batch.GraphicsDevice.Viewport.Width > 0 ? batch.GraphicsDevice.Viewport.Width : GameMain.GraphicsWidth;
            int viewH = batch.GraphicsDevice.Viewport.Height > 0 ? batch.GraphicsDevice.Viewport.Height : GameMain.GraphicsHeight;
            float thickness = bars.Value * MathF.Max(arrival ? viewH*.055f : 0f, (viewH - viewW / aspect) * .5f);
            float darkness = fade.Value;
            float intro = introActive && (!arrival || darkness > .002f) ? Math.Clamp(introAlpha.Value, 0f, 1f) : 0f;
            if (thickness < .5f && darkness < .002f && intro < .002f && titles.Count == 0) return;
            if (darkness > .002f) GUI.DrawRectangle(batch, new Rectangle(0, 0, viewW, viewH), Color.Black * darkness, isFilled: true);
            if (thickness >= .5f) {
                int band = (int)MathF.Ceiling(thickness);
                GUI.DrawRectangle(batch, new Rectangle(0, 0, viewW, band), Color.Black, isFilled: true);
                GUI.DrawRectangle(batch, new Rectangle(0, viewH - band, viewW, band), Color.Black, isFilled: true);
            }
            if (intro > .002f) DrawSyncLoader(batch, viewW, viewH, now, intro * Math.Clamp(darkness > .002f ? darkness : 1f, 0f, 1f));
            foreach (Title title in titles) DrawTitle(batch, title);
        }

        private static void EnsureSpinnerTextures(GraphicsDevice device) {
            if (spinnerCometTex != null && !spinnerCometTex.IsDisposed &&
                spinnerOuterTex != null && !spinnerOuterTex.IsDisposed) return;
            spinnerCometTex?.Dispose();
            spinnerOuterTex?.Dispose();
            const int size = 256;
            const float half = (size - 1) * .5f, cometSweep = MathF.Tau * .78f, midR = .695f;
            float headX = MathF.Cos(cometSweep) * midR, headY = MathF.Sin(cometSweep) * midR;
            var cometPixels = new Color[size * size];
            var outerPixels = new Color[size * size];
            for (int y = 0; y < size; y++) {
                float dy = (y - half) / half;
                for (int x = 0; x < size; x++) {
                    float dx = (x - half) / half;
                    float r = MathF.Sqrt(dx * dx + dy * dy);
                    int idx = y * size + x;
                    if (r > .98f) {
                        cometPixels[idx] = outerPixels[idx] = Color.Transparent;
                        continue;
                    }
                    float angle = MathF.Atan2(dy, dx);
                    if (angle < 0f) angle += MathF.Tau;

                    float cometRing = SmoothStep(.625f, .648f, r) * (1f - SmoothStep(.738f, .762f, r));
                    float trail = angle <= cometSweep ? MathF.Pow(angle / cometSweep, 1.75f) : 0f;
                    float headDist = MathF.Sqrt((dx - headX) * (dx - headX) + (dy - headY) * (dy - headY));
                    float headCap = 1f - SmoothStep(.040f, .062f, headDist);
                    float headGlow = MathF.Exp(-headDist * headDist * 42f) * .38f * (1f - SmoothStep(.82f, .96f, r));
                    float cometAlpha = MathF.Max(cometRing * MathF.Max(.11f, MathF.Max(trail, headCap)), headGlow);
                    byte cv = Scalar.ToByte(Math.Clamp(cometAlpha, 0f, 1f));
                    cometPixels[idx] = cv > 0 ? new Color(cv, cv, cv, cv) : Color.Transparent;

                    float outerBand = SmoothStep(.838f, .850f, r) * (1f - SmoothStep(.862f, .875f, r));
                    float outerAlpha = outerBand * SmoothStep(.25f, .45f, MathF.Abs(MathF.Cos(angle))) * .38f;
                    byte ov = Scalar.ToByte(Math.Clamp(outerAlpha, 0f, 1f));
                    outerPixels[idx] = ov > 0 ? new Color(ov, ov, ov, ov) : Color.Transparent;
                }
            }
            spinnerCometTex = new Texture2D(device, size, size);
            spinnerCometTex.SetData(cometPixels);
            spinnerOuterTex = new Texture2D(device, size, size);
            spinnerOuterTex.SetData(outerPixels);
        }

        private static float SmoothStep(float e0, float e1, float x) {
            float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static void EnsureFonts(float unit) {
            uint titlePx = (uint)Math.Clamp(MathF.Round(24f * unit), 18f, 36f);
            uint introPx = (uint)Math.Clamp(MathF.Round(23f * unit), 17f, 34f);
            uint subPx = (uint)Math.Clamp(MathF.Round(16f * unit), 13f, 24f);
            int gen = FontStore.Generation;
            if (gen == cachedFontGen && titlePx == cachedTitlePx && introPx == cachedIntroPx && subPx == cachedSubPx &&
                cachedTitleFont != null && cachedIntroFont != null && cachedSubFont != null) return;
            cachedFontGen = gen;
            cachedTitlePx = titlePx; cachedIntroPx = introPx; cachedSubPx = subPx;
            cachedTitleFont = FontStore.Optional(IntroResources.Bold, titlePx) ?? FontStore.Optional(IntroResources.Alternate, titlePx) ?? GUIStyle.Font?.Value;
            cachedIntroFont = FontStore.Optional(IntroResources.Regular, introPx) ?? FontStore.Optional(IntroResources.Bold, introPx) ?? FontStore.Optional(IntroResources.Alternate, introPx) ?? GUIStyle.SmallFont?.Value ?? GUIStyle.Font?.Value;
            cachedSubFont = FontStore.Optional(IntroResources.Regular, subPx) ?? FontStore.Optional(IntroResources.Bold, subPx) ?? FontStore.Optional(IntroResources.Alternate, subPx) ?? GUIStyle.SmallFont?.Value ?? GUIStyle.Font?.Value;
        }

        private static void DrawSyncLoader(SpriteBatch batch, int w, int h, double now, float alpha) {
            if (alpha <= .002f) return;
            float unit = Math.Clamp(h / DesignHeight, .72f, 1.35f);
            EnsureFonts(unit);
            if (cachedTitleFont == null || cachedIntroFont == null || cachedSubFont == null) return;
            int sec = introStartedAt >= 0 ? Math.Max(0, (int)Math.Floor(now - introStartedAt)) : 0;
            if (sec != cachedTimerSec || syncShownReady != cachedTimerReady || syncShownTotal != cachedTimerTotal) {
                cachedTimerSec = sec; cachedTimerReady = syncShownReady; cachedTimerTotal = syncShownTotal;
                int mm = sec / 60, ss = sec % 60;
                syncSubText = syncShownTotal > 0 ? $"ИГРОКИ: {syncShownReady} / {syncShownTotal}   {mm:00}:{ss:00}" : $"{mm:00}:{ss:00}";
            }
            GraphicsDevice device = GameMain.Instance.GraphicsDevice;
            EnsureSpinnerTextures(device);
            EnsureSyncIntroLayout(cachedIntroFont, w, h, cachedIntroPx);
            Rectangle savedScissor = device.ScissorRectangle;
            batch.End();
            device.ScissorRectangle = new Rectangle(0, 0, w, h);
            batch.Begin(SpriteSortMode.Deferred, null, SamplerState.LinearClamp, null, GameMain.ScissorTestEnable);
            try {
                GUI.DrawRectangle(batch, new Rectangle(0, 0, w, h), Color.Black * alpha, isFilled: true);

                if (!arrival || !preparingArrival)
                    DrawSyncIntroLines(batch, cachedIntroFont, w, h, now, alpha, unit);
                if (arrival && !preparingArrival) return;

                float slide = loaderSlide.Value * unit;
                float pulse = loaderPulse.Value;
                float pulseGlow = Math.Clamp(pulse * .12f, 0f, .35f);
                float scale = Math.Clamp(loaderScale.Value + pulse * .03f, .82f, 1.18f);
                float nudge = statusShift.Value * unit;

                float spinnerSize = 54f * unit;
                Vector2 center = new Vector2(w - 54f * unit - spinnerSize * .5f + slide, h - 46f * unit - spinnerSize * .5f);
                Vector2 texOrigin = new Vector2(spinnerCometTex.Width * .5f, spinnerCometTex.Height * .5f);
                float drawScale = (spinnerSize * scale) / spinnerCometTex.Width;
                Color primary = pulse > .01f ? Color.Lerp(loaderPrimary, Color.White, pulseGlow) : loaderPrimary;

                const float bitStep = MathF.Tau / 24f;
                float outerAngle = MathF.Floor(loaderRingSpin.Value / bitStep) * bitStep;
                batch.Draw(spinnerOuterTex, center, null, loaderAccent * (alpha * .34f), outerAngle, texOrigin, drawScale, SpriteEffects.None, 0f);
                batch.Draw(spinnerCometTex, center, null, primary * alpha, loaderSpin.Value, texOrigin, drawScale, SpriteEffects.None, 0f);

                Vector2 titleSize = cachedTitleFont.MeasureString(syncStatusText);
                Vector2 subSize = cachedSubFont.MeasureString(syncSubText);
                float titleH = MathF.Max(titleSize.Y, cachedTitlePx);
                float subH = MathF.Max(subSize.Y, cachedSubPx);
                float textRight = center.X - spinnerSize * .5f - 18f * unit;
                float totalH = titleH + subH + 6f * unit;
                float topY = MathF.Round(center.Y - totalH * .5f);
                var titlePos = new Vector2(MathF.Round(textRight - titleSize.X), MathF.Round(topY + nudge));
                var subPos = new Vector2(MathF.Round(textRight - subSize.X), MathF.Round(topY + titleH + 6f * unit));
                cachedTitleFont.DrawString(batch, syncStatusText, titlePos + new Vector2(2f, 2f), shadow * (alpha * .88f), 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                cachedTitleFont.DrawString(batch, syncStatusText, titlePos, primary * alpha, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                cachedSubFont.DrawString(batch, syncSubText, subPos + Vector2.One, shadow * (alpha * .88f), 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                cachedSubFont.DrawString(batch, syncSubText, subPos, loaderMuted * (alpha * .92f), 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            } finally {
                batch.End();
                device.ScissorRectangle = savedScissor;
                batch.Begin(SpriteSortMode.Deferred, null, GUI.SamplerState, null, GameMain.ScissorTestEnable);
            }
        }

        private static void DrawSyncIntroLines(SpriteBatch batch, ScalableFont font, int width, int height, double now, float alpha, float unit) {
            if (introLines.Length == 0) return;
            bool reduced = MotionClient.Runtime.ReducedMotion;
            double elapsed = reduced ? 1e6 : arrival ? openingAge : Math.Max(0, introStartedAt >= 0 ? now - introStartedAt : 0);
            float rowStep = introRowHeight * SyncLineSpacing;
            float x0 = MathF.Round((width - introBlockWidth) * .5f);
            float y = MathF.Round(height * .44f - introTotalHeight * .5f);
            var shadowOffset = new Vector2(MathF.Max(1f, unit * 1.5f), MathF.Max(1f, unit * 1.5f));
            int latestVisibleGlyph = -1;
            int runningGlyphIndex = 0;
            float cursorX = x0, cursorY = y;
            bool hasCursor = false;
            for (int l = 0; l < introLines.Length; l++) {
                if (l == introParagraph2FirstLine) y += introRowHeight * SyncParagraphExtra;
                SyncIntroLine line = introLines[l];
                Color lineColor = line.SecondParagraph ? introPunchInk : introInk;
                for (int c = 0; c < line.Glyphs.Length; c++) {
                    double tAt = line.RevealAt[c];
                    if (elapsed < tAt && !reduced) {
                        cursorX = x0 + line.PrefixWidths[c];
                        cursorY = y;
                        hasCursor = true;
                        runningGlyphIndex += line.Glyphs.Length - c;
                        goto DoneLines;
                    }
                    float reveal = reduced ? 1f : Math.Clamp((float)((elapsed - tAt) / SyncFadeRamp), 0f, 1f);
                    float soft = reveal * reveal * (3f - 2f * reveal);
                    cursorX = x0 + line.PrefixWidths[c];
                    cursorY = y;
                    if (!line.IsWhitespace[c]) {
                        latestVisibleGlyph = runningGlyphIndex;
                        float glyphAlpha = alpha * soft;
                        var at = new Vector2(MathF.Round(x0 + line.PrefixWidths[c]), MathF.Round(y + (1f - soft) * introRowHeight * .10f));
                        string glyph = line.Glyphs[c];
                        font.DrawString(batch, glyph, at + shadowOffset, shadow * (glyphAlpha * .85f), 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                        font.DrawString(batch, glyph, at, lineColor * glyphAlpha, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                    }
                    runningGlyphIndex++;
                }
                y += rowStep;
            }
        DoneLines:
            if (!reduced && !introClosing && elapsed < introDuration - SyncEndHoldSeconds && ((int)(now * 5.0) & 1) == 0) {
                if (!hasCursor && introLines.Length > 0) cursorX += MathF.Round(8f * unit);
                int cw = Math.Max(2, (int)MathF.Round(8f * unit));
                int ch = Math.Max(2, (int)MathF.Round(2f * unit));
                int cx = (int)MathF.Round(cursorX + 2f * unit);
                int cy = (int)MathF.Round(cursorY + introRowHeight - ch);
                GUI.DrawRectangle(batch, new Rectangle(cx, cy, cw, ch), loaderAccent * (alpha * .85f), isFilled: true);
            }
            if (!introClosing && !reduced && latestVisibleGlyph > introLastSoundGlyph) {
                introLastSoundGlyph = latestVisibleGlyph;
                if (now - introLastClickAt >= SyncClickMinInterval) {
                    introLastClickAt = now;
                    PlayTypeClick(SyncClickGain * alpha);
                }
            }
        }

        private static void EnsureSyncIntroLayout(ScalableFont font, int width, int height, uint targetPx) {
            uint size = font.Size;
            bool upper = font.ForceUpperCase;
            if (introLines.Length > 0 && introLayoutW == width && introLayoutH == height &&
                ReferenceEquals(introFontRef, font) && introFontSize == size && introFontUpper == upper) {
                return;
            }
            introLayoutW = width; introLayoutH = height;
            introFontRef = font; introFontSize = size; introFontUpper = upper;

            introScale = 1f;
            introRowHeight = MathF.Max(font.MeasureString("AgАг").Y, targetPx * 1.18f);
            float maxUnscaledWidth = Math.Clamp(MathF.Min(width * .60f, height * 1.06f), 260f, 1140f);

            var built = new List<SyncIntroLine>(24);
            double cursor = .25;
            AppendWrappedParagraph(font, introFirstParagraph, false, maxUnscaledWidth, ref cursor, built, out float w1);
            cursor += SyncParagraphGap;
            introParagraph2FirstLine = built.Count;
            AppendWrappedParagraph(font, SyncIntroParagraph2, true, maxUnscaledWidth, ref cursor, built, out float w2);
            introDuration = cursor + SyncFadeRamp + SyncEndHoldSeconds;

            introLines = built.ToArray();
            introBlockWidth = MathF.Max(w1, w2) * introScale;
            float rowStep = introRowHeight * SyncLineSpacing;
            introTotalHeight = introLines.Length > 0
                ? introLines.Length * rowStep - (rowStep - introRowHeight) + (introParagraph2FirstLine < introLines.Length ? introRowHeight * SyncParagraphExtra : 0f)
                : 0f;
        }

        private static void AppendWrappedParagraph(ScalableFont font, string text, bool secondParagraph, float maxUnscaledWidth, ref double cursor, List<SyncIntroLine> target, out float maxWidth) {
            maxWidth = 0f;
            var rawLines = new List<string>(16);
            var current = new StringBuilder(128);
            int i = 0;
            while (i < text.Length) {
                while (i < text.Length && text[i] == ' ') i++;
                if (i >= text.Length) break;
                int wordStart = i;
                while (i < text.Length && text[i] != ' ') i++;
                string word = text.Substring(wordStart, i - wordStart);
                if (current.Length == 0) {
                    current.Append(word);
                    continue;
                }
                string candidate = current.ToString() + " " + word;
                if (font.MeasureString(candidate).X <= maxUnscaledWidth) {
                    current.Append(' ').Append(word);
                } else {
                    rawLines.Add(current.ToString());
                    current.Clear();
                    current.Append(word);
                }
            }
            if (current.Length > 0) rawLines.Add(current.ToString());

            for (int r = 0; r < rawLines.Count; r++) {
                if (r > 0) cursor += SyncCharStep; // space replaced by the line break
                string lineText = rawLines[r];
                float w = font.MeasureString(lineText).X;
                if (w > maxWidth) maxWidth = w;
                var line = new SyncIntroLine {
                    Text = lineText,
                    Glyphs = new string[lineText.Length],
                    PrefixWidths = new float[lineText.Length],
                    RevealAt = new double[lineText.Length],
                    IsWhitespace = new bool[lineText.Length],
                    SecondParagraph = secondParagraph
                };
                for (int c = 0; c < lineText.Length; c++) {
                    char ch = lineText[c];
                    line.Glyphs[c] = lineText.Substring(c, 1);
                    line.PrefixWidths[c] = font.MeasureString(lineText.Substring(0, c)).X;
                    line.IsWhitespace[c] = char.IsWhiteSpace(ch);
                    line.RevealAt[c] = cursor;
                    double step = SyncCharStep;
                    if (ch == ',') step += SyncCommaPause;
                    else if (ch == '.') {
                        bool isDoubleDotSecond = c > 0 && lineText[c - 1] == '.';
                        bool isDoubleDotFirst = c + 1 < lineText.Length && lineText[c + 1] == '.';
                        if (isDoubleDotSecond) step += SyncEllipsisPause;
                        else if (!isDoubleDotFirst) step += SyncSentencePause;
                    } else if (ch == '?') {
                        step += SyncSentencePause;
                    }
                    cursor += step;
                }
                target.Add(line);
            }
        }

        private static readonly Random pitch = new Random(17);

        internal static void PrepareArrival() {
            if (GameMain.Instance?.GraphicsDevice is not { IsDisposed: false } device) return;
            Ensure();
            EnsureFonts(Math.Clamp(GameMain.GraphicsHeight / DesignHeight, .72f, 1.35f));
            EnsureSpinnerTextures(device);
            if (cachedIntroFont != null) EnsureSyncIntroLayout(cachedIntroFont, GameMain.GraphicsWidth, GameMain.GraphicsHeight, cachedIntroPx);
            ResolveTypeSound();
        }

        private static Sound ResolveTypeSound() {
            if (!SoundStore.Ready) return null;
            if (soundProbed && ReferenceEquals(soundOwner, GameMain.SoundManager) && typeSound?.Disposed != true) return typeSound;
            soundOwner = GameMain.SoundManager;
            soundProbed = true;
            return typeSound = SoundStore.Optional(IntroResources.PrimaryClick) ?? SoundStore.Optional(IntroResources.LocalClick);
        }

        private static void PlayTypeClick(float gain) {
            Sound sound = ResolveTypeSound();
            if (sound == null || sound.Disposed || sound.Loading) return;
            SoundChannel channel = sound.Play(gain, SoundManager.SoundCategoryUi);
            if (channel != null) channel.FrequencyMultiplier = 1f + ((float)pitch.NextDouble() * 2f - 1f) * TypePitchSpread;
        }

        private static void TypeSounds(Title title, double now) {
            if (title.Releasing) return;
            int total = 0;
            for (int l = 0; l < title.Lines.Length; l++) total += title.Lines[l].Length;
            int reached = Math.Min(total, (int)((now - title.Started) * TypeCharsPerSecond));
            if (reached <= title.Clicked) return;
            title.Clicked = reached;
            PlayTypeClick(TypeGain);
        }

        private static void DrawTitle(SpriteBatch batch, Title title) {
            float alpha = Math.Clamp(title.Alpha.Value, 0f, 1f);
            if (alpha <= .002f) return;
            GUIFont font = GUIStyle.LargeFont;
            MeasureTitle(title, font);
            float unit = GameMain.GraphicsHeight / DesignHeight, baseScale = title.Scale * unit * 1.35f;
            float rowHeight = title.RowHeight * baseScale;
            float total = 0;
            for (int l = 0; l < title.Lines.Length; l++) total += rowHeight * (title.Small[l] ? SmallScale : 1f) * 1.2f;
            float y = GameMain.GraphicsHeight * title.Place - total * .5f;
            float typed = (float)(MotionClient.Runtime.Time - title.Started) * TypeCharsPerSecond;
            for (int l = 0; l < title.Lines.Length; l++) {
                bool small = title.Small[l];
                string text = title.Lines[l];
                float scale = baseScale * (small ? SmallScale : 1f), height = rowHeight * (small ? SmallScale : 1f);
                float width = title.Widths[l] * scale;
                float x0 = title.Left ? GameMain.GraphicsWidth * LeftMargin : (GameMain.GraphicsWidth - width) * .5f;
                for (int c = 0; c < text.Length; c++) {
                    float reveal = Math.Clamp((typed - c) / TypeSoftChars, 0f, 1f);
                    if (reveal <= 0f) break;
                    if (text[c] == ' ') continue;
                    float soft = reveal * reveal * (3f - 2f * reveal), line = alpha * soft * (small ? .85f : 1f);
                    var at = new Vector2(x0 + title.PrefixWidths[l][c] * scale, y + (1f - soft) * height * .15f);
                    string glyph = title.Glyphs[l][c];
                    font.DrawString(batch, glyph, at + new Vector2(unit * 2f, unit * 2f), shadow * (line * .8f), 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
                    font.DrawString(batch, glyph, at, ink * line, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
                }
                typed -= text.Length;
                y += height * 1.2f;
            }
        }

        private static void MeasureTitle(Title title, GUIFont font) {
            ScalableFont selected = font.Value;
            uint size = selected?.Size ?? 0;
            bool upperCase = selected?.ForceUpperCase ?? false;
            if (title.MetricsReady && ReferenceEquals(title.MeasuredFont, selected) && title.MeasuredSize == size && title.MeasuredUpperCase == upperCase) return;
            title.RowHeight = font.MeasureString("Ag").Y;
            for (int line = 0; line < title.Lines.Length; line++) {
                string text = title.Lines[line];
                title.Widths[line] = font.MeasureString(text).X;
                for (int c = 0; c < text.Length; c++) title.PrefixWidths[line][c] = font.MeasureString(text.Substring(0, c)).X;
            }
            title.MeasuredFont = selected;
            title.MeasuredSize = size;
            title.MeasuredUpperCase = upperCase;
            title.MetricsReady = true;
        }

        internal static void SetSyncVeil(bool active, bool cutsceneStarting = false) {
            syncVeilHeld = active;
            if (active) {
                Ensure();
                cutsceneOwnsFade = false;
                fadeLowering = false;
                if (fade.Value <= .001f) fade.Snap(1f);
                else if (fade.Value < .99f) Drive(fade, 1f, .25f);
                if (!introActive || introClosing) {
                    if (!introActive) {
                        introLastClickAt = -1;
                        introLastSoundGlyph = -1;
                        loaderSlide.Snap(22f); loaderScale.Snap(.90f);
                        loaderPulse.Snap(0f); statusShift.Snap(0f);
                    }
                    introActive = true;
                    introClosing = false;
                    if (introStartedAt < 0) introStartedAt = MotionClient.Runtime.Time;
                    cachedTimerSec = -1;
                    Drive(introAlpha, 1f, .30f);
                    loaderSlide.To(0f, MotionTransition.Spring(24f, .92f));
                    loaderScale.To(1f, MotionTransition.Spring(26f, .86f));
                    StartLoaderLoops();
                }
                return;
            }
            if (!Live) return;
            if (introActive && !introClosing) {
                introClosing = true;
                Drive(introAlpha, 0f, .42f);
                loaderSlide.To(12f, MotionTransition.Spring(22f, 1f));
                loaderScale.To(.94f, MotionTransition.Spring(22f, 1f));
            }
            if (!cutsceneOwnsFade && fade.Value > .001f && !fadeLowering) {
                fadeLowering = true;
                Drive(fade, 0f, cutsceneStarting ? 1.0f : 1.15f);
            }
        }

        internal static void ResetScene() {
            cutsceneOwnsFade = false;
            fadeLowering = false;
            for (int i = titles.Count - 1; i >= 0; i--) Release(titles[i], true);
            if (Live && bars.Value > .001f) Drive(bars, 0f, .45f);
        }

        internal static void Clear() {
            syncVeilHeld = false;
            cutsceneOwnsFade = false;
            fadeLowering = false;
            if (!Live) return;
            Drive(bars, 0f, 1.2f); Drive(fade, 0f, .9f);
            if (introActive && !introClosing) {
                introClosing = true;
                Drive(introAlpha, 0f, .42f);
                loaderSlide.To(12f, MotionTransition.Spring(22f, 1f));
                loaderScale.To(.94f, MotionTransition.Spring(22f, 1f));
            }
            for (int i = titles.Count - 1; i >= 0; i--) Release(titles[i], false);
        }

        internal static void Reset() {
            DisposeHandles();
            introFontRef = null;
            arrival = titleStarted = preparingArrival = soundProbed = false;
            typeSound = null;
            soundOwner = null;
            introActive = false;
            introClosing = false;
            syncVeilHeld = false;
            cutsceneOwnsFade = false;
            fadeLowering = false;
            introStartedAt = -1;
            introLastClickAt = -1;
            introLastSoundGlyph = -1;
            introLines = Array.Empty<SyncIntroLine>();
            introLayoutW = introLayoutH = 0;
            cachedTitleFont = cachedIntroFont = cachedSubFont = null;
            cachedFontGen = -1;
            cachedTimerSec = -1;
            cachedTimerReady = -1;
            cachedTimerTotal = -1;
            syncShownReady = -1;
            syncShownTotal = -1;
            syncLocalReady = true;
            syncLaunching = false;
            syncStatusText = "ЗАГРУЗКА";
            syncSubText = "00:00";
        }
    }
}
