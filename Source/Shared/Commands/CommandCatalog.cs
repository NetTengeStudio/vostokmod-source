using System;
using System.Collections.Generic;

namespace Vostok.Commands {
    public sealed class CommandSpec {
        public readonly string Usage;
        public readonly CommandNode Root;

        public CommandSpec(string usage, CommandNode root) {
            Usage = usage ?? string.Empty;
            Root = root;
        }
    }

    public static class CommandCatalog {
        private static readonly string[] onOff = { "on", "off" };
        private static readonly string[] trueFalse = { "true", "false" };
        private static readonly Dictionary<string, CommandSpec> specs = Build();

        public static bool TryGet(string name, out CommandSpec spec) => specs.TryGetValue(name, out spec);

        private static Dictionary<string, CommandSpec> Build() {
            var table = new Dictionary<string, CommandSpec>(StringComparer.OrdinalIgnoreCase);
            Add(table, "vostok_motionstats", "vostok_motionstats", null);
            Add(table, "vostok_reducedmotion", "vostok_reducedmotion", null);
            Add(table, "vostok_motionblur", "vostok_motionblur [on|off]", CommandNode.Leaf("state", onOff));
            Add(table, "vostok_frameprof", "vostok_frameprof", null);
            Add(table, "vostok_typespeed", "vostok_typespeed <factor 0.25-4|instant|normal>", CommandNode.Leaf("factor or mode", "instant", "normal", "0.25", "0.5", "1", "2", "4"));
            Add(table, "vostok_typevolume", "vostok_typevolume <0..0.15|normal>", CommandNode.Leaf("volume", "0", "normal", "0.04", "0.15"));
            Add(table, "vostok_invtrace", "vostok_invtrace", null);
            Add(table, "vostok_invstate", "vostok_invstate", null);
            Add(table, "vostok_menuinstall", "vostok_menuinstall", null);
            Add(table, "vostok_pcstats", "vostok_pcstats", null);
            Add(table, "vostok_roster", "vostok_roster", null);
            Add(table, "vostok_who", "vostok_who", null);
            Add(table, "vostok_recordvoice", "vostok_recordvoice <true|false>", CommandNode.Leaf("allowed", trueFalse));
            Add(table, "vostok_memory", "vostok_memory", null);
            Add(table, "vostok_uicapture", "vostok_uicapture [frames 1..600] [stride 1..600]", new CommandNode("frames 1..600", null, null, CommandNode.Leaf("stride 1..600")));
            Add(table, "vostok_cardgrant", "vostok_cardgrant <card item id> <tag>", new CommandNode("card item id", null, null, CommandNode.Leaf("tag")));
            Add(table, "vostok_cardrevoke", "vostok_cardrevoke <card item id> <tag>", new CommandNode("card item id", null, null, CommandNode.Leaf("tag")));
            Add(table, "vostok_voluntarydeath", "vostok_voluntarydeath [on|off]", CommandNode.Leaf("state", onOff));
            Add(table, "vostok_meteo", "vostok_meteo", null);
            Add(table, "vostok_pc", "vostok_pc", null);
            Add(table, "vostok_people", "vostok_people", null);
            Add(table, "vostok_profilelock", "vostok_profilelock <on|off>", CommandNode.Leaf("state", onOff));
            Add(table, "vostok_poolstats", "vostok_poolstats", null);
            Add(table, "vostok_cams", "vostok_cams", null);
            Add(table, "vostok_cine_list", "vostok_cine_list", null);
            Add(table, "vostok_cine_start", "vostok_cine_start <scene> [binding=id ...] [audience=characterId,...]", CommandNode.Leaf("scene"));
            Add(table, "vostok_cine_trigger", "vostok_cine_trigger <signal>", CommandNode.Leaf("signal"));
            Add(table, "vostok_cine_stop", "vostok_cine_stop <instance>", CommandNode.Leaf("instance"));
            Add(table, "vostok_cine_skip", "vostok_cine_skip [instance]", CommandNode.Leaf("instance"));
            Add(table, "vostok_cine_skipall", "vostok_cine_skipall <instance>", CommandNode.Leaf("instance"));
            Add(table, "vostok_cine_signal", "vostok_cine_signal <instance> <event>", new CommandNode("instance", null, null, CommandNode.Leaf("event")));
            Add(table, "vostok_cine_reload", "vostok_cine_reload", null);
            Add(table, "vostok_cine_status", "vostok_cine_status", null);
            Add(table, "vostok_net_trace", "vostok_net_trace <on|off|dump>", CommandNode.Leaf("action", "on", "off", "dump"));
            Add(table, "vostok_profile", "vostok_profile start [scenario] [seconds<=120] | stop | dump | frame | mark [event] | status",
                CommandNode.Branch("action", new[] { "start", "stop", "dump", "frame", "mark", "status" }, null,
                    CommandNode.Word("start", new CommandNode("scenario", null, null, CommandNode.Leaf("seconds <= 120"))),
                    CommandNode.Word("mark", CommandNode.Leaf("event"))));
            Add(table, "vostok_invcheck", "vostok_invcheck", null);
            Add(table, "vostok_emote_trace", "vostok_emote_trace", null);
            Add(table, "vostok_status", "vostok_status", null);
            Add(table, "cold", "cold status|on|off|toggle|map air|map surface|map off|trace start|trace stop",
                CommandNode.Branch("action", new[] { "status", "on", "off", "toggle", "map", "trace" }, null,
                    CommandNode.Word("map", CommandNode.Leaf("map mode", "air", "surface", "off")),
                    CommandNode.Word("trace", CommandNode.Leaf("trace", "start", "stop"))));
            Add(table, "vostok_cold", "vostok_cold [on|off|toggle]", CommandNode.Leaf("state", "on", "off", "toggle"));
            Add(table, "weather", "weather set|wind|temp|time|season|timescale|snowdepth|freeze|forecast|dump|replica|quality|dig|hulls|cold",
                CommandNode.Branch("subcommand", new[] { "set", "wind", "temp", "time", "season", "timescale", "snowdepth", "freeze", "forecast", "dump", "replica", "quality", "dig", "hulls", "cold" }, null,
                    CommandNode.Word("set", CommandNode.Branch("regime", new[] { "Clear", "Snowfall", "Drifting", "Blizzard", "Storm", "Recovery" }, CommandNode.Leaf("seconds"))),
                    CommandNode.Word("wind", new CommandNode("speed m/s", null, null, CommandNode.Leaf("direction deg"))),
                    CommandNode.Word("temp", CommandNode.Leaf("celsius -80..-15")),
                    CommandNode.Word("time", new CommandNode("hour 0..23.999 or hh:mm", null, null, CommandNode.Leaf("seconds"))),
                    CommandNode.Word("season", CommandNode.Leaf("season", "polar_day", "polar_night", "equinox")),
                    CommandNode.Word("timescale", CommandNode.Leaf("factor 1..10080")),
                    CommandNode.Word("snowdepth", CommandNode.Leaf("metres")),
                    CommandNode.Word("freeze", CommandNode.Leaf("state", onOff)),
                    CommandNode.Word("forecast", CommandNode.Leaf("hours 1..48")),
                    CommandNode.Word("quality", CommandNode.Leaf("quality 0.1..1")),
                    CommandNode.Word("cold", CommandNode.Branch("action", new[] { "status", "on", "off", "toggle", "trace" }, null,
                        CommandNode.Word("trace", CommandNode.Leaf("trace", "start", "stop"))))));
            Add(table, "vostok_ambient", "vostok_ambient [true|false]", CommandNode.Leaf("value", trueFalse));
            Add(table, "generalambient", "generalambient [true|false]", CommandNode.Leaf("value", trueFalse));
            Add(table, "ambientzone", "ambientzone [general|interior|machinery|outpost|none]", CommandNode.Leaf("zone", "general", "interior", "machinery", "outpost", "none"));
            Add(table, "audiofollowdevice", "audiofollowdevice [true|false]", CommandNode.Leaf("value", trueFalse));
            Add(table, "alwaysblinkenable", "alwaysblinkenable [true|false]", CommandNode.Leaf("value", trueFalse));
            Add(table, "respawninterval", "respawninterval <seconds>", CommandNode.Leaf("seconds"));
            Add(table, "respawnratio", "respawnratio <0..1>", CommandNode.Leaf("ratio 0..1", "0", "0.5", "1"));
            return table;
        }

        private static void Add(Dictionary<string, CommandSpec> table, string name, string usage, CommandNode root) {
            table[name] = new CommandSpec(usage, root);
        }
    }
}
