using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using Barotrauma;
using Vostok.Core;

namespace Vostok.Cinematics {
    internal static class CinematicDocumentLoader {
        private static readonly XmlReaderSettings ReaderSettings = new() {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 524288
        };

        internal static List<CinematicAuthoredScene> LoadEnabled() {
            var loaded = new List<CinematicAuthoredScene>();
            string directory = ModAssets.Resolve("Content/Cinematics");
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return loaded;

            string[] files = Directory.GetFiles(directory, "*.xml", SearchOption.AllDirectories);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            BovCinematicAdapter.TryCreate(out BovCinematicAdapter bov, out _);
            string subName = Submarine.MainSub?.Info?.Name ?? string.Empty;

            foreach (string path in files) {
                try {
                    using XmlReader reader = XmlReader.Create(path, ReaderSettings);
                    XDocument doc = XDocument.Load(reader, LoadOptions.SetLineInfo);
                    XElement root = doc.Root;
                    if (root == null) continue;

                    if (root.Name == "Cinematics") {
                        foreach (XElement child in root.Elements("Cinematic"))
                            TryCompileElement(child, subName, bov, loaded);
                    } else if (root.Name == "Cinematic") {
                        TryCompileElement(root, subName, bov, loaded);
                    }
                } catch (Exception error) {
                    ModLog.Error("Cinematic document " + Path.GetFileName(path) + " failed: " + error.Message);
                }
            }
            return loaded;
        }

        private static void TryCompileElement(XElement source, string subName, BovCinematicAdapter bov, List<CinematicAuthoredScene> results) {
            if (string.Equals((string)source.Attribute("enabled"), "false", StringComparison.OrdinalIgnoreCase)) return;
            string mapFilter = (string)source.Attribute("map");
            if (!MatchesMap(mapFilter, subName)) return;

            var clone = new XElement(source);
            CinematicSceneTrigger trigger = ParseTrigger((string)clone.Attribute("trigger"));
            string triggerSignal = (string)clone.Attribute("triggerSignal") ?? string.Empty;
            bool overrides = string.Equals((string)clone.Attribute("overrideRoundStart"), "true", StringComparison.OrdinalIgnoreCase);
            string routeFrom = (string)clone.Attribute("routeFrom");
            CinematicAuthoredScene layout = null;
            if (routeFrom != null && (!CinematicSubScenes.Scenes.TryGetValue(routeFrom, out layout) ||
                Entity.FindEntityByID(layout.SceneMarker) is not Item layoutAnchor ||
                !ReferenceEquals(layoutAnchor.Submarine, Submarine.MainSub))) return;

            clone.Attribute("enabled")?.Remove();
            clone.Attribute("map")?.Remove();
            clone.Attribute("trigger")?.Remove();
            clone.Attribute("triggerSignal")?.Remove();
            clone.Attribute("overrideRoundStart")?.Remove();
            clone.Attribute("routeFrom")?.Remove();

            var resolved = new Dictionary<string, ushort>(StringComparer.Ordinal);
            Item anchor = null;
            var usedIds = new HashSet<ushort>();
            XElement bindingsNode = clone.Element("Bindings");
            if (bindingsNode != null) {
                foreach (XElement bind in bindingsNode.Elements("Bind")) {
                    string id = (string)bind.Attribute("id") ?? string.Empty;
                    string kind = (string)bind.Attribute("kind") ?? string.Empty;
                    string tag = (string)bind.Attribute("tag");
                    string identifier = (string)bind.Attribute("identifier");
                    string job = (string)bind.Attribute("job");
                    bool req = !string.Equals((string)bind.Attribute("required"), "false", StringComparison.OrdinalIgnoreCase);

                    bind.Attribute("tag")?.Remove();
                    bind.Attribute("identifier")?.Remove();
                    bind.Attribute("job")?.Remove();

                    if (id.Length == 0) continue;
                    if (bind.Attribute("seat") != null && string.Equals(kind, "Actor", StringComparison.OrdinalIgnoreCase)) continue;
                    ushort entityId = layout != null && id == CinematicAuthoring.AnchorBinding && kind == "Anchor" ? layout.SceneMarker :
                        ResolveBinding(kind, tag, identifier, job, bov, usedIds, anchor);
                    if (string.Equals(kind, "Anchor", StringComparison.OrdinalIgnoreCase) && entityId != 0)
                        anchor = Entity.FindEntityByID(entityId) as Item;
                    if (entityId != 0) {
                        resolved[id] = entityId;
                        usedIds.Add(entityId);
                    } else if (req && !string.Equals(kind, "Actor", StringComparison.OrdinalIgnoreCase)) {
                        return;
                    }
                }
            }

            if (layout != null) {
                if (bindingsNode == null) throw new InvalidDataException("Map landing route requires bindings");
                bool found = false;
                foreach (XElement bind in bindingsNode.Elements("Bind")) {
                    string id = (string)bind.Attribute("id");
                    if ((string)bind.Attribute("kind") != "Rotorcraft" || id == null || !resolved.TryGetValue(id, out ushort entityId)) continue;
                    if (CinematicAuthoring.ApplyLandingRoute(clone, layout, id, entityId)) { found = true; break; }
                }
                if (!found) throw new InvalidDataException("No compatible landing route in " + routeFrom);
            }
            var document = new XDocument(clone);
            CinematicPlan plan = CinematicPlan.Parse(document);
            var scene = new CinematicAuthoredScene {
                Id = plan.Id,
                SceneMarker = anchor?.ID ?? 0,
                Trigger = trigger,
                TriggerSignal = triggerSignal,
                Document = document,
                Plan = plan,
                OverridesRoundStart = overrides
            };
            foreach (var pair in resolved) scene.Bindings[pair.Key] = pair.Value;

            results.Add(scene);
        }

