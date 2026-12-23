using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Xunit;
using Desk = HPD.Agent.ToolHarness.Computer.Tests.ActRunnerTests.Desk;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Dropdowns by an option's name, and date fields made of number parts by one ISO value.</summary>
public class FormFieldTests
{
    private const string UsOrder = "1..12 1..31 1..275760";

    [Theory]
    [InlineData(UsOrder, "Month Day Year")]
    [InlineData("1..31 1..12 1..9999", "Day Month Year")]
    [InlineData("1..12 1..275760", "Month Year")]
    [InlineData("1..12 0..59 1..2", "Hour12 Minute Meridiem")]
    [InlineData("0..23 0..59 0..59", "Hour24 Minute Second")]
    [InlineData(UsOrder + " 1..12 0..59 1..2", "Month Day Year Hour12 Minute Meridiem")]
    [InlineData("1..28 1..12 1..275760 0..23 0..59", "Day Month Year Hour24 Minute")]
    [InlineData("1..12 0..59 1..2 1..12 1..31 1..9999", null)] // the time first: the first 1..12 is not the month
    [InlineData(UsOrder + " " + UsOrder, null)]                 // two dates in one element
    [InlineData("1..12 0..59", null)]                           // a 12-hour clock that does not say which half
    [InlineData("0..100 0..100", null)]
    [InlineData("1..31", null)]
    public void Parts_are_told_apart_by_their_range(string ranges, string? parts)
    {
        var read = DateFields.Read([.. ranges.Split(' ').Select((r, i) => (Desk.Node(i, null, 0, Role.SpinButton, ""), (string?)r))]);
        (read is null ? null : string.Join(' ', read.Select(s => s.Part))).Should().Be(parts);
    }

    [Theory]
    [InlineData(UsOrder, "2027-03-14", "2027 3 14")]
    [InlineData("1..31 1..12 1..9999", "2027-03-14", "2027 3 14")]
    [InlineData("1..12 0..59 1..2", "14:30", "2 30 2")]
    [InlineData("1..12 0..59 1..2", "00:05", "12 5 1")]
    [InlineData("0..11 0..59 0..1", "12:05", "0 5 1")]
    [InlineData("0..23 0..59", "00:05", "0 5")]
    [InlineData("1..24 0..59", "00:05", "24 5")]
    [InlineData("1..12 1..275760", "2027-03", "2027 3")]
    [InlineData(UsOrder, "2027-03", null)]
    [InlineData(UsOrder, "14:30", null)]
    [InlineData(UsOrder, "2027-03-14T14:30", null)]
    [InlineData("0..23 0..59", "2027-03-14", null)]
    [InlineData("0..23 0..59", "14:30:15", null)]
    [InlineData("1..12 1..275760", "2027-03-14", null)]
    public void A_value_fills_exactly_the_parts_the_field_has(string ranges, string value, string? numbers)
    {
        var slots = DateFields.Read([.. ranges.Split(' ').Select((r, i) => (Desk.Node(i, null, 0, Role.SpinButton, ""), (string?)r))])!;
        var plan = DateFields.Plan(slots, DateFields.Parse(value)!.Value, out var why);
        (plan is null ? null : string.Join(' ', plan.Select(p => p.Number))).Should().Be(numbers);
        (why is null).Should().Be(plan is not null);
    }

    [Theory]
    [InlineData("2027-02-30")]
    [InlineData("03/14/2027")]
    [InlineData("14 March 2027")]
    [InlineData("25:00")]
    public void A_value_that_is_no_ISO_date_or_time_is_not_guessed(string value) => DateFields.Parse(value).Should().BeNull();

    [Fact]
    public async Task A_date_is_typed_part_by_part_and_read_back()
    {
        var (desk, host) = await DateDesk();
        var set = await ActRunnerTests.Run(host, null, "w1", new ActSetValue { Find = new ActQuery { Role = "textbox", Name = "Delivery" }, Value = "2027-03-14" });
        set.Ok.Should().BeTrue();
        set.Steps[0].Effect.Should().Be("confirmed");
        desk.Sent.Should().Equal("text@n8", "text@n6", "text@n7");
        (desk.Values["n6"], desk.Values["n7"], desk.Values["n8"]).Should().Be(("3", "14", "2027"));
        var again = await ActRunnerTests.Run(host, null, "w1", new ActSetValue { Find = new ActQuery { Role = "textbox", Name = "Delivery" }, Value = "2027-03-14" });
        again.Steps[0].Delivery.Should().Be("not_delivered");
        desk.Sent.Should().HaveCount(3);
    }

