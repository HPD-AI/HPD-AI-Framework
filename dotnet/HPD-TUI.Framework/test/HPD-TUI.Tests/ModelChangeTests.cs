using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Models;
using HPD.TUI.Rendering;
using HPD.TUI.Views;

namespace HPD.TUI.Tests;

public sealed class ModelChangeTests
{
    [Fact]
    public void ActivityView_RedrawsWhenAppCodeChangesItsModel()
    {
        var renders = 0;
        var model = new ActivityModel("step 1/5");
        var view = new ActivityView(model);
        var surface = new ComponentSurface(() => renders++);
        surface.ReplaceRoot(view);
        var layout = view.LayoutRevision;
        var before = renders;

        model.Label = "step 3/5";

        Assert.NotEqual(layout, view.LayoutRevision);
        Assert.True(renders > before);
    }

    [Fact]
    public void View_StopsListeningWhenDetached_AndCatchesUpWhenAttachedAgain()
    {
        var renders = 0;
        var model = new ActivityModel("one");
        var view = new ActivityView(model);
        var root = new Container();
        root.Add(view);
        var surface = new ComponentSurface(() => renders++);
        surface.ReplaceRoot(root);

        Assert.True(root.Remove(view));
        var detached = view.LayoutRevision;
        var afterRemove = renders;
        model.Label = "two";

        Assert.Equal(detached, view.LayoutRevision);
        Assert.Equal(afterRemove, renders);

        root.Add(view);

        Assert.NotEqual(detached, view.LayoutRevision);
    }

    [Fact]
    public void View_NotAttached_DoesNotListen()
    {
        var model = new ActivityModel("one");
        var view = new ActivityView(model);
        var layout = view.LayoutRevision;

        model.Label = "two";

        Assert.Equal(layout, view.LayoutRevision);
    }

    [Fact]
    public void SettingTheSameValue_IsNotAChange()
    {
        var model = new ActivityModel("same");
        var version = model.Version;

        model.Label = "same";
        model.State = ActivityState.Running;

        Assert.Equal(version, model.Version);
    }

    [Fact]
    public void TableModel_RowMutators_RedrawTheTable()
    {
        var model = TableModel<string>.From(["a", "b", "c"]).AddColumn("Name", static row => row);
        var view = new TableView<string>(model);
        var surface = new ComponentSurface(() => { });
        surface.ReplaceRoot(view);

        void Changes(Action change)
        {
            var layout = view.LayoutRevision;
            change();
            Assert.NotEqual(layout, view.LayoutRevision);
        }

        Changes(() => model.SetRow(0, "z"));
        Changes(() => model.RemoveRow(1));
        Changes(() => model.ReplaceRows(["x", "y"]));
        Changes(() => model.Clear());

        Assert.Empty(model.Rows);
    }

    [Fact]
    public void SelectionChange_IsPaintOnly()
    {
        var model = SelectionModel<string>.From(["a", "b"], static value => value);
        var version = model.Version;

        var changes = new List<ModelChange>();
        model.Changed += changes.Add;
        model.Selection.SelectedKey = "b";

        Assert.Equal([ModelChange.Paint], changes);
        Assert.NotEqual(version, model.Version);
    }

    [Fact]
    public void ActivityGroup_ForwardsActivityChanges_AndAutoClearsOnCompletion()
    {
        var group = new ActivityGroupModel { AutoClearCompleted = true };
        var activity = group.Add("build");
        var changes = 0;
        group.Changed += _ => changes++;

        activity.Progress = 0.5;
        Assert.Equal(1, changes);

        activity.State = ActivityState.Completed;

        Assert.Empty(group.Activities);
    }

    [Fact]
    public void ActivityGroup_GetVisibleActivities_DoesNotChangeTheModel()
    {
        var group = new ActivityGroupModel { HideCompleted = true };
        group.Add("done").State = ActivityState.Completed;
        group.Add("running");
        var version = group.Version;

        var visible = group.GetVisibleActivities();

        Assert.Single(visible);
        Assert.Equal(2, group.Activities.Count);
        Assert.Equal(version, group.Version);
    }

    [Fact]
    public void CommandPalette_ShowsCommandsRegisteredAfterItWasCreated()
    {
        var commands = new CommandModel();
        commands.Register(new CommandDescriptor("first", static _ => { }));
        var palette = new CommandPaletteView(commands, new Controllers.CommandRouter(commands));
        var surface = new ComponentSurface(() => { });
        surface.ReplaceRoot(palette);
        var layout = palette.LayoutRevision;

        commands.Register(new CommandDescriptor("second", static _ => { }));

        Assert.NotEqual(layout, palette.LayoutRevision);
        var rendered = TuiCapture.RenderToString(palette, 40, 10);
        Assert.Contains("/second", rendered);
    }
}
