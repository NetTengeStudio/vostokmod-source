using System;
using System.Collections.Generic;
using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Menu;

internal sealed class MenuShelf
{
    private readonly record struct Retired(GUIComponent Component, bool Visible, bool Ignored);
    private readonly List<Retired> retired = new(6);
    private GUITextBlock banner, footer;
    private Action<GUIComponent> bannerUpdate;
    private Color bannerColor;
    private LocalizedString bannerText, footerText;
    private int childCount = -1;

    internal void Mount(MainMenuScreen menu)
    {
        Retire(menu.buttonsParent);
        Retire(menu.remoteContentContainer);
        Retire(menu.gameAnalyticsStatusText);
        var title = menu.titleText?.Style;
        for (int i = 0; i < menu.Frame.CountChildren; i++)
        {
            if (menu.Frame.GetChild(i) is GUIImage image && (image == menu.titleText || title != null && image.Style == title))
                Retire(image);
        }
        GUIComponent group = menu.leftTextFooterLayout;
        if (group == null) return;
        for (int i = 0; i < group.CountChildren; i++)
        {
            if (group.GetChild(i) is not GUITextBlock text || text == menu.gameAnalyticsStatusText) continue;
            footer = text;
            footerText = text.Text;
            text.Text = $"Barotrauma v{GameMain.Version}. SCP: Into The Darkness";
            break;
        }
    }

    private void Retire(GUIComponent component)
    {
        if (component == null) return;
        retired.Add(new(component, component.Visible, component.IgnoreLayoutGroups));
        component.Visible = false;
        component.IgnoreLayoutGroups = true;
    }

    internal void BeforeList(GUIComponent frame)
    {
        for (int i = 0; i < retired.Count; i++) retired[i].Component.Visible = false;
        if (banner != null || childCount == frame.CountChildren) return;
        childCount = frame.CountChildren;
        GUITextBlock found = null;
        for (int i = 0; i < childCount; i++)
        {
            if (frame.GetChild(i) is not GUITextBlock text || text.OnAddedToGUIUpdateList == null) continue;
            if (found != null) return;
            found = text;
        }
        if (found == null) return;
        banner = found;
        bannerUpdate = found.OnAddedToGUIUpdateList;
        bannerColor = found.TextColor;
        bannerText = found.Text;
        found.OnAddedToGUIUpdateList = null;
        found.Text = "Lua active";
        found.TextColor = HudPaint.Ink;
    }

    internal void Restore()
    {
        if (banner != null)
        {
            banner.OnAddedToGUIUpdateList = bannerUpdate;
            banner.TextColor = bannerColor;
            banner.Text = bannerText;
        }
        if (footer != null) footer.Text = footerText;
        for (int i = retired.Count - 1; i >= 0; i--)
        {
            Retired saved = retired[i];
            saved.Component.Visible = saved.Visible;
            saved.Component.IgnoreLayoutGroups = saved.Ignored;
        }
        retired.Clear();
    }
}
