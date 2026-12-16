using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace Vostok.Vehicles.Core;

internal enum VehicleCrewVoice : byte { Driver, Gunner, Commander, Loader, Troops, Engineer }

internal sealed class VehicleCrewLine
{
    internal readonly string Event, Audio;
    internal readonly string[] Ru, En;
    internal readonly VehicleCrewVoice Voice;
    internal readonly int Priority;
    internal readonly float Cooldown;

    internal VehicleCrewLine(XElement e)
    {
        Event = Required(e, "event");
        Voice = VehicleCrewProfiles.ParseVoice(Required(e, "role"));
        Priority = (int)e.Attribute("priority");
        Cooldown = (float)e.Attribute("cooldown");
        if (Priority is < 0 or > 6 || !float.IsFinite(Cooldown) || Cooldown is < 1 or > 60) throw new InvalidDataException("Invalid crew line timing: " + Event);
        Audio = (string)e.Attribute("audio") ?? "";
        Ru = Variants(e, "Ru"); En = Variants(e, "En");
    }

    private static string[] Variants(XElement e, string language)
    {
        string[] lines = ((string)e.Element(language) ?? "").Split('|');
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) throw new InvalidDataException("Empty crew line: " + (string)e.Attribute("event"));
            for (int open = line.IndexOf('{'); open >= 0; open = line.IndexOf('{', open + 1))
            {
                int close = line.IndexOf('}', open);
                if (close < 0 || Array.IndexOf(VehicleCrewProfiles.Fields, line.Substring(open, close - open + 1)) < 0)
                    throw new InvalidDataException("Unknown crew line field: " + line);
            }
        }
        return lines;
    }

    internal static string Required(XElement e, string name)
    {
        string value = (string)e.Attribute(name);
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Missing crew attribute: " + name);
        return value;
    }
}

internal sealed class VehicleCrewProfile
{
    internal readonly string Id, Name, NameRu;
    internal readonly string[] Models;
    internal readonly string[] Roles = new string[VehicleCrewProfiles.VoiceCount], RolesRu = new string[VehicleCrewProfiles.VoiceCount];
    internal readonly Dictionary<string, VehicleCrewLine> Lines = new(StringComparer.Ordinal);

    internal VehicleCrewProfile(XElement e)
    {
        Id = VehicleCrewLine.Required(e, "id"); Name = VehicleCrewLine.Required(e, "name"); NameRu = VehicleCrewLine.Required(e, "nameRu");
        Models = VehicleCrewLine.Required(e, "models").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (XElement role in e.Elements("Role"))
        {
            int voice = (int)VehicleCrewProfiles.ParseVoice(VehicleCrewLine.Required(role, "role"));
            if (Roles[voice] != null) throw new InvalidDataException("Duplicate crew role: " + Id);
            Roles[voice] = VehicleCrewLine.Required(role, "en"); RolesRu[voice] = VehicleCrewLine.Required(role, "ru");
        }
        foreach (XElement element in e.Elements("Line"))
        {
            VehicleCrewLine line = new(element);
            if (Lines.Count >= 64 || !Lines.TryAdd(line.Event, line)) throw new InvalidDataException("Duplicate crew line: " + Id + "/" + line.Event);
            if (Roles[(int)line.Voice] == null) throw new InvalidDataException("Crew line spoken by an unnamed role: " + Id + "/" + line.Event);
        }
    }
}

internal static class VehicleCrewProfiles
{
    internal const int VoiceCount = 6;
    internal static readonly string[] Fields = ["{ammo}", "{clock}", "{range}", "{charge}", "{seconds}"];
    private static readonly string[] VoiceNames = ["driver", "gunner", "commander", "loader", "troops", "engineer"];

    internal static VehicleCrewVoice ParseVoice(string name)
    {
        int index = Array.IndexOf(VoiceNames, name);
        if (index < 0) throw new InvalidDataException("Unknown crew role: " + name);
        return (VehicleCrewVoice)index;
    }

    internal static Dictionary<string, VehicleCrewProfile> Load(string path)
    {
        using XmlReader reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        XElement root = XElement.Load(reader);
        if (root.Name != "CrewBarks" || (string)root.Attribute("version") != "2") throw new InvalidDataException("Unsupported crew catalogue");
        var byModel = new Dictionary<string, VehicleCrewProfile>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (XElement e in root.Elements("Crew"))
        {
            VehicleCrewProfile crew = new(e);
            if (!ids.Add(crew.Id)) throw new InvalidDataException("Duplicate crew: " + crew.Id);
            foreach (string model in crew.Models)
                if (!byModel.TryAdd(model, crew)) throw new InvalidDataException("Model manned by two crews: " + model);
        }
        return byModel;
    }

    internal static IEnumerable<string> Validate(string model, VehicleCrewVoice[] stations, Dictionary<string, VehicleCrewProfile> crews)
    {
        if (!crews.TryGetValue(model, out VehicleCrewProfile crew)) { yield return "no crew mans model " + model; yield break; }
        foreach (VehicleCrewVoice station in stations)
            if (crew.Roles[(int)station] == null)
                yield return "crew " + crew.Id + " has no name for the " + VoiceNames[(int)station] + " station of " + model;
    }
}
