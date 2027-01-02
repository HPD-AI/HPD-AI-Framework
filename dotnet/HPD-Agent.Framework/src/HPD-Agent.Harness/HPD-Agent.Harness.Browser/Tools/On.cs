using System.ComponentModel;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>
/// Something on a page, for steps, looks and pictures alike: by its ref, by its words, or by a point of a picture. In an answer a thing is the same object, so that it can be
/// copied into the next step; that step is refused when the thing has another name by then.
/// </summary>
[AIRecursiveContract(MaxDepth = 4)]
[Description("Something on the page: by ref, by words, or a point of a picture. With a ref and words both have to fit.")]
public sealed record On
{
    [Description("The ref the page's text gave it, e.g. \"b12\".")] public string? Ref { get; init; }
    [Description("What it is: button, link, textbox, checkbox, combobox, heading, row, ...")] public string? Role { get; init; }
    [Description("What it is called. An exact name beats a part of one.")] public string? Name { get; init; }
    [Description("Words in it.")] public string? Text { get; init; }
    [Description("How it is: checked, expanded, disabled, focused, ...")] public string? State { get; init; }
    [Description("What it is in, or what the row, card or item around it holds too, e.g. {\"text\": \"Blue mug\"}.")] public On? In { get; init; }
    [Description("Which of several, from 0. Without it several are refused, with what they are.")] public int? Nth { get; init; }
    [Description("A picture's name, e.g. \"cap-3\", with x and y in its pixels: for what has no ref.")] public string? Capture { get; init; }
    public double? X { get; init; }
    public double? Y { get; init; }
    [Description("With height: a part of the picture, to look at closer.")] public double? Width { get; init; }
    public double? Height { get; init; }
}