    /// <summary>A field whose parts report no range, with the half of the day in the user's language: End shows a part's largest value.</summary>
    [Theory]
    [InlineData("2027-03-14T14:05", "14 03 2027 2 5 nm")]
    [InlineData("2027-03-14T12:05", "14 03 2027 12 5 nm")]
    [InlineData("2027-03-14T00:05", "14 03 2027 12 5 vm")]
    [InlineData("2027-03-14T09:05", "14 03 2027 9 5 vm")]
    public async Task Parts_without_a_range_are_asked_with_the_end_key(string value, string shown)
    {
        var (desk, host) = await ActRunnerTests.StartAsync(d =>
        {
            d.Nodes.Add(Desk.Node(4, 0, 1, Role.Group, "Meeting"));
            for (var i = 5; i < 10; i++) d.Nodes.Add(Desk.Node(i, 4, 2, Role.SpinButton, "part"));
            d.Nodes.Add(Desk.Node(10, 4, 2, Role.TextBox, "half"));
            foreach (var id in new[] { "n6", "n7", "n8", "n9", "n10", "n11" }) d.Values[id] = "--";
            var most = new Dictionary<string, string> { ["n6"] = "31", ["n7"] = "12", ["n9"] = "12", ["n10"] = "59" };
            d.OnKey = key => { if (key == "end" && most.TryGetValue(d.Focus!.Identity.NativeId, out var m)) d.Values[d.Focus.Identity.NativeId] = m; };
            d.OnText = (id, text) =>
            {
                if (id is "n6" or "n7" or "n8") return text;
                if (id != "n9") return int.Parse(text).ToString();
                var hour = int.Parse(text);
                if (hour is 0 or >= 12) d.Values["n11"] = hour == 0 ? "vm" : "nm";
                return (hour % 12 == 0 ? 12 : hour % 12).ToString();
            };
        });
        var set = await ActRunnerTests.Run(host, null, "w1", new ActSetValue { Find = new ActQuery { Role = "group", Name = "Meeting" }, Value = value });
        set.Steps[0].Effect.Should().Be("confirmed");
        string.Join(' ', new[] { "n6", "n7", "n8", "n9", "n10", "n11" }.Select(id => desk.Values[id])).Should().Be(shown);
    }

