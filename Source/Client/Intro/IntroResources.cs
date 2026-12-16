using System;
using System.IO;

namespace Vostok.Intro;

internal static class IntroResources
{
    internal const string LocalClick = "Content/Sound/type_click.ogg";
    internal const string PrimaryClick = "@Primary package/Sounds/pp_type.ogg";
    internal const string Bold = "Content/Font/Bender-Bold.otf";
    internal const string Regular = "Content/Font/Bender-Regular.otf";
    internal const string Alternate = "Content/Font/Exo2-Bold.ttf";

    internal static T Optional<T>(string resource, Func<string, string> resolve, Func<string, T> load) where T : class =>
        File.Exists(resolve(resource)) ? load(resource) : null;
}
