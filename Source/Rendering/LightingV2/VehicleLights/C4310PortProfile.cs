#if CLIENT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace Vostok.Rendering.LightingV2;

internal readonly record struct C4310FaceDef(Vector3 A, Vector3 B, Vector3 C, FaceClass Class,
    float Roughness, float Transmission);
internal enum C4310Switch { Off, On, Toggle }
internal enum C4310ProfileStatus { Missing, Invalid, HistoricalOnly, Pinned }

// Optical cross-section explicitly supplied by the asset author. Never infer glass from a transparent
// pixel, a cabin from an AABB, or new socket positions from a generic vehicle. Asset hashes bind this
// declaration to a package, not proof that its author measured the rig correctly (live sign-off still required).
internal sealed class C4310PortProfile
{
    internal const int MaxFaces = 128;
    internal const float MaxRange = 40f;
    internal C4310ProfileStatus Status { get; private set; }
    internal C4310Switch High, Beacon;
    internal Identifier HighToggle, BeaconToggle;
    internal C4310Mount[] Mounts = Array.Empty<C4310Mount>();
    internal C4310FaceDef[] Faces = Array.Empty<C4310FaceDef>();
    internal int Present, Verified;
    internal string MeshFile, LodFile, PrefabFile;
    private float centreYaw, yawAcceptance, nominalScale;

