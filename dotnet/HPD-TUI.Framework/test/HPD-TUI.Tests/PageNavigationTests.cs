using HPD.TUI.Models;
using HPD.TUI.Views;

namespace HPD.TUI.Tests;

public sealed class PageNavigationTests
{
    [Fact]
    public void StartsAtHome()
    {
        var navigation = new PageNavigation();

        Assert.True(navigation.IsHome);
        Assert.Null(navigation.ActivePageId);
        Assert.False(navigation.CanGoBack);
        Assert.Equal(NavigationFrameKind.Home, navigation.ActiveFrame.Kind);
    }

    [Fact]
    public void GoTo_PushesAPageOnce_AndBackReturns()
    {
        var navigation = new PageNavigation();

        navigation.GoTo("models");
        navigation.GoTo("MODELS");

        Assert.Equal("models", navigation.ActivePageId);
        Assert.Equal(2, navigation.Frames.Count);
        Assert.True(navigation.Back());
        Assert.True(navigation.IsHome);
        Assert.False(navigation.Back());
    }

    [Fact]
    public void Dialogs_KeepThePage_AndAreClosedWhenLeft()
    {
        var navigation = new PageNavigation();
        var closed = 0;
        navigation.GoTo("settings");
        navigation.PushDialog("Confirm", () => closed++);

        Assert.Equal("settings", navigation.ActivePageId);
        Assert.Equal(NavigationFrameKind.Dialog, navigation.ActiveFrame.Kind);

        navigation.Home();

        Assert.Equal(1, closed);
        Assert.True(navigation.IsHome);
    }

    [Fact]
    public void RemoveDialog_DoesNotRunItsCloseAction()
    {
        var navigation = new PageNavigation();
        var closed = 0;
        var id = navigation.PushDialog("Pick", () => closed++);

        Assert.True(navigation.RemoveDialog(id));
        Assert.Equal(0, closed);
        Assert.False(navigation.RemoveDialog(id));
    }

    [Fact]
    public void Changes_AreReported()
    {
        var navigation = new PageNavigation();
        var changes = 0;
        navigation.Changed += _ => changes++;

        navigation.GoTo("a");
        navigation.Back();
        navigation.Home();

        Assert.Equal(2, changes);
    }

    [Fact]
    public void SourceLanguage_MapsExtensions()
    {
        Assert.Equal("csharp", SourceLanguage.FromPath("src/Program.cs"));
        Assert.Null(SourceLanguage.FromPath("notes.unknown"));
    }
}
