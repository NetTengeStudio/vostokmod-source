using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace Vostok.Assets;

internal static class RelaunchPlan
{
    internal static string[] Compose(IReadOnlyList<string> original, string endpoint = null, ulong lobby = 0)
    {
        static InvalidDataException Unsafe() => new("Неоднозначные параметры запуска.");
        var result = new List<string>(original.Count + 3);
        if (endpoint != null)
        {
            if (lobby != 0 || !Address(endpoint)) throw Unsafe();
            result.Add("-connect");
            result.Add("Vostok");
            result.Add(endpoint);
        }
        else if (lobby != 0)
        {
            result.Add("+connect_lobby");
            result.Add(lobby.ToString(CultureInfo.InvariantCulture));
        }
        bool username = false;
        for (int i = 0; i < original.Count; i++)
        {
            string item = original[i];
            switch (item?.ToLowerInvariant())
            {
                case "-connect":
                    if (i != 0 || original.Count < 3 || !Address(original[2])) throw Unsafe();
                    i += 2;
                    break;
                case "+connect_lobby":
                    if (i != 0 || original.Count < 2 ||
                        !ulong.TryParse(original[1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) || value == 0) throw Unsafe();
                    i++;
                    break;
                case "-username":
                    if (username || i + 1 >= original.Count || string.IsNullOrWhiteSpace(original[i + 1]) ||
                        original[i + 1][0] is '-' or '+' or '/' || original[i + 1].Any(char.IsControl)) throw Unsafe();
                    username = true;
                    result.Add(item);
                    result.Add(original[++i]);
                    break;
                case "-skipintro":
                case "-nocrashreport":
                case "-windowed":
                case "-fullscreen":
                case "-borderless":
                case "-nosound":
                    result.Add(item);
                    break;
                default: throw Unsafe();
            }
        }
        return result.ToArray();
    }

    private static bool Address(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024 || value[0] is '-' or '+' or ',' ||
            value[^1] == ',' || value.Contains(",,", StringComparison.Ordinal)) return false;
        foreach (char ch in value)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or ':' or '[' or ']' or '%' or '_' or '-' or ',')) return false;
        return true;
    }

    internal static ProcessStartInfo Create(string executable, string assembly, IReadOnlyList<string> arguments)
    {
        if (string.IsNullOrEmpty(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable) ||
            string.IsNullOrEmpty(assembly) || !Path.IsPathFullyQualified(assembly) || !File.Exists(assembly))
            throw new IOException("Не найден исполняемый файл игры.");
        string host = Path.GetFileName(executable);
        if (host.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) host = host[..^4];
        bool managed = host.Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        string folder = Path.GetDirectoryName(assembly);
        if (!Path.GetFileName(assembly).Equals("Barotrauma.dll", StringComparison.OrdinalIgnoreCase) ||
            !managed && (!host.Equals("Barotrauma", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(folder, Path.GetDirectoryName(executable), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new IOException("Неизвестный способ запуска Barotrauma.");
        var start = new ProcessStartInfo(executable) { WorkingDirectory = folder, UseShellExecute = false };
        if (managed) start.ArgumentList.Add(assembly);
        for (int i = 0; i < arguments.Count; i++) start.ArgumentList.Add(arguments[i]);
        return start;
    }

    internal static XDocument Read(string path)
    {
        using var reader = XmlReader.Create(path, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 16 * 1024 * 1024
        });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    internal static bool Approved(XDocument doc, string path, string hash)
    {
        if (doc.Root?.Name != "ApprovedAssemblies" || string.IsNullOrEmpty(path) || string.IsNullOrEmpty(hash)) return false;
        bool found = false;
        foreach (var element in doc.Root.Elements())
        {
            if ((string)element.Attribute("filePath") != path) continue;
            if (found || element.Name != "ApprovedAssembly" ||
                !string.Equals((string)element.Attribute("hash"), hash, StringComparison.OrdinalIgnoreCase)) return false;
            found = true;
        }
        return found;
    }

    internal static bool Matches(XDocument doc, string core, IReadOnlyList<string> regular)
    {
        if (!Canonical(doc) || string.IsNullOrWhiteSpace(core)) return false;
        var packages = doc.Root.Element("contentpackages");
        if (packages == null || packages.ElementsAfterSelf("contentpackages").Any()) return false;
        var first = packages.Element("corepackage");
        var list = packages.Element("regularpackages");
        if ((string)first?.Attribute("path") != core || list == null ||
            first.ElementsAfterSelf("corepackage").Any() ||
            list.ElementsAfterSelf("regularpackages").Any()) return false;
        int i = 0;
        foreach (var package in list.Elements())
        {
            if (package.Name != "package" || i >= regular.Count || string.IsNullOrWhiteSpace(regular[i]) ||
                (string)package.Attribute("path") != regular[i++]) return false;
        }
        return i == regular.Count;
    }

    private static bool Canonical(XDocument doc)
    {
        if (doc.Root?.Name != "config") return false;
        var blocks = doc.Root.Elements().Where(x => x.Name.LocalName.Equals("contentpackages", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (blocks.Length == 0) return true;
        if (blocks.Length != 1 || blocks[0].Name != "contentpackages") return false;
        var root = blocks[0];
        if (root.Elements().Any(x => x.Name != "corepackage" && x.Name != "regularpackages") ||
            root.Elements("corepackage").Count() != 1 || root.Elements("regularpackages").Count() != 1 ||
            root.Element("corepackage").HasElements ||
            root.Element("regularpackages").Elements().Any(x => x.Name != "package" || x.HasElements)) return false;
        foreach (var element in root.Descendants())
            if (element.Name != "regularpackages" && element.Name != "corepackage" && element.Name != "package" ||
                element.Attributes().Any(a => a.Name.LocalName.Equals("path", StringComparison.OrdinalIgnoreCase) && a.Name != "path"))
                return false;
        return true;
    }

    internal static void Save(string path, string core, IReadOnlyList<string> regular) =>
        SaveAndLaunch(path, core, regular, null);

    internal static void SaveAndLaunch(string path, string core, IReadOnlyList<string> regular, Action launch)
    {
        if (string.IsNullOrWhiteSpace(core) || regular.Any(string.IsNullOrWhiteSpace) ||
            regular.Append(core).Distinct(StringComparer.OrdinalIgnoreCase).Count() != regular.Count + 1)
            throw new InvalidDataException("Неоднозначный список модов.");
        var config = Read(path);
        if (!Canonical(config)) throw new InvalidDataException("Повреждён config_player.xml.");
        if (Matches(config, core, regular)) { launch?.Invoke(); return; }
        byte[] original = File.ReadAllBytes(path);
        if (!XNode.DeepEquals(config, Read(path))) throw new IOException("Настройки изменились.");
        var list = new XElement("regularpackages");
        foreach (string package in regular) list.Add(new XElement("package", new XAttribute("path", package)));
        var next = new XElement("contentpackages", new XElement("corepackage", new XAttribute("path", core)), list);
        if (config.Root.Element("contentpackages") is { } current) current.ReplaceWith(next);
        else config.Root.Add(next);
        if (!Matches(config, core, regular)) throw new InvalidDataException("Неоднозначный список модов.");
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                config.Save(stream, SaveOptions.DisableFormatting);
                stream.Flush(true);
            }
            if (!Matches(Read(temporary), core, regular)) throw new IOException("Не удалось записать список модов.");
            var written = File.ReadAllBytes(temporary);
            if (!original.AsSpan().SequenceEqual(File.ReadAllBytes(path))) throw new IOException("Настройки изменились во время сохранения.");
            File.Move(temporary, path, true);
            try
            {
                if (!Matches(Read(path), core, regular)) throw new IOException("Не удалось проверить сохранённый список модов.");
                launch?.Invoke();
            }
            catch
            {
                if (written.AsSpan().SequenceEqual(File.ReadAllBytes(path)))
                {
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(original);
                        stream.Flush(true);
                    }
                    if (written.AsSpan().SequenceEqual(File.ReadAllBytes(path))) File.Move(temporary, path, true);
                }
                throw;
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
