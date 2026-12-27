namespace HPD.ML.MulticlassClassification;

/// <summary>Refuses options that cannot work, when a learner is made.</summary>
internal static class OptionCheck
{
    public static void Classes(int? count)
    {
        if (count < 2)
            throw new ArgumentException($"NumberOfClasses is {count}, but there must be at least 2. Leave it out to take it from the data.");
    }

    public static void AtLeastZero(double value, string option)
    {
        if (!(value >= 0 && double.IsFinite(value)))
            throw new ArgumentException($"{option} is {value}, but it must be 0 or more, and finite.");
    }

    public static void AtLeastOne(int value, string option)
    {
        if (value < 1)
            throw new ArgumentException($"{option} is {value}, but it must be at least 1.");
    }
}
