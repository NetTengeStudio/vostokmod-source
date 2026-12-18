#if SNOW_RD
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Graphics.PackedVector;
using Vostok.Core;
using Vostok.Weather;

namespace Vostok.Diagnostics;

// Only hashes shader bytes on load and reads targets when the existing full probe is armed.
internal static partial class GpuPipelineProbe
{
    private static long drawMapFrame;
    private static readonly Guid probeSession = Guid.NewGuid();
    private static readonly Dictionary<string, string> loaderHashes = new(StringComparer.Ordinal);

    internal static void RecordShader(string relative, byte[] bytes) =>
        loaderHashes[relative] = Convert.ToHexString(SHA256.HashData(bytes));

    private static string FileHash(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static object CaptureIdentity(Camera cam)
    {
        var client = typeof(GpuPipelineProbe).Assembly;
        var game = typeof(GameMain).Assembly;
        string profile = OperatingSystem.IsWindows() ? "dx11" : "opengl";
        Vector2 anchor = cam?.Position ?? Vector2.Zero;
        // Pixels in the full-size window, NOT local coordinates of a low-resolution mask.
        Vector2 p = cam?.WorldToScreen(anchor) ?? default;
        Vector2 px = cam?.WorldToScreen(anchor + new Vector2(100, 0)) ?? default;
        Vector2 py = cam?.WorldToScreen(anchor + new Vector2(0, 100)) ?? default;
        return new {
            schema = 1, source = "Barotrauma.DrawMap/SNOW_RD", session = probeSession,
            frame = drawMapFrame,
#if VOSTOK_DIAG
            admittedUpdate = InEngineDiagHost.AdmittedUpdate,
            paused = InEngineDiagHost.ScenePaused, hostRunning = InEngineDiagHost.Running,
#else
            admittedUpdate = 0, paused = false, hostRunning = false,
#endif
            snowVerifiedTick = WeatherNetwork.VerifiedTick, // replica journal, not a local clock
            roundEpoch = WeatherService.Epoch, map = Submarine.MainSub?.Info?.Name,
            inRound = GameMain.GameSession?.IsRunning == true,
            guiBlocked = GUIMessageBox.VisibleBox != null || GUI.InputBlockingMenuOpen || DebugConsole.IsOpen,
            backend = profile, gameVersion = GameMain.Version?.ToString(),
            gameMvid = game.ManifestModule.ModuleVersionId, clientMvid = client.ManifestModule.ModuleVersionId,
            gameSha256 = FileHash(game.Location), clientSha256 = FileHash(client.Location),
            // These are the loader's actual bytes, NOT a hash of whatever is in the package at capture time.
            shaderLoaderSha256 = loaderHashes,
            screen = new[] { GameMain.GraphicsWidth, GameMain.GraphicsHeight },
            basis = new[] { anchor.X, anchor.Y, p.X, p.Y, px.X-p.X, px.Y-p.Y, py.X-p.X, py.Y-p.Y }
        };
    }

    internal static void OnEarlySky(GameScreen screen, bool after)
    {
        if (!capturingThisFrame || !captureFullStages || screen == null) return;
        CaptureTarget(after ? "02b_background_after_sky" : "02a_background_before_sky",
            screen.renderTargetBackground, "Early background; identical native target either side of sky draw");
    }

    private static void CaptureHalf(string name, Texture2D texture, string note)
    {
        var stage = new StageStats { Name = name, Width = texture.Width, Height = texture.Height,
            Format = texture.Format.ToString(), IsContentLost = texture is RenderTarget2D rt && rt.IsContentLost, Note = note };
        try
        {
            var half = new HalfVector4[checked(texture.Width * texture.Height)];
            texture.GetData(half);
            string path = Path.Combine(activeDir, name + ".rgba16f");
            using (var data = new BinaryWriter(File.Create(path)))
                foreach (var pixel in half) data.Write(pixel.PackedValue);
            stage.FileSha256 = FileHash(path);
        }
        catch (Exception ex) { stage.Note += " [ERR: " + ex.Message + "]"; }
        stages.Add(stage);
    }
}
#endif