    internal static C4310PortProfile Load(string root)
    {
        if (string.IsNullOrEmpty(root)) return new();
        try
        {
            var file = Path.Combine(root, "Content", "Vehicles", "LightingV2", "C4310Lights.xml");
            if (!File.Exists(file)) return new();
            using var stream = File.OpenRead(file);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing=DtdProcessing.Prohibit,
                XmlResolver=null, MaxCharactersInDocument=131072 });
            return Parse(XDocument.Load(reader).Root, root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException or FormatException or
                                       ArgumentException or InvalidDataException or NotSupportedException or CryptographicException)
        { return new() { Status = C4310ProfileStatus.Invalid }; }
    }

    internal static C4310PortProfile Parse(XElement x, string root)
    {
        if (x?.Name != "C4310Lights" || Need(x,"version") != "1" || Need(x,"prefab") != "bovc4310" ||
            Need(x,"model") != "c4310" || Need(x,"units") != "prefab-display-before-item-scale") throw Bad();
        var p = new C4310PortProfile { Status = C4310ProfileStatus.HistoricalOnly };
        var primary = new Dictionary<string,C4310Optic>(StringComparer.Ordinal);
        var mounts = new List<C4310Mount>((int)C4310Port.Count);
        var tris = new List<C4310FaceDef>(); int seen = 0;
        bool controls = false, bound = false, allowHistorical = Need(x,"allowHistoricalHeads") switch {
            "yes" => true, "no" => false, _ => throw Bad() };
        foreach (var e in x.Elements()) switch (e.Name.LocalName)
        {
            case "Controls":
                if (controls) throw Bad(); controls = true;
                p.High = Switch(e, "highBeam", "highToggleTag", out p.HighToggle);
                p.Beacon = Switch(e, "beacon", "beaconToggleTag", out p.BeaconToggle); break;
            case "Optic":
                if (primary.Count >= 12 || !primary.TryAdd(Need(e,"id"), Optic(e))) throw Bad(); break;
            case "Mount":
                string name = Need(e,"port");
                if (!Enum.TryParse(name, false, out C4310Port port) || port < 0 || port >= C4310Port.Count ||
                    port.ToString() != name || ((seen >> (int)port) & 1) != 0) throw Bad();
                seen |= 1 << (int)port;
                // No absent mount is manufactured. A disabled mount carries no coordinates at all.
                if (Need(e,"origin") == "unavailable") break;
                bool measured = Need(e,"origin") == "authored";
                bool head = port is C4310Port.HeadLeft or C4310Port.HeadRight;
                if (!measured && (!head || Need(e,"origin") != "station-lights-v1")) throw Bad();
                Vector3 pos = V(e,"xyz",-6000,6000);
                if (!measured && pos != new Vector3(-784,68,port == C4310Port.HeadLeft ? -174 : 174)) throw Bad();
                if (!primary.TryGetValue(Need(e,"optic"), out var opt)) throw Bad();
                var high = opt;
                if (head && (!primary.TryGetValue(Need(e,"highOptic"), out high) || opt.OuterCos < 0 || high.OuterCos < 0)) throw Bad();
                float hz = port == C4310Port.Beacon ? N(e,"turnsPerSecond", .1f, 4f) : 0f;
                if (port == C4310Port.Beacon && opt.OuterCos < 0) throw Bad();
                foreach (var prior in mounts) if (prior.Local==pos) throw Bad(); // two records cannot claim one physical socket
                mounts.Add(new(port,pos,opt,high,hz,Tag(e,"nativeOwnerTag"),measured));
                if (measured || allowHistorical) p.Present |= 1 << (int)port;
                if (measured) p.Verified |= 1 << (int)port;
                break;
            case "Rig":
                if (bound || Need(e,"topology") != "authored-complete-closed" || Need(e,"front") != "model+z") throw Bad();
                p.PrefabFile = Pin(root,e,"prefabFile","prefabSha256");
                p.MeshFile = Pin(root,e,"meshFile","meshSha256");
                p.LodFile = e.Attribute("lodFile") != null ? Pin(root,e,"lodFile","lodSha256") : null;
                p.nominalScale=N(e,"nominalScale",.001f,10f);
                p.centreYaw=N(e,"referenceYawDeg",-180,180) * (MathF.PI/180f);
                p.yawAcceptance=MathF.Cos(N(e,"yawToleranceDeg",0,45) * (MathF.PI/180f));
                bool steel=false, cabin=false;
                foreach (var face in e.Elements())
                {
                    if (face.Name!="Face" || tris.Count>=MaxFaces) throw Bad();
                    FaceClass mat = Need(face,"class") switch { "steel"=>FaceClass.Steel, "cab-air"=>FaceClass.CabinAir,
                        "glass"=>FaceClass.Glass, _=>throw Bad() };
                    Vector3 a=V(face,"a",-6000,6000), b=V(face,"b",-6000,6000), c=V(face,"c",-6000,6000);
                    if (Vector3.Cross(b-a,c-a).LengthSquared() < 1e-8f) throw Bad();
                    float t = mat==FaceClass.Glass ? N(face,"transmission",.001f,1f) : 0;
                    tris.Add(new(a,b,c,mat,N(face,"roughness",.04f,1f),t));
                    steel |= mat==FaceClass.Steel; cabin |= mat==FaceClass.CabinAir;
                }
                if (!steel || !cabin || !C4310Topology.Closed(tris)) throw Bad();
                bound=true; break;
            default: throw Bad();
        }
        if (!controls) throw Bad();
        p.Mounts=mounts.ToArray(); p.Faces=tris.ToArray();
        if (bound) p.Status=C4310ProfileStatus.Pinned;
        return p;
    }

    internal bool Accepts(string activePrefab, string catalogPrefab, string mesh, float scale, in Matrix yaw)
    {
        if (Status != C4310ProfileStatus.Pinned || nominalScale != scale || !Same(activePrefab,PrefabFile) ||
            !Same(catalogPrefab,PrefabFile) || !(Same(mesh,MeshFile) || LodFile != null && Same(mesh,LodFile))) return false;
        (float s,float c) = MathF.SinCos(centreYaw);
        return float.IsFinite(yaw.M11) && float.IsFinite(yaw.M31) && yaw.M11*c + yaw.M31*s >= yawAcceptance - 1e-6f;
    }
    private static bool Same(string a,string b)
    {
        if(a==null || b==null || a.Length!=b.Length)return false;
        if(!OperatingSystem.IsWindows())return string.Equals(a,b,StringComparison.Ordinal);
        // ContentPath.FullPath may use '/' on Windows while Path.GetFullPath uses the OS separator.
        for(int i=0;i<a.Length;i++) {char x=a[i],y=b[i];if(x==y)continue;
            if((x=='/' || x=='\\') && (y=='/' || y=='\\'))continue;
            if(char.ToUpperInvariant(x)!=char.ToUpperInvariant(y))return false;
        }
        return true;
    }
    private static string Pin(string root,XElement e,string file,string sha)
    {
        string name=Need(e,file), hex=Need(e,sha);
        if (hex.Length!=64 || Path.IsPathRooted(name)) throw Bad();
        root=Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string full=Path.GetFullPath(Path.Combine(root,name));
        if (!full.StartsWith(root,OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw Bad();
        using var s=File.OpenRead(full);
        if (s.Length<=0 || s.Length>128L*1024*1024 || !Convert.ToHexString(SHA256.HashData(s)).Equals(hex,StringComparison.OrdinalIgnoreCase)) throw Bad();
        return full;
    }
    private static C4310Optic Optic(XElement e)
    {
        Vector3 pow = V(e,"linearPower",0,32); if (pow.LengthSquared() <= 0) throw Bad();
        Vector3 axis=Vector3.UnitX; float inner=-1,outer=-1;
        switch (Need(e,"type")) {
            case "cone":
                axis=V(e,"axis",-1,1); if(axis.LengthSquared()<1e-6f) throw Bad(); axis.Normalize();
                float i=N(e,"innerDeg",.25f,80f), o=N(e,"outerDeg",.5f,85f); if (o-i < .25f) throw Bad();
                inner=MathF.Cos(i*(MathF.PI/180)); outer=MathF.Cos(o*(MathF.PI/180)); break;
            case "omni": break;
            default: throw Bad(); }
        return new(axis,N(e,"rangeM",.15f,MaxRange),N(e,"radiusM",.04f,.6f),N(e,"heightM",.04f,3),inner,outer,pow);
    }
    private static C4310Switch Switch(XElement e,string key,string tagKey,out Identifier tag)
    {
        tag=Tag(e,tagKey);
        return Need(e,key) switch { "on" when tag.IsEmpty=>C4310Switch.On, "off" when tag.IsEmpty=>C4310Switch.Off,
            "linked-toggle" when !tag.IsEmpty=>C4310Switch.Toggle,_=>throw Bad() };
    }
    private static Identifier Tag(XElement e,string key)
    {
        var a=e.Attribute(key); if (a==null) return Identifier.Empty;
        if (a.Value.Length is <1 or >64) throw Bad();
        foreach (char c in a.Value) if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) throw Bad();
        return a.Value.ToIdentifier();
    }
    private static InvalidDataException Bad() => new("Invalid C-4310 optical profile or asset pin.");
    private static string Need(XElement e,string k) => (string)e.Attribute(k) is { Length: >0 and <=512 } v ? v : throw Bad();
    private static float Scalar(string s,float lo,float hi) => float.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out float f)
        && float.IsFinite(f) && f>=lo && f<=hi ? f : throw Bad();
    private static float N(XElement e,string k,float lo,float hi)=>Scalar(Need(e,k),lo,hi);
    private static Vector3 V(XElement e,string k,float lo,float hi)
    {
        string[] v=Need(e,k).Split(' ',StringSplitOptions.RemoveEmptyEntries);
        if(v.Length!=3) throw Bad(); return new(Scalar(v[0],lo,hi),Scalar(v[1],lo,hi),Scalar(v[2],lo,hi));
    }
}
#endif
