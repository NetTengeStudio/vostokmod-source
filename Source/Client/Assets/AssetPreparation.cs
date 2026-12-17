using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Xml.Linq;
using Barotrauma;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;

namespace Vostok.Assets;

internal sealed class AssetPreparation
{
    internal const string Use = "Content/HUD/handsymbol.png";
    internal const string Take = "Content/HUD/handsymbol2.png";
    internal readonly record struct Image(int Width, int Height, byte[] Pixels, byte[] Hash);
    internal readonly record struct Style(XElement Node, bool Overriding);
    internal readonly Dictionary<string, List<Style>> Styles = new(StringComparer.Ordinal);
    internal Image Slot, Hand, Grab;
    internal AssetFault Failure;

    internal static Task<AssetPreparation> Start(ContentPackage package)
    {
        var paths = new List<string>();
        foreach (var file in package.GetFiles<UIStyleFile>()) paths.Add(file.Path.FullPath);
        string root = package.Dir;
        return Task.Run(() => Read(root, paths));
    }

    private static AssetPreparation Read(string root, List<string> paths)
    {
        var batch = new AssetPreparation();
        try
        {
            foreach (string path in paths) batch.Styles.Add(path, ReadStyle(path));
            if (batch.Styles.Count == 0) throw new AssetFault("В составе Vostok нет UIStyle.");
            batch.Slot = Decode(root, VanillaSlotSprite.Path);
            batch.Hand = Decode(root, Use);
            batch.Grab = Decode(root, Take);
        }
        catch (AssetFault error) { batch.Failure = error; }
        catch (Exception) { batch.Failure = new AssetFault("Не удалось прочитать файлы интерфейса Vostok."); }
        return batch;
    }

    private static Image Decode(string root, string relative)
    {
        try
        {
            using var stream = File.OpenRead(Path.Combine(root, relative));
            Span<byte> header = stackalloc byte[24];
            stream.ReadExactly(header);
            int w = BinaryPrimitives.ReadInt32BigEndian(header[16..]);
            int h = BinaryPrimitives.ReadInt32BigEndian(header[20..]);
            if (w is <= 0 or > 4096 || h is <= 0 or > 4096 || stream.Length > 32 * 1024 * 1024 ||
                BinaryPrimitives.ReadUInt64BigEndian(header) != 0x89504e470d0a1a0aUL ||
                !header[12..16].SequenceEqual("IHDR"u8)) throw new InvalidDataException();
            stream.Position = 0;
            byte[] data = Texture2D.TextureDataFromStream(stream, out int width, out int height, out _);
            if (width != w || height != h || data?.Length != 4 * w * h) throw new InvalidDataException();
            return new Image(w, h, data, SHA256.HashData(data));
        }
        catch (Exception) { throw new AssetFault("Не загружен " + relative); }
    }

    internal static List<Style> ReadStyle(string path)
    {
        if (!File.Exists(path)) throw new AssetFault("Не найден файл стиля Vostok.");
        var entries = new List<Style>();
        Collect(RelaunchPlan.Read(path).Root, entries, false, 0);
        if (entries.Count == 0) throw new AssetFault("Файл стиля Vostok пуст.");
        return entries;
    }

    private static void Collect(XElement node, List<Style> entries, bool overriding, int depth)
    {
        if (depth > 64) throw new AssetFault("Некорректная вложенность UIStyle.");
        string name = node.Name.LocalName;
        bool replace = name.Equals("override", StringComparison.OrdinalIgnoreCase);
        if (name.Equals("style", StringComparison.OrdinalIgnoreCase) || replace)
        {
            foreach (var child in node.Elements()) Collect(child, entries, overriding || replace, depth + 1);
        }
        else entries.Add(new Style(node, overriding));
    }
}