    [Fact]
    public async Task Numbers_that_are_no_date_are_not_asked()
    {
        var (desk, host) = await ActRunnerTests.StartAsync(d =>
        {
            d.Nodes.AddRange([Desk.Node(4, 0, 1, Role.Group, "Size"), Desk.Node(5, 4, 2, Role.SpinButton, "Width"), Desk.Node(6, 4, 2, Role.SpinButton, "Height")]);
            d.Refuses.Add("n5:set_value");
        });
        (await ActRunnerTests.Run(host, null, "w1", new ActSetValue { Find = new ActQuery { Role = "group", Name = "Size" }, Value = "2027-03-14" })).Ok.Should().BeFalse();
        desk.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_part_the_field_did_not_take_is_named()
    {
        var (desk, host) = await DateDesk();
        desk.OnText = (id, text) => id == "n7" ? "12" : int.Parse(text).ToString();
        var set = await ActRunnerTests.Run(host, null, "w1", new ActSetValue { Find = new ActQuery { Role = "textbox", Name = "Delivery" }, Value = "2027-03-14" });
        set.Ok.Should().BeFalse();
        set.Steps[0].Effect.Should().Be("partial");
        set.Steps[0].Evidence![0].Detail.Should().Be("the day reads 12 instead of 14");
    }

    [Fact]
    public async Task A_value_that_does_not_fit_types_nothing_and_says_why()
    {
        var (desk, host) = await DateDesk();
        var set = await ActRunnerTests.Run(host, null, "w1", new ActSetValue { Find = new ActQuery { Role = "textbox", Name = "Delivery" }, Value = "14:30" });
        set.Steps[0].Error!.Message.Should().Contain("the field has a date, and the value has none").And.Contain("2027-03-14");
        desk.Refuses.Add("n5:set_value");
        var words = await ActRunnerTests.Run(host, null, "w1", new ActSetValue { Find = new ActQuery { Role = "textbox", Name = "Delivery" }, Value = "14 March 2027" });
        words.Steps[0].Error!.Message.Should().Contain("2027-03-14");
        desk.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_number_part_that_ignores_accessibility_is_typed_and_compared_as_a_number()
    {
        var (desk, host) = await DateDesk();
        var set = await ActRunnerTests.Run(host, null, "w1", new ActSetValue { Find = new ActQuery { Role = "spinbutton", Name = "Month" }, Value = "03" });
        set.Ok.Should().BeTrue();
        desk.Sent.Should().Equal("text@n6");
        var typed = await ActRunnerTests.Run(host, null, "w1", new ActType { Find = new ActQuery { Role = "spinbutton", Name = "Day" }, Text = "05" });
        typed.Steps[0].Effect.Should().Be("confirmed");
        // A text field that drops the zero holds something else than was typed.
        desk.Transform = t => "7";
        desk.Values["n3"] = "";
        var code = await ActRunnerTests.Run(host, null, "w1", new ActType { Find = new ActQuery { Role = "textbox", Name = "Title" }, Text = "007" });
        code.Steps[0].Effect.Should().Be("partial");
    }

    [Theory]
    [InlineData("Large", "Large")]
    [InlineData("large", "Large")]
    public async Task An_option_is_chosen_by_name_without_opening_and_the_dropdown_proves_it(string asked, string shown)
    {
        var (desk, host) = await DropdownDesk();
        var picked = await ActRunnerTests.Run(host, null, "w1", new ActSelect { Find = new ActQuery { Role = "combobox", Name = "Size" }, Option = asked });
        picked.Steps[0].Effect.Should().Be("confirmed");
        picked.Steps[0].Evidence![0].Detail.Should().Contain(shown);
        desk.Performed.Should().Equal("n7:select");
        var again = await ActRunnerTests.Run(host, null, "w1", new ActSelect { Find = new ActQuery { Role = "combobox", Name = "Size" }, Option = "Large" });
        again.Steps[0].Delivery.Should().Be("not_delivered");
    }

    [Fact]
    public async Task Setting_a_dropdowns_value_chooses_the_option()
    {
        var (desk, host) = await DropdownDesk();
        desk.Refuses.Add("n5:set_value");
        var set = await ActRunnerTests.Run(host, null, "w1", new ActSetValue { Find = new ActQuery { Role = "combobox", Name = "Size" }, Value = "Large" });
        set.Ok.Should().BeTrue();
        desk.Values["n5"].Should().Be("Large");
    }

    [Fact]
    public async Task A_choice_the_dropdown_does_not_show_is_not_confirmed()
    {
        var (desk, host) = await DropdownDesk();
        desk.OnPerform = null;
        var picked = await ActRunnerTests.Run(host, null, "w1", new ActSelect { Find = new ActQuery { Role = "combobox", Name = "Size" }, Option = "Large" });
        picked.Steps[0].Effect.Should().Be("suspected_noop");
        picked.Steps[0].Evidence![0].Detail.Should().Contain("Small");
    }

    [Fact]
    public async Task Half_of_the_day_that_reads_as_a_word_is_set_by_its_number()
    {
        var (desk, host) = await ActRunnerTests.StartAsync(d =>
        {
            d.Nodes.AddRange([Desk.Node(4, 0, 1, Role.Group, "Alarm"), Desk.Node(5, 4, 2, Role.SpinButton, "Hours"), Desk.Node(6, 4, 2, Role.SpinButton, "Minutes"), Desk.Node(7, 4, 2, Role.SpinButton, "AM/PM")]);
            foreach (var (id, range) in new[] { ("n6", "1..12"), ("n7", "0..59"), ("n8", "1..2") }) { d.Values[id] = "0"; d.Ranges[id] = range; d.Refuses.Add(id + ":set_value"); }
            d.OnText = (id, text) => id is "n6" or "n7" ? text : null;
            d.OnKey = key =>
            {
                if (key != "up") return;
                d.Numbers["n8"] = d.Numbers.GetValueOrDefault("n8") == "1" ? "2" : "1";
                d.Values["n8"] = d.Numbers["n8"] == "1" ? "AM" : "PM";
            };
        });
        var set = await ActRunnerTests.Run(host, null, "w1", new ActSetValue { Find = new ActQuery { Name = "Alarm" }, Value = "14:05" });
        set.Steps[0].Effect.Should().Be("confirmed", set.Steps[0].Error?.Message);
        desk.Values["n8"].Should().Be("PM");
    }

    [Fact]
    public async Task An_option_whose_selection_the_app_ignores_is_pressed()
    {
        var (desk, host) = await DropdownDesk();
        desk.OnPerform = () => { if (desk.Performed[^1] == "n7:press") desk.Values["n5"] = "Large"; };
        var picked = await ActRunnerTests.Run(host, null, "w1", new ActSelect { Find = new ActQuery { Role = "combobox", Name = "Size" }, Option = "Large" });
        picked.Steps[0].Effect.Should().Be("confirmed");
        desk.Performed.Should().Equal("n7:select", "n7:press");
    }

    [Fact]
    public async Task An_option_that_is_not_there_is_refused_with_the_names_and_the_list_is_closed()
    {
        var (desk, host) = await DropdownDesk();
        var picked = await ActRunnerTests.Run(host, null, "w1", new ActSelect { Find = new ActQuery { Role = "combobox", Name = "Size" }, Option = "Huge" });
        picked.Steps[0].Error!.Code.Should().Be("option_not_found");
        picked.Steps[0].Error!.Message.Should().Contain("\"Small\", \"Large\"");
        desk.Performed.Should().Equal("n5:expand", "n5:collapse");
    }

    [Fact]
    public async Task A_list_that_opens_elsewhere_gives_the_option_and_what_was_there_before_does_not()
    {
        var (desk, host) = await DropdownDesk();
        // The page already has a list with a row of the same name.
        desk.Nodes.Add(Desk.Node(7, 0, 1, Role.ListItem, "Lisbon"));
        desk.Nodes.Add(Desk.Node(8, 0, 1, Role.MenuButton, "City"));
        desk.OnPerform = () =>
        {
            if (desk.Performed[^1] == "n9:expand") desk.Nodes.Add(Desk.Node(9, 0, 1, Role.Option, "Lisbon"));
            if (desk.Performed[^1] == "n10:select") { desk.Nodes.RemoveAt(9); desk.Values["n9"] = "Lisbon"; }
        };
        var picked = await ActRunnerTests.Run(host, null, "w1", new ActSelect { Find = new ActQuery { Role = "menubutton", Name = "City" }, Option = "Lisbon" });
        picked.Steps[0].Effect.Should().Be("confirmed");
        desk.Performed.Should().Equal("n9:expand", "n10:select");
    }

    [Fact]
    public void Two_options_of_one_name_are_not_chosen_between_and_a_row_with_its_cell_is_one()
    {
        Choices.Pick([Desk.Node(0, null, 0, Role.Option, "A"), Desk.Node(1, null, 0, Role.Option, "A")], "A", out var several).Should().BeNull();
        several.Should().BeTrue();
        Choices.Pick([Desk.Node(0, null, 0, Role.Row, "A"), Desk.Node(1, 0, 1, Role.Cell, "A")], "A", out several)!.Role.Role.Should().Be(Role.Row);
        Choices.Pick([Desk.Node(0, null, 0, Role.Option, "• A")], "A", out several)!.Index.Should().Be(0);
        Choices.Pick([Desk.Node(0, null, 0, Role.Option, "a"), Desk.Node(1, null, 0, Role.Option, "A")], "A", out several)!.Index.Should().Be(1);
    }

    /// <summary>n5 is the date field; n6, n7, n8 its month, day and year, which take digits only from the keyboard.</summary>
    private static Task<(Desk Desk, ActHost Host)> DateDesk()
    {
        void Fill(Desk desk)
        {
        desk.Nodes.AddRange([Desk.Node(4, 0, 1, Role.TextBox, "Delivery"), Desk.Node(5, 4, 2, Role.SpinButton, "Month"), Desk.Node(6, 4, 2, Role.SpinButton, "Day"), Desk.Node(7, 4, 2, Role.SpinButton, "Year")]);
        foreach (var (id, range) in new[] { ("n6", "1..12"), ("n7", "1..31"), ("n8", "1..275760") })
        {
            desk.Values[id] = "0";
            desk.Ranges[id] = range;
            desk.Refuses.Add(id + ":set_value");
        }
        desk.OnText = (id, text) => id is "n6" or "n7" or "n8" ? int.Parse(text).ToString() : null;
        }
        return ActRunnerTests.StartAsync(Fill);
    }

    /// <summary>n5 is a closed dropdown with n6 Small and n7 Large, which shows what was selected.</summary>
    private static Task<(Desk Desk, ActHost Host)> DropdownDesk()
    {
        void Fill(Desk desk)
        {
        desk.Nodes.AddRange([Desk.Node(4, 0, 1, Role.ComboBox, "Size"), Desk.Node(5, 4, 2, Role.Option, "Small"), Desk.Node(6, 4, 2, Role.Option, "Large")]);
        desk.Values["n5"] = "Small";
        desk.OnPerform = () => { if (desk.Performed[^1] == "n7:select") desk.Values["n5"] = "Large"; };
        }
        return ActRunnerTests.StartAsync(Fill);
    }
}