        private static bool MatchesMap(string filter, string subName) {
            if (string.IsNullOrWhiteSpace(filter) || filter == "*") return true;
            foreach (string part in filter.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (part == "*" || string.Equals(part, subName, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static CinematicSceneTrigger ParseTrigger(string value) {
            if (string.IsNullOrWhiteSpace(value)) return CinematicSceneTrigger.RoundStart;
            return Enum.TryParse(value, true, out CinematicSceneTrigger trigger) ? trigger : CinematicSceneTrigger.RoundStart;
        }

        private static ushort ResolveBinding(string kind, string tag, string identifier, string job, BovCinematicAdapter bov, HashSet<ushort> usedIds, Item anchor) {
            if (string.Equals(kind, "Actor", StringComparison.OrdinalIgnoreCase)) {
                foreach (Character ch in Character.CharacterList) {
                    if (ch.Removed || usedIds.Contains(ch.ID)) continue;
                    if (!string.IsNullOrEmpty(tag) && (string.Equals(ch.Name, tag, StringComparison.OrdinalIgnoreCase) || string.Equals(ch.Info?.Name, tag, StringComparison.OrdinalIgnoreCase))) return ch.ID;
                    if (!string.IsNullOrEmpty(identifier) && string.Equals(ch.SpeciesName.Value, identifier, StringComparison.OrdinalIgnoreCase)) return ch.ID;
                    if (!string.IsNullOrEmpty(job) && string.Equals(ch.Info?.Job?.Prefab?.Identifier.Value, job, StringComparison.OrdinalIgnoreCase)) return ch.ID;
                }
                return 0;
            }

            bool wantRotorcraft = string.Equals(kind, "Rotorcraft", StringComparison.OrdinalIgnoreCase);
            bool wantAnchor = string.Equals(kind, "Anchor", StringComparison.OrdinalIgnoreCase);
            if (wantRotorcraft && anchor != null && bov != null) {
                foreach (MapEntity linked in anchor.linkedTo) {
                    if (linked is not Item { Removed: false } item || usedIds.Contains(item.ID) || !bov.IsRotorcraft(item)) continue;
                    if (!string.IsNullOrEmpty(tag) && !item.HasTag(tag.ToIdentifier())) continue;
                    if (!string.IsNullOrEmpty(identifier) && !string.Equals(item.Prefab.Identifier.Value, identifier, StringComparison.OrdinalIgnoreCase)) continue;
                    return item.ID;
                }
            }
            foreach (Item item in Item.ItemList) {
                if (item.Removed || usedIds.Contains(item.ID)) continue;
                if (wantRotorcraft && (bov == null || !bov.IsRotorcraft(item))) continue;
                if (!string.IsNullOrEmpty(tag) && !item.HasTag(tag.ToIdentifier())) continue;
                if (!string.IsNullOrEmpty(identifier) && !string.Equals(item.Prefab.Identifier.Value, identifier, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(tag) || !string.IsNullOrEmpty(identifier) || wantRotorcraft) return item.ID;
            }

            if (wantAnchor && string.IsNullOrEmpty(tag) && string.IsNullOrEmpty(identifier)) {
                foreach (VostokCineMarker marker in VostokCineMarker.All) {
                    if (marker.Owner is { Removed: false } owner && ReferenceEquals(owner.Submarine, Submarine.MainSub) && !usedIds.Contains(owner.ID) && marker.MarkerKind == CinematicMarkerKind.Scene)
                        return owner.ID;
                }

            }
            return 0;
        }
    }
}
