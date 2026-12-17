using System;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Vehicles;

sealed class MipTest : Game
{
    readonly GraphicsDeviceManager manager;
    int checkedLevels, mismatches;

    MipTest()
    {
        manager = new(this) { SynchronizeWithVerticalRetrace = false };
        IsFixedTimeStep = false;
    }

    static int Main()
    {
        using var test = new MipTest();
        test.RunOneFrame();
        Console.WriteLine($"checked {test.checkedLevels} levels, mismatches {test.mismatches}");
        return test.checkedLevels > 0 && test.mismatches == 0 ? 0 : 1;
    }

    protected override void LoadContent()
    {
        foreach (var (w, h) in new[] { (1, 1), (2, 3), (4, 4), (7, 5), (9, 17), (64, 4), (4, 64), (128, 128) })
            foreach (bool alpha in new[] { true, false })
                Verify(w, h, alpha);
    }

    void Verify(int w, int h, bool alpha)
    {
        var input = new Color[w * h];
        for (int i = 0; i < input.Length; i++)
            input[i] = new Color((i * 13 + 19) & 255, (i * 37 + 3) & 255, (i * 17 + 51) & 255,
                !alpha || i % 4 == 0 ? 255 : i % 4 == 1 ? 64 : 0);
        using var source = new Texture2D(GraphicsDevice, w, h);
        source.SetData(input);
        using var png = new MemoryStream();
        source.SaveAsPng(png, w, h);
        var data = VehicleTextureMips.DecodeCpu(png.ToArray());
        using var uploaded = VehicleTextureMips.Upload(GraphicsDevice, data);
        using var built = VehicleTextureMips.Build(GraphicsDevice, source);
        bool hasChain = w >= 4 && h >= 4;
        int n = hasChain ? 1 + System.Numerics.BitOperations.Log2((uint)Math.Max(w, h)) : 1;
        if (uploaded.LevelCount != n || built.LevelCount != n || data.Mips.Length != n ||
            (hasChain && data.Mips[^1].Length != 1) || source.IsDisposed != hasChain ||
            !ReferenceEquals(VehicleTextureMips.Build(GraphicsDevice, built), built))
            throw new InvalidDataException("incorrect mip layout or ownership");
        if (!input.AsSpan().SequenceEqual(data.Mips[0])) throw new InvalidDataException("png mismatch");
        if (alpha && hasChain && data.Mips[1][0].A != 255) throw new InvalidDataException("alpha coverage lost");
        for (int i = 0; i < n; i++)
        {
            var pixels = new Color[Math.Max(1, w >> i) * Math.Max(1, h >> i)];
            Compare(uploaded, "upload", i, pixels, data.Mips[i], alpha);
            Compare(built, "build", i, pixels, data.Mips[i], alpha);
        }
    }

    void Compare(Texture2D tex, string path, int i, Color[] pixels, Color[] expected, bool alpha)
    {
        tex.GetData(i, null, pixels, 0, pixels.Length);
        checkedLevels++;
        if (pixels.AsSpan().SequenceEqual(expected)) return;
        mismatches++;
        Console.WriteLine($"{path} {tex.Width}x{tex.Height} alpha {(alpha ? 1 : 0)} level {i} mismatch");
    }
}
