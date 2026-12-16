using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace Vostok.Assets;

internal static class RelaunchPlan
{
    internal static ProcessStartInfo Create(string executable, string assembly, IReadOnlyList<string> arguments)
    {
        if (string.IsNullOrEmpty(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable) ||
            string.IsNullOrEmpty(assembly) || !Path.IsPathFullyQualified(assembly) || !File.Exists(assembly))
            throw new IOException("Не найден исполняемый файл игры.");
        string host = Path.GetFileNameWithoutExtension(executable);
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
        if (doc.Root?.Name != "config" || string.IsNullOrWhiteSpace(core)) return false;
        var packages = doc.Root.Element("contentpackages");
        if (packages == null || packages.ElementsAfterSelf("contentpackages").Any()) return false;
        var first = packages.Element("corepackage");
        var list = packages.Element("regularpackages");
        if ((string)first?.Attribute("path") != core || list == null ||
            first.ElementsAfterSelf("corepackage").Any() ||
            list.ElementsAfterSelf("regularpackages").Any()) return false;
        int i = 0;
        foreach (var package in list.Elements("package"))
        {
            if (i >= regular.Count || string.IsNullOrWhiteSpace(regular[i]) || (string)package.Attribute("path") != regular[i++]) return false;
        }
        return i == regular.Count;
    }

    internal static void Save(string path, string core, IReadOnlyList<string> regular)
    {
        var config = Read(path);
        if (Matches(config, core, regular)) return;
        var original = new XDocument(config);
        if (config.Root?.Name != "config") throw new InvalidDataException("Повреждён config_player.xml.");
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
            if (!XNode.DeepEquals(original, Read(path))) throw new IOException("Настройки изменились во время сохранения.");
            File.Move(temporary, path, true);
            if (!Matches(Read(path), core, regular)) throw new IOException("Не удалось проверить сохранённый список модов.");
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
